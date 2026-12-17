using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Import;
using MusicPlatform.API.Services.Providers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Controllers
{
    [ApiController]
    [Route("api/import-assistant")]
    [Authorize(Policy = "AdminOnly")]
    public class ImportAssistantController : ControllerBase
    {
        private readonly MusicDbContext _context;
        private readonly IMusicDiscoveryService _discoveryService;
        private readonly IImportQueueService _queueService;
        private readonly IAiImportChatbotService _chatbotService;
        private readonly IAiMetadataEnrichmentService _metadataEnrichment;
        private readonly IDuplicateDetectionService _duplicateDetection;
        private readonly LocalAuthorizedCatalogProvider _localStaging;
        private readonly IMemoryCache _cache;
        private readonly IHttpClientFactory _httpClientFactory;

        public ImportAssistantController(
            MusicDbContext context,
            IMusicDiscoveryService discoveryService,
            IImportQueueService queueService,
            IAiImportChatbotService chatbotService,
            IAiMetadataEnrichmentService metadataEnrichment,
            IDuplicateDetectionService duplicateDetection,
            LocalAuthorizedCatalogProvider localStaging,
            IMemoryCache cache,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _discoveryService = discoveryService;
            _queueService = queueService;
            _chatbotService = chatbotService;
            _metadataEnrichment = metadataEnrichment;
            _duplicateDetection = duplicateDetection;
            _localStaging = localStaging;
            _cache = cache;
            _httpClientFactory = httpClientFactory;
        }

        private string GetAdminIdentity() => User.Identity?.Name ?? "admin";

        [HttpPost("chat")]
        public async Task<IActionResult> Chat([FromBody] AdminChatRequest request, CancellationToken ct)
        {
            var response = await _chatbotService.ProcessAdminMessageAsync(request, GetAdminIdentity(), ct);
            return Ok(response);
        }

        [HttpGet("chat/history")]
        public async Task<IActionResult> GetChatHistory([FromQuery] string sessionId = "default")
        {
            var messages = await _context.ChatSessionMessages
                .Where(m => m.SessionId == sessionId)
                .OrderBy(m => m.CreatedAt)
                .Take(100)
                .ToListAsync();
            return Ok(messages);
        }

        [HttpDelete("chat/history")]
        public async Task<IActionResult> ClearChatHistory([FromQuery] string sessionId = "default")
        {
            var messages = await _context.ChatSessionMessages
                .Where(m => m.SessionId == sessionId)
                .ToListAsync();
            _context.ChatSessionMessages.RemoveRange(messages);
            await _context.SaveChangesAsync();
            return NoContent();
        }

        // Discovery Search with Pagination & Filters
        [HttpPost("discover")]
        public async Task<IActionResult> Discover([FromBody] DiscoveryQuery query, CancellationToken ct)
        {
            var result = await _discoveryService.DiscoverAndStoreAsync(query ?? new DiscoveryQuery(), GetAdminIdentity(), ct);
            return Ok(result);
        }

        [HttpGet("discovered")]
        public async Task<IActionResult> GetDiscoveredSongs(
            [FromQuery] string? status = null,
            [FromQuery] bool onlyNotInDb = false,
            [FromQuery] bool authorizedOnly = false,
            [FromQuery] string? search = null,
            [FromQuery] string? artist = null,
            [FromQuery] string? album = null,
            [FromQuery] string? language = null,
            [FromQuery] int? year = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 25)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);

            var query = _context.DiscoveredSongs.AsQueryable();

            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ImportSongStatus>(status, true, out var parsedStatus))
            {
                query = query.Where(d => d.Status == parsedStatus);
            }

            if (onlyNotInDb)
            {
                query = query.Where(d => !d.IsDuplicate &&
                                         d.Status != ImportSongStatus.Published &&
                                         d.Status != ImportSongStatus.Uploaded);
            }

            if (authorizedOnly)
            {
                query = query.Where(d => (d.IsDistributionAuthorized && d.IsDownloadPermitted) || d.IsEmbedPublishPermitted);
            }

            if (year.HasValue)
            {
                query = query.Where(d => d.ReleaseYear == year.Value);
            }

            if (!string.IsNullOrWhiteSpace(language))
            {
                query = query.Where(d => d.Language == language.Trim());
            }

            if (!string.IsNullOrWhiteSpace(artist))
            {
                var a = artist.Trim();
                query = query.Where(d => d.Singer.Contains(a) || d.MusicDirector.Contains(a));
            }

            if (!string.IsNullOrWhiteSpace(album))
            {
                var al = album.Trim();
                query = query.Where(d => d.AlbumName.Contains(al) || d.MovieName.Contains(al));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(d =>
                    d.Title.Contains(term) ||
                    d.MovieName.Contains(term) ||
                    d.AlbumName.Contains(term) ||
                    d.Singer.Contains(term) ||
                    d.MusicDirector.Contains(term));
            }

            var totalCount = await query.CountAsync();
            var items = await query
                .OrderByDescending(d => d.UpdatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new
            {
                items,
                totalCount,
                page,
                pageSize,
                totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize))
            });
        }

        [HttpGet("discovered/{id:guid}")]
        public async Task<IActionResult> PreviewDiscoveredSong(Guid id)
        {
            var song = await _context.DiscoveredSongs
                .Include(d => d.LicenseRecords)
                .FirstOrDefaultAsync(d => d.Id == id);

            if (song == null) return NotFound("Discovered song not found.");

            Song? existingCatalogSong = null;
            if (song.DuplicateSongId.HasValue)
            {
                existingCatalogSong = await _context.Songs.FindAsync(song.DuplicateSongId.Value);
            }

            return Ok(new { song, existingCatalogSong });
        }

        // Admin-corrected Metadata Editing (no AI fabrication)
        [HttpPut("discovered/{id:guid}/metadata")]
        public async Task<IActionResult> UpdateMetadata(Guid id, [FromBody] UpdateMetadataRequest request, CancellationToken ct)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");

            if (string.IsNullOrWhiteSpace(request.Title))
                return BadRequest("Title cannot be empty.");

            song.Title = request.Title.Trim();
            if (request.Singer != null) song.Singer = request.Singer.Trim();
            if (request.MusicDirector != null) song.MusicDirector = request.MusicDirector.Trim();
            if (request.Lyricist != null) song.Lyricist = string.IsNullOrWhiteSpace(request.Lyricist) ? null : request.Lyricist.Trim();
            if (request.MovieName != null) song.MovieName = request.MovieName.Trim();
            if (request.AlbumName != null) song.AlbumName = request.AlbumName.Trim();
            if (request.Language != null) song.Language = request.Language.Trim();
            if (request.ReleaseYear.HasValue) song.ReleaseYear = request.ReleaseYear;
            if (request.Genre != null) song.Genre = string.IsNullOrWhiteSpace(request.Genre) ? null : request.Genre.Trim();
            if (request.ArtworkUrl != null) song.ArtworkUrl = string.IsNullOrWhiteSpace(request.ArtworkUrl) ? null : request.ArtworkUrl.Trim();
            if (request.EstimatedDuration.HasValue) song.EstimatedDuration = request.EstimatedDuration;

            _metadataEnrichment.OrganizeAndValidate(song);
            var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(
                song.Title,
                !string.IsNullOrWhiteSpace(song.Singer) ? song.Singer : song.MusicDirector,
                !string.IsNullOrWhiteSpace(song.MovieName) ? song.MovieName : song.AlbumName,
                null,
                null,
                ct);
            song.IsDuplicate = dup.IsDuplicate;
            song.DuplicateSongId = dup.ExistingSongId;
            song.DuplicateReason = dup.Reason;
            song.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync(ct);
            return Ok(song);
        }

        public class YouTubeUrlImportRequest
        {
            public string Url { get; set; } = string.Empty;
            public string? Title { get; set; }
            public string? Artist { get; set; }
            public string? Album { get; set; }
            public bool AutoPublish { get; set; } = true;
        }

        // Zero-Key YouTube URL Import via Official YouTube oEmbed + IFrame Embed Player
        [HttpPost("youtube-url")]
        public async Task<IActionResult> ImportYouTubeUrl([FromBody] YouTubeUrlImportRequest request, CancellationToken ct)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Url))
                return BadRequest(new { message = "Please paste a valid YouTube URL or Video ID." });

            var videoId = ExtractYouTubeVideoId(request.Url.Trim());
            if (string.IsNullOrWhiteSpace(videoId))
                return BadRequest(new { message = "Could not extract a valid 11-character YouTube Video ID from that URL." });

            var existingYt = await _context.Songs.AsNoTracking()
                .FirstOrDefaultAsync(s => s.ExternalVideoId == videoId, ct);
            if (existingYt != null)
                return Conflict(new { message = $"'{existingYt.Title}' is already in your library.", existingSong = existingYt });

            string title = request.Title?.Trim() ?? string.Empty;
            string artist = request.Artist?.Trim() ?? string.Empty;
            string? thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

            try
            {
                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                var oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString($"https://www.youtube.com/watch?v={videoId}")}&format=json";
                using var resp = await client.GetAsync(oembedUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    if (string.IsNullOrWhiteSpace(title) && doc.RootElement.TryGetProperty("title", out var tEl))
                        title = tEl.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(artist) && doc.RootElement.TryGetProperty("author_name", out var aEl))
                        artist = aEl.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("thumbnail_url", out var thEl) && !string.IsNullOrWhiteSpace(thEl.GetString()))
                        thumbUrl = thEl.GetString();
                }
            }
            catch
            {
                // Non-fatal fallback if oEmbed unreachable
            }

            if (string.IsNullOrWhiteSpace(title)) title = $"YouTube Track ({videoId})";
            if (string.IsNullOrWhiteSpace(artist)) artist = "YouTube Artist";
            var album = string.IsNullOrWhiteSpace(request.Album) ? "YouTube Music" : request.Album.Trim();
            var admin = GetAdminIdentity();

            var discovered = new DiscoveredSong
            {
                Id = Guid.NewGuid(),
                ExternalSourceId = $"yt:{videoId}",
                ExternalVideoId = videoId,
                PlaybackType = "YouTubeEmbed",
                IsEmbedPublishPermitted = true,
                SourceName = "YouTube Official Embed (URL)",
                SourceUrl = $"https://www.youtube.com/watch?v={videoId}",
                ProviderStreamingUrl = $"https://www.youtube.com/watch?v={videoId}",
                Title = title,
                MovieName = album,
                AlbumName = album,
                Singer = artist,
                MusicDirector = artist,
                Language = "Tamil",
                ReleaseYear = DateTime.UtcNow.Year,
                ArtworkUrl = thumbUrl,
                IsDistributionAuthorized = true,
                IsDownloadPermitted = false,
                LicenseStatus = "YouTubeOfficialEmbed",
                LicenseReference = "Official YouTube IFrame Player API Embed",
                Status = request.AutoPublish ? ImportSongStatus.Published : ImportSongStatus.PendingApproval,
                DiscoveredByAdmin = admin,
                ApprovedByAdmin = admin,
                ApprovedAt = DateTime.UtcNow,
                DiscoveredAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var song = new Song
            {
                Id = Guid.NewGuid(),
                Title = title,
                Artist = artist,
                Album = album,
                FileKey = $"yt:{videoId}",
                ContentType = "video/youtube",
                Duration = 0,
                FileSize = 0,
                ArtworkUri = thumbUrl,
                Singer = artist,
                MusicDirector = artist,
                MovieName = album,
                ReleaseYear = DateTime.UtcNow.Year,
                SourceName = "YouTube Official Embed (URL)",
                LicenseStatus = "YouTubeOfficialEmbed",
                PlaybackType = "YouTubeEmbed",
                ExternalVideoId = videoId,
                IsPublished = request.AutoPublish,
                CreatedAt = DateTime.UtcNow
            };

            discovered.PublishedSongId = song.Id;

            _context.DiscoveredSongs.Add(discovered);
            _context.Songs.Add(song);
            _context.LicenseRecords.Add(new LicenseRecord
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = discovered.Id,
                SongId = song.Id,
                ProviderName = "YouTube Official Embed (URL)",
                LicenseType = "YouTubeOfficialEmbed",
                LicenseReference = "Official YouTube IFrame Player API Embed",
                ProviderStreamingUrl = $"https://www.youtube.com/watch?v={videoId}",
                IsDownloadPermitted = false,
                IsRedistributionPermitted = false,
                VerifiedByAdmin = admin,
                VerifiedAt = DateTime.UtcNow
            });
            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = discovered.Id,
                SongId = song.Id,
                SongTitle = song.Title,
                Action = request.AutoPublish ? "Published" : "ImportedPendingApproval",
                AdminIdentity = admin,
                SourceInfo = "YouTube Official Embed (URL)",
                RightsVerificationStatus = "YouTubeOfficialEmbed",
                FinalStatus = discovered.Status.ToString(),
                Details = $"Added via YouTube oEmbed + IFrame Player (videoId={videoId})."
            });

            await _context.SaveChangesAsync(ct);
            _cache.Remove("songs_list_all");

            return Ok(new { message = $"Added '{song.Title}' to your library!", song, discovered });
        }

        private static string? ExtractYouTubeVideoId(string input)
        {
            if (Regex.IsMatch(input, @"^[A-Za-z0-9_-]{11}$"))
                return input;

            var match = Regex.Match(
                input,
                @"(?:youtube\.com/(?:watch\?v=|embed/|shorts/)|youtu\.be/)([A-Za-z0-9_-]{11})",
                RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        [HttpPost("register-authorized")]
        public async Task<IActionResult> RegisterAuthorizedSong([FromBody] RegisterAuthorizedSongRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Singer))
                return BadRequest("Title and Singer are required.");

            var created = await _discoveryService.RegisterAuthorizedSongAsync(request, GetAdminIdentity(), ct);
            return Ok(created);
        }

        // Admin-Supplied Multi-File Bulk Upload -> Stages files & creates Bulk Import Job
        [HttpPost("upload-batch")]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> UploadAuthorizedBatch(
            [FromForm] List<IFormFile> files,
            [FromForm] string licenseReference,
            [FromForm] string? artist,
            [FromForm] string? album,
            [FromForm] string? movieName,
            [FromForm] string? language,
            [FromForm] int? releaseYear,
            [FromForm] bool autoPublish = false,
            CancellationToken ct = default)
        {
            if (files == null || files.Count == 0)
                return BadRequest("At least one audio file must be uploaded.");

            if (string.IsNullOrWhiteSpace(licenseReference))
                return BadRequest("A valid distribution license reference is required.");

            var admin = GetAdminIdentity();
            var stagingRoot = _localStaging.GetStagingRootPath();
            Directory.CreateDirectory(stagingRoot);

            var stagedIds = new List<Guid>();
            var rejectedFiles = new List<string>();

            foreach (var file in files)
            {
                if (file.Length == 0)
                {
                    rejectedFiles.Add($"{file.FileName}: Empty file.");
                    continue;
                }

                await using var checkStream = new MemoryStream();
                await file.CopyToAsync(checkStream, ct);
                checkStream.Position = 0;

                var validation = AudioValidationHelper.ValidateAudioStream(checkStream, file.FileName, file.ContentType);
                if (!validation.IsValid)
                {
                    rejectedFiles.Add($"{file.FileName}: {validation.ErrorMessage}");
                    continue;
                }

                var safeName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
                var fullPath = Path.Combine(stagingRoot, safeName);
                checkStream.Position = 0;
                await using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await checkStream.CopyToAsync(fs, ct);
                }

                var baseTitle = Path.GetFileNameWithoutExtension(file.FileName).Trim();
                var inferredSinger = !string.IsNullOrWhiteSpace(artist) ? artist.Trim() : "Unknown Artist";
                if (baseTitle.Contains(" - ") && string.IsNullOrWhiteSpace(artist))
                {
                    var parts = baseTitle.Split(" - ", 2, StringSplitOptions.TrimEntries);
                    inferredSinger = parts[0];
                    baseTitle = parts[1];
                }

                var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(
                    baseTitle,
                    inferredSinger,
                    movieName ?? album ?? baseTitle,
                    null,
                    null,
                    ct);

                var entity = new DiscoveredSong
                {
                    Id = Guid.NewGuid(),
                    SourceName = "Admin Supplied Upload",
                    Title = baseTitle,
                    Singer = inferredSinger,
                    MusicDirector = !string.IsNullOrWhiteSpace(artist) ? artist.Trim() : inferredSinger,
                    MovieName = movieName?.Trim() ?? album?.Trim() ?? string.Empty,
                    AlbumName = album?.Trim() ?? movieName?.Trim() ?? string.Empty,
                    Language = string.IsNullOrWhiteSpace(language) ? "Tamil" : language.Trim(),
                    ReleaseYear = releaseYear ?? DateTime.UtcNow.Year,
                    AuthorizedAudioSourceUrl = $"local://{safeName}",
                    AudioFormat = validation.DetectedFormat,
                    IsDistributionAuthorized = true,
                    IsDownloadPermitted = true,
                    LicenseStatus = "Authorized",
                    LicenseReference = licenseReference.Trim(),
                    IsDuplicate = dup.IsDuplicate,
                    DuplicateSongId = dup.ExistingSongId,
                    DuplicateReason = dup.Reason,
                    Status = ImportSongStatus.AudioAvailable,
                    DiscoveredByAdmin = admin,
                    DiscoveredAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _metadataEnrichment.OrganizeAndValidate(entity);
                _context.DiscoveredSongs.Add(entity);
                _context.LicenseRecords.Add(new LicenseRecord
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = entity.Id,
                    ProviderName = "Admin Supplied Upload",
                    LicenseType = "AdminSuppliedAuthorizedFile",
                    LicenseReference = licenseReference.Trim(),
                    AuthorizedDownloadUrl = entity.AuthorizedAudioSourceUrl,
                    IsDownloadPermitted = true,
                    IsRedistributionPermitted = true,
                    VerifiedByAdmin = admin,
                    VerifiedAt = DateTime.UtcNow
                });
                stagedIds.Add(entity.Id);
            }

            await _context.SaveChangesAsync(ct);

            if (stagedIds.Count == 0)
            {
                return BadRequest(new { message = "All uploaded files failed validation.", rejectedFiles });
            }

            var batchResult = await _queueService.EnqueueBulkImportAsync(
                stagedIds,
                $"Admin Bulk Upload ({stagedIds.Count} files)",
                admin,
                autoPublish,
                false,
                ct);

            return Accepted(new
            {
                message = batchResult.Message,
                job = batchResult.Job,
                queuedSongIds = stagedIds,
                rejectedFiles
            });
        }

        // Bulk Import Endpoint (Selected Songs)
        [HttpPost("bulk-import")]
        public async Task<IActionResult> BulkImport([FromBody] BulkImportRequest request, CancellationToken ct)
        {
            if (request?.DiscoveredSongIds == null || request.DiscoveredSongIds.Count == 0)
                return BadRequest(new { message = "Please select at least one song to import." });

            var res = await _queueService.EnqueueBulkImportAsync(
                request.DiscoveredSongIds,
                request.BatchName ?? $"Bulk Import ({request.DiscoveredSongIds.Count} songs)",
                GetAdminIdentity(),
                request.AutoPublishAfterImport,
                request.ApproveUpdateExistingForDuplicates,
                ct);

            if (!res.Enqueued) return BadRequest(new { message = res.Message });
            return Accepted(new { message = res.Message, job = res.Job });
        }

        // License Validation & Approval
        [HttpPost("discovered/{id:guid}/approve")]
        public async Task<IActionResult> ApproveSong(Guid id, [FromBody] ApprovalRequest? request, CancellationToken ct)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");

            var req = request ?? new ApprovalRequest();
            var admin = GetAdminIdentity();

            if (!string.IsNullOrWhiteSpace(req.AuthorizedAudioSourceUrl))
            {
                song.AuthorizedAudioSourceUrl = req.AuthorizedAudioSourceUrl.Trim();
                song.IsDownloadPermitted = true;
            }

            if (!string.IsNullOrWhiteSpace(req.LicenseReference))
            {
                song.LicenseReference = req.LicenseReference.Trim();
            }

            if (req.VerifyDistributionRights)
            {
                if (string.IsNullOrWhiteSpace(song.AuthorizedAudioSourceUrl))
                {
                    return BadRequest("Cannot verify download authorization without an AuthorizedAudioSourceUrl or admin-supplied audio file.");
                }
                song.IsDistributionAuthorized = true;
                song.IsDownloadPermitted = true;
                song.LicenseStatus = "Authorized";

                var lic = await _context.LicenseRecords.FirstOrDefaultAsync(l => l.DiscoveredSongId == song.Id, ct);
                if (lic != null)
                {
                    lic.IsDownloadPermitted = true;
                    lic.IsRedistributionPermitted = true;
                    lic.LicenseReference = song.LicenseReference;
                    lic.AuthorizedDownloadUrl = song.AuthorizedAudioSourceUrl;
                    lic.VerifiedByAdmin = admin;
                    lic.VerifiedAt = DateTime.UtcNow;
                }
            }

            if (!song.IsDistributionAuthorized)
                return BadRequest("Distribution rights must be verified before importing.");

            song.UpdateExistingRequested = req.ApproveUpdateExisting;
            song.ApprovedByAdmin = admin;
            song.ApprovedAt = DateTime.UtcNow;
            song.UpdatedAt = DateTime.UtcNow;

            // If song was already imported & waiting at PendingApproval, publish it immediately!
            if ((song.Status == ImportSongStatus.PendingApproval || song.Status == ImportSongStatus.Imported) &&
                song.PublishedSongId.HasValue)
            {
                var catalogSong = await _context.Songs.FindAsync(new object[] { song.PublishedSongId.Value }, ct);
                if (catalogSong != null && req.PublishImmediately)
                {
                    catalogSong.IsPublished = true;
                    song.Status = ImportSongStatus.Published;
                    _cache.Remove("songs_list_all");
                }
            }
            else
            {
                song.Status = ImportSongStatus.AudioAvailable;
            }

            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = song.Id,
                SongId = song.PublishedSongId,
                SongTitle = song.Title,
                Action = song.Status == ImportSongStatus.Published ? "Published" : "Approved",
                AdminIdentity = admin,
                SourceInfo = song.SourceName,
                RightsVerificationStatus = song.LicenseStatus,
                FinalStatus = song.Status.ToString(),
                Details = $"Approved (License Ref: {song.LicenseReference ?? "Verified"})."
            });

            await _context.SaveChangesAsync(ct);

            ImportJob? queuedJob = null;
            if (req.AutoQueueImport && song.Status != ImportSongStatus.Published)
            {
                var (_, _, job) = await _queueService.EnqueueSongImportAsync(song.Id, admin, req.PublishImmediately, ct);
                queuedJob = job;
            }

            return Ok(new { song, queuedJob });
        }

        // Attach an admin-supplied authorized audio file directly onto an existing discovered song (keeping all metadata & artwork!)
        [HttpPost("discovered/{id:guid}/upload-audio")]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> AttachAuthorizedAudioFile(
            Guid id,
            IFormFile file,
            [FromForm] string licenseReference,
            [FromForm] bool approveUpdateExisting = false,
            [FromForm] bool autoQueueImport = true,
            CancellationToken ct = default)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");

            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Please select a valid audio file (.mp3, .flac, or .wav)." });

            if (string.IsNullOrWhiteSpace(licenseReference))
                return BadRequest(new { message = "Distribution license reference is required." });

            await using var checkStream = new MemoryStream();
            await file.CopyToAsync(checkStream, ct);
            checkStream.Position = 0;

            var validation = AudioValidationHelper.ValidateAudioStream(checkStream, file.FileName, file.ContentType);
            if (!validation.IsValid)
                return BadRequest(new { message = validation.ErrorMessage ?? "Invalid audio file." });

            var stagingRoot = _localStaging.GetStagingRootPath();
            Directory.CreateDirectory(stagingRoot);

            var safeName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
            var fullPath = Path.Combine(stagingRoot, safeName);
            checkStream.Position = 0;
            await using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await checkStream.CopyToAsync(fs, ct);
            }

            var admin = GetAdminIdentity();
            song.AuthorizedAudioSourceUrl = $"local://{safeName}";
            song.AudioFormat = validation.DetectedFormat;
            song.IsDistributionAuthorized = true;
            song.IsDownloadPermitted = true;
            song.LicenseStatus = "Authorized";
            song.LicenseReference = licenseReference.Trim();
            song.UpdateExistingRequested = approveUpdateExisting;
            song.Status = ImportSongStatus.AudioAvailable;
            song.ApprovedByAdmin = admin;
            song.ApprovedAt = DateTime.UtcNow;
            song.UpdatedAt = DateTime.UtcNow;

            var lic = await _context.LicenseRecords.FirstOrDefaultAsync(l => l.DiscoveredSongId == song.Id, ct);
            if (lic == null)
            {
                lic = new LicenseRecord
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = song.Id,
                    ProviderName = song.SourceName
                };
                _context.LicenseRecords.Add(lic);
            }
            lic.LicenseType = "AdminSuppliedAuthorizedFile";
            lic.LicenseReference = song.LicenseReference;
            lic.AuthorizedDownloadUrl = song.AuthorizedAudioSourceUrl;
            lic.IsDownloadPermitted = true;
            lic.IsRedistributionPermitted = true;
            lic.VerifiedByAdmin = admin;
            lic.VerifiedAt = DateTime.UtcNow;

            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = song.Id,
                SongTitle = song.Title,
                Action = "AudioAttached",
                AdminIdentity = admin,
                SourceInfo = song.SourceName,
                RightsVerificationStatus = "Authorized",
                FinalStatus = song.Status.ToString(),
                Details = $"Admin attached authorized {validation.DetectedFormat.ToUpperInvariant()} file ({file.FileName})."
            });

            await _context.SaveChangesAsync(ct);

            ImportJob? queuedJob = null;
            if (autoQueueImport)
            {
                var (_, _, job) = await _queueService.EnqueueSongImportAsync(song.Id, admin, false, ct);
                queuedJob = job;
            }

            return Ok(new { message = $"Attached authorized audio to '{song.Title}'.", song, queuedJob });
        }

        [HttpPost("discovered/{id:guid}/publish")]
        public async Task<IActionResult> PublishImportedSong(Guid id, CancellationToken ct)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");
            if (!song.IsDistributionAuthorized || !song.PublishedSongId.HasValue)
                return BadRequest("Song must be authorized and imported into storage before publishing.");

            var catalogSong = await _context.Songs.FindAsync(new object[] { song.PublishedSongId.Value }, ct);
            if (catalogSong == null) return NotFound("Imported catalog song record not found.");

            var admin = GetAdminIdentity();
            catalogSong.IsPublished = true;
            song.Status = ImportSongStatus.Published;
            song.ApprovedByAdmin = admin;
            song.ApprovedAt = DateTime.UtcNow;
            song.UpdatedAt = DateTime.UtcNow;

            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = song.Id,
                SongId = catalogSong.Id,
                SongTitle = catalogSong.Title,
                Action = "Published",
                AdminIdentity = admin,
                SourceInfo = song.SourceName,
                RightsVerificationStatus = song.LicenseStatus,
                FinalStatus = "Published",
                Details = "Published from Pending Approval to live platform catalog."
            });

            await _context.SaveChangesAsync(ct);
            _cache.Remove("songs_list_all");
            return Ok(new { song, catalogSong });
        }

        [HttpPost("discovered/publish-pending")]
        public async Task<IActionResult> PublishAllPending(CancellationToken ct)
        {
            var pending = await _context.DiscoveredSongs
                .Where(d => (d.Status == ImportSongStatus.PendingApproval || d.Status == ImportSongStatus.Imported) &&
                            d.IsDistributionAuthorized &&
                            d.PublishedSongId.HasValue)
                .ToListAsync(ct);

            var admin = GetAdminIdentity();
            int publishedCount = 0;

            foreach (var item in pending)
            {
                var catalogSong = await _context.Songs.FindAsync(new object[] { item.PublishedSongId!.Value }, ct);
                if (catalogSong == null) continue;

                catalogSong.IsPublished = true;
                item.Status = ImportSongStatus.Published;
                item.ApprovedByAdmin = admin;
                item.ApprovedAt = DateTime.UtcNow;
                item.UpdatedAt = DateTime.UtcNow;
                publishedCount++;

                _context.ImportHistoryLogs.Add(new ImportHistoryLog
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = item.Id,
                    SongId = catalogSong.Id,
                    SongTitle = catalogSong.Title,
                    Action = "Published",
                    AdminIdentity = admin,
                    SourceInfo = item.SourceName,
                    RightsVerificationStatus = item.LicenseStatus,
                    FinalStatus = "Published",
                    Details = "Bulk published to live platform catalog."
                });
            }

            if (publishedCount > 0)
            {
                await _context.SaveChangesAsync(ct);
                _cache.Remove("songs_list_all");
            }

            return Ok(new { publishedCount });
        }

        [HttpPost("discovered/{id:guid}/reject")]
        public async Task<IActionResult> RejectSong(Guid id, [FromBody] RejectionRequest? request, CancellationToken ct)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");

            var admin = GetAdminIdentity();
            song.Status = ImportSongStatus.Rejected;
            song.IsDistributionAuthorized = false;
            song.IsDownloadPermitted = false;
            song.LicenseStatus = "Rejected";
            song.RejectionReason = request?.Reason ?? "Rejected by administrator.";
            song.UpdatedAt = DateTime.UtcNow;

            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = song.Id,
                SongTitle = song.Title,
                Action = "Rejected",
                AdminIdentity = admin,
                SourceInfo = song.SourceName,
                RightsVerificationStatus = "Rejected",
                FinalStatus = "Rejected",
                Details = song.RejectionReason
            });

            await _context.SaveChangesAsync(ct);
            return Ok(song);
        }

        [HttpPost("discovered/approve-authorized")]
        public async Task<IActionResult> BatchApproveAuthorized([FromBody] BatchApproveRequest? request, CancellationToken ct)
        {
            var req = request ?? new BatchApproveRequest();
            var admin = GetAdminIdentity();

            var query = _context.DiscoveredSongs
                .Where(d => d.Status != ImportSongStatus.Published &&
                            d.Status != ImportSongStatus.Uploaded &&
                            d.Status != ImportSongStatus.Rejected &&
                            d.Status != ImportSongStatus.Uploading);

            if (req.DiscoveredSongIds != null && req.DiscoveredSongIds.Count > 0)
            {
                query = query.Where(d => req.DiscoveredSongIds.Contains(d.Id));
            }

            if (req.OnlyAuthorized)
            {
                query = query.Where(d => (d.IsDistributionAuthorized && d.IsDownloadPermitted && !string.IsNullOrEmpty(d.AuthorizedAudioSourceUrl)) ||
                                         d.IsEmbedPublishPermitted);
            }

            var targets = await query
                .Where(d => !d.IsDuplicate || d.UpdateExistingRequested)
                .Select(d => d.Id)
                .ToListAsync(ct);

            if (targets.Count == 0)
                return Ok(new { approvedCount = 0, queuedCount = 0 });

            if (!req.AutoQueueImport)
            {
                return Ok(new { approvedCount = targets.Count, queuedCount = 0 });
            }

            var batch = await _queueService.EnqueueBulkImportAsync(targets, $"Authorized Batch ({targets.Count})", admin, false, false, ct);
            return Accepted(new
            {
                approvedCount = targets.Count,
                queuedCount = batch.Job?.TotalItems ?? 0,
                job = batch.Job
            });
        }

        [HttpPost("discovered/{id:guid}/import")]
        public async Task<IActionResult> StartSongImport(Guid id, [FromQuery] bool autoPublish = false, CancellationToken ct = default)
        {
            var res = await _queueService.EnqueueSongImportAsync(id, GetAdminIdentity(), autoPublish, ct);
            if (!res.Enqueued) return BadRequest(new { message = res.Message });
            return Accepted(new { message = res.Message, job = res.Job });
        }

        [HttpGet("jobs")]
        public async Task<IActionResult> GetJobs([FromQuery] string? status = null)
        {
            var query = _context.ImportJobs
                .Include(j => j.Items)
                .ThenInclude(i => i.DiscoveredSong)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ImportJobStatus>(status, true, out var parsed))
            {
                query = query.Where(j => j.Status == parsed);
            }

            var jobs = await query
                .OrderByDescending(j => j.QueuedAt)
                .Take(50)
                .Select(j => new
                {
                    j.Id,
                    j.BatchName,
                    j.DiscoveredSongId,
                    Status = j.Status.ToString(),
                    j.TotalItems,
                    j.CompletedItems,
                    j.FailedItems,
                    j.CancelledItems,
                    j.ProgressPercent,
                    j.CurrentStep,
                    j.ErrorMessage,
                    j.TriggeredByAdmin,
                    j.CancellationRequested,
                    j.QueuedAt,
                    j.StartedAt,
                    j.CompletedAt,
                    Items = j.Items.OrderBy(i => i.QueuedAt).Select(i => new
                    {
                        i.Id,
                        i.DiscoveredSongId,
                        SongTitle = i.DiscoveredSong != null ? i.DiscoveredSong.Title : "Unknown",
                        SourceName = i.DiscoveredSong != null ? i.DiscoveredSong.SourceName : "",
                        LicenseStatus = i.DiscoveredSong != null ? i.DiscoveredSong.LicenseStatus : "",
                        Status = i.Status.ToString(),
                        StageStatus = i.StageStatus.ToString(),
                        i.ProgressPercent,
                        i.CurrentStep,
                        i.AttemptCount,
                        i.MaxRetries,
                        i.ErrorMessage,
                        i.ResultSongId,
                        i.QueuedAt,
                        i.CompletedAt
                    }).ToList()
                })
                .ToListAsync();

            return Ok(jobs);
        }

        [HttpPost("jobs/{jobId:guid}/retry")]
        public async Task<IActionResult> RetryJob(Guid jobId, CancellationToken ct)
        {
            var res = await _queueService.RetryJobAsync(jobId, GetAdminIdentity(), ct);
            if (!res.Requeued) return BadRequest(new { message = res.Message });
            return Accepted(new { message = res.Message, job = res.Job });
        }

        [HttpPost("jobs/items/{itemId:guid}/retry")]
        public async Task<IActionResult> RetryJobItem(Guid itemId, CancellationToken ct)
        {
            var res = await _queueService.RetryJobItemAsync(itemId, GetAdminIdentity(), ct);
            if (!res.Requeued) return BadRequest(new { message = res.Message });
            return Accepted(new { message = res.Message, item = res.Item });
        }

        [HttpPost("jobs/retry-failed")]
        public async Task<IActionResult> RetryAllFailed(CancellationToken ct)
        {
            var failedJobs = await _context.ImportJobs
                .Where(j => j.Status == ImportJobStatus.Failed || j.Status == ImportJobStatus.PartiallyCompleted)
                .ToListAsync(ct);

            int retried = 0;
            var admin = GetAdminIdentity();
            foreach (var job in failedJobs)
            {
                var res = await _queueService.RetryJobAsync(job.Id, admin, ct);
                if (res.Requeued) retried++;
            }

            return Accepted(new { totalFailedBatches = failedJobs.Count, retriedBatches = retried });
        }

        [HttpPost("jobs/{jobId:guid}/cancel")]
        public async Task<IActionResult> CancelJob(Guid jobId, CancellationToken ct)
        {
            var res = await _queueService.CancelJobAsync(jobId, GetAdminIdentity(), ct);
            if (!res.Cancelled) return BadRequest(new { message = res.Message });
            return Ok(new { message = res.Message });
        }

        [HttpDelete("jobs/{jobId:guid}")]
        public async Task<IActionResult> DeleteJob(Guid jobId, CancellationToken ct)
        {
            var job = await _context.ImportJobs.FindAsync(new object[] { jobId }, ct);
            if (job == null) return NotFound("Import job not found.");

            if (job.Status == ImportJobStatus.Queued || job.Status == ImportJobStatus.Processing)
                return BadRequest(new { message = "Cancel active jobs before deleting." });

            _context.ImportJobs.Remove(job);
            await _context.SaveChangesAsync(ct);
            return NoContent();
        }

        [HttpGet("history")]
        public async Task<IActionResult> GetHistory([FromQuery] string? action = null)
        {
            var query = _context.ImportHistoryLogs.AsQueryable();
            if (!string.IsNullOrWhiteSpace(action))
            {
                query = query.Where(h => h.Action == action);
            }

            var logs = await query
                .OrderByDescending(h => h.Timestamp)
                .Take(200)
                .ToListAsync();

            return Ok(logs);
        }

        [HttpGet("licenses")]
        public async Task<IActionResult> GetLicenseRecords()
        {
            var records = await _context.LicenseRecords
                .Include(l => l.DiscoveredSong)
                .OrderByDescending(l => l.CreatedAt)
                .Take(200)
                .Select(l => new
                {
                    l.Id,
                    l.DiscoveredSongId,
                    l.SongId,
                    SongTitle = l.DiscoveredSong != null ? l.DiscoveredSong.Title : "N/A",
                    l.ProviderName,
                    l.LicenseType,
                    l.LicenseReference,
                    l.IsDownloadPermitted,
                    l.IsRedistributionPermitted,
                    l.ProviderStreamingUrl,
                    l.VerifiedByAdmin,
                    l.VerifiedAt,
                    l.Notes,
                    l.CreatedAt
                })
                .ToListAsync();

            return Ok(records);
        }
    }
}
