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
using System.Net;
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

        [HttpPost("discover-albums")]
        public async Task<IActionResult> DiscoverAlbums([FromBody] DiscoveryQuery? query, CancellationToken ct)
        {
            var result = await _discoveryService.DiscoverAlbumsAsync(query ?? new DiscoveryQuery(), ct);
            return Ok(result);
        }

        [HttpPost("albums/load-tracks")]
        public async Task<IActionResult> LoadAlbumTracks([FromBody] LoadAlbumTracksRequest request, CancellationToken ct)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.AlbumKey))
                return BadRequest(new { message = "AlbumKey is required to load album tracks." });

            var summary = await _discoveryService.LoadAlbumTracksAsync(request, GetAdminIdentity(), ct);
            return Ok(summary);
        }

        [HttpPost("browser-assist/inspect-url")]
        public async Task<IActionResult> BrowserAssistInspectUrl([FromBody] BrowserInspectUrlRequest request, CancellationToken ct)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Url))
                return BadRequest(new { message = "Please provide a valid http/https page or permitted audio URL." });

            if (!Uri.TryCreate(request.Url.Trim(), UriKind.Absolute, out var targetUri) ||
                (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
            {
                return BadRequest(new { message = "Only http:// and https:// URLs are supported." });
            }

            var admin = GetAdminIdentity();
            var client = _httpClientFactory.CreateClient("DiscoveryClient");

            // Check robots.txt compliance first (never bypass restrictions)
            try
            {
                var robotsUri = new Uri($"{targetUri.Scheme}://{targetUri.Authority}/robots.txt");
                using var robotsResp = await client.GetAsync(robotsUri, ct);
                if (robotsResp.IsSuccessStatusCode)
                {
                    var robotsTxt = await robotsResp.Content.ReadAsStringAsync(ct);
                    if (IsPathDisallowedByRobots(robotsTxt, targetUri.AbsolutePath))
                    {
                        return Ok(await TryStageFromSlugFallbackAsync(
                            targetUri, request, "robots.txt restricts automated reading", admin, ct));
                    }
                }
            }
            catch
            {
                // Ignore robots.txt timeout cleanly; proceed to standard request
            }

            try
            {
                using var reqMsg = new HttpRequestMessage(HttpMethod.Get, targetUri);
                using var resp = await client.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ct);

                if (resp.StatusCode == HttpStatusCode.Forbidden ||
                    resp.StatusCode == HttpStatusCode.Unauthorized ||
                    resp.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    resp.StatusCode == (HttpStatusCode)429)
                {
                    return Ok(await TryStageFromSlugFallbackAsync(
                        targetUri, request, $"HTTP {(int)resp.StatusCode} access/bot protection", admin, ct));
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return Ok(await TryStageFromSlugFallbackAsync(
                        targetUri, request, $"HTTP {(int)resp.StatusCode}", admin, ct));
                }

                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                var looksLikeAudio = mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                                     targetUri.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                                     targetUri.AbsolutePath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ||
                                     targetUri.AbsolutePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

                if (looksLikeAudio)
                {
                    if (!request.AuthorizedForDownload || string.IsNullOrWhiteSpace(request.DefaultLicenseReference))
                    {
                        return Ok(new BrowserInspectUrlResponse
                        {
                            Success = false,
                            SourceUrl = targetUri.ToString(),
                            Message = "Direct audio URL detected. Check 'I confirm distribution/download rights' and provide a License Reference to stage this URL for import."
                        });
                    }

                    var rawName = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(targetUri.AbsolutePath));
                    var songTitle = !string.IsNullOrWhiteSpace(rawName) ? rawName.Replace("_", " ").Replace("-", " ").Trim() : "Imported Audio Track";
                    var singer = !string.IsNullOrWhiteSpace(request.DefaultArtist) ? request.DefaultArtist.Trim() : "Unknown Artist";
                    var album = !string.IsNullOrWhiteSpace(request.DefaultAlbum) ? request.DefaultAlbum.Trim() : songTitle;

                    var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(songTitle, singer, album, null, null, ct);
                    var staged = new DiscoveredSong
                    {
                        Id = Guid.NewGuid(),
                        SourceName = $"Permitted Audio URL ({targetUri.Host})",
                        SourceUrl = targetUri.ToString(),
                        Title = songTitle,
                        MovieName = album,
                        AlbumName = album,
                        Singer = singer,
                        MusicDirector = singer,
                        Language = "Tamil",
                        ReleaseYear = DateTime.UtcNow.Year,
                        AuthorizedAudioSourceUrl = targetUri.ToString(),
                        IsDistributionAuthorized = true,
                        IsDownloadPermitted = true,
                        LicenseStatus = "Authorized",
                        LicenseReference = request.DefaultLicenseReference.Trim(),
                        IsDuplicate = dup.IsDuplicate,
                        DuplicateSongId = dup.ExistingSongId,
                        DuplicateReason = dup.Reason,
                        Status = ImportSongStatus.AudioAvailable,
                        DiscoveredByAdmin = admin,
                        ApprovedByAdmin = admin,
                        ApprovedAt = DateTime.UtcNow,
                        DiscoveredAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };
                    _metadataEnrichment.OrganizeAndValidate(staged);
                    _context.DiscoveredSongs.Add(staged);
                    await _context.SaveChangesAsync(ct);

                    return Ok(new BrowserInspectUrlResponse
                    {
                        Success = true,
                        SourceUrl = targetUri.ToString(),
                        PageTitle = songTitle,
                        Message = $"Staged permitted audio URL '{songTitle}' and verified license.",
                        DiscoveredSongs = new List<DiscoveredSong> { staged }
                    });
                }

                var html = await resp.Content.ReadAsStringAsync(ct);
                if (html.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("hcaptcha", StringComparison.OrdinalIgnoreCase))
                {
                    return Ok(await TryStageFromSlugFallbackAsync(
                        targetUri, request, "Cloudflare/CAPTCHA browser verification", admin, ct));
                }

                var pageTitle = ExtractHtmlMeta(html, @"<meta[^>]+property=[""']og:title[""'][^>]+content=[""']([^""']+)[""']")
                                ?? ExtractHtmlMeta(html, @"<title[^>]*>([^<]+)</title>")
                                ?? targetUri.Host;
                var artworkUrl = ExtractHtmlMeta(html, @"<meta[^>]+property=[""']og:image[""'][^>]+content=[""']([^""']+)[""']");
                if (!string.IsNullOrWhiteSpace(artworkUrl) && Uri.TryCreate(targetUri, artworkUrl, out var absArt))
                    artworkUrl = absArt.ToString();

                var extractedTracks = ExtractJsonLdTracks(html, targetUri, pageTitle, artworkUrl, request);
                if (extractedTracks.Count == 0)
                {
                    var cleanPageTitle = WebUtility.HtmlDecode(pageTitle).Trim();
                    extractedTracks.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = targetUri.ToString(),
                        SourceName = $"Browser Page Reference ({targetUri.Host})",
                        SourceUrl = targetUri.ToString(),
                        Title = cleanPageTitle,
                        MovieName = request.DefaultAlbum ?? cleanPageTitle,
                        AlbumName = request.DefaultAlbum ?? cleanPageTitle,
                        Singer = request.DefaultArtist ?? string.Empty,
                        MusicDirector = request.DefaultArtist ?? string.Empty,
                        ArtworkUrl = artworkUrl,
                        ProviderStreamingUrl = targetUri.ToString(),
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = "Extracted public page metadata; attach authorized audio file or URL to import."
                    });
                }

                var createdList = new List<DiscoveredSong>();
                foreach (var item in extractedTracks.Take(25))
                {
                    var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(
                        item.Title, item.Singer, item.AlbumName, null, item.EstimatedDuration, null, ct);

                    var entity = new DiscoveredSong
                    {
                        Id = Guid.NewGuid(),
                        ExternalSourceId = item.ExternalSourceId,
                        SourceName = item.SourceName,
                        SourceUrl = item.SourceUrl,
                        Title = item.Title,
                        MovieName = item.MovieName,
                        AlbumName = item.AlbumName,
                        Singer = item.Singer,
                        MusicDirector = item.MusicDirector,
                        Language = "Tamil",
                        ReleaseYear = item.ReleaseYear,
                        ArtworkUrl = item.ArtworkUrl,
                        ProviderStreamingUrl = item.ProviderStreamingUrl,
                        EstimatedDuration = item.EstimatedDuration,
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = item.LicenseReference,
                        IsDuplicate = dup.IsDuplicate,
                        DuplicateSongId = dup.ExistingSongId,
                        DuplicateReason = dup.Reason,
                        Status = ImportSongStatus.MetadataRetrieved,
                        DiscoveredByAdmin = admin,
                        DiscoveredAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };
                    _metadataEnrichment.OrganizeAndValidate(entity);
                    _context.DiscoveredSongs.Add(entity);
                    createdList.Add(entity);
                }

                await _context.SaveChangesAsync(ct);

                return Ok(new BrowserInspectUrlResponse
                {
                    Success = true,
                    SourceUrl = targetUri.ToString(),
                    PageTitle = WebUtility.HtmlDecode(pageTitle).Trim(),
                    ArtworkUrl = artworkUrl,
                    Message = $"Extracted {createdList.Count} metadata item(s) from {targetUri.Host}. Attach authorized audio files or review metadata before importing.",
                    DiscoveredSongs = createdList
                });
            }
            catch (Exception ex)
            {
                return Ok(await TryStageFromSlugFallbackAsync(
                    targetUri, request, ex.Message, admin, ct));
            }
        }

        private async Task<BrowserInspectUrlResponse> TryStageFromSlugFallbackAsync(
            Uri targetUri,
            BrowserInspectUrlRequest request,
            string restrictionReason,
            string admin,
            CancellationToken ct)
        {
            var (hasSlug, slugTitle, slugYear, slugGenre) = DiscoveryQueryHelper.ParseMetadataFromUrlSlug(targetUri);
            if (!hasSlug)
            {
                return new BrowserInspectUrlResponse
                {
                    Success = false,
                    SourceUrl = targetUri.ToString(),
                    SiteBlockedOrRestricted = true,
                    Message = $"Source restricted automated reading ({restrictionReason}). Open the page in your browser and attach authorized files locally."
                };
            }

            var urlStr = targetUri.ToString();
            var existing = await _context.DiscoveredSongs
                .FirstOrDefaultAsync(d => d.ExternalSourceId == urlStr || d.SourceUrl == urlStr, ct);

            var title = !string.IsNullOrWhiteSpace(request.DefaultAlbum) ? request.DefaultAlbum.Trim() : slugTitle;
            var singer = !string.IsNullOrWhiteSpace(request.DefaultArtist) ? request.DefaultArtist.Trim() : string.Empty;
            var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(title, singer, title, null, null, ct);

            if (existing == null)
            {
                existing = new DiscoveredSong
                {
                    Id = Guid.NewGuid(),
                    ExternalSourceId = urlStr,
                    SourceName = targetUri.Host.Contains("masstamilan", StringComparison.OrdinalIgnoreCase)
                        ? "MassTamilan (Metadata Reference)"
                        : $"Browser Reference ({targetUri.Host})",
                    SourceUrl = urlStr,
                    Title = title,
                    MovieName = title,
                    AlbumName = title,
                    Singer = singer,
                    MusicDirector = singer,
                    Language = "Tamil",
                    ReleaseYear = slugYear,
                    Genre = slugGenre,
                    ProviderStreamingUrl = urlStr,
                    IsDistributionAuthorized = false,
                    IsDownloadPermitted = false,
                    LicenseStatus = "MetadataAndStreamOnly",
                    LicenseReference = "Unique song URL slug staged; click Attach Audio to upload a licensed audio file.",
                    IsDuplicate = dup.IsDuplicate,
                    DuplicateSongId = dup.ExistingSongId,
                    DuplicateReason = dup.Reason,
                    Status = ImportSongStatus.MetadataRetrieved,
                    DiscoveredByAdmin = admin,
                    DiscoveredAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                _metadataEnrichment.OrganizeAndValidate(existing);
                _context.DiscoveredSongs.Add(existing);
            }
            else
            {
                existing.IsDuplicate = dup.IsDuplicate;
                existing.DuplicateSongId = dup.ExistingSongId;
                existing.DuplicateReason = dup.Reason;
                if (slugYear.HasValue && !existing.ReleaseYear.HasValue) existing.ReleaseYear = slugYear;
                if (!string.IsNullOrWhiteSpace(slugGenre) && string.IsNullOrWhiteSpace(existing.Genre)) existing.Genre = slugGenre;
                _metadataEnrichment.OrganizeAndValidate(existing);
                existing.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(ct);

            return new BrowserInspectUrlResponse
            {
                Success = true,
                SourceUrl = urlStr,
                PageTitle = title,
                SiteBlockedOrRestricted = true,
                Message = $"Source protected direct scraping ({restrictionReason}). Staged '{title}'{(slugYear.HasValue ? $" ({slugYear})" : "")} from its unique URL slug cleanly — click 'Attach Audio' or 'Edit Metadata' below.",
                DiscoveredSongs = new List<DiscoveredSong> { existing }
            };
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
            await _discoveryService.EnsureDefaultProvidersSeededAsync();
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

        // Admin-Supplied Multi-File Bulk Upload -> Stages files, reads ID3 tags, matches tracks & creates Bulk Import Job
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
            [FromForm] string? trackMetadataJson = null,
            CancellationToken ct = default)
        {
            if (files == null || files.Count == 0)
                return BadRequest("At least one audio file must be uploaded.");

            if (string.IsNullOrWhiteSpace(licenseReference))
                return BadRequest("A valid distribution license reference is required.");

            List<BatchTrackMetadataItem>? suppliedMetadata = null;
            if (!string.IsNullOrWhiteSpace(trackMetadataJson))
            {
                try
                {
                    suppliedMetadata = JsonSerializer.Deserialize<List<BatchTrackMetadataItem>>(
                        trackMetadataJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch
                {
                    suppliedMetadata = null;
                }
            }

            var admin = GetAdminIdentity();
            var stagingRoot = _localStaging.GetStagingRootPath();
            Directory.CreateDirectory(stagingRoot);

            var stagedIds = new List<Guid>();
            var rejectedFiles = new List<string>();
            bool updateDuplicatesRequested = false;

            for (int idx = 0; idx < files.Count; idx++)
            {
                var file = files[idx];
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

                var extractedTags = AudioTagInspector.ExtractTags(checkStream);
                var checksum = await AudioValidationHelper.ComputeSha256Async(checkStream, ct);

                var safeName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
                var fullPath = Path.Combine(stagingRoot, safeName);
                checkStream.Position = 0;
                await using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await checkStream.CopyToAsync(fs, ct);
                }

                var rowMeta = suppliedMetadata != null && idx < suppliedMetadata.Count ? suppliedMetadata[idx] : null;
                if (rowMeta?.ApproveUpdateExisting == true) updateDuplicatesRequested = true;

                var baseTitle = Path.GetFileNameWithoutExtension(file.FileName).Trim();
                // Clean common track-number prefixes like "01 - Song Name"
                baseTitle = Regex.Replace(baseTitle, @"^\d{1,3}[\s\.\-_]+", "").Trim();
                var parsedArtist = !string.IsNullOrWhiteSpace(artist) ? artist.Trim() : string.Empty;
                if (baseTitle.Contains(" - ") && string.IsNullOrWhiteSpace(rowMeta?.Title) && string.IsNullOrWhiteSpace(extractedTags.Title))
                {
                    var parts = baseTitle.Split(" - ", 2, StringSplitOptions.TrimEntries);
                    if (string.IsNullOrWhiteSpace(parsedArtist) && string.IsNullOrWhiteSpace(extractedTags.Artist))
                        parsedArtist = parts[0];
                    baseTitle = parts[1];
                }

                var effectiveTitle = FirstNonEmpty(rowMeta?.Title, extractedTags.Title, baseTitle) ?? baseTitle;
                var effectiveSinger = FirstNonEmpty(rowMeta?.Singer, extractedTags.Artist, parsedArtist, "Unknown Artist")!;
                var effectiveComposer = FirstNonEmpty(rowMeta?.MusicDirector, extractedTags.Composer, parsedArtist, effectiveSinger)!;
                var effectiveMovie = FirstNonEmpty(rowMeta?.MovieName, movieName, album, extractedTags.Album, string.Empty)!;
                var effectiveAlbum = FirstNonEmpty(rowMeta?.AlbumName, album, movieName, extractedTags.Album, effectiveMovie)!;
                var effectiveYear = rowMeta?.ReleaseYear ?? releaseYear ?? extractedTags.ReleaseYear ?? DateTime.UtcNow.Year;
                var effectiveGenre = FirstNonEmpty(rowMeta?.Genre, extractedTags.Genre);
                var effectiveDuration = rowMeta?.Duration;

                var dup = await _duplicateDetection.CheckCatalogDuplicateAsync(
                    effectiveTitle,
                    effectiveSinger,
                    !string.IsNullOrWhiteSpace(effectiveMovie) ? effectiveMovie : effectiveAlbum,
                    checksum,
                    effectiveDuration,
                    null,
                    ct);

                // If matched against an existing DiscoveredSong from an album search, update it directly
                DiscoveredSong? matchedDiscovered = null;
                if (rowMeta?.DiscoveredSongId.HasValue == true)
                {
                    matchedDiscovered = await _context.DiscoveredSongs.FindAsync(new object[] { rowMeta.DiscoveredSongId.Value }, ct);
                }

                if (matchedDiscovered != null)
                {
                    matchedDiscovered.Title = effectiveTitle;
                    matchedDiscovered.Singer = effectiveSinger;
                    matchedDiscovered.MusicDirector = effectiveComposer;
                    if (!string.IsNullOrWhiteSpace(effectiveMovie)) matchedDiscovered.MovieName = effectiveMovie;
                    if (!string.IsNullOrWhiteSpace(effectiveAlbum)) matchedDiscovered.AlbumName = effectiveAlbum;
                    matchedDiscovered.ReleaseYear = effectiveYear;
                    if (!string.IsNullOrWhiteSpace(effectiveGenre)) matchedDiscovered.Genre = effectiveGenre;
                    if (!string.IsNullOrWhiteSpace(rowMeta?.ArtworkUrl)) matchedDiscovered.ArtworkUrl = rowMeta!.ArtworkUrl;
                    if (effectiveDuration.HasValue) matchedDiscovered.EstimatedDuration = effectiveDuration;

                    matchedDiscovered.AuthorizedAudioSourceUrl = $"local://{safeName}";
                    matchedDiscovered.AudioFormat = validation.DetectedFormat;
                    matchedDiscovered.FileChecksumSha256 = checksum;
                    matchedDiscovered.IsDistributionAuthorized = true;
                    matchedDiscovered.IsDownloadPermitted = true;
                    matchedDiscovered.LicenseStatus = "Authorized";
                    matchedDiscovered.LicenseReference = licenseReference.Trim();
                    matchedDiscovered.IsDuplicate = dup.IsDuplicate;
                    matchedDiscovered.DuplicateSongId = dup.ExistingSongId;
                    matchedDiscovered.DuplicateReason = dup.Reason;
                    matchedDiscovered.UpdateExistingRequested = rowMeta?.ApproveUpdateExisting ?? false;
                    matchedDiscovered.Status = ImportSongStatus.AudioAvailable;
                    matchedDiscovered.ApprovedByAdmin = admin;
                    matchedDiscovered.ApprovedAt = DateTime.UtcNow;
                    matchedDiscovered.UpdatedAt = DateTime.UtcNow;
                    _metadataEnrichment.OrganizeAndValidate(matchedDiscovered);
                    stagedIds.Add(matchedDiscovered.Id);
                    continue;
                }

                var entity = new DiscoveredSong
                {
                    Id = Guid.NewGuid(),
                    SourceName = "Admin Supplied Upload",
                    Title = effectiveTitle,
                    Singer = effectiveSinger,
                    MusicDirector = effectiveComposer,
                    MovieName = effectiveMovie,
                    AlbumName = effectiveAlbum,
                    Language = string.IsNullOrWhiteSpace(language) ? "Tamil" : language.Trim(),
                    ReleaseYear = effectiveYear,
                    Genre = effectiveGenre,
                    ArtworkUrl = rowMeta?.ArtworkUrl,
                    EstimatedDuration = effectiveDuration,
                    FileChecksumSha256 = checksum,
                    AuthorizedAudioSourceUrl = $"local://{safeName}",
                    AudioFormat = validation.DetectedFormat,
                    IsDistributionAuthorized = true,
                    IsDownloadPermitted = true,
                    LicenseStatus = "Authorized",
                    LicenseReference = licenseReference.Trim(),
                    IsDuplicate = dup.IsDuplicate,
                    DuplicateSongId = dup.ExistingSongId,
                    DuplicateReason = dup.Reason,
                    UpdateExistingRequested = rowMeta?.ApproveUpdateExisting ?? false,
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
                !string.IsNullOrWhiteSpace(album ?? movieName)
                    ? $"Album Import: {(album ?? movieName)!.Trim()} ({stagedIds.Count} tracks)"
                    : $"Admin Bulk Upload ({stagedIds.Count} files)",
                admin,
                autoPublish,
                updateDuplicatesRequested,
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

            var extractedTags = AudioTagInspector.ExtractTags(checkStream);
            var checksum = await AudioValidationHelper.ComputeSha256Async(checkStream, ct);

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
            if (string.IsNullOrWhiteSpace(song.Genre) && !string.IsNullOrWhiteSpace(extractedTags.Genre))
                song.Genre = extractedTags.Genre;
            if (!song.ReleaseYear.HasValue && extractedTags.ReleaseYear.HasValue)
                song.ReleaseYear = extractedTags.ReleaseYear;
            if (string.IsNullOrWhiteSpace(song.MusicDirector) && !string.IsNullOrWhiteSpace(extractedTags.Composer))
                song.MusicDirector = extractedTags.Composer;

            song.AuthorizedAudioSourceUrl = $"local://{safeName}";
            song.AudioFormat = validation.DetectedFormat;
            song.FileChecksumSha256 = checksum;
            song.IsDistributionAuthorized = true;
            song.IsDownloadPermitted = true;
            song.LicenseStatus = "Authorized";
            song.LicenseReference = licenseReference.Trim();
            song.UpdateExistingRequested = approveUpdateExisting;
            song.Status = ImportSongStatus.AudioAvailable;
            song.ApprovedByAdmin = admin;
            song.ApprovedAt = DateTime.UtcNow;
            song.UpdatedAt = DateTime.UtcNow;
            _metadataEnrichment.OrganizeAndValidate(song);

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

        private static string? FirstNonEmpty(params string?[] candidates)
        {
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c))
                    return c.Trim();
            }
            return null;
        }

        private static bool IsPathDisallowedByRobots(string robotsTxt, string path)
        {
            bool inGlobalAgent = false;
            foreach (var rawLine in robotsTxt.Split('\n'))
            {
                var line = rawLine.Split('#')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith("User-agent:", StringComparison.OrdinalIgnoreCase))
                {
                    inGlobalAgent = line.Substring("User-agent:".Length).Trim() == "*";
                }
                else if (inGlobalAgent && line.StartsWith("Disallow:", StringComparison.OrdinalIgnoreCase))
                {
                    var disallowed = line.Substring("Disallow:".Length).Trim();
                    if (disallowed == "/" || (!string.IsNullOrEmpty(disallowed) && path.StartsWith(disallowed, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            return false;
        }

        private static string? ExtractHtmlMeta(string html, string pattern)
        {
            var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
            return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
        }

        private static List<DiscoveredMetadataItem> ExtractJsonLdTracks(
            string html,
            Uri sourceUri,
            string fallbackTitle,
            string? fallbackArtwork,
            BrowserInspectUrlRequest req)
        {
            var items = new List<DiscoveredMetadataItem>();
            var scriptMatches = Regex.Matches(
                html,
                @"<script[^>]+type=[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script>",
                RegexOptions.IgnoreCase);

            foreach (Match sm in scriptMatches)
            {
                try
                {
                    using var doc = JsonDocument.Parse(sm.Groups[1].Value.Trim());
                    CollectJsonLdElement(doc.RootElement, sourceUri, fallbackTitle, fallbackArtwork, req, items);
                }
                catch
                {
                    // Skip malformed JSON-LD blocks cleanly
                }
            }

            return items;
        }

        private static void CollectJsonLdElement(
            JsonElement el,
            Uri sourceUri,
            string albumTitleFallback,
            string? artworkFallback,
            BrowserInspectUrlRequest req,
            List<DiscoveredMetadataItem> items)
        {
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in el.EnumerateArray())
                    CollectJsonLdElement(child, sourceUri, albumTitleFallback, artworkFallback, req, items);
                return;
            }

            if (el.ValueKind != JsonValueKind.Object) return;

            var typeStr = el.TryGetProperty("@type", out var tEl) ? tEl.ToString() : string.Empty;
            var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var currentAlbum = string.Equals(typeStr, "MusicAlbum", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : req.DefaultAlbum ?? albumTitleFallback;

            if (string.Equals(typeStr, "MusicRecording", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name))
            {
                var artist = req.DefaultArtist ?? string.Empty;
                if (el.TryGetProperty("byArtist", out var baEl))
                {
                    if (baEl.ValueKind == JsonValueKind.Object && baEl.TryGetProperty("name", out var bn))
                        artist = bn.GetString() ?? artist;
                    else if (baEl.ValueKind == JsonValueKind.String)
                        artist = baEl.GetString() ?? artist;
                }

                items.Add(new DiscoveredMetadataItem
                {
                    ExternalSourceId = $"{sourceUri}|{name.Trim()}",
                    SourceName = $"Browser Page Reference ({sourceUri.Host})",
                    SourceUrl = sourceUri.ToString(),
                    Title = WebUtility.HtmlDecode(name).Trim(),
                    MovieName = currentAlbum,
                    AlbumName = currentAlbum,
                    Singer = artist,
                    MusicDirector = artist,
                    ArtworkUrl = artworkFallback,
                    ProviderStreamingUrl = sourceUri.ToString(),
                    IsDistributionAuthorized = false,
                    IsDownloadPermitted = false,
                    LicenseStatus = "MetadataAndStreamOnly",
                    LicenseReference = "Extracted JSON-LD metadata from permitted page; attach licensed audio to import."
                });
            }

            if (el.TryGetProperty("track", out var tracksEl))
                CollectJsonLdElement(tracksEl, sourceUri, currentAlbum, artworkFallback, req, items);

            if (el.TryGetProperty("itemListElement", out var ileEl))
                CollectJsonLdElement(ileEl, sourceUri, currentAlbum, artworkFallback, req, items);

            if (el.TryGetProperty("item", out var itemEl))
                CollectJsonLdElement(itemEl, sourceUri, currentAlbum, artworkFallback, req, items);
        }

        private class BatchTrackMetadataItem
        {
            public Guid? DiscoveredSongId { get; set; }
            public string? Title { get; set; }
            public string? Singer { get; set; }
            public string? MusicDirector { get; set; }
            public string? MovieName { get; set; }
            public string? AlbumName { get; set; }
            public int? ReleaseYear { get; set; }
            public string? Genre { get; set; }
            public string? ArtworkUrl { get; set; }
            public double? Duration { get; set; }
            public bool ApproveUpdateExisting { get; set; }
        }
    }
}
