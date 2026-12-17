using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MusicPlatform.API.Models
{
    public class DiscoveredSong
    {
        public Guid Id { get; set; }
        public Guid? ProviderConfigId { get; set; }
        public string? ExternalSourceId { get; set; }
        public string SourceName { get; set; } = string.Empty;
        public string? SourceUrl { get; set; }

        public string Title { get; set; } = string.Empty;
        public string MovieName { get; set; } = string.Empty;
        public string AlbumName { get; set; } = string.Empty;
        public string Singer { get; set; } = string.Empty;
        public string MusicDirector { get; set; } = string.Empty;
        public string? Lyricist { get; set; }
        public string Language { get; set; } = "Tamil";
        public int? ReleaseYear { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? Genre { get; set; }
        public string? ArtworkUrl { get; set; }

        // Only populated from an authorized licensed source or admin-supplied authorized file
        public string? AuthorizedAudioSourceUrl { get; set; }
        // Official streaming/preview URL when source does not permit downloading or redistribution
        public string? ProviderStreamingUrl { get; set; }
        public string PlaybackType { get; set; } = "R2Audio"; // "R2Audio" or "YouTubeEmbed"
        public string? ExternalVideoId { get; set; }
        public bool IsEmbedPublishPermitted { get; set; } = false;
        public string? AudioFormat { get; set; }
        public double? EstimatedDuration { get; set; }
        public string? FileChecksumSha256 { get; set; }

        public ImportSongStatus Status { get; set; } = ImportSongStatus.Discovered;
        public bool IsDistributionAuthorized { get; set; } = false;
        public bool IsDownloadPermitted { get; set; } = false;
        public string LicenseStatus { get; set; } = "AwaitingLicenseValidation";
        public string? LicenseReference { get; set; }

        public bool IsDuplicate { get; set; } = false;
        public Guid? DuplicateSongId { get; set; }
        public string? DuplicateReason { get; set; }
        public bool UpdateExistingRequested { get; set; } = false;

        public string? ValidationErrors { get; set; }
        public string? MissingMetadataFields { get; set; }
        public Guid? PublishedSongId { get; set; }

        public string? DiscoveredByAdmin { get; set; }
        public string? ApprovedByAdmin { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public string? RejectionReason { get; set; }

        public DateTime DiscoveredAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public MusicProviderConfig? ProviderConfig { get; set; }

        [JsonIgnore]
        public ICollection<ImportJob> ImportJobs { get; set; } = new List<ImportJob>();

        [JsonIgnore]
        public ICollection<ImportJobItem> ImportJobItems { get; set; } = new List<ImportJobItem>();

        [JsonIgnore]
        public ICollection<LicenseRecord> LicenseRecords { get; set; } = new List<LicenseRecord>();
    }
}
