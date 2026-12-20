using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Import
{
    public interface IAiImportChatbotService
    {
        Task<AdminChatResponse> ProcessAdminMessageAsync(AdminChatRequest request, string adminIdentity, CancellationToken ct = default);
    }

    public class AiImportChatbotService : IAiImportChatbotService
    {
        private readonly MusicDbContext _context;
        private readonly IMusicDiscoveryService _discoveryService;
        private readonly IImportQueueService _queueService;
        private readonly IMemoryCache _cache;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AiImportChatbotService> _logger;

        public AiImportChatbotService(
            MusicDbContext context,
            IMusicDiscoveryService discoveryService,
            IImportQueueService queueService,
            IMemoryCache cache,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<AiImportChatbotService> logger)
        {
            _context = context;
            _discoveryService = discoveryService;
            _queueService = queueService;
            _cache = cache;
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _logger = logger;
        }

        public async Task<AdminChatResponse> ProcessAdminMessageAsync(
            AdminChatRequest request,
            string adminIdentity,
            CancellationToken ct = default)
        {
            var sessionId = string.IsNullOrWhiteSpace(request.SessionId) ? "default" : request.SessionId.Trim();
            var message = (request.Message ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(message))
            {
                return new AdminChatResponse
                {
                    SessionId = sessionId,
                    Intent = "empty",
                    Reply = "Enter an instruction such as 'Find the latest Tamil songs from authorized catalogs.' or 'Import all selected songs.'"
                };
            }

            _context.ChatSessionMessages.Add(new ChatSessionMessage
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Role = "admin",
                Content = message,
                AdminIdentity = adminIdentity,
                CreatedAt = DateTime.UtcNow
            });

            var plan = await ParseIntentSafelyAsync(message, ct);
            var response = await ExecuteValidatedPlanAsync(plan, request.SelectedSongIds, sessionId, adminIdentity, ct);

            _context.ChatSessionMessages.Add(new ChatSessionMessage
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Role = "assistant",
                Content = response.Reply,
                Intent = response.Intent,
                StructuredDataJson = JsonSerializer.Serialize(response.Summary),
                AdminIdentity = adminIdentity,
                CreatedAt = DateTime.UtcNow
            });

            await _context.SaveChangesAsync(ct);
            return response;
        }

        private async Task<ParsedAdminPlan> ParseIntentSafelyAsync(string message, CancellationToken ct)
        {
            var ytMatch = Regex.Match(
                message,
                @"(?:youtube\.com/(?:watch\?v=|embed/|shorts/)|youtu\.be/)([A-Za-z0-9_-]{11})",
                RegexOptions.IgnoreCase);
            if (ytMatch.Success)
            {
                return new ParsedAdminPlan
                {
                    Action = "import_youtube_url",
                    Query = ytMatch.Groups[1].Value
                };
            }

            var aiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                ?? _configuration["MusicImport:AiApiKey"];

            if (!string.IsNullOrWhiteSpace(aiKey))
            {
                try
                {
                    var llmPlan = await TryParseWithLlmToolSchemaAsync(message, aiKey, ct);
                    if (llmPlan != null) return llmPlan;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "LLM intent parser fallback triggered; using deterministic NLU parser.");
                }
            }

            return ParseDeterministically(message);
        }

        private async Task<ParsedAdminPlan?> TryParseWithLlmToolSchemaAsync(string message, string apiKey, CancellationToken ct)
        {
            var endpoint = Environment.GetEnvironmentVariable("OPENAI_BASE_URL")
                ?? _configuration["MusicImport:AiEndpoint"]
                ?? "https://api.openai.com/v1/chat/completions";
            var model = Environment.GetEnvironmentVariable("OPENAI_MODEL")
                ?? _configuration["MusicImport:AiModel"]
                ?? "gpt-4o-mini";

            var systemPrompt = """
                You are an intent parser for a music platform admin import assistant.
                Extract ONLY a valid JSON object matching this schema:
                {
                  "action": "discover_and_import_authorized" | "discover" | "import_selected" | "import_authorized" | "show_awaiting_approval" | "publish_approved" | "show_not_in_db" | "show_failed" | "retry_failed" | "show_progress" | "cancel_pending",
                  "query": string|null,
                  "movieName": string|null,
                  "singer": string|null,
                  "releaseYear": number|null,
                  "thisWeekOnly": boolean,
                  "latestOnly": boolean
                }
                Return JSON only.
                """;

            var payload = new
            {
                model,
                temperature = 0,
                response_format = new { type = "json_object" },
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = message }
                }
            };

            var client = _httpClientFactory.CreateClient("DiscoveryClient");
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();

            if (string.IsNullOrWhiteSpace(content)) return null;
            return JsonSerializer.Deserialize<ParsedAdminPlan>(content, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }

        private static ParsedAdminPlan ParseDeterministically(string message)
        {
            var lower = message.ToLowerInvariant();
            var plan = new ParsedAdminPlan();

            var yearMatch = Regex.Match(message, @"\b(19\d{2}|20\d{2})\b");
            if (yearMatch.Success && int.TryParse(yearMatch.Value, out var year))
                plan.ReleaseYear = year;

            if (lower.Contains("this week") || lower.Contains("recent week") || lower.Contains("past 7 days"))
            {
                plan.ThisWeekOnly = true;
                plan.LatestOnly = true;
            }

            if (lower.Contains("latest") || lower.Contains("new"))
                plan.LatestOnly = true;

            var albumExplicitMatch = Regex.Match(
                message,
                @"(?:search|find|load|open|get)?\s*(?:all\s+songs\s+from\s+|songs?\s+from\s+)?([A-Za-z0-9\s\.\-\':]+?)\s+album\b",
                RegexOptions.IgnoreCase);
            if (albumExplicitMatch.Success)
            {
                var cleanedAlbum = DiscoveryQueryHelper.NormalizeQuery(albumExplicitMatch.Groups[1].Value).CleanQuery.Trim('.', '?', '!');
                if (!string.IsNullOrWhiteSpace(cleanedAlbum) &&
                    !cleanedAlbum.Equals("this", StringComparison.OrdinalIgnoreCase) &&
                    !cleanedAlbum.Equals("the", StringComparison.OrdinalIgnoreCase))
                {
                    plan.MovieName = cleanedAlbum;
                    plan.Query = cleanedAlbum;
                    plan.IsAlbumSearch = true;
                }
            }

            var movieMatch = Regex.Match(message, @"(?:from\s+(?:the\s+)?movie\s+|movie\s+)([A-Za-z0-9\s\-\':]+?)(?:\s+and\s+|\s+in\s+\d{4}|$)", RegexOptions.IgnoreCase);
            if (movieMatch.Success)
            {
                plan.MovieName = movieMatch.Groups[1].Value.Trim().TrimEnd('.', '?', '!');
            }
            else
            {
                var fromMatch = Regex.Match(message, @"\bsongs?\s+from\s+([A-Za-z0-9\s\-\':]+?)(?:\s+and\s+|\s+in\s+\d{4}|$)", RegexOptions.IgnoreCase);
                if (fromMatch.Success &&
                    !fromMatch.Groups[1].Value.Contains("this week", StringComparison.OrdinalIgnoreCase) &&
                    !fromMatch.Groups[1].Value.Contains("authorized", StringComparison.OrdinalIgnoreCase) &&
                    !fromMatch.Groups[1].Value.Contains("particular", StringComparison.OrdinalIgnoreCase))
                {
                    plan.MovieName = fromMatch.Groups[1].Value.Trim().TrimEnd('.', '?', '!');
                }
            }

            var byMatch = Regex.Match(message, @"\bby\s+(?:singer\s+|artist\s+)?([A-Za-z0-9\s\.\-\']+?)(?:\s+and\s+|\s+in\s+\d{4}|$)", RegexOptions.IgnoreCase);
            if (byMatch.Success &&
                !byMatch.Groups[1].Value.Contains("particular", StringComparison.OrdinalIgnoreCase) &&
                !byMatch.Groups[1].Value.Equals("this artist", StringComparison.OrdinalIgnoreCase))
            {
                plan.Singer = byMatch.Groups[1].Value.Trim().TrimEnd('.', '?', '!');
            }

            if (lower.Contains("retry") && lower.Contains("fail"))
            {
                plan.Action = "retry_failed";
            }
            else if ((lower.Contains("show") || lower.Contains("list") || lower.Contains("which")) && lower.Contains("fail"))
            {
                plan.Action = "show_failed";
            }
            else if (lower.Contains("awaiting approval") || lower.Contains("pending approval"))
            {
                plan.Action = "show_awaiting_approval";
            }
            else if (lower.Contains("publish") && (lower.Contains("approved") || lower.Contains("pending") || lower.Contains("all")))
            {
                plan.Action = "publish_approved";
            }
            else if (lower.Contains("import") && lower.Contains("selected"))
            {
                plan.Action = "import_selected";
            }
            else if (lower.Contains("cancel"))
            {
                plan.Action = "cancel_pending";
            }
            else if (lower.Contains("progress") || lower.Contains("status") || lower.Contains("queue"))
            {
                plan.Action = "show_progress";
            }
            else if (lower.Contains("available for import") || lower.Contains("eligible for import") || lower.Contains("ready to import"))
            {
                plan.Action = "show_available_for_import";
            }
            else if (lower.Contains("already exist") || lower.Contains("already in") || lower.Contains("duplicate"))
            {
                plan.Action = "show_existing_in_platform";
            }
            else if (lower.Contains("not already") || lower.Contains("not in") || lower.Contains("missing from") || lower.Contains("new to database"))
            {
                plan.Action = "show_not_in_db";
            }
            else if ((lower.Contains("find") || lower.Contains("discover") || lower.Contains("search") || lower.Contains("latest")) &&
                     lower.Contains("import") &&
                     (lower.Contains("authorized") || lower.Contains("distribution")))
            {
                plan.Action = "discover_and_import_authorized";
            }
            else if (lower.Contains("import") && lower.Contains("authorized"))
            {
                plan.Action = "import_authorized";
            }
            else
            {
                plan.Action = "discover";
                if (string.IsNullOrWhiteSpace(plan.Query) && string.IsNullOrWhiteSpace(plan.MovieName) && string.IsNullOrWhiteSpace(plan.Singer))
                {
                    var stripped = Regex.Replace(
                        message,
                        @"^(please\s+)?(search|find|discover|look\s+up|get)(\s+for)?\s*",
                        "",
                        RegexOptions.IgnoreCase).Trim('.', '?', '!', ' ');
                    var (cleanQ, _) = DiscoveryQueryHelper.NormalizeQuery(stripped);
                    if (!string.IsNullOrWhiteSpace(cleanQ) &&
                        !cleanQ.Contains("all songs", StringComparison.OrdinalIgnoreCase) &&
                        !cleanQ.Contains("this album", StringComparison.OrdinalIgnoreCase))
                    {
                        plan.Query = cleanQ;
                    }
                }
            }

            return plan;
        }

        private async Task<AdminChatResponse> ExecuteValidatedPlanAsync(
            ParsedAdminPlan plan,
            List<Guid>? selectedSongIds,
            string sessionId,
            string adminIdentity,
            CancellationToken ct)
        {
            var summary = new ChatActionSummary();

            switch (plan.Action)
            {
                case "import_youtube_url":
                {
                    var videoId = plan.Query?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(videoId))
                    {
                        return new AdminChatResponse
                        {
                            SessionId = sessionId,
                            Intent = plan.Action,
                            Summary = summary,
                            Reply = "Could not extract a valid 11-character YouTube Video ID from that link."
                        };
                    }

                    var existingYt = await _context.Songs.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.ExternalVideoId == videoId, ct);
                    if (existingYt != null)
                    {
                        summary.AlreadyExistCount = 1;
                        return new AdminChatResponse
                        {
                            SessionId = sessionId,
                            Intent = plan.Action,
                            Summary = summary,
                            Reply = $"'{existingYt.Title}' (YouTube ID `{videoId}`) is already in your live library."
                        };
                    }

                    var title = $"YouTube Track ({videoId})";
                    var artist = "YouTube Artist";
                    var thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

                    try
                    {
                        var client = _httpClientFactory.CreateClient("DiscoveryClient");
                        var oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString($"https://www.youtube.com/watch?v={videoId}")}&format=json";
                        using var resp = await client.GetAsync(oembedUrl, ct);
                        if (resp.IsSuccessStatusCode)
                        {
                            var json = await resp.Content.ReadAsStringAsync(ct);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString()))
                                title = tEl.GetString()!;
                            if (doc.RootElement.TryGetProperty("author_name", out var aEl) && !string.IsNullOrWhiteSpace(aEl.GetString()))
                                artist = aEl.GetString()!;
                            if (doc.RootElement.TryGetProperty("thumbnail_url", out var thEl) && !string.IsNullOrWhiteSpace(thEl.GetString()))
                                thumbUrl = thEl.GetString()!;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "YouTube oEmbed lookup fallback for video {VideoId}", videoId);
                    }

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
                        MovieName = "YouTube Music",
                        AlbumName = "YouTube Music",
                        Singer = artist,
                        MusicDirector = artist,
                        Language = "Tamil",
                        ReleaseYear = DateTime.UtcNow.Year,
                        ArtworkUrl = thumbUrl,
                        IsDistributionAuthorized = true,
                        IsDownloadPermitted = false,
                        LicenseStatus = "YouTubeOfficialEmbed",
                        LicenseReference = "Official YouTube IFrame Player API Embed",
                        Status = ImportSongStatus.Published,
                        DiscoveredByAdmin = adminIdentity,
                        ApprovedByAdmin = adminIdentity,
                        ApprovedAt = DateTime.UtcNow,
                        DiscoveredAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };

                    var song = new Song
                    {
                        Id = Guid.NewGuid(),
                        Title = title,
                        Artist = artist,
                        Album = "YouTube Music",
                        FileKey = $"yt:{videoId}",
                        ContentType = "video/youtube",
                        Duration = 0,
                        FileSize = 0,
                        ArtworkUri = thumbUrl,
                        Singer = artist,
                        MusicDirector = artist,
                        MovieName = "YouTube Music",
                        ReleaseYear = DateTime.UtcNow.Year,
                        SourceName = "YouTube Official Embed (URL)",
                        LicenseStatus = "YouTubeOfficialEmbed",
                        PlaybackType = "YouTubeEmbed",
                        ExternalVideoId = videoId,
                        IsPublished = true,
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
                        VerifiedByAdmin = adminIdentity,
                        VerifiedAt = DateTime.UtcNow
                    });
                    _context.ImportHistoryLogs.Add(new ImportHistoryLog
                    {
                        Id = Guid.NewGuid(),
                        DiscoveredSongId = discovered.Id,
                        SongId = song.Id,
                        SongTitle = song.Title,
                        Action = "Published",
                        AdminIdentity = adminIdentity,
                        SourceInfo = "YouTube Official Embed (URL)",
                        RightsVerificationStatus = "YouTubeOfficialEmbed",
                        FinalStatus = "Published",
                        Details = $"Imported & published from chat via YouTube oEmbed + IFrame Player (videoId={videoId})."
                    });

                    await _context.SaveChangesAsync(ct);
                    _cache.Remove("songs_list_all");

                    summary.DiscoveredCount = 1;
                    summary.PublishedCount = 1;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = new List<DiscoveredSong> { discovered },
                        Reply = $"Added and published '{song.Title}' by {song.Artist} to your live library using YouTube Official IFrame Player!"
                    };
                }

                case "import_selected":
                {
                    if (selectedSongIds == null || selectedSongIds.Count == 0)
                    {
                        return new AdminChatResponse
                        {
                            SessionId = sessionId,
                            Intent = plan.Action,
                            Summary = summary,
                            Reply = "No songs are currently selected. Use the checkboxes in the Discovery table to select songs, then ask me to import all selected songs."
                        };
                    }

                    var batch = await _queueService.EnqueueBulkImportAsync(
                        selectedSongIds,
                        $"AI Chatbot Bulk Import ({selectedSongIds.Count})",
                        adminIdentity,
                        autoPublish: false,
                        approveUpdateExisting: false,
                        ct);

                    summary.QueuedCount = batch.Job?.TotalItems ?? 0;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = batch.Job != null ? new List<ImportJob> { batch.Job } : null,
                        Reply = batch.Enqueued
                            ? $"{batch.Message} Background validation and R2 upload are now running; monitor progress in Import Queue & Batch Progress."
                            : $"Could not queue selected songs: {batch.Message}"
                    };
                }

                case "show_awaiting_approval":
                {
                    var pending = await _context.DiscoveredSongs
                        .Where(d => d.Status == ImportSongStatus.PendingApproval || d.Status == ImportSongStatus.Imported)
                        .OrderByDescending(d => d.UpdatedAt)
                        .Take(50)
                        .ToListAsync(ct);

                    summary.PendingPublishCount = pending.Count;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = pending,
                        Reply = pending.Count == 0
                            ? "No imported songs are awaiting final publish approval."
                            : $"Found {pending.Count} imported song(s) awaiting admin approval to publish. Review them in the Pending Approval tab or say 'Publish approved songs.'"
                    };
                }

                case "publish_approved":
                {
                    var pending = await _context.DiscoveredSongs
                        .Where(d => (d.Status == ImportSongStatus.PendingApproval || d.Status == ImportSongStatus.Imported) &&
                                    d.IsDistributionAuthorized &&
                                    d.PublishedSongId.HasValue)
                        .ToListAsync(ct);

                    int publishedCount = 0;
                    foreach (var item in pending)
                    {
                        var catalogSong = await _context.Songs.FindAsync(new object[] { item.PublishedSongId!.Value }, ct);
                        if (catalogSong == null) continue;

                        catalogSong.IsPublished = true;
                        item.Status = ImportSongStatus.Published;
                        item.ApprovedByAdmin = adminIdentity;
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
                            AdminIdentity = adminIdentity,
                            SourceInfo = item.SourceName,
                            RightsVerificationStatus = item.LicenseStatus,
                            FinalStatus = "Published",
                            Details = "Published to live platform catalog."
                        });
                    }

                    if (publishedCount > 0)
                    {
                        await _context.SaveChangesAsync(ct);
                        _cache.Remove("songs_list_all");
                    }

                    summary.PublishedCount = publishedCount;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = pending,
                        Reply = publishedCount == 0
                            ? "No pending imported songs were eligible to publish."
                            : $"Published {publishedCount} authorized song(s) to your live platform catalog."
                    };
                }

                case "retry_failed":
                {
                    var failedJobs = await _context.ImportJobs
                        .Include(j => j.Items)
                        .ThenInclude(i => i.DiscoveredSong)
                        .Where(j => j.Status == ImportJobStatus.Failed || j.Status == ImportJobStatus.PartiallyCompleted)
                        .OrderByDescending(j => j.QueuedAt)
                        .ToListAsync(ct);

                    int retriedItems = 0;
                    foreach (var job in failedJobs)
                    {
                        var res = await _queueService.RetryJobAsync(job.Id, adminIdentity, ct);
                        if (res.Requeued) retriedItems += job.Items.Count(i => i.Status == ImportJobStatus.Queued);
                        else summary.FailureReasons.Add($"{job.BatchName}: {res.Message}");
                    }

                    summary.FailedCount = failedJobs.Sum(j => j.FailedItems);
                    summary.QueuedCount = retriedItems;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = failedJobs,
                        Reply = failedJobs.Count == 0
                            ? "There are currently no failed imports to retry."
                            : $"Re-queued failed items across {failedJobs.Count} batch(es) without reprocessing already succeeded songs."
                    };
                }

                case "show_failed":
                {
                    var failedItems = await _context.ImportJobItems
                        .Include(i => i.DiscoveredSong)
                        .Where(i => i.Status == ImportJobStatus.Failed)
                        .OrderByDescending(i => i.CompletedAt ?? i.QueuedAt)
                        .Take(25)
                        .ToListAsync(ct);

                    summary.FailedCount = failedItems.Count;
                    foreach (var i in failedItems)
                    {
                        summary.FailureReasons.Add($"{i.DiscoveredSong?.Title ?? "Unknown"}: {i.ErrorMessage ?? "Unknown error"}");
                    }

                    var sb = new StringBuilder();
                    if (failedItems.Count == 0)
                    {
                        sb.Append("No failed imports were found.");
                    }
                    else
                    {
                        sb.AppendLine($"Found {failedItems.Count} failed import item(s):");
                        foreach (var i in failedItems.Take(10))
                        {
                            sb.AppendLine($"- **{i.DiscoveredSong?.Title ?? "Unknown"}**: {i.ErrorMessage ?? "Unknown failure"}");
                        }
                        sb.Append("Say **\"Retry failed imports.\"** to reprocess only the failed tracks.");
                    }

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Reply = sb.ToString()
                    };
                }

                case "cancel_pending":
                {
                    var pendingJobs = await _context.ImportJobs
                        .Where(j => j.Status == ImportJobStatus.Queued || j.Status == ImportJobStatus.Processing)
                        .ToListAsync(ct);

                    int cancelled = 0;
                    foreach (var job in pendingJobs)
                    {
                        var res = await _queueService.CancelJobAsync(job.Id, adminIdentity, ct);
                        if (res.Cancelled) cancelled++;
                    }

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = pendingJobs,
                        Reply = cancelled > 0
                            ? $"Cancelled {cancelled} active/queued import batch(es)."
                            : "No active or queued import batches to cancel."
                    };
                }

                case "show_progress":
                {
                    var jobs = await _context.ImportJobs
                        .OrderByDescending(j => j.QueuedAt)
                        .Take(15)
                        .ToListAsync(ct);

                    summary.QueuedCount = jobs.Count(j => j.Status == ImportJobStatus.Queued || j.Status == ImportJobStatus.Processing);
                    summary.UploadedCount = jobs.Sum(j => j.CompletedItems);
                    summary.FailedCount = jobs.Sum(j => j.FailedItems);

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = jobs,
                        Reply = $"Queue summary: {summary.QueuedCount} active batch(es), {summary.UploadedCount} completed track(s), {summary.FailedCount} failed track(s)."
                    };
                }

                case "show_not_in_db":
                {
                    var candidates = await _context.DiscoveredSongs
                        .Where(d => !d.IsDuplicate &&
                                    d.Status != ImportSongStatus.Published &&
                                    d.Status != ImportSongStatus.Uploaded &&
                                    d.Status != ImportSongStatus.Rejected)
                        .OrderByDescending(d => d.DiscoveredAt)
                        .Take(50)
                        .ToListAsync(ct);

                    summary.DiscoveredCount = candidates.Count;
                    summary.AuthorizedCount = candidates.Count(c => c.IsDistributionAuthorized && c.IsDownloadPermitted);
                    summary.RequireApprovalCount = candidates.Count - summary.AuthorizedCount;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = candidates,
                        Reply = $"Found {candidates.Count} discovered song(s) not yet published in your catalog ({summary.AuthorizedCount} download-authorized, {summary.RequireApprovalCount} stream-only or pending rights)."
                    };
                }

                case "show_available_for_import":
                {
                    var eligible = await _context.DiscoveredSongs
                        .Where(d => ((d.IsDistributionAuthorized && d.IsDownloadPermitted) || d.IsEmbedPublishPermitted) &&
                                    d.Status != ImportSongStatus.Published &&
                                    d.Status != ImportSongStatus.Rejected)
                        .OrderByDescending(d => d.UpdatedAt)
                        .Take(50)
                        .ToListAsync(ct);

                    summary.AuthorizedCount = eligible.Count;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = eligible,
                        Reply = eligible.Count == 0
                            ? "No songs currently have verified download or official streaming playback ready for import. Discover tracks, paste a YouTube URL, or attach authorized audio files."
                            : $"Found {eligible.Count} song(s) ready for one-click/bulk import (Audius streams, YouTube official embeds, or download-authorized audio). Check the boxes in Discovery and click Import Selected."
                    };
                }

                case "show_existing_in_platform":
                {
                    var duplicates = await _context.DiscoveredSongs
                        .Where(d => d.IsDuplicate || d.Status == ImportSongStatus.Published)
                        .OrderByDescending(d => d.UpdatedAt)
                        .Take(50)
                        .ToListAsync(ct);

                    var totalCatalog = await _context.Songs.CountAsync(ct);
                    summary.AlreadyExistCount = duplicates.Count;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = duplicates,
                        Reply = $"Your platform currently has {totalCatalog} song(s), with {duplicates.Count} discovered item(s) matched as already existing or published. Review duplicate warnings in Discovery before deciding to skip or update."
                    };
                }

                case "import_authorized":
                {
                    var eligible = await _context.DiscoveredSongs
                        .Where(d => ((d.IsDistributionAuthorized && d.IsDownloadPermitted) || d.IsEmbedPublishPermitted) &&
                                    !d.IsDuplicate &&
                                    d.Status != ImportSongStatus.Published &&
                                    d.Status != ImportSongStatus.PendingApproval &&
                                    d.Status != ImportSongStatus.Rejected)
                        .Select(d => d.Id)
                        .ToListAsync(ct);

                    if (eligible.Count == 0)
                    {
                        return new AdminChatResponse
                        {
                            SessionId = sessionId,
                            Intent = plan.Action,
                            Summary = summary,
                            Reply = "No non-duplicate download-authorized tracks are waiting to be imported."
                        };
                    }

                    var batch = await _queueService.EnqueueBulkImportAsync(eligible, "All Authorized Tracks", adminIdentity, false, false, ct);
                    summary.QueuedCount = batch.Job?.TotalItems ?? 0;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = batch.Job != null ? new List<ImportJob> { batch.Job } : null,
                        Reply = batch.Message
                    };
                }

                case "discover_and_import_authorized":
                case "discover":
                default:
                {
                    var discoveryQuery = new DiscoveryQuery
                    {
                        Query = plan.Query,
                        MovieName = plan.MovieName,
                        Singer = plan.Singer,
                        Artist = plan.Singer,
                        ReleaseYear = plan.ReleaseYear,
                        ThisWeekOnly = plan.ThisWeekOnly,
                        LatestOnly = plan.LatestOnly,
                        Language = "Tamil",
                        Page = 1,
                        PageSize = 25,
                        Limit = 25
                    };

                    var discovery = await _discoveryService.DiscoverAndStoreAsync(discoveryQuery, adminIdentity, ct);
                    AlbumDiscoveryResponse? albumSearch = null;
                    if (plan.IsAlbumSearch || !string.IsNullOrWhiteSpace(plan.MovieName) || !string.IsNullOrWhiteSpace(plan.Query))
                    {
                        albumSearch = await _discoveryService.DiscoverAlbumsAsync(discoveryQuery, ct);
                    }

                    summary.DiscoveredCount = discovery.TotalDiscovered;
                    summary.AlreadyExistCount = discovery.AlreadyInCatalogDuplicates;
                    summary.AuthorizedCount = discovery.AuthorizedForImport;
                    summary.RequireApprovalCount = discovery.PendingRightsVerification + discovery.StreamOnlyCount;

                    if (plan.Action == "discover_and_import_authorized")
                    {
                        var autoIds = discovery.Songs
                            .Where(s => ((s.IsDistributionAuthorized && s.IsDownloadPermitted) || s.IsEmbedPublishPermitted) && !s.IsDuplicate)
                            .Select(s => s.Id)
                            .ToList();

                        if (autoIds.Count > 0)
                        {
                            var batch = await _queueService.EnqueueBulkImportAsync(autoIds, "AI Auto-Authorized Batch", adminIdentity, true, false, ct);
                            summary.QueuedCount = batch.Job?.TotalItems ?? 0;
                        }
                    }

                    var sb = new StringBuilder();
                    if (albumSearch != null && albumSearch.Albums.Count > 0)
                    {
                        sb.AppendLine($"Found {albumSearch.Albums.Count} matching album(s) for '{albumSearch.NormalizedQuery}' (see Album Discovery cards to load full tracklists or open source pages).");
                    }
                    sb.AppendLine($"Discovered {discovery.TotalDiscovered} track(s):");
                    sb.AppendLine($"- Already in database: {discovery.AlreadyInCatalogDuplicates}");
                    sb.AppendLine($"- Authorized / direct playable: {discovery.AuthorizedForImport}");
                    sb.AppendLine($"- Official stream/metadata only: {discovery.StreamOnlyCount}");
                    sb.AppendLine($"- Pending rights validation: {discovery.PendingRightsVerification}");
                    if (summary.QueuedCount > 0)
                        sb.AppendLine($"- Queued {summary.QueuedCount} song(s) for background import & publishing.");
                    if (discovery.ProviderMessages.Count > 0)
                        sb.AppendLine($"Providers: {string.Join(" | ", discovery.ProviderMessages)}");

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = discovery.Songs,
                        Reply = sb.ToString().Trim()
                    };
                }
            }
        }

        private class ParsedAdminPlan
        {
            public string Action { get; set; } = "discover";
            public string? Query { get; set; }
            public string? MovieName { get; set; }
            public string? Singer { get; set; }
            public int? ReleaseYear { get; set; }
            public bool ThisWeekOnly { get; set; }
            public bool LatestOnly { get; set; }
            public bool IsAlbumSearch { get; set; }
        }
    }
}
