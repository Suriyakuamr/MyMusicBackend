using System;
using System.Text.Json.Serialization;

namespace MusicPlatform.API.Models
{
    public class ImportJob
    {
        public Guid Id { get; set; }
        public Guid DiscoveredSongId { get; set; }
        public ImportJobStatus Status { get; set; } = ImportJobStatus.Queued;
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
    }
}
