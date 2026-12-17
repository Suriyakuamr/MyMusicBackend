namespace MusicPlatform.API.Models
{
    public enum ImportSongStatus
    {
        Discovered = 0,
        MetadataRetrieved = 1,
        AwaitingLicenseValidation = 2,
        AudioAvailable = 3,
        Uploading = 4,
        Imported = 5,
        PendingApproval = 6,
        Published = 7,
        Failed = 8,
        Rejected = 9,
        // Backward-compatible aliases kept at distinct values if referenced
        MetadataVerified = 10,
        RightsVerificationPending = 11,
        Approved = 12,
        Importing = 13,
        Uploaded = 14
    }

    public enum ImportJobStatus
    {
        Queued = 0,
        Processing = 1,
        Completed = 2,
        PartiallyCompleted = 3,
        Failed = 4,
        Cancelled = 5
    }

    public enum MusicProviderType
    {
        DiscoveryReference = 0,
        LicensedDiscoveryAndAudio = 1,
        AuthorizedAudioSource = 2,
        LocalAuthorizedStaging = 3,
        OfficialMetadataAndStreamOnly = 4,
        YouTubeOfficialApi = 5
    }
}
