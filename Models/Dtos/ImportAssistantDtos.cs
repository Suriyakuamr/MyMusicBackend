using System;
using System.Collections.Generic;

namespace MusicPlatform.API.Models.Dtos
{
    public class DiscoveryQuery
    {
        public string? Query { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? MovieName { get; set; }
        public string? Singer { get; set; }
        public string? MusicDirector { get; set; }
        public int? ReleaseYear { get; set; }
        public bool LatestOnly { get; set; }
        public bool ThisWeekOnly { get; set; }
        public string? Language { get; set; } = "Tamil";
        public Guid? ProviderConfigId { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 25;
        public int Limit { get; set; } = 25;
    }

    public class DiscoveredMetadataItem
    {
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
        public string? AuthorizedAudioSourceUrl { get; set; }
        public string? ProviderStreamingUrl { get; set; }
        public string PlaybackType { get; set; } = "R2Audio";
        public string? ExternalVideoId { get; set; }
        public bool IsEmbedPublishPermitted { get; set; }
        public string? AudioFormat { get; set; }
        public double? EstimatedDuration { get; set; }
        public bool IsDistributionAuthorized { get; set; }
        public bool IsDownloadPermitted { get; set; }
        public string LicenseStatus { get; set; } = "AwaitingLicenseValidation";
        public string? LicenseReference { get; set; }
    }

    public class DiscoveryBatchResult
    {
        public string ProviderName { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<DiscoveredMetadataItem> Items { get; set; } = new();
    }

    public class DiscoveryExecutionSummary
    {
        public int TotalDiscovered { get; set; }
        public int NewlySaved { get; set; }
        public int AlreadyInCatalogDuplicates { get; set; }
        public int AuthorizedForImport { get; set; }
        public int PendingRightsVerification { get; set; }
        public int StreamOnlyCount { get; set; }
        public int ValidationFailed { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 25;
        public int TotalPages { get; set; } = 1;
        public List<string> ProviderMessages { get; set; } = new();
        public List<DiscoveredSong> Songs { get; set; } = new();
    }

    public class DuplicateCheckResult
    {
        public bool IsDuplicate { get; set; }
        public Guid? ExistingSongId { get; set; }
        public string? ExistingTitle { get; set; }
        public string? ExistingArtist { get; set; }
        public string? ExistingAlbum { get; set; }
        public string? Reason { get; set; }
    }

    public class BulkImportRequest
    {
        public List<Guid> DiscoveredSongIds { get; set; } = new();
        public string? BatchName { get; set; }
        public bool AutoPublishAfterImport { get; set; } = false;
        public bool ApproveUpdateExistingForDuplicates { get; set; } = false;
    }

    public class UpdateMetadataRequest
    {
        public string Title { get; set; } = string.Empty;
        public string? Singer { get; set; }
        public string? MusicDirector { get; set; }
        public string? Lyricist { get; set; }
        public string? MovieName { get; set; }
        public string? AlbumName { get; set; }
        public string? Language { get; set; }
        public int? ReleaseYear { get; set; }
        public string? Genre { get; set; }
        public string? ArtworkUrl { get; set; }
        public double? EstimatedDuration { get; set; }
    }

    public class ApprovalRequest
    {
        public bool VerifyDistributionRights { get; set; } = true;
        public string? LicenseReference { get; set; }
        public string? AuthorizedAudioSourceUrl { get; set; }
        public bool ApproveUpdateExisting { get; set; } = false;
        public bool AutoQueueImport { get; set; } = false;
        public bool PublishImmediately { get; set; } = true;
    }

    public class RejectionRequest
    {
        public string? Reason { get; set; }
    }

    public class BatchApproveRequest
    {
        public List<Guid>? DiscoveredSongIds { get; set; }
        public bool OnlyAuthorized { get; set; } = true;
        public bool AutoQueueImport { get; set; } = true;
    }

    public class RegisterAuthorizedSongRequest
    {
        public string Title { get; set; } = string.Empty;
        public string MovieName { get; set; } = string.Empty;
        public string AlbumName { get; set; } = string.Empty;
        public string Singer { get; set; } = string.Empty;
        public string MusicDirector { get; set; } = string.Empty;
        public string? Lyricist { get; set; }
        public int? ReleaseYear { get; set; }
        public string? Genre { get; set; }
        public string? ArtworkUrl { get; set; }
        public string AuthorizedAudioSourceUrl { get; set; } = string.Empty;
        public string LicenseReference { get; set; } = string.Empty;
        public string SourceName { get; set; } = "Admin Authorized Catalog";
    }

    public class AdminChatRequest
    {
        public string Message { get; set; } = string.Empty;
        public string? SessionId { get; set; } = "default";
        public List<Guid>? SelectedSongIds { get; set; }
    }

    public class AdminChatResponse
    {
        public string Reply { get; set; } = string.Empty;
        public string Intent { get; set; } = string.Empty;
        public string SessionId { get; set; } = "default";
        public ChatActionSummary Summary { get; set; } = new();
        public List<DiscoveredSong>? DiscoveredSongs { get; set; }
        public List<ImportJob>? Jobs { get; set; }
    }

    public class ChatActionSummary
    {
        public int DiscoveredCount { get; set; }
        public int AlreadyExistCount { get; set; }
        public int AuthorizedCount { get; set; }
        public int RequireApprovalCount { get; set; }
        public int PendingPublishCount { get; set; }
        public int QueuedCount { get; set; }
        public int UploadedCount { get; set; }
        public int PublishedCount { get; set; }
        public int FailedCount { get; set; }
        public List<string> FailureReasons { get; set; } = new();
    }

    public class AlbumDiscoveryItem
    {
        public string AlbumKey { get; set; } = string.Empty;
        public string ProviderKey { get; set; } = string.Empty;
        public string SourceName { get; set; } = string.Empty;
        public string? SourceUrl { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public int? ReleaseYear { get; set; }
        public int TrackCount { get; set; }
        public string? Genre { get; set; }
        public string? ArtworkUrl { get; set; }
        public string Language { get; set; } = "Tamil";
        public bool CanLoadTracksDirectly { get; set; } = true;
        public bool IsDownloadPermitted { get; set; }
        public string LicenseStatus { get; set; } = "MetadataAndStreamOnly";
    }

    public class BrowserReferenceLink
    {
        public string Label { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string SourceType { get; set; } = string.Empty;
        public string PermissionNote { get; set; } = string.Empty;
    }

    public class AlbumDiscoveryResponse
    {
        public string OriginalQuery { get; set; } = string.Empty;
        public string NormalizedQuery { get; set; } = string.Empty;
        public List<string> DetectedSourceHints { get; set; } = new();
        public List<AlbumDiscoveryItem> Albums { get; set; } = new();
        public List<BrowserReferenceLink> BrowserReferenceLinks { get; set; } = new();
        public List<string> ProviderMessages { get; set; } = new();
    }

    public class LoadAlbumTracksRequest
    {
        public string AlbumKey { get; set; } = string.Empty;
        public string? AlbumTitle { get; set; }
        public string? Artist { get; set; }
        public string? Language { get; set; } = "Tamil";
    }

    public class BrowserInspectUrlRequest
    {
        public string Url { get; set; } = string.Empty;
        public string? DefaultAlbum { get; set; }
        public string? DefaultArtist { get; set; }
        public string? DefaultLicenseReference { get; set; }
        public bool AuthorizedForDownload { get; set; } = false;
    }

    public class BrowserInspectUrlResponse
    {
        public bool Success { get; set; }
        public string SourceUrl { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? PageTitle { get; set; }
        public string? ArtworkUrl { get; set; }
        public bool SiteBlockedOrRestricted { get; set; }
        public List<DiscoveredSong> DiscoveredSongs { get; set; } = new();
    }
}
