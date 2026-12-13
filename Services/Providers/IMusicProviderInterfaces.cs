using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    public interface IMusicDiscoveryProvider
    {
        bool CanHandle(MusicProviderConfig config);
        Task<DiscoveryBatchResult> DiscoverAsync(MusicProviderConfig config, DiscoveryQuery query, CancellationToken ct);
    }

    public class AuthorizedAudioResult
    {
        public bool Success { get; set; }
        public Stream? AudioStream { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string ContentType { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public interface IAuthorizedAudioProvider
    {
        bool CanHandle(MusicProviderConfig? config, DiscoveredSong song);
        Task<AuthorizedAudioResult> FetchAuthorizedAudioAsync(MusicProviderConfig? config, DiscoveredSong song, CancellationToken ct);
    }
}
