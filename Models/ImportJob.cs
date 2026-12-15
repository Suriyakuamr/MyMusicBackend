using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MusicPlatform.API.Models
{
    public class ImportJob
    {
        public Guid Id { get; set; }
        public string BatchName { get; set; } = "Single Import";
        public Guid? DiscoveredSongId { get; set; }
        public ImportJobStatus Status { get; set; } = ImportJobStatus.Queued;
        public int TotalItems { get; set; } = 1;
        public int CompletedItems { get; set; } = 0;
        public int FailedItems { get; set; } = 0;
        public int CancelledItems { get; set; } = 0;
        public int ProgressPercent { get; set; } = 0;
        public string CurrentStep { get; set; } = "Queued";
        public int AttemptCount { get; set; } = 0;
        public int MaxRetries { get; set; } = 3;
        public string? ErrorMessage { get; set; }
        public string? TriggeredByAdmin { get; set; }
        public bool CancellationRequested { get; set; } = false;

        public DateTime QueuedAt { get; set; } = DateTime.UtcNow;
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }

        [JsonIgnore]
        public DiscoveredSong? DiscoveredSong { get; set; }

        [JsonIgnore]
        public ICollection<ImportJobItem> Items { get; set; } = new List<ImportJobItem>();
    }

    public class ImportJobItem
    {
        public Guid Id { get; set; }
        public Guid ImportJobId { get; set; }
        public Guid DiscoveredSongId { get; set; }
        public ImportJobStatus Status { get; set; } = ImportJobStatus.Queued;
        public ImportSongStatus StageStatus { get; set; } = ImportSongStatus.AudioAvailable;
        public int ProgressPercent { get; set; } = 0;
        public string CurrentStep { get; set; } = "Queued";
        public int AttemptCount { get; set; } = 0;
        public int MaxRetries { get; set; } = 3;
        public string? ErrorMessage { get; set; }
        public Guid? ResultSongId { get; set; }
        public bool CancellationRequested { get; set; } = false;
        public DateTime QueuedAt { get; set; } = DateTime.UtcNow;
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }

        [JsonIgnore]
        public ImportJob? ImportJob { get; set; }

        [JsonIgnore]
        public DiscoveredSong? DiscoveredSong { get; set; }
    }

    public class LicenseRecord
    {
        public Guid Id { get; set; }
        public Guid? DiscoveredSongId { get; set; }
        public Guid? SongId { get; set; }
        public string ProviderName { get; set; } = string.Empty;
        public string LicenseType { get; set; } = "AwaitingValidation";
        public string? LicenseReference { get; set; }
        public string? AuthorizedDownloadUrl { get; set; }
        public string? ProviderStreamingUrl { get; set; }
        public bool IsDownloadPermitted { get; set; }
        public bool IsRedistributionPermitted { get; set; }
        public string? VerifiedByAdmin { get; set; }
        public DateTime? VerifiedAt { get; set; }
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public DiscoveredSong? DiscoveredSong { get; set; }
    }
}
