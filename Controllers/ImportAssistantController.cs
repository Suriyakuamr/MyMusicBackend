using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Import;
using System;
using System.Collections.Generic;
using System.Linq;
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

        public ImportAssistantController(
            MusicDbContext context,
            IMusicDiscoveryService discoveryService,
            IImportQueueService queueService,
            IAiImportChatbotService chatbotService)
        {
            _context = context;
            _discoveryService = discoveryService;
            _queueService = queueService;
            _chatbotService = chatbotService;
        }

        private string GetAdminIdentity() => User.Identity?.Name ?? "admin";

        // 1. AI Chatbot Endpoint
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

        // 2. Song Discovery & Registration
        [HttpPost("discover")]
        public async Task<IActionResult> Discover([FromBody] DiscoveryQuery query, CancellationToken ct)
        {
            var result = await _discoveryService.DiscoverAndStoreAsync(query ?? new DiscoveryQuery(), GetAdminIdentity(), ct);
            return Ok(result);
        }

        [HttpPost("register-authorized")]
        public async Task<IActionResult> RegisterAuthorizedSong([FromBody] RegisterAuthorizedSongRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Singer))
                return BadRequest("Title and Singer are required.");

            var created = await _discoveryService.RegisterAuthorizedSongAsync(request, GetAdminIdentity(), ct);
            return Ok(created);
        }

        [HttpGet("discovered")]
        public async Task<IActionResult> GetDiscoveredSongs(
            [FromQuery] string? status = null,
            [FromQuery] bool onlyNotInDb = false,
            [FromQuery] bool authorizedOnly = false,
            [FromQuery] string? search = null,
            [FromQuery] int? year = null)
        {
            var query = _context.DiscoveredSongs.AsQueryable();

            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ImportSongStatus>(status, true, out var parsedStatus))
            {
                query = query.Where(d => d.Status == parsedStatus);
            }

            if (onlyNotInDb)
            {
                query = query.Where(d => !d.IsDuplicate && d.Status != ImportSongStatus.Uploaded);
            }

            if (authorizedOnly)
            {
                query = query.Where(d => d.IsDistributionAuthorized);
            }

            if (year.HasValue)
            {
                query = query.Where(d => d.ReleaseYear == year.Value);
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

            var items = await query
                .OrderByDescending(d => d.UpdatedAt)
                .Take(200)
                .ToListAsync();

            return Ok(items);
        }

        [HttpGet("discovered/{id:guid}")]
        public async Task<IActionResult> PreviewDiscoveredSong(Guid id)
        {
            var song = await _context.DiscoveredSongs
                .Include(d => d.ImportJobs)
                .FirstOrDefaultAsync(d => d.Id == id);

            if (song == null) return NotFound("Discovered song not found.");

            Song? existingCatalogSong = null;
            if (song.DuplicateSongId.HasValue)
            {
                existingCatalogSong = await _context.Songs.FindAsync(song.DuplicateSongId.Value);
            }

            return Ok(new
            {
                song,
                existingCatalogSong
            });
        }

        // 3. Approval & Copyright Verification Workflow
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
            }

            if (!string.IsNullOrWhiteSpace(req.LicenseReference))
            {
                song.LicenseReference = req.LicenseReference.Trim();
            }

            if (req.VerifyDistributionRights)
            {
                if (string.IsNullOrWhiteSpace(song.AuthorizedAudioSourceUrl))
                {
                    return BadRequest("Cannot mark distribution authorized without an AuthorizedAudioSourceUrl.");
                }
                song.IsDistributionAuthorized = true;
                song.LicenseStatus = "Authorized";
            }

            if (!song.IsDistributionAuthorized)
            {
                return BadRequest("Distribution rights must be verified before approving for publish.");
            }

            song.UpdateExistingRequested = req.ApproveUpdateExisting;
            song.Status = ImportSongStatus.Approved;
            song.ApprovedByAdmin = admin;
            song.ApprovedAt = DateTime.UtcNow;
            song.UpdatedAt = DateTime.UtcNow;

            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = song.Id,
                SongTitle = song.Title,
                Action = "Approved",
                AdminIdentity = admin,
                SourceInfo = song.SourceName,
                RightsVerificationStatus = song.LicenseStatus,
                FinalStatus = "Approved",
                Details = req.ApproveUpdateExisting
                    ? "Approved with duplicate update permission."
                    : $"Approved for authorized import (License Ref: {song.LicenseReference ?? "Verified"})."
            });

            await _context.SaveChangesAsync(ct);

            ImportJob? queuedJob = null;
            if (req.AutoQueueImport)
            {
                var (_, _, job) = await _queueService.EnqueueSongImportAsync(song.Id, admin, ct);
                queuedJob = job;
            }

            return Ok(new { song, queuedJob });
        }

        [HttpPost("discovered/{id:guid}/reject")]
        public async Task<IActionResult> RejectSong(Guid id, [FromBody] RejectionRequest? request, CancellationToken ct)
        {
            var song = await _context.DiscoveredSongs.FindAsync(new object[] { id }, ct);
            if (song == null) return NotFound("Discovered song not found.");

            var admin = GetAdminIdentity();
            song.Status = ImportSongStatus.Rejected;
            song.IsDistributionAuthorized = false;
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
                .Where(d => d.Status != ImportSongStatus.Uploaded && d.Status != ImportSongStatus.Rejected && d.Status != ImportSongStatus.Importing);

            if (req.DiscoveredSongIds != null && req.DiscoveredSongIds.Count > 0)
            {
                query = query.Where(d => req.DiscoveredSongIds.Contains(d.Id));
            }

            if (req.OnlyAuthorized)
            {
                query = query.Where(d => d.IsDistributionAuthorized && !string.IsNullOrEmpty(d.AuthorizedAudioSourceUrl));
            }

            var targets = await query.ToListAsync(ct);
            int approvedCount = 0;
            int queuedCount = 0;

            foreach (var song in targets)
            {
                if (!song.IsDistributionAuthorized || (song.IsDuplicate && !song.UpdateExistingRequested))
                    continue;

                song.Status = ImportSongStatus.Approved;
                song.ApprovedByAdmin = admin;
                song.ApprovedAt = DateTime.UtcNow;
                song.UpdatedAt = DateTime.UtcNow;
                approvedCount++;

                await _context.SaveChangesAsync(ct);

                if (req.AutoQueueImport)
                {
                    var enq = await _queueService.EnqueueSongImportAsync(song.Id, admin, ct);
                    if (enq.Enqueued) queuedCount++;
                }
            }

            return Ok(new { approvedCount, queuedCount });
        }

        // 4. Background Import Jobs, Progress, Retry, Cancellation, & Audit History
        [HttpPost("discovered/{id:guid}/import")]
        public async Task<IActionResult> StartSongImport(Guid id, CancellationToken ct)
        {
            var res = await _queueService.EnqueueSongImportAsync(id, GetAdminIdentity(), ct);
            if (!res.Enqueued) return BadRequest(new { message = res.Message });
            return Accepted(new { message = res.Message, job = res.Job });
        }

        [HttpPost("imports/start-approved")]
        public async Task<IActionResult> StartAllApprovedImports(CancellationToken ct)
        {
            var approved = await _context.DiscoveredSongs
                .Where(d => d.Status == ImportSongStatus.Approved && d.IsDistributionAuthorized)
                .ToListAsync(ct);

            var queuedJobs = new List<ImportJob>();
            var skipped = new List<string>();
            var admin = GetAdminIdentity();

            foreach (var song in approved)
            {
                var res = await _queueService.EnqueueSongImportAsync(song.Id, admin, ct);
                if (res.Enqueued && res.Job != null) queuedJobs.Add(res.Job);
                else skipped.Add($"{song.Title}: {res.Message}");
            }

            return Accepted(new { queuedCount = queuedJobs.Count, jobs = queuedJobs, skipped });
        }

        [HttpGet("jobs")]
        public async Task<IActionResult> GetJobs([FromQuery] string? status = null)
        {
            var query = _context.ImportJobs
                .Include(j => j.DiscoveredSong)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ImportJobStatus>(status, true, out var parsed))
            {
                query = query.Where(j => j.Status == parsed);
            }

            var jobs = await query
                .OrderByDescending(j => j.QueuedAt)
                .Take(100)
                .Select(j => new
                {
                    j.Id,
                    j.DiscoveredSongId,
                    SongTitle = j.DiscoveredSong != null ? j.DiscoveredSong.Title : "Unknown",
                    SourceName = j.DiscoveredSong != null ? j.DiscoveredSong.SourceName : "",
                    LicenseStatus = j.DiscoveredSong != null ? j.DiscoveredSong.LicenseStatus : "",
                    Status = j.Status.ToString(),
                    j.ProgressPercent,
                    j.CurrentStep,
                    j.AttemptCount,
                    j.MaxRetries,
                    j.ErrorMessage,
                    j.TriggeredByAdmin,
                    j.CancellationRequested,
                    j.QueuedAt,
                    j.StartedAt,
                    j.CompletedAt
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

        [HttpPost("jobs/retry-failed")]
        public async Task<IActionResult> RetryAllFailed(CancellationToken ct)
        {
            var failed = await _context.ImportJobs
                .Where(j => j.Status == ImportJobStatus.Failed)
                .ToListAsync(ct);

            int retried = 0;
            var admin = GetAdminIdentity();
            foreach (var job in failed)
            {
                var res = await _queueService.RetryJobAsync(job.Id, admin, ct);
                if (res.Requeued) retried++;
            }

            return Accepted(new { totalFailed = failed.Count, retriedCount = retried });
        }

        [HttpPost("jobs/{jobId:guid}/cancel")]
        public async Task<IActionResult> CancelJob(Guid jobId, CancellationToken ct)
        {
            var res = await _queueService.CancelJobAsync(jobId, GetAdminIdentity(), ct);
            if (!res.Cancelled) return BadRequest(new { message = res.Message });
            return Ok(new { message = res.Message });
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
    }
}
