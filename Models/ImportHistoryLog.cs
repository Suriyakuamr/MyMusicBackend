using System;

namespace MusicPlatform.API.Models
{
    public class ImportHistoryLog
    {
        public Guid Id { get; set; }
        public Guid? DiscoveredSongId { get; set; }
        public Guid? ImportJobId { get; set; }
        public Guid? SongId { get; set; }
        public string SongTitle { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string AdminIdentity { get; set; } = string.Empty;
        public string SourceInfo { get; set; } = string.Empty;
        public string RightsVerificationStatus { get; set; } = string.Empty;
        public string FinalStatus { get; set; } = string.Empty;
        public string? Details { get; set; }
        public string? ErrorDetails { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class ChatSessionMessage
    {
        public Guid Id { get; set; }
        public string SessionId { get; set; } = "default";
        public string Role { get; set; } = "assistant"; // "admin" or "assistant"
        public string Content { get; set; } = string.Empty;
        public string? Intent { get; set; }
        public string? StructuredDataJson { get; set; }
        public string AdminIdentity { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
