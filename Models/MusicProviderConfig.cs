using System;

namespace MusicPlatform.API.Models
{
    public class MusicProviderConfig
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string ProviderKey { get; set; } = string.Empty;
        public MusicProviderType ProviderType { get; set; } = MusicProviderType.DiscoveryReference;
        public string BaseUrl { get; set; } = string.Empty;
        public string? ApiEndpoint { get; set; }
        public string? AuthHeaderName { get; set; }
        public string? CredentialEnvVarName { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsDiscoveryAllowed { get; set; } = true;
        public bool IsAudioDownloadAuthorized { get; set; } = false;
        public bool RequiresWrittenAuthorization { get; set; } = true;
        public string? WrittenAuthorizationRef { get; set; }
        public string? LicenseNotes { get; set; }
        public int Priority { get; set; } = 10;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
