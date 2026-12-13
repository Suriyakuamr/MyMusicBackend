using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// AI Music Import Assistant orchestrator.
    /// Maps natural-language admin instructions strictly to validated predefined backend operations.
    /// Never generates or executes arbitrary SQL or shell commands.
    /// </summary>
    public class AiImportChatbotService : IAiImportChatbotService
    {
        private readonly MusicDbContext _context;
        private readonly IMusicDiscoveryService _discoveryService;
        private readonly IImportQueueService _queueService;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AiImportChatbotService> _logger;

        public AiImportChatbotService(
            MusicDbContext context,
            IMusicDiscoveryService discoveryService,
            IImportQueueService queueService,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<AiImportChatbotService> logger)
        {
            _context = context;
            _discoveryService = discoveryService;
            _queueService = queueService;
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
                    Reply = "Please enter an instruction, such as 'Find the latest Tamil songs and import all songs that are authorized for distribution.'"
                };
            }

            // Persist admin turn
            _context.ChatSessionMessages.Add(new ChatSessionMessage
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Role = "admin",
                Content = message,
                AdminIdentity = adminIdentity,
                CreatedAt = DateTime.UtcNow
            });

            // Classify intent & extract validated parameters (uses optional LLM tool extraction if configured, otherwise deterministic NLU)
            var plan = await ParseIntentSafelyAsync(message, ct);
            var response = await ExecuteValidatedPlanAsync(plan, sessionId, adminIdentity, ct);

            // Persist assistant reply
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
            // Optional OpenAI-compatible function-calling intent extractor (never executes arbitrary code)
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
                  "action": "discover_and_import_authorized" | "discover" | "import_authorized" | "upload_approved" | "show_not_in_db" | "show_failed" | "retry_failed" | "show_progress" | "cancel_pending",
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

            // Extract 4-digit year (e.g., 2024, 2025, 2026)
            var yearMatch = Regex.Match(message, @"\b(19\d{2}|20\d{2})\b");
            if (yearMatch.Success && int.TryParse(yearMatch.Value, out var year))
            {
                plan.ReleaseYear = year;
            }

            if (lower.Contains("this week") || lower.Contains("recent week") || lower.Contains("past 7 days"))
            {
                plan.ThisWeekOnly = true;
                plan.LatestOnly = true;
            }

            if (lower.Contains("latest") || lower.Contains("new"))
            {
                plan.LatestOnly = true;
            }

            // Extract movie name if phrased as "from movie X" or "from X"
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
                    !fromMatch.Groups[1].Value.Contains("particular", StringComparison.OrdinalIgnoreCase))
                {
                    plan.MovieName = fromMatch.Groups[1].Value.Trim().TrimEnd('.', '?', '!');
                }
            }

            // Extract singer/artist if phrased as "by <Name>"
            var byMatch = Regex.Match(message, @"\bby\s+(?:singer\s+)?([A-Za-z0-9\s\.\-\']+?)(?:\s+and\s+|\s+in\s+\d{4}|$)", RegexOptions.IgnoreCase);
            if (byMatch.Success && !byMatch.Groups[1].Value.Contains("particular", StringComparison.OrdinalIgnoreCase))
            {
                plan.Singer = byMatch.Groups[1].Value.Trim().TrimEnd('.', '?', '!');
            }

            // Determine primary action
            if (lower.Contains("retry") && lower.Contains("fail"))
            {
                plan.Action = "retry_failed";
            }
            else if ((lower.Contains("show") || lower.Contains("list") || lower.Contains("which")) && lower.Contains("fail"))
            {
                plan.Action = "show_failed";
            }
            else if (lower.Contains("cancel"))
            {
                plan.Action = "cancel_pending";
            }
            else if (lower.Contains("progress") || lower.Contains("status") || lower.Contains("queue"))
            {
                plan.Action = "show_progress";
            }
            else if (lower.Contains("not already") || lower.Contains("not in") || lower.Contains("missing from") || lower.Contains("new to database"))
            {
                plan.Action = "show_not_in_db";
            }
            else if ((lower.Contains("upload") || lower.Contains("start") || lower.Contains("process")) && lower.Contains("approved"))
            {
                plan.Action = "upload_approved";
            }
            else if ((lower.Contains("find") || lower.Contains("discover") || lower.Contains("search") || lower.Contains("latest") || lower.Contains("import")) &&
                     (lower.Contains("authorized") || lower.Contains("distribution")) &&
                     (lower.Contains("find") || lower.Contains("discover") || lower.Contains("latest") || lower.Contains("new")))
            {
                plan.Action = "discover_and_import_authorized";
            }
            else if (lower.Contains("import") && lower.Contains("authorized"))
            {
                plan.Action = "import_authorized";
            }
            else if (lower.Contains("find") || lower.Contains("discover") || lower.Contains("search") || lower.Contains("latest") || lower.Contains("import"))
            {
                // If user simply says "Import the latest Tamil songs" or "Import songs by <singer>", discover first; if they say "Import all authorized", import_authorized
                plan.Action = lower.Contains("import") && !lower.Contains("find") && !lower.Contains("search")
                    ? "discover_then_report"
                    : "discover";
            }
            else
            {
                plan.Action = "discover";
            }

            return plan;
        }

        private async Task<AdminChatResponse> ExecuteValidatedPlanAsync(
            ParsedAdminPlan plan,
            string sessionId,
            string adminIdentity,
            CancellationToken ct)
        {
            var summary = new ChatActionSummary();

            switch (plan.Action)
            {
                case "retry_failed":
                {
                    var failedJobs = await _context.ImportJobs
                        .Include(j => j.DiscoveredSong)
                        .Where(j => j.Status == ImportJobStatus.Failed)
                        .OrderByDescending(j => j.QueuedAt)
                        .ToListAsync(ct);

                    int retried = 0;
                    foreach (var job in failedJobs)
                    {
                        var res = await _queueService.RetryJobAsync(job.Id, adminIdentity, ct);
                        if (res.Requeued) retried++;
                        else summary.FailureReasons.Add($"{job.DiscoveredSong?.Title ?? job.Id.ToString()}: {res.Message}");
                    }

                    summary.FailedCount = failedJobs.Count;
                    summary.QueuedCount = retried;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = failedJobs,
                        Reply = failedJobs.Count == 0
                            ? "There are currently no failed import jobs to retry."
                            : $"Retried {retried} of {failedJobs.Count} failed upload(s) in the background import queue." +
                              (summary.FailureReasons.Count > 0 ? $" Skipped: {string.Join("; ", summary.FailureReasons)}" : "")
                    };
                }

                case "show_failed":
                {
                    var failedJobs = await _context.ImportJobs
                        .Include(j => j.DiscoveredSong)
                        .Where(j => j.Status == ImportJobStatus.Failed)
                        .OrderByDescending(j => j.CompletedAt ?? j.QueuedAt)
                        .Take(25)
                        .ToListAsync(ct);

                    summary.FailedCount = failedJobs.Count;
                    foreach (var j in failedJobs)
                    {
                        summary.FailureReasons.Add($"{j.DiscoveredSong?.Title ?? "Unknown"}: {j.ErrorMessage ?? "Unknown error"}");
                    }

                    var sb = new StringBuilder();
                    if (failedJobs.Count == 0)
                    {
                        sb.Append("No failed imports were found.");
                    }
                    else
                    {
                        sb.AppendLine($"Found {failedJobs.Count} failed import(s):");
                        foreach (var j in failedJobs.Take(10))
                        {
                            sb.AppendLine($"- **{j.DiscoveredSong?.Title ?? "Unknown"}**: {j.ErrorMessage ?? "Unknown failure"}");
                        }
                        sb.Append("You can say **\"Retry failed uploads\"** or use the Retry buttons below.");
                    }

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = failedJobs,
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
                            ? $"Cancelled {cancelled} pending/active import job(s)."
                            : "There are no queued or active import jobs to cancel."
                    };
                }

                case "show_progress":
                {
                    var jobs = await _context.ImportJobs
                        .Include(j => j.DiscoveredSong)
                        .OrderByDescending(j => j.QueuedAt)
                        .Take(20)
                        .ToListAsync(ct);

                    summary.QueuedCount = jobs.Count(j => j.Status == ImportJobStatus.Queued || j.Status == ImportJobStatus.Processing);
                    summary.UploadedCount = jobs.Count(j => j.Status == ImportJobStatus.Completed);
                    summary.FailedCount = jobs.Count(j => j.Status == ImportJobStatus.Failed);

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        Jobs = jobs,
                        Reply = $"Import queue status: {summary.QueuedCount} active/queued, {summary.UploadedCount} completed, {summary.FailedCount} failed (showing latest {jobs.Count} job(s))."
                    };
                }

                case "show_not_in_db":
                {
                    var candidates = await _context.DiscoveredSongs
                        .Where(d => !d.IsDuplicate && d.Status != ImportSongStatus.Uploaded && d.Status != ImportSongStatus.Rejected)
                        .OrderByDescending(d => d.DiscoveredAt)
                        .Take(50)
                        .ToListAsync(ct);

                    summary.DiscoveredCount = candidates.Count;
                    summary.AuthorizedCount = candidates.Count(c => c.IsDistributionAuthorized);
                    summary.RequireApprovalCount = candidates.Count(c => !c.IsDistributionAuthorized);

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = candidates,
                        Reply = $"Found {candidates.Count} discovered song(s) not yet in your main database ({summary.AuthorizedCount} authorized for import, {summary.RequireApprovalCount} pending rights verification)."
                    };
                }

                case "upload_approved":
                {
                    var approved = await _context.DiscoveredSongs
                        .Where(d => d.Status == ImportSongStatus.Approved && d.IsDistributionAuthorized)
                        .ToListAsync(ct);

                    int queued = 0;
                    foreach (var s in approved)
                    {
                        var res = await _queueService.EnqueueSongImportAsync(s.Id, adminIdentity, ct);
                        if (res.Enqueued) queued++;
                        else summary.FailureReasons.Add($"{s.Title}: {res.Message}");
                    }

                    summary.QueuedCount = queued;
                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = approved,
                        Reply = approved.Count == 0
                            ? "No approved and distribution-authorized songs are waiting to upload. Approve authorized tracks first."
                            : $"Queued {queued} approved & authorized song(s) for background upload to Cloudflare R2 and your database."
                    };
                }

                case "import_authorized":
                {
                    var eligible = await _context.DiscoveredSongs
                        .Where(d => d.IsDistributionAuthorized &&
                                    d.Status != ImportSongStatus.Uploaded &&
                                    d.Status != ImportSongStatus.Rejected &&
                                    d.Status != ImportSongStatus.Importing)
                        .ToListAsync(ct);

                    var pendingRights = await _context.DiscoveredSongs
                        .CountAsync(d => !d.IsDistributionAuthorized && d.Status != ImportSongStatus.Rejected, ct);

                    int queued = 0;
                    int duplicatesSkipped = 0;

                    foreach (var song in eligible)
                    {
                        if (song.IsDuplicate && !song.UpdateExistingRequested)
                        {
                            duplicatesSkipped++;
                            continue;
                        }

                        song.Status = ImportSongStatus.Approved;
                        song.ApprovedByAdmin = adminIdentity;
                        song.ApprovedAt = DateTime.UtcNow;
                        song.UpdatedAt = DateTime.UtcNow;
                        await _context.SaveChangesAsync(ct);

                        var res = await _queueService.EnqueueSongImportAsync(song.Id, adminIdentity, ct);
                        if (res.Enqueued) queued++;
                        else summary.FailureReasons.Add($"{song.Title}: {res.Message}");
                    }

                    summary.AuthorizedCount = eligible.Count;
                    summary.AlreadyExistCount = duplicatesSkipped;
                    summary.RequireApprovalCount = pendingRights;
                    summary.QueuedCount = queued;

                    return new AdminChatResponse
                    {
                        SessionId = sessionId,
                        Intent = plan.Action,
                        Summary = summary,
                        DiscoveredSongs = eligible,
                        Reply = $"Importing {queued} authorized song(s) in the background. " +
                                $"{duplicatesSkipped} duplicate(s) skipped awaiting update confirmation, and {pendingRights} song(s) require licensing verification."
                    };
                }

                case "discover_and_import_authorized":
                case "discover":
                case "discover_then_report":
                default:
                {
                    var discoveryQuery = new DiscoveryQuery
                    {
                        Query = plan.Query,
                        MovieName = plan.MovieName,
                        Singer = plan.Singer,
                        ReleaseYear = plan.ReleaseYear,
                        ThisWeekOnly = plan.ThisWeekOnly,
                        LatestOnly = plan.LatestOnly,
                        Language = "Tamil",
                        Limit = 25
                    };

                    var discovery = await _discoveryService.DiscoverAndStoreAsync(discoveryQuery, adminIdentity, ct);

                    summary.DiscoveredCount = discovery.TotalDiscovered;
                    summary.AlreadyExistCount = discovery.AlreadyInCatalogDuplicates;
                    summary.AuthorizedCount = discovery.AuthorizedForImport;
                    summary.RequireApprovalCount = discovery.PendingRightsVerification;

                    int queued = 0;
                    if (plan.Action == "discover_and_import_authorized")
                    {
                        foreach (var song in discovery.Songs.Where(s => s.IsDistributionAuthorized && !s.IsDuplicate && s.Status != ImportSongStatus.Uploaded))
                        {
                            song.Status = ImportSongStatus.Approved;
                            song.ApprovedByAdmin = adminIdentity;
                            song.ApprovedAt = DateTime.UtcNow;
                            song.UpdatedAt = DateTime.UtcNow;
                            await _context.SaveChangesAsync(ct);

                            var res = await _queueService.EnqueueSongImportAsync(song.Id, adminIdentity, ct);
                            if (res.Enqueued) queued++;
                            else summary.FailureReasons.Add($"{song.Title}: {res.Message}");
                        }
                        summary.QueuedCount = queued;
                    }

                    var sb = new StringBuilder();
                    sb.AppendLine($"Found {discovery.TotalDiscovered} song(s) across enabled discovery sources.");
                    if (discovery.TotalDiscovered > 0)
                    {
                        sb.AppendLine($"- Already in database (duplicates): {discovery.AlreadyInCatalogDuplicates}");
                        sb.AppendLine($"- Authorized for distribution: {discovery.AuthorizedForImport}");
                        sb.AppendLine($"- Pending licensing / approval verification: {discovery.PendingRightsVerification}");
                    }
                    if (plan.Action == "discover_and_import_authorized")
                    {
                        sb.AppendLine($"- Queued {queued} authorized non-duplicate song(s) for background import.");
                    }
                    else if (discovery.AuthorizedForImport > 0)
                    {
                        sb.AppendLine("Say **\"Import all authorized songs\"** to approve and queue authorized tracks, or review them in the Discovery table.");
                    }
                    if (discovery.ProviderMessages.Count > 0)
                    {
                        sb.AppendLine($"Provider notes: {string.Join(" | ", discovery.ProviderMessages)}");
                    }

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
        }
    }
}
