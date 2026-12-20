using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Import;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Official zero-key MusicBrainz Web Service v2 metadata discovery adapter.
    /// Retrieves album (release) and recording metadata cleanly with Cover Art Archive references.
    /// Does not provide copyrighted audio downloads.
    /// </summary>
    public class MusicBrainzDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<MusicBrainzDiscoveryProvider> _logger;

        public MusicBrainzDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<MusicBrainzDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderKey.Contains("musicbrainz", StringComparison.OrdinalIgnoreCase) ||
                   config.BaseUrl.Contains("musicbrainz.org", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<DiscoveryBatchResult> DiscoverAsync(MusicProviderConfig config, DiscoveryQuery query, CancellationToken ct)
        {
            var result = new DiscoveryBatchResult
            {
                ProviderName = config.Name,
                Success = false
            };

            if (!config.IsEnabled || !config.IsDiscoveryAllowed)
            {
                result.Message = $"{config.Name} is disabled.";
                return result;
            }

            try
            {
                var albums = await DiscoverAlbumsAsync(config, query, ct);
                foreach (var album in albums.Take(10))
                {
                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = $"mb-release:{album.AlbumKey}",
                        SourceName = config.Name,
                        SourceUrl = album.SourceUrl,
                        Title = album.Title,
                        MovieName = album.Title,
                        AlbumName = album.Title,
                        Singer = album.Artist,
                        MusicDirector = album.Artist,
                        Language = query.Language ?? "Tamil",
                        ReleaseYear = album.ReleaseYear,
                        Genre = album.Genre ?? "Soundtrack",
                        ArtworkUrl = album.ArtworkUrl,
                        ProviderStreamingUrl = album.SourceUrl,
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = "Official MusicBrainz CC0 metadata reference; attach licensed audio file or URL to import."
                    });
                }

                result.Success = true;
                result.Message = $"Retrieved {result.Items.Count} album/release metadata record(s) from {config.Name}.";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying MusicBrainz API");
                result.Message = $"{config.Name} lookup failed: {ex.Message}";
                return result;
            }
        }

        public async Task<List<AlbumDiscoveryItem>> DiscoverAlbumsAsync(MusicProviderConfig? config, DiscoveryQuery query, CancellationToken ct)
        {
            var baseUrl = config != null && !string.IsNullOrWhiteSpace(config.BaseUrl)
                ? config.BaseUrl.TrimEnd('/')
                : "https://musicbrainz.org";
            var sourceName = config?.Name ?? "MusicBrainz Open Encyclopedia";
            var searchTerm = DiscoveryQueryHelper.BuildEffectiveSearchTerm(query, "Tamil");
            var limit = Math.Clamp(query.PageSize > 0 ? query.PageSize : 12, 1, 20);

            var url = $"{baseUrl}/ws/2/release/?query={Uri.EscapeDataString(searchTerm)}&fmt=json&limit={limit}";
            var client = _httpClientFactory.CreateClient("DiscoveryClient");
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return new List<AlbumDiscoveryItem>();

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("releases", out var relEl) || relEl.ValueKind != JsonValueKind.Array)
                return new List<AlbumDiscoveryItem>();

            var albums = new List<AlbumDiscoveryItem>();
            foreach (var r in relEl.EnumerateArray())
            {
                var id = r.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var title = r.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

                var artist = ExtractArtistCredit(r);
                int? releaseYear = null;
                if (r.TryGetProperty("date", out var dEl) && !string.IsNullOrWhiteSpace(dEl.GetString()))
                {
                    var ds = dEl.GetString()!;
                    if (ds.Length >= 4 && int.TryParse(ds[..4], out var yr))
                        releaseYear = yr;
                }

                if (query.ReleaseYear.HasValue && releaseYear.HasValue && releaseYear.Value != query.ReleaseYear.Value)
                    continue;

                int trackCount = r.TryGetProperty("track-count", out var tcEl) && tcEl.TryGetInt32(out var tc) ? tc : 0;

                albums.Add(new AlbumDiscoveryItem
                {
                    AlbumKey = $"mb:{id}",
                    ProviderKey = "musicbrainz-open-api",
                    SourceName = sourceName,
                    SourceUrl = $"https://musicbrainz.org/release/{id}",
                    Title = title.Trim(),
                    Artist = string.IsNullOrWhiteSpace(artist) ? "Various Artists" : artist,
                    ReleaseYear = releaseYear,
                    TrackCount = trackCount,
                    Genre = "Soundtrack",
                    ArtworkUrl = $"https://coverartarchive.org/release/{id}/front-250",
                    Language = query.Language ?? "Tamil",
                    CanLoadTracksDirectly = true,
                    IsDownloadPermitted = false,
                    LicenseStatus = "MetadataAndStreamOnly"
                });
            }

            return albums;
        }

        public async Task<List<DiscoveredMetadataItem>> GetReleaseTracksAsync(string releaseId, string language, CancellationToken ct)
        {
            var mbid = releaseId.StartsWith("mb:", StringComparison.OrdinalIgnoreCase)
                ? releaseId.Substring(3)
                : releaseId;

            var url = $"https://musicbrainz.org/ws/2/release/{Uri.EscapeDataString(mbid)}?inc=recordings+artist-credits&fmt=json";
            var client = _httpClientFactory.CreateClient("DiscoveryClient");
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return new List<DiscoveredMetadataItem>();

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var albumTitle = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Unknown Album" : "Unknown Album";
            var albumArtist = ExtractArtistCredit(root);
            int? releaseYear = null;
            if (root.TryGetProperty("date", out var dEl) && !string.IsNullOrWhiteSpace(dEl.GetString()))
            {
                var ds = dEl.GetString()!;
                if (ds.Length >= 4 && int.TryParse(ds[..4], out var yr))
                    releaseYear = yr;
            }

            var artUrl = $"https://coverartarchive.org/release/{mbid}/front-500";
            var items = new List<DiscoveredMetadataItem>();

            if (!root.TryGetProperty("media", out var mediaEl) || mediaEl.ValueKind != JsonValueKind.Array)
                return items;

            foreach (var medium in mediaEl.EnumerateArray())
            {
                if (!medium.TryGetProperty("tracks", out var tracksEl) || tracksEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var trk in tracksEl.EnumerateArray())
                {
                    var trackTitle = trk.TryGetProperty("title", out var trTitle) ? trTitle.GetString() : null;
                    if (string.IsNullOrWhiteSpace(trackTitle)) continue;

                    var singer = ExtractArtistCredit(trk);
                    if (string.IsNullOrWhiteSpace(singer) && trk.TryGetProperty("recording", out var recEl))
                        singer = ExtractArtistCredit(recEl);
                    if (string.IsNullOrWhiteSpace(singer))
                        singer = albumArtist;

                    double? durationSec = null;
                    if (trk.TryGetProperty("length", out var lenEl) && lenEl.TryGetDouble(out var ms) && ms > 0)
                        durationSec = Math.Round(ms / 1000.0, 2);

                    var trkId = trk.TryGetProperty("id", out var tidEl) ? tidEl.GetString() : $"{mbid}|{trackTitle}";

                    items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = $"mb-track:{trkId}",
                        SourceName = "MusicBrainz Open Encyclopedia",
                        SourceUrl = $"https://musicbrainz.org/release/{mbid}",
                        Title = trackTitle.Trim(),
                        MovieName = albumTitle.Trim(),
                        AlbumName = albumTitle.Trim(),
                        Singer = string.IsNullOrWhiteSpace(singer) ? "Various Artists" : singer.Trim(),
                        MusicDirector = string.IsNullOrWhiteSpace(albumArtist) ? (singer ?? "") : albumArtist.Trim(),
                        Language = string.IsNullOrWhiteSpace(language) ? "Tamil" : language,
                        ReleaseYear = releaseYear,
                        Genre = "Soundtrack",
                        ArtworkUrl = artUrl,
                        ProviderStreamingUrl = $"https://musicbrainz.org/release/{mbid}",
                        EstimatedDuration = durationSec,
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = "MusicBrainz official track metadata; attach your licensed audio file or URL to import."
                    });
                }
            }

            return items;
        }

        private static string ExtractArtistCredit(JsonElement element)
        {
            if (!element.TryGetProperty("artist-credit", out var acEl) || acEl.ValueKind != JsonValueKind.Array)
                return string.Empty;

            var parts = new List<string>();
            foreach (var entry in acEl.EnumerateArray())
            {
                var name = entry.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) &&
                    entry.TryGetProperty("artist", out var aEl) &&
                    aEl.TryGetProperty("name", out var anEl))
                {
                    name = anEl.GetString();
                }

                if (!string.IsNullOrWhiteSpace(name))
                    parts.Add(name.Trim());
            }

            return string.Join(", ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
        }
    }
}
