using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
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
    public class QueueItemRequest
    {
        public Guid ItemId { get; set; }
        public bool AutoPublish { get; set; }
    }

    public interface IImportQueueService
    {
        Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueSongImportAsync(
            Guid discoveredSongId,
            string adminIdentity,
            bool autoPublish = false,
            CancellationToken ct = default);

        Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueBulkImportAsync(
            IReadOnlyList<Guid> discoveredSongIds,
            string batchName,
            string adminIdentity,
            bool autoPublish = false,
            bool approveUpdateExisting = false,
            CancellationToken ct = default);

        Task<(bool Cancelled, string Message)> CancelJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default);
        Task<(bool Requeued, string Message, ImportJob? Job)> RetryJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default);
        Task<(bool Requeued, string Message, ImportJobItem? Item)> RetryJobItemAsync(Guid itemId, string adminIdentity, CancellationToken ct = default);

        Task EnqueueExistingItemAsync(QueueItemRequest request, CancellationToken ct = default);
        ChannelReader<QueueItemRequest> Reader { get; }
        CancellationTokenSource RegisterItemCancellation(Guid itemId, CancellationToken hostToken);
        void UnregisterItemCancellation(Guid itemId);
    }

    public class ImportQueueService : IImportQueueService
    {
        private readonly Channel<QueueItemRequest> _channel;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ImportQueueService> _logger;
        private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeCancellations = new();

        public ImportQueueService(IServiceScopeFactory scopeFactory, ILogger<ImportQueueService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _channel = Channel.CreateUnbounded<QueueItemRequest>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        }

        public ChannelReader<QueueItemRequest> Reader => _channel.Reader;

        public async Task EnqueueExistingItemAsync(QueueItemRequest request, CancellationToken ct = default)
        {
            await _channel.Writer.WriteAsync(request, ct);
        }

        public CancellationTokenSource RegisterItemCancellation(Guid itemId, CancellationToken hostToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            _activeCancellations[itemId] = cts;
            return cts;
        }

        public void UnregisterItemCancellation(Guid itemId)
        {
            if (_activeCancellations.TryRemove(itemId, out var cts))
            {
                cts.Dispose();
            }
        }

        public Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueSongImportAsync(
            Guid discoveredSongId,
            string adminIdentity,
            bool autoPublish = false,
            CancellationToken ct = default)
        {
            return EnqueueBulkImportAsync(
                new[] { discoveredSongId },
                "Single Song Import",
                adminIdentity,
                autoPublish,
                false,
                ct);
        }

        public async Task<(bool Enqueued, string Message, ImportJob? Job)> EnqueueBulkImportAsync(
            IReadOnlyList<Guid> discoveredSongIds,
            string batchName,
            string adminIdentity,
            bool autoPublish = false,
            bool approveUpdateExisting = false,
            CancellationToken ct = default)
        {
            var distinctIds = discoveredSongIds?.Distinct().ToList() ?? new List<Guid>();
            if (distinctIds.Count == 0)
                return (false, "No songs selected for import.", null);

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var songs = await db.DiscoveredSongs
                .Where(d => distinctIds.Contains(d.Id))
                .ToListAsync(ct);

            if (songs.Count == 0)
                return (false, "Selected songs were not found.", null);

            // Prevent duplicate concurrent active jobs for the same discovered songs
            var activeSongIds = await db.ImportJobItems
                .Where(i => distinctIds.Contains(i.DiscoveredSongId) &&
                            (i.Status == ImportJobStatus.Queued || i.Status == ImportJobStatus.Processing))
                .Select(i => i.DiscoveredSongId)
                .ToListAsync(ct);

            var candidateSongs = songs.Where(s => !activeSongIds.Contains(s.Id)).ToList();
            if (candidateSongs.Count == 0)
                return (false, "All selected songs already have queued or running import jobs.", null);

            var batchJob = new ImportJob
            {
                Id = Guid.NewGuid(),
                BatchName = string.IsNullOrWhiteSpace(batchName) ? $"Bulk Import ({candidateSongs.Count} songs)" : batchName.Trim(),
                DiscoveredSongId = candidateSongs.Count == 1 ? candidateSongs[0].Id : null,
                Status = ImportJobStatus.Queued,
                TotalItems = candidateSongs.Count,
                ProgressPercent = 0,
                CurrentStep = $"Queued {candidateSongs.Count} song(s)",
                MaxRetries = 3,
                TriggeredByAdmin = adminIdentity,
                QueuedAt = DateTime.UtcNow
            };

            db.ImportJobs.Add(batchJob);

            var queuedRequests = new List<QueueItemRequest>();
            foreach (var song in candidateSongs)
            {
                if (approveUpdateExisting && song.IsDuplicate)
                {
                    song.UpdateExistingRequested = true;
                }

                var item = new ImportJobItem
                {
                    Id = Guid.NewGuid(),
                    ImportJobId = batchJob.Id,
                    DiscoveredSongId = song.Id,
                    Status = ImportJobStatus.Queued,
                    StageStatus = song.Status,
                    ProgressPercent = 0,
                    CurrentStep = "Queued",
                    MaxRetries = 3,
                    QueuedAt = DateTime.UtcNow
                };

                db.ImportJobItems.Add(item);
                queuedRequests.Add(new QueueItemRequest { ItemId = item.Id, AutoPublish = autoPublish });

                db.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = song.Id,
                    ImportJobId = batchJob.Id,
                    SongTitle = song.Title,
                    Action = "ImportQueued",
                    AdminIdentity = adminIdentity,
                    SourceInfo = song.SourceName,
                    RightsVerificationStatus = song.LicenseStatus,
                    FinalStatus = "Queued",
                    Details = $"Added to batch '{batchJob.BatchName}'."
                });
            }

            await db.SaveChangesAsync(ct);

            foreach (var req in queuedRequests)
            {
                await _channel.Writer.WriteAsync(req, ct);
            }

            _logger.LogInformation("Queued batch job {JobId} with {Count} items by {Admin}", batchJob.Id, queuedRequests.Count, adminIdentity);
            return (true, $"Queued {queuedRequests.Count} song(s) in background batch '{batchJob.BatchName}'.", batchJob);
        }

        public async Task<(bool Cancelled, string Message)> CancelJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var job = await db.ImportJobs
                .Include(j => j.Items)
                .ThenInclude(i => i.DiscoveredSong)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            if (job == null) return (false, "Import job not found.");

            if (job.Status == ImportJobStatus.Completed || job.Status == ImportJobStatus.Cancelled)
                return (false, $"Job is already {job.Status}.");

            job.CancellationRequested = true;

            foreach (var item in job.Items.Where(i => i.Status == ImportJobStatus.Queued || i.Status == ImportJobStatus.Processing))
            {
                item.CancellationRequested = true;
                if (item.Status == ImportJobStatus.Queued)
                {
                    item.Status = ImportJobStatus.Cancelled;
                    item.CurrentStep = "Cancelled by administrator";
                    item.CompletedAt = DateTime.UtcNow;
                }
                if (_activeCancellations.TryGetValue(item.Id, out var activeCts))
                {
                    activeCts.Cancel();
                }
            }

            RecalculateBatchAggregate(job);

            db.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                ImportJobId = job.Id,
                SongTitle = job.BatchName,
                Action = "Cancelled",
                AdminIdentity = adminIdentity,
                SourceInfo = "Batch Queue",
                RightsVerificationStatus = "N/A",
                FinalStatus = "Cancelled",
                Details = "Batch cancellation requested by administrator."
            });

            await db.SaveChangesAsync(ct);
            return (true, "Import job cancellation processed.");
        }

        public async Task<(bool Requeued, string Message, ImportJob? Job)> RetryJobAsync(Guid jobId, string adminIdentity, CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var job = await db.ImportJobs
                .Include(j => j.Items)
                .ThenInclude(i => i.DiscoveredSong)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            if (job == null) return (false, "Import job not found.", null);

            // Retry ONLY failed or cancelled items — never reprocess already Completed items!
            var failedItems = job.Items
                .Where(i => i.Status == ImportJobStatus.Failed || i.Status == ImportJobStatus.Cancelled)
                .ToList();

            if (failedItems.Count == 0)
                return (false, "No failed or cancelled items remain in this batch to retry.", job);

            job.Status = ImportJobStatus.Queued;
            job.CancellationRequested = false;
            job.CurrentStep = $"Retrying {failedItems.Count} failed item(s)";
            job.CompletedAt = null;
            job.ErrorMessage = null;

            var retryRequests = new List<QueueItemRequest>();
            foreach (var item in failedItems)
            {
                item.Status = ImportJobStatus.Queued;
                item.CancellationRequested = false;
                item.ErrorMessage = null;
                item.ProgressPercent = 0;
                item.CurrentStep = "Queued for retry";
                item.CompletedAt = null;

                if (item.DiscoveredSong != null)
                {
                    item.DiscoveredSong.Status = item.DiscoveredSong.IsDistributionAuthorized
                        ? ImportSongStatus.AudioAvailable
                        : ImportSongStatus.AwaitingLicenseValidation;
                    item.DiscoveredSong.UpdatedAt = DateTime.UtcNow;
                }

                db.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = item.DiscoveredSongId,
                    ImportJobId = job.Id,
                    SongTitle = item.DiscoveredSong?.Title ?? "Unknown",
                    Action = "Retried",
                    AdminIdentity = adminIdentity,
                    SourceInfo = item.DiscoveredSong?.SourceName ?? "",
                    RightsVerificationStatus = item.DiscoveredSong?.LicenseStatus ?? "",
                    FinalStatus = "Queued",
                    Details = "Failed item queued for retry without reprocessing succeeded items."
                });

                retryRequests.Add(new QueueItemRequest { ItemId = item.Id, AutoPublish = false });
            }

            RecalculateBatchAggregate(job);
            await db.SaveChangesAsync(ct);

            foreach (var req in retryRequests)
            {
                await _channel.Writer.WriteAsync(req, ct);
            }

            return (true, $"Retrying {failedItems.Count} failed item(s) without reprocessing completed tracks.", job);
        }

        public async Task<(bool Requeued, string Message, ImportJobItem? Item)> RetryJobItemAsync(Guid itemId, string adminIdentity, CancellationToken ct = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

            var item = await db.ImportJobItems
                .Include(i => i.ImportJob)
                .ThenInclude(j => j!.Items)
                .Include(i => i.DiscoveredSong)
                .FirstOrDefaultAsync(i => i.Id == itemId, ct);

            if (item == null) return (false, "Import job item not found.", null);
            if (item.Status != ImportJobStatus.Failed && item.Status != ImportJobStatus.Cancelled)
                return (false, $"Item cannot be retried from status {item.Status}.", item);

            item.Status = ImportJobStatus.Queued;
            item.CancellationRequested = false;
            item.ErrorMessage = null;
            item.ProgressPercent = 0;
            item.CurrentStep = "Queued for retry";
            item.CompletedAt = null;

            if (item.ImportJob != null)
            {
                item.ImportJob.Status = ImportJobStatus.Queued;
                item.ImportJob.CompletedAt = null;
                RecalculateBatchAggregate(item.ImportJob);
            }

            await db.SaveChangesAsync(ct);
            await _channel.Writer.WriteAsync(new QueueItemRequest { ItemId = item.Id, AutoPublish = false }, ct);
            return (true, $"Retrying '{item.DiscoveredSong?.Title ?? itemId.ToString()}'.", item);
        }

        public static void RecalculateBatchAggregate(ImportJob job)
        {
            if (job.Items == null || job.Items.Count == 0) return;

            job.TotalItems = job.Items.Count;
            job.CompletedItems = job.Items.Count(i => i.Status == ImportJobStatus.Completed);
            job.FailedItems = job.Items.Count(i => i.Status == ImportJobStatus.Failed);
            job.CancelledItems = job.Items.Count(i => i.Status == ImportJobStatus.Cancelled);

            int pendingOrActive = job.Items.Count(i => i.Status == ImportJobStatus.Queued || i.Status == ImportJobStatus.Processing);
            job.ProgressPercent = (int)Math.Round(job.Items.Average(i => i.ProgressPercent));

            if (pendingOrActive > 0)
            {
                job.Status = job.Items.Any(i => i.Status == ImportJobStatus.Processing)
                    ? ImportJobStatus.Processing
                    : ImportJobStatus.Queued;
                job.CurrentStep = $"Processed {job.CompletedItems + job.FailedItems}/{job.TotalItems} item(s)";
            }
            else
            {
                job.CompletedAt ??= DateTime.UtcNow;
                if (job.CancelledItems == job.TotalItems)
                {
                    job.Status = ImportJobStatus.Cancelled;
                    job.CurrentStep = "Cancelled";
                }
                else if (job.FailedItems == job.TotalItems)
                {
                    job.Status = ImportJobStatus.Failed;
                    job.CurrentStep = $"All {job.TotalItems} item(s) failed";
                }
                else if (job.FailedItems > 0 || job.CancelledItems > 0)
                {
                    job.Status = ImportJobStatus.PartiallyCompleted;
                    job.CurrentStep = $"{job.CompletedItems} imported, {job.FailedItems} failed";
                }
                else
                {
                    job.Status = ImportJobStatus.Completed;
                    job.CurrentStep = $"Completed all {job.TotalItems} item(s)";
                }
            }
        }
    }

    public class AudioImportWorker : BackgroundService
    {
        private readonly IImportQueueService _queueService;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IMemoryCache _cache;
        private readonly ILogger<AudioImportWorker> _logger;
        private readonly int _maxConcurrentImports;
        private readonly ConcurrentDictionary<Guid, byte> _inFlightItems = new();
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _jobAggregateLocks = new();
        private readonly SemaphoreSlim _catalogEntityLock = new(1, 1);

        public AudioImportWorker(
            IImportQueueService queueService,
            IServiceScopeFactory scopeFactory,
            IMemoryCache cache,
            ILogger<AudioImportWorker> logger,
            IConfiguration? configuration = null)
        {
            _queueService = queueService;
            _scopeFactory = scopeFactory;
            _cache = cache;
            _logger = logger;

            var configured = configuration?.GetValue<int?>("MusicImport:MaxConcurrentImports");
            if (!configured.HasValue && int.TryParse(Environment.GetEnvironmentVariable("MAX_CONCURRENT_IMPORTS"), out var envVal))
                configured = envVal;

            _maxConcurrentImports = Math.Clamp(configured ?? 3, 1, 8);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("AudioImportWorker background pipeline started (MaxConcurrentImports={Concurrency}).", _maxConcurrentImports);
            await RecoverPendingItemsAsync(stoppingToken);

            using var concurrencyGate = new SemaphoreSlim(_maxConcurrentImports, _maxConcurrentImports);
            var runningTasks = new ConcurrentDictionary<Guid, Task>();

            await foreach (var req in _queueService.Reader.ReadAllAsync(stoppingToken))
            {
                if (!_inFlightItems.TryAdd(req.ItemId, 0))
                    continue;

                await concurrencyGate.WaitAsync(stoppingToken);

                var itemTask = Task.Run(async () =>
                {
                    using var cts = _queueService.RegisterItemCancellation(req.ItemId, stoppingToken);
                    try
                    {
                        await ProcessItemAsync(req, cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogWarning("Import item {ItemId} was cancelled.", req.ItemId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unhandled exception while processing import item {ItemId}", req.ItemId);
                    }
                    finally
                    {
                        _queueService.UnregisterItemCancellation(req.ItemId);
                        _inFlightItems.TryRemove(req.ItemId, out _);
                        runningTasks.TryRemove(req.ItemId, out _);
                        concurrencyGate.Release();
                    }
                }, CancellationToken.None);

                runningTasks[req.ItemId] = itemTask;
            }

            await Task.WhenAll(runningTasks.Values);
        }

        private async Task RecoverPendingItemsAsync(CancellationToken stoppingToken)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();

                var stuckItems = await db.ImportJobItems
                    .Where(i => i.Status == ImportJobStatus.Queued || i.Status == ImportJobStatus.Processing)
                    .OrderBy(i => i.QueuedAt)
                    .ToListAsync(stoppingToken);

                foreach (var item in stuckItems)
                {
                    if (item.Status == ImportJobStatus.Processing)
                    {
                        item.Status = ImportJobStatus.Queued;
                        item.CurrentStep = "Re-queued after server restart";
                    }
                    await db.SaveChangesAsync(stoppingToken);
                    await _queueService.EnqueueExistingItemAsync(new QueueItemRequest { ItemId = item.Id, AutoPublish = false }, stoppingToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not recover pending import items on startup.");
            }
        }

        private async Task ProcessItemAsync(QueueItemRequest req, CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();
            var storageService = scope.ServiceProvider.GetRequiredService<IR2StorageService>();
            var duplicateService = scope.ServiceProvider.GetRequiredService<IDuplicateDetectionService>();
            var metadataEnrichment = scope.ServiceProvider.GetRequiredService<IAiMetadataEnrichmentService>();
            var audioProviders = scope.ServiceProvider.GetServices<IAuthorizedAudioProvider>();
            var httpClientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
            var localCatalogProvider = scope.ServiceProvider.GetRequiredService<LocalAuthorizedCatalogProvider>();

            var item = await db.ImportJobItems
                .Include(i => i.ImportJob)
                .Include(i => i.DiscoveredSong)
                .ThenInclude(d => d!.ProviderConfig)
                .FirstOrDefaultAsync(i => i.Id == req.ItemId, ct);

            if (item == null || item.DiscoveredSong == null || item.ImportJob == null) return;

            var jobId = item.ImportJobId;
            var cancellationRequested = item.ImportJob.CancellationRequested;
            var adminId = item.ImportJob.TriggeredByAdmin ?? item.DiscoveredSong.ApprovedByAdmin ?? "system";
            var songRecord = item.DiscoveredSong;

            if (item.CancellationRequested || cancellationRequested || item.Status == ImportJobStatus.Cancelled)
            {
                item.Status = ImportJobStatus.Cancelled;
                item.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                await RecalculateAndSaveJobAggregateAsync(jobId, CancellationToken.None);
                return;
            }

            async Task UpdateProgressAsync(int percent, string step, ImportSongStatus stage)
            {
                ct.ThrowIfCancellationRequested();
                item.ProgressPercent = percent;
                item.CurrentStep = step;
                item.StageStatus = stage;
                songRecord.Status = stage;
                songRecord.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                await RecalculateAndSaveJobAggregateAsync(jobId, ct);
            }

            try
            {
                item.Status = ImportJobStatus.Processing;
                item.StartedAt ??= DateTime.UtcNow;
                item.AttemptCount++;

                // Stage 1: Source & License Validation
                await UpdateProgressAsync(10, "Source & license validation", ImportSongStatus.AwaitingLicenseValidation);

                bool isYouTubeEmbed = string.Equals(songRecord.PlaybackType, "YouTubeEmbed", StringComparison.OrdinalIgnoreCase) &&
                                      songRecord.IsEmbedPublishPermitted &&
                                      !string.IsNullOrWhiteSpace(songRecord.ExternalVideoId);

                bool isExternalStream = string.Equals(songRecord.PlaybackType, "ExternalStream", StringComparison.OrdinalIgnoreCase) &&
                                        songRecord.IsEmbedPublishPermitted &&
                                        !string.IsNullOrWhiteSpace(songRecord.ProviderStreamingUrl);

                if (!isYouTubeEmbed &&
                    !isExternalStream &&
                    (!songRecord.IsDistributionAuthorized ||
                     !songRecord.IsDownloadPermitted ||
                     string.IsNullOrWhiteSpace(songRecord.AuthorizedAudioSourceUrl)))
                {
                    throw new InvalidOperationException(
                        !string.IsNullOrWhiteSpace(songRecord.ProviderStreamingUrl)
                            ? $"Source '{songRecord.SourceName}' does not permit audio downloading/redistribution (use streaming link: {songRecord.ProviderStreamingUrl})."
                            : "Distribution authorization is not verified or no authorized audio source is provided.");
                }

                // Stage 2: Metadata Retrieval & Validation (no fabrication)
                await UpdateProgressAsync(20, "Validating retrieved metadata", ImportSongStatus.MetadataRetrieved);
                metadataEnrichment.OrganizeAndValidate(songRecord);
                if (!string.IsNullOrWhiteSpace(songRecord.ValidationErrors))
                {
                    throw new InvalidOperationException(songRecord.ValidationErrors);
                }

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
                    throw new InvalidOperationException($"Duplicate song detected: {metaDup.Reason}");
                }

                string uploadedFileKey;
                string normalizedContentType;
                long audioFileSize = 0;
                string? checksum = null;
                string? storedArtworkKey;
                string detectedFormat = "youtube";

                if (isYouTubeEmbed)
                {
                    await UpdateProgressAsync(60, "Preparing official YouTube IFrame embed", ImportSongStatus.AudioAvailable);
                    var existingYtDup = await db.Songs.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.ExternalVideoId == songRecord.ExternalVideoId &&
                                                  (!songRecord.UpdateExistingRequested || s.Id != songRecord.DuplicateSongId), ct);
                    if (existingYtDup != null)
                    {
                        songRecord.IsDuplicate = true;
                        songRecord.DuplicateSongId = existingYtDup.Id;
                        songRecord.DuplicateReason = $"YouTube video '{songRecord.ExternalVideoId}' already exists in catalog.";
                        throw new InvalidOperationException(songRecord.DuplicateReason);
                    }

                    uploadedFileKey = $"yt:{songRecord.ExternalVideoId}";
                    normalizedContentType = "video/youtube";
                    storedArtworkKey = songRecord.ArtworkUrl;
                }
                else if (isExternalStream)
                {
                    await UpdateProgressAsync(65, "Linking official streaming track", ImportSongStatus.AudioAvailable);
                    uploadedFileKey = songRecord.ProviderStreamingUrl!;
                    normalizedContentType = "audio/mpeg";
                    detectedFormat = "stream";
                    storedArtworkKey = songRecord.ArtworkUrl;
                }
                else
                {
                    // Stage 3: Audio Acquisition from authorized provider
                    await UpdateProgressAsync(38, "Acquiring audio from authorized source", ImportSongStatus.AudioAvailable);
                    var provider = audioProviders.FirstOrDefault(p => p.CanHandle(songRecord.ProviderConfig, songRecord));
                    if (provider == null)
                    {
                        throw new InvalidOperationException("No authorized audio provider can handle this source.");
                    }

                    var audioResult = await provider.FetchAuthorizedAudioAsync(songRecord.ProviderConfig, songRecord, ct);
                    if (!audioResult.Success || audioResult.AudioStream == null)
                    {
                        throw new InvalidOperationException(audioResult.ErrorMessage ?? "Failed to acquire authorized audio.");
                    }

                    await using var audioStream = audioResult.AudioStream;

                    // Stage 4: Audio Validation & Checksum
                    await UpdateProgressAsync(55, "Validating audio format, size, and SHA-256 checksum", ImportSongStatus.AudioAvailable);
                    var (isValidAudio, fmt, ctType, validationError) = AudioValidationHelper.ValidateAudioStream(
                        audioStream,
                        audioResult.FileName,
                        audioResult.ContentType);

                    if (!isValidAudio)
                    {
                        throw new InvalidOperationException(validationError ?? "Invalid audio file.");
                    }

                    detectedFormat = fmt;
                    normalizedContentType = ctType;
                    audioFileSize = audioResult.FileSize;

                    checksum = await AudioValidationHelper.ComputeSha256Async(audioStream, ct);
                    songRecord.FileChecksumSha256 = checksum;
                    songRecord.AudioFormat = detectedFormat;

                    var checksumDup = await duplicateService.CheckCatalogDuplicateAsync(
                        songRecord.Title,
                        artistDisplay,
                        albumDisplay,
                        checksum,
                        songRecord.EstimatedDuration,
                        songRecord.UpdateExistingRequested ? songRecord.DuplicateSongId : null,
                        ct);

                    if (checksumDup.IsDuplicate && !songRecord.UpdateExistingRequested)
                    {
                        songRecord.IsDuplicate = true;
                        songRecord.DuplicateSongId = checksumDup.ExistingSongId;
                        songRecord.DuplicateReason = checksumDup.Reason;
                        throw new InvalidOperationException($"Exact binary checksum duplicate detected: {checksumDup.Reason}");
                    }

                    // Stage 5: Storage Upload (Artwork + Audio to Cloudflare R2)
                    await UpdateProgressAsync(70, "Uploading licensed artwork to Cloudflare R2", ImportSongStatus.Uploading);
                    storedArtworkKey = await TryUploadArtworkToR2Async(
                        songRecord.ArtworkUrl,
                        storageService,
                        httpClientFactory,
                        localCatalogProvider,
                        ct);

                    await UpdateProgressAsync(84, "Uploading audio stream to Cloudflare R2", ImportSongStatus.Uploading);
                    audioStream.Position = 0;
                    uploadedFileKey = await storageService.UploadFileAsync(audioStream, audioResult.FileName, normalizedContentType);
                }

                // Stage 6: Database Save (Imported -> Pending Approval or Published)
                await UpdateProgressAsync(94, "Saving metadata and entity relationships", ImportSongStatus.Imported);

                Song catalogSong;
                string historyAction;
                ImportSongStatus finalSongStatus;

                await _catalogEntityLock.WaitAsync(ct);
                try
                {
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
                        catalogSong.FileSize = audioFileSize;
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
                        catalogSong.LicenseStatus = isYouTubeEmbed
                            ? "YouTubeOfficialEmbed"
                            : isExternalStream
                                ? (songRecord.LicenseStatus ?? "ExternalOfficialStream")
                                : "Authorized";
                        catalogSong.PlaybackType = isYouTubeEmbed
                            ? "YouTubeEmbed"
                            : isExternalStream
                                ? "ExternalStream"
                                : "R2Audio";
                        catalogSong.ExternalVideoId = isYouTubeEmbed ? songRecord.ExternalVideoId : null;
                        catalogSong.IsPublished = req.AutoPublish || catalogSong.IsPublished;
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
                            FileSize = audioFileSize,
                            ArtworkUri = storedArtworkKey,
                            Singer = songRecord.Singer,
                            MusicDirector = songRecord.MusicDirector,
                            Lyricist = songRecord.Lyricist,
                            MovieName = songRecord.MovieName,
                            ReleaseYear = songRecord.ReleaseYear,
                            Genre = songRecord.Genre,
                            ChecksumSha256 = checksum,
                            SourceName = songRecord.SourceName,
                            LicenseStatus = isYouTubeEmbed
                                ? "YouTubeOfficialEmbed"
                                : isExternalStream
                                    ? (songRecord.LicenseStatus ?? "ExternalOfficialStream")
                                    : "Authorized",
                            PlaybackType = isYouTubeEmbed
                                ? "YouTubeEmbed"
                                : isExternalStream
                                    ? "ExternalStream"
                                    : "R2Audio",
                            ExternalVideoId = isYouTubeEmbed ? songRecord.ExternalVideoId : null,
                            IsPublished = req.AutoPublish,
                            ArtistId = artistEntity.Id,
                            AlbumId = albumEntity?.Id,
                            MovieId = movieEntity?.Id,
                            GenreId = genreEntity?.Id,
                            CreatedAt = DateTime.UtcNow
                        };
                        db.Songs.Add(catalogSong);
                        historyAction = req.AutoPublish ? "Published" : "ImportedPendingApproval";
                    }

                    // Link LicenseRecord to created Song
                    var licenseRec = await db.LicenseRecords.FirstOrDefaultAsync(l => l.DiscoveredSongId == songRecord.Id, ct);
                    if (licenseRec != null)
                    {
                        licenseRec.SongId = catalogSong.Id;
                    }

                    finalSongStatus = catalogSong.IsPublished ? ImportSongStatus.Published : ImportSongStatus.PendingApproval;
                    songRecord.PublishedSongId = catalogSong.Id;
                    songRecord.Status = finalSongStatus;
                    songRecord.UpdatedAt = DateTime.UtcNow;

                    item.ResultSongId = catalogSong.Id;
                    item.Status = ImportJobStatus.Completed;
                    item.StageStatus = finalSongStatus;
                    item.ProgressPercent = 100;
                    item.CurrentStep = catalogSong.IsPublished ? "Published to catalog" : "Imported - Pending Admin Approval";
                    item.CompletedAt = DateTime.UtcNow;

                    db.ImportHistoryLogs.Add(new ImportHistoryLog
                    {
                        Id = Guid.NewGuid(),
                        DiscoveredSongId = songRecord.Id,
                        ImportJobId = jobId,
                        SongId = catalogSong.Id,
                        SongTitle = catalogSong.Title,
                        Action = historyAction,
                        AdminIdentity = adminId,
                        SourceInfo = songRecord.SourceName,
                        RightsVerificationStatus = songRecord.LicenseStatus ?? string.Empty,
                        FinalStatus = finalSongStatus.ToString(),
                        Details = isYouTubeEmbed
                            ? $"Linked YouTube Official IFrame Embed (videoId={songRecord.ExternalVideoId})."
                            : isExternalStream
                                ? $"Linked Official External Stream ({uploadedFileKey})."
                                : $"Uploaded to R2 ({uploadedFileKey}), format={detectedFormat}, size={audioFileSize} bytes."
                    });

                    await db.SaveChangesAsync(ct);
                }
                finally
                {
                    _catalogEntityLock.Release();
                }

                await RecalculateAndSaveJobAggregateAsync(jobId, CancellationToken.None);

                _cache.Remove("songs_list_all");
                _cache.Remove($"song_metadata_{catalogSong.Id}");
            }
            catch (OperationCanceledException)
            {
                item.Status = ImportJobStatus.Cancelled;
                item.CurrentStep = "Cancelled";
                item.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                await RecalculateAndSaveJobAggregateAsync(jobId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Import item {ItemId} failed for '{Title}'", req.ItemId, songRecord.Title);
                item.Status = ImportJobStatus.Failed;
                item.StageStatus = ImportSongStatus.Failed;
                item.ErrorMessage = ex.Message;
                item.CurrentStep = "Failed";
                item.CompletedAt = DateTime.UtcNow;

                songRecord.Status = ImportSongStatus.Failed;
                songRecord.UpdatedAt = DateTime.UtcNow;

                db.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = songRecord.Id,
                    ImportJobId = jobId,
                    SongTitle = songRecord.Title,
                    Action = "Failed",
                    AdminIdentity = adminId,
                    SourceInfo = songRecord.SourceName,
                    RightsVerificationStatus = songRecord.LicenseStatus ?? string.Empty,
                    FinalStatus = "Failed",
                    ErrorDetails = ex.Message
                });

                await db.SaveChangesAsync(CancellationToken.None);
                await RecalculateAndSaveJobAggregateAsync(jobId, CancellationToken.None);
            }
        }

        private async Task RecalculateAndSaveJobAggregateAsync(Guid jobId, CancellationToken ct)
        {
            var gate = _jobAggregateLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();
                var job = await db.ImportJobs
                    .Include(j => j.Items)
                    .FirstOrDefaultAsync(j => j.Id == jobId, ct);

                if (job == null) return;
                job.StartedAt ??= DateTime.UtcNow;
                ImportQueueService.RecalculateBatchAggregate(job);
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                gate.Release();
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
