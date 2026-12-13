using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Services.Providers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Import
{
    public interface IImportQueueService
    {
        Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueSongImportAsync(Guid discoveredSongId, string adminIdentity, CancellationToken ct = default);
        Task EnqueueExistingJobIdAsync(Guid jobId, CancellationToken ct = default);
        Task<(bool Cancelled, string Message)> CancelJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default);
        Task<(bool Requeued, string Message, ImportJob? Job)> RetryJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default);
        ChannelReader<Guid> Reader { get; }
        CancellationTokenSource RegisterJobCancellation(Guid jobId, CancellationToken hostToken);
        void UnregisterJobCancellation(Guid jobId);
    }

    public class ImportQueueService : IImportQueueService
    {
        private readonly Channel<Guid> _channel;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ImportQueueService> _logger;
        private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeCancellations = new();

        public ImportQueueService(IServiceScopeFactory scopeFactory, ILogger<ImportQueueService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        }

        public ChannelReader<Guid> Reader => _channel.Reader;

        public async Task EnqueueExistingJobIdAsync(Guid jobId, CancellationToken ct = default)
        {
            await _channel.Writer.WriteAsync(jobId, ct);
        }

        public CancellationTokenSource RegisterJobCancellation(Guid jobId, CancellationToken hostToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            _activeCancellations[jobId] = cts;
            return cts;
        }

        public void UnregisterJobCancellation(Guid jobId)
        {
            if (_activeCancellations.TryRemove(jobId, out var cts))
            {
                cts.Dispose();
            }
        }

        public async Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueSongImportAsync(
            Guid discoveredSongId,
            string adminIdentity,
            CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var discovered = await db.DiscoveredSongs.FindAsync(new object[] { discoveredSongId }, ct);
            if (discovered == null)
                return (false, "Discovered song record not found.", null);

            if (!discovered.IsDistributionAuthorized || string.IsNullOrWhiteSpace(discovered.AuthorizedAudioSourceUrl))
                return (false, $"Cannot import '{discovered.Title}': distribution authorization is not verified.", null);

            if (discovered.Status != ImportSongStatus.Approved)
                return (false, $"Cannot import '{discovered.Title}': song must be Approved first (current status: {discovered.Status}).", null);

            // Prevent duplicate concurrent imports for the same discovered song
            var activeJobExists = await db.ImportJobs.AnyAsync(j =>
                j.DiscoveredSongId == discoveredSongId &&
                (j.Status == ImportJobStatus.Queued || j.Status == ImportJobStatus.Processing), ct);

            if (activeJobExists)
                return (false, $"An import job is already queued or running for '{discovered.Title}'.", null);

            var job = new ImportJob
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = discoveredSongId,
                Status = ImportJobStatus.Queued,
                ProgressPercent = 0,
                CurrentStep = "Queued for background import",
                AttemptCount = 0,
                MaxRetries = 3,
                TriggeredByAdmin = adminIdentity,
                QueuedAt = DateTime.UtcNow
            };

            db.ImportJobs.Add(job);
            db.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = discoveredSongId,
                ImportJobId = job.Id,
                SongTitle = discovered.Title,
                Action = "ImportQueued",
                AdminIdentity = adminIdentity,
                SourceInfo = discovered.SourceName,
                RightsVerificationStatus = discovered.LicenseStatus,
                FinalStatus = "Queued",
                Details = "Background import job queued."
            });

            await db.SaveChangesAsync(ct);
            await _channel.Writer.WriteAsync(job.Id, ct);

            _logger.LogInformation("Queued import job {JobId} for '{Title}' by {Admin}", job.Id, discovered.Title, adminIdentity);
            return (true, $"Queued import job for '{discovered.Title}'.", job);
        }

        public async Task<(bool Cancelled, string Message)> CancelJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var job = await db.ImportJobs
                .Include(j => j.DiscoveredSong)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            if (job == null) return (false, "Import job not found.");

            if (job.Status == ImportJobStatus.Completed || job.Status == ImportJobStatus.Cancelled)
                return (false, $"Job is already {job.Status}.");

            job.CancellationRequested = true;

            if (job.Status == ImportJobStatus.Queued)
            {
                job.Status = ImportJobStatus.Cancelled;
                job.CurrentStep = "Cancelled by administrator";
                job.CompletedAt = DateTime.UtcNow;
                if (job.DiscoveredSong != null && job.DiscoveredSong.Status == ImportSongStatus.Importing)
                {
                    job.DiscoveredSong.Status = ImportSongStatus.Approved;
                }
            }

            if (_activeCancellations.TryGetValue(jobId, out var activeCts))
            {
                activeCts.Cancel();
            }

            db.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = job.DiscoveredSongId,
                ImportJobId = job.Id,
                SongTitle = job.DiscoveredSong?.Title ?? "Unknown",
                Action = "Cancelled",
                AdminIdentity = adminIdentity,
                SourceInfo = job.DiscoveredSong?.SourceName ?? "",
                RightsVerificationStatus = job.DiscoveredSong?.LicenseStatus ?? "",
                FinalStatus = "Cancelled",
                Details = "Job cancellation requested by administrator."
            });

            await db.SaveChangesAsync(ct);
            return (true, "Import job cancellation processed.");
        }

        public async Task<(bool Requeued, string Message, ImportJob? Job)> RetryJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var oldJob = await db.ImportJobs
                .Include(j => j.DiscoveredSong)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            if (oldJob == null || oldJob.DiscoveredSong == null)
                return (false, "Import job not found.", null);

            if (oldJob.Status != ImportJobStatus.Failed && oldJob.Status != ImportJobStatus.Cancelled)
                return (false, $"Only Failed or Cancelled jobs can be retried (current status: {oldJob.Status}).", null);

            var song = oldJob.DiscoveredSong;
            if (!song.IsDistributionAuthorized)
                return (false, $"Cannot retry '{song.Title}': distribution authorization is not verified.", null);

            song.Status = ImportSongStatus.Approved;
            song.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var result = await EnqueueSongImportAsync(song.Id, adminIdentity, ct);
            return (result.Enqueued, result.Message, result.Job);
        }
    }

    public class AudioImportWorker : BackgroundService
    {
        private readonly IImportQueueService _queueService;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IMemoryCache _cache;
        private readonly ILogger<AudioImportWorker> _logger;

        public AudioImportWorker(
            IImportQueueService queueService,
            IServiceScopeFactory scopeFactory,
            IMemoryCache cache,
            ILogger<AudioImportWorker> logger)
        {
            _queueService = queueService;
            _scopeFactory = scopeFactory;
            _cache = cache;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("AudioImportWorker background pipeline started.");

            // Recover any queued jobs left over from previous app restart
            await RecoverPendingJobsAsync(stoppingToken);

            await foreach (var jobId in _queueService.Reader.ReadAllAsync(stoppingToken))
            {
                using var cts = _queueService.RegisterJobCancellation(jobId, stoppingToken);
                try
                {
                    await ProcessJobAsync(jobId, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning("Import job {JobId} was cancelled.", jobId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception while processing import job {JobId}", jobId);
                }
                finally
                {
                    _queueService.UnregisterJobCancellation(jobId);
                }
            }
        }

        private async Task RecoverPendingJobsAsync(CancellationToken stoppingToken)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

                var stuckOrQueued = await db.ImportJobs
                    .Where(j => j.Status == ImportJobStatus.Queued || j.Status == ImportJobStatus.Processing)
                    .OrderBy(j => j.QueuedAt)
                    .ToListAsync(stoppingToken);

                foreach (var job in stuckOrQueued)
                {
                    if (job.Status == ImportJobStatus.Processing)
                    {
                        job.Status = ImportJobStatus.Queued;
                        job.CurrentStep = "Re-queued after server restart";
                    }
                    await db.SaveChangesAsync(stoppingToken);
                    await _queueService.EnqueueExistingJobIdAsync(job.Id, stoppingToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not recover pending import jobs on startup (database may not be migrated yet).");
            }
        }

        private async Task ProcessJobAsync(Guid jobId, CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();
            var storageService = scope.ServiceProvider.GetRequiredService<IR2StorageService>();
            var duplicateService = scope.ServiceProvider.GetRequiredService<IDuplicateDetectionService>();
            var audioProviders = scope.ServiceProvider.GetServices<IAuthorizedAudioProvider>();
            var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
            var localCatalogProvider = scope.ServiceProvider.GetRequiredService<LocalAuthorizedCatalogProvider>();

            var job = await db.ImportJobs
                .Include(j => j.DiscoveredSong)
                .ThenInclude(d => d!.ProviderConfig)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            if (job == null || job.DiscoveredSong == null) return;
            if (job.CancellationRequested || job.Status == ImportJobStatus.Cancelled)
            {
                job.Status = ImportJobStatus.Cancelled;
                job.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return;
            }

            var songRecord = job.DiscoveredSong;
            var adminId = job.TriggeredByAdmin ?? songRecord.ApprovedByAdmin ?? "system";

            async Task UpdateProgressAsync(int percent, string step)
            {
                ct.ThrowIfCancellationRequested();
                job.ProgressPercent = percent;
                job.CurrentStep = step;
                await db.SaveChangesAsync(ct);
            }

            try
            {
                job.Status = ImportJobStatus.Processing;
                job.StartedAt = DateTime.UtcNow;
                job.AttemptCount++;
                songRecord.Status = ImportSongStatus.Importing;
                songRecord.UpdatedAt = DateTime.UtcNow;
                await UpdateProgressAsync(5, "Verifying distribution authorization");

                // Strict Copyright & Authorization Gate
                if (!songRecord.IsDistributionAuthorized || string.IsNullOrWhiteSpace(songRecord.AuthorizedAudioSourceUrl))
                {
                    throw new InvalidOperationException("Distribution authorization is not verified. Publishing blocked.");
                }

                // Mandatory field check
                await UpdateProgressAsync(15, "Validating mandatory metadata");
                if (string.IsNullOrWhiteSpace(songRecord.Title) ||
                    (string.IsNullOrWhiteSpace(songRecord.Singer) && string.IsNullOrWhiteSpace(songRecord.MusicDirector)))
                {
                    throw new InvalidOperationException("Mandatory metadata missing (Title and Singer/MusicDirector required).");
                }

                // Metadata Duplicate Check
                await UpdateProgressAsync(25, "Checking catalog for metadata duplicates");
                var artistDisplay = !string.IsNullOrWhiteSpace(songRecord.MusicDirector)
                    ? songRecord.MusicDirector
                    : songRecord.Singer;
                var albumDisplay = !string.IsNullOrWhiteSpace(songRecord.MovieName)
                    ? songRecord.MovieName
                    : songRecord.AlbumName;

                var metaDup = await duplicateService.CheckCatalogDuplicateAsync(
                    songRecord.Title,
                    !string.IsNullOrWhiteSpace(songRecord.Singer) ? songRecord.Singer : artistDisplay,
                    albumDisplay,
                    null,
                    null,
                    ct);

                if (metaDup.IsDuplicate && !songRecord.UpdateExistingRequested)
                {
                    songRecord.IsDuplicate = true;
                    songRecord.DuplicateSongId = metaDup.ExistingSongId;
                    songRecord.DuplicateReason = metaDup.Reason;
                    throw new InvalidOperationException($"Duplicate song detected: {metaDup.Reason} Enable 'Approve Update Existing' to update.");
                }

                // Fetch audio from authorized source
                await UpdateProgressAsync(40, "Retrieving audio from authorized provider");
                var provider = audioProviders.FirstOrDefault(p => p.CanHandle(songRecord.ProviderConfig, songRecord));
                if (provider == null)
                {
                    throw new InvalidOperationException("No authorized audio provider can handle this source.");
                }

                var audioResult = await provider.FetchAuthorizedAudioAsync(songRecord.ProviderConfig, songRecord, ct);
                if (!audioResult.Success || audioResult.AudioStream == null)
                {
                    throw new InvalidOperationException(audioResult.ErrorMessage ?? "Failed to retrieve audio from authorized provider.");
                }

                await using var audioStream = audioResult.AudioStream;

                // Validate audio format & file integrity
                await UpdateProgressAsync(55, "Validating audio format, size, and SHA-256 checksum");
                var (isValidAudio, detectedFormat, normalizedContentType, validationError) = AudioValidationHelper.ValidateAudioStream(
                    audioStream,
                    audioResult.FileName,
                    audioResult.ContentType);

                if (!isValidAudio)
                {
                    throw new InvalidOperationException(validationError ?? "Audio validation failed.");
                }

                var checksum = await AudioValidationHelper.ComputeSha256Async(audioStream, ct);
                songRecord.FileChecksumSha256 = checksum;
                songRecord.AudioFormat = detectedFormat;

                // Check binary checksum duplicate
                var checksumDup = await duplicateService.CheckCatalogDuplicateAsync(
                    songRecord.Title,
                    artistDisplay,
                    albumDisplay,
                    checksum,
                    songRecord.UpdateExistingRequested ? songRecord.DuplicateSongId : null,
                    ct);

                if (checksumDup.IsDuplicate && !songRecord.UpdateExistingRequested)
                {
                    songRecord.IsDuplicate = true;
                    songRecord.DuplicateSongId = checksumDup.ExistingSongId;
                    songRecord.DuplicateReason = checksumDup.Reason;
                    throw new InvalidOperationException($"Exact binary checksum duplicate detected: {checksumDup.Reason}");
                }

                // Retrieve & upload artwork to R2 if available
                await UpdateProgressAsync(70, "Processing album artwork to Cloudflare R2");
                string? storedArtworkKey = await TryUploadArtworkToR2Async(
                    songRecord.ArtworkUrl,
                    storageService,
                    httpClientFactory,
                    localCatalogProvider,
                    ct);

                // Upload audio file using existing Cloudflare R2 storage service
                await UpdateProgressAsync(85, "Uploading audio track to Cloudflare R2");
                audioStream.Position = 0;
                var uploadedFileKey = await storageService.UploadFileAsync(audioStream, audioResult.FileName, normalizedContentType);

                // Associate normalized Artist, Movie, Album, Genre & save Song
                await UpdateProgressAsync(95, "Saving song metadata and entity relationships");
                var artistEntity = await GetOrCreateArtistAsync(db, artistDisplay, ct);
                var movieEntity = !string.IsNullOrWhiteSpace(songRecord.MovieName)
                    ? await GetOrCreateMovieAsync(db, songRecord.MovieName, songRecord.ReleaseYear, songRecord.Language, ct)
                    : null;
                var albumEntity = !string.IsNullOrWhiteSpace(albumDisplay)
                    ? await GetOrCreateAlbumAsync(db, albumDisplay, songRecord.ReleaseYear, storedArtworkKey, movieEntity?.Id, ct)
                    : null;
                var genreEntity = !string.IsNullOrWhiteSpace(songRecord.Genre)
                    ? await GetOrCreateGenreAsync(db, songRecord.Genre, ct)
                    : null;

                Song catalogSong;
                string historyAction;

                if (songRecord.UpdateExistingRequested && songRecord.DuplicateSongId.HasValue)
                {
                    catalogSong = await db.Songs.FindAsync(new object[] { songRecord.DuplicateSongId.Value }, ct)
                        ?? new Song { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };

                    bool isNew = db.Entry(catalogSong).State == EntityState.Detached;
                    if (!isNew && !string.IsNullOrWhiteSpace(catalogSong.FileKey))
                    {
                        try { await storageService.DeleteFileAsync(catalogSong.FileKey); } catch { }
                    }

                    catalogSong.Title = songRecord.Title;
                    catalogSong.Artist = artistDisplay;
                    catalogSong.Album = albumDisplay;
                    catalogSong.FileKey = uploadedFileKey;
                    catalogSong.ContentType = normalizedContentType;
                    catalogSong.Duration = songRecord.EstimatedDuration ?? catalogSong.Duration;
                    catalogSong.FileSize = audioResult.FileSize;
                    if (!string.IsNullOrWhiteSpace(storedArtworkKey))
                        catalogSong.ArtworkUri = storedArtworkKey;
                    catalogSong.Singer = songRecord.Singer;
                    catalogSong.MusicDirector = songRecord.MusicDirector;
                    catalogSong.Lyricist = songRecord.Lyricist;
                    catalogSong.MovieName = songRecord.MovieName;
                    catalogSong.ReleaseYear = songRecord.ReleaseYear;
                    catalogSong.Genre = songRecord.Genre;
                    catalogSong.ChecksumSha256 = checksum;
                    catalogSong.SourceName = songRecord.SourceName;
                    catalogSong.LicenseStatus = "Authorized";
                    catalogSong.ArtistId = artistEntity.Id;
                    catalogSong.AlbumId = albumEntity?.Id;
                    catalogSong.MovieId = movieEntity?.Id;
                    catalogSong.GenreId = genreEntity?.Id;

                    if (isNew) db.Songs.Add(catalogSong);
                    historyAction = "UpdatedExisting";
                }
                else
                {
                    catalogSong = new Song
                    {
                        Id = Guid.NewGuid(),
                        Title = songRecord.Title,
                        Artist = artistDisplay,
                        Album = albumDisplay,
                        FileKey = uploadedFileKey,
                        ContentType = normalizedContentType,
                        Duration = songRecord.EstimatedDuration ?? 0,
                        FileSize = audioResult.FileSize,
                        ArtworkUri = storedArtworkKey,
                        Singer = songRecord.Singer,
                        MusicDirector = songRecord.MusicDirector,
                        Lyricist = songRecord.Lyricist,
                        MovieName = songRecord.MovieName,
                        ReleaseYear = songRecord.ReleaseYear,
                        Genre = songRecord.Genre,
                        ChecksumSha256 = checksum,
                        SourceName = songRecord.SourceName,
                        LicenseStatus = "Authorized",
                        ArtistId = artistEntity.Id,
                        AlbumId = albumEntity?.Id,
                        MovieId = movieEntity?.Id,
                        GenreId = genreEntity?.Id,
                        CreatedAt = DateTime.UtcNow
                    };
                    db.Songs.Add(catalogSong);
                    historyAction = "Uploaded";
                }

                songRecord.PublishedSongId = catalogSong.Id;
                songRecord.Status = ImportSongStatus.Uploaded;
                songRecord.UpdatedAt = DateTime.UtcNow;

                job.Status = ImportJobStatus.Completed;
                job.ProgressPercent = 100;
                job.CurrentStep = "Completed & Published";
                job.CompletedAt = DateTime.UtcNow;

                db.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = songRecord.Id,
                    ImportJobId = job.Id,
                    SongId = catalogSong.Id,
                    SongTitle = catalogSong.Title,
                    Action = historyAction,
                    AdminIdentity = adminId,
                    SourceInfo = songRecord.SourceName,
                    RightsVerificationStatus = songRecord.LicenseStatus,
                    FinalStatus = "Uploaded",
                    Details = $"Uploaded to R2 ({uploadedFileKey}), format={detectedFormat}, size={audioResult.FileSize} bytes."
                });

                await db.SaveChangesAsync(ct);

                // Evict cached song lists so platform catalog reflects update immediately
                _cache.Remove("songs_list_all");
                _cache.Remove($"song_metadata_{catalogSong.Id}");
            }
            catch (OperationCanceledException)
            {
                job.Status = ImportJobStatus.Cancelled;
                job.CurrentStep = "Cancelled";
                job.CompletedAt = DateTime.UtcNow;
                songRecord.Status = ImportSongStatus.Approved;
                songRecord.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Import job {JobId} failed for '{Title}'", jobId, songRecord.Title);
                job.Status = ImportJobStatus.Failed;
                job.ErrorMessage = ex.Message;
                job.CurrentStep = "Failed";
                job.CompletedAt = DateTime.UtcNow;
                songRecord.Status = ImportSongStatus.Failed;
                songRecord.UpdatedAt = DateTime.UtcNow;

                db.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = songRecord.Id,
                    ImportJobId = job.Id,
                    SongTitle = songRecord.Title,
                    Action = "Failed",
                    AdminIdentity = adminId,
                    SourceInfo = songRecord.SourceName,
                    RightsVerificationStatus = songRecord.LicenseStatus,
                    FinalStatus = "Failed",
                    ErrorDetails = ex.Message
                });

                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        private async Task<string?> TryUploadArtworkToR2Async(
            string? artworkUrl,
            IR2StorageService storageService,
            IHttpClientFactory httpClientFactory,
            LocalAuthorizedCatalogProvider localCatalog,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(artworkUrl)) return null;

            try
            {
                if (artworkUrl.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = artworkUrl.Substring("local://".Length).TrimStart('/', '\\');
                    var root = localCatalog.GetStagingRootPath();
                    var full = Path.GetFullPath(Path.Combine(root, rel));
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                        return null;

                    await using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var ext = Path.GetExtension(full).ToLowerInvariant();
                    var ctType = ext == ".png" ? "image/png" : ext == ".webp" ? "image/webp" : "image/jpeg";
                    return await storageService.UploadFileAsync(fs, Path.GetFileName(full), ctType);
                }

                if (Uri.TryCreate(artworkUrl, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    var client = httpClientFactory.CreateClient("AuthorizedAudioClient");
                    using var resp = await client.GetAsync(uri, ct);
                    if (!resp.IsSuccessStatusCode) return null;

                    var contentType = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                    if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;

                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length == 0 || bytes.Length > 10 * 1024 * 1024) return null;

                    var ext = contentType.Contains("png") ? "png" : contentType.Contains("webp") ? "webp" : "jpg";
                    using var ms = new MemoryStream(bytes);
                    return await storageService.UploadFileAsync(ms, $"artwork.{ext}", contentType);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Non-fatal error uploading artwork from {Url}", artworkUrl);
            }

            return null;
        }

        private static async Task<ArtistEntity> GetOrCreateArtistAsync(MusicDbContext db, string name, CancellationToken ct)
        {
            var normalized = DuplicateDetectionService.Normalize(name);
            var existing = await db.Artists.FirstOrDefaultAsync(a => a.NormalizedName == normalized, ct);
            if (existing != null) return existing;

            var entity = new ArtistEntity { Id = Guid.NewGuid(), Name = name.Trim(), NormalizedName = normalized };
            db.Artists.Add(entity);
            return entity;
        }

        private static async Task<Movie> GetOrCreateMovieAsync(MusicDbContext db, string title, int? year, string language, CancellationToken ct)
        {
            var normalized = DuplicateDetectionService.Normalize(title);
            var existing = await db.Movies.FirstOrDefaultAsync(m => m.NormalizedTitle == normalized, ct);
            if (existing != null) return existing;

            var entity = new Movie { Id = Guid.NewGuid(), Title = title.Trim(), NormalizedTitle = normalized, ReleaseYear = year, Language = language };
            db.Movies.Add(entity);
            return entity;
        }

        private static async Task<AlbumEntity> GetOrCreateAlbumAsync(MusicDbContext db, string title, int? year, string? artworkUri, Guid? movieId, CancellationToken ct)
        {
            var normalized = DuplicateDetectionService.Normalize(title);
            var existing = await db.Albums.FirstOrDefaultAsync(a => a.NormalizedTitle == normalized, ct);
            if (existing != null) return existing;

            var entity = new AlbumEntity { Id = Guid.NewGuid(), Title = title.Trim(), NormalizedTitle = normalized, ReleaseYear = year, ArtworkUri = artworkUri, MovieId = movieId };
            db.Albums.Add(entity);
            return entity;
        }

        private static async Task<Genre> GetOrCreateGenreAsync(MusicDbContext db, string name, CancellationToken ct)
        {
            var normalized = DuplicateDetectionService.Normalize(name);
            var existing = await db.Genres.FirstOrDefaultAsync(g => g.NormalizedName == normalized, ct);
            if (existing != null) return existing;

            var entity = new Genre { Id = Guid.NewGuid(), Name = name.Trim(), NormalizedName = normalized };
            db.Genres.Add(entity);
            return entity;
        }
    }
}
