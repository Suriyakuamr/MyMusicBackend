namespace MusicPlatform.API.Models
{
    public enum ImportSongStatus
    {
        Discovered = 0,
        MetadataVerified = 1,
        RightsVerificationPending = 2,
        Approved = 3,
        Importing = 4,
        Uploaded = 5,
        Failed = 6,
        Rejected = 7
    }

    public enum ImportJobStatus
    {
        Queued = 0,
        Processing = 1,
        Completed = 2,
        Failed = 3,
        Cancelled = 4
    }

    public enum MusicProviderType
    {
        DiscoveryReference = 0,
        LicensedDiscoveryAndAudio = 1,
        AuthorizedAudioSource = 2,
        LocalAuthorizedStaging = 3
    }
}
