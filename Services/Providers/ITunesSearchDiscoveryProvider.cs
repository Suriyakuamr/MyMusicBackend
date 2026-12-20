using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Import;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Official iTunes Search API metadata & preview discovery provider.
    /// Provides verified song metadata, artwork, duration, and official streaming/provider links.
    /// Strictly marks tracks as stream/provider-link only (IsDownloadPermitted = false) unless
    /// an authorized distribution license & file are separately supplied by the administrator.
    /// </summary>
    public class ITunesSearchDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<ITunesSearchDiscoveryProvider> _logger;

        public ITunesSearchDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<ITunesSearchDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            if (config.ProviderKey.Contains("musicbrainz", StringComparison.OrdinalIgnoreCase) ||
                config.BaseUrl.Contains("musicbrainz.org", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return config.ProviderType == MusicProviderType.OfficialMetadataAndStreamOnly ||
                   config.ProviderKey.Contains("itunes", StringComparison.OrdinalIgnoreCase);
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
                var searchTerm = DiscoveryQueryHelper.BuildEffectiveSearchTerm(query, "Tamil songs");
                var limit = Math.Clamp(query.PageSize * query.Page, 10, 100);
                var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://itunes.apple.com" : config.BaseUrl.TrimEnd('/');
                var url = $"{baseUrl}/search?term={Uri.EscapeDataString(searchTerm)}&media=music&entity=song&country=IN&limit={limit}";

                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    result.Message = $"{config.Name} API returned HTTP {(int)resp.StatusCode}.";
                    return result;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("results", out var resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
                {
                    result.Message = $"{config.Name} returned no results array.";
                    return result;
                }

                foreach (var item in resultsEl.EnumerateArray())
                {
                    var trackName = item.TryGetProperty("trackName", out var tn) ? tn.GetString() : null;
                    if (string.IsNullOrWhiteSpace(trackName)) continue;

                    var artistName = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                    var albumName = item.TryGetProperty("collectionName", out var cn) ? cn.GetString() ?? "" : "";
                    var genre = item.TryGetProperty("primaryGenreName", out var gn) ? gn.GetString() ?? "Tamil" : "Tamil";
                    var trackId = item.TryGetProperty("trackId", out var tid) ? tid.ToString() : $"{trackName}|{artistName}";
                    var trackViewUrl = item.TryGetProperty("trackViewUrl", out var tvu) ? tvu.GetString() : null;
                    var previewUrl = item.TryGetProperty("previewUrl", out var pvu) ? pvu.GetString() : null;
                    var art100 = item.TryGetProperty("artworkUrl100", out var au) ? au.GetString() : null;
                    var highResArt = !string.IsNullOrWhiteSpace(art100)
                        ? art100.Replace("100x100bb", "600x600bb")
                        : null;

                    double? durationSec = null;
                    if (item.TryGetProperty("trackTimeMillis", out var ttm) && ttm.TryGetDouble(out var ms))
                    {
                        durationSec = Math.Round(ms / 1000.0, 2);
                    }

                    DateTime? releaseDate = null;
                    int? releaseYear = null;
                    if (item.TryGetProperty("releaseDate", out var rd) && DateTime.TryParse(rd.GetString(), out var parsedDate))
                    {
                        releaseDate = parsedDate;
                        releaseYear = parsedDate.Year;
                    }

                    if (query.ReleaseYear.HasValue && releaseYear.HasValue && releaseYear.Value != query.ReleaseYear.Value)
                        continue;

                    if (!string.IsNullOrWhiteSpace(query.Artist) &&
                        !artistName.Contains(query.Artist, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrWhiteSpace(query.Album) &&
                        !albumName.Contains(query.Album, StringComparison.OrdinalIgnoreCase))
                        continue;

                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = $"itunes:{trackId}",
                        SourceName = config.Name,
                        SourceUrl = trackViewUrl ?? config.BaseUrl,
                        Title = trackName.Trim(),
                        MovieName = albumName.Trim(),
                        AlbumName = albumName.Trim(),
                        Singer = artistName.Trim(),
                        MusicDirector = artistName.Trim(),
                        Language = query.Language ?? "Tamil",
                        ReleaseYear = releaseYear,
                        ReleaseDate = releaseDate,
                        Genre = genre,
                        ArtworkUrl = highResArt,
                        AuthorizedAudioSourceUrl = null, // Never download copyrighted iTunes previews/streams as catalog audio
                        ProviderStreamingUrl = trackViewUrl ?? previewUrl,
                        EstimatedDuration = durationSec,
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = "Official metadata & streaming link only; supply licensed audio file or authorized provider URL to import."
                    });
                }

                result.Success = true;
                result.Message = $"Retrieved {result.Items.Count} official metadata record(s) from {config.Name} (streaming link provided; licensed audio required for download/import).";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying iTunes Search API");
                result.Message = $"{config.Name} lookup failed: {ex.Message}";
                return result;
            }
        }

        public async Task<List<AlbumDiscoveryItem>> DiscoverAlbumsAsync(MusicProviderConfig? config, DiscoveryQuery query, CancellationToken ct)
        {
            var baseUrl = config != null && !string.IsNullOrWhiteSpace(config.BaseUrl)
                ? config.BaseUrl.TrimEnd('/')
                : "https://itunes.apple.com";
            var sourceName = config?.Name ?? "iTunes Official Music Catalog";
            var searchTerm = DiscoveryQueryHelper.BuildEffectiveSearchTerm(query, "Tamil songs");
            var limit = Math.Clamp(query.PageSize > 0 ? query.PageSize : 12, 1, 25);
            var url = $"{baseUrl}/search?term={Uri.EscapeDataString(searchTerm)}&media=music&entity=album&country=IN&limit={limit}";

            var client = _httpClientFactory.CreateClient("DiscoveryClient");
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return new List<AlbumDiscoveryItem>();

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
                return new List<AlbumDiscoveryItem>();

            var albums = new List<AlbumDiscoveryItem>();
            foreach (var item in resultsEl.EnumerateArray())
            {
                var collectionId = item.TryGetProperty("collectionId", out var cidEl) ? cidEl.ToString() : null;
                var title = item.TryGetProperty("collectionName", out var cnEl) ? cnEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(collectionId) || string.IsNullOrWhiteSpace(title)) continue;

                var artist = item.TryGetProperty("artistName", out var anEl) ? anEl.GetString() ?? "Various Artists" : "Various Artists";
                var genre = item.TryGetProperty("primaryGenreName", out var gEl) ? gEl.GetString() ?? "Tamil" : "Tamil";
                var trackCount = item.TryGetProperty("trackCount", out var tcEl) && tcEl.TryGetInt32(out var tc) ? tc : 0;
                var viewUrl = item.TryGetProperty("collectionViewUrl", out var vuEl) ? vuEl.GetString() : null;
                var art100 = item.TryGetProperty("artworkUrl100", out var auEl) ? auEl.GetString() : null;
                var art600 = !string.IsNullOrWhiteSpace(art100) ? art100.Replace("100x100bb", "600x600bb") : null;

                int? releaseYear = null;
                if (item.TryGetProperty("releaseDate", out var rdEl) && DateTime.TryParse(rdEl.GetString(), out var parsedDate))
                    releaseYear = parsedDate.Year;

                if (query.ReleaseYear.HasValue && releaseYear.HasValue && releaseYear.Value != query.ReleaseYear.Value)
                    continue;

                albums.Add(new AlbumDiscoveryItem
                {
                    AlbumKey = $"itunes:{collectionId}",
                    ProviderKey = "itunes-official-api",
                    SourceName = sourceName,
                    SourceUrl = viewUrl ?? $"https://music.apple.com/in/album/{collectionId}",
                    Title = title.Trim(),
                    Artist = artist.Trim(),
                    ReleaseYear = releaseYear,
                    TrackCount = trackCount,
                    Genre = genre,
                    ArtworkUrl = art600,
                    Language = query.Language ?? "Tamil",
                    CanLoadTracksDirectly = true,
                    IsDownloadPermitted = false,
                    LicenseStatus = "MetadataAndStreamOnly"
                });
            }

            return albums;
        }

        public async Task<List<DiscoveredMetadataItem>> GetAlbumTracksAsync(string albumKeyOrId, string language, CancellationToken ct)
        {
            var collectionId = albumKeyOrId.StartsWith("itunes:", StringComparison.OrdinalIgnoreCase)
                ? albumKeyOrId.Substring(7)
                : albumKeyOrId;

            var url = $"https://itunes.apple.com/lookup?id={Uri.EscapeDataString(collectionId)}&entity=song&country=IN";
            var client = _httpClientFactory.CreateClient("DiscoveryClient");
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return new List<DiscoveredMetadataItem>();

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
                return new List<DiscoveredMetadataItem>();

            string albumArtist = string.Empty;
            var tracks = new List<DiscoveredMetadataItem>();

            foreach (var item in resultsEl.EnumerateArray())
            {
                var wrapperType = item.TryGetProperty("wrapperType", out var wtEl) ? wtEl.GetString() : null;
                if (string.Equals(wrapperType, "collection", StringComparison.OrdinalIgnoreCase))
                {
                    albumArtist = item.TryGetProperty("artistName", out var caEl) ? caEl.GetString() ?? "" : "";
                    continue;
                }

                var trackName = item.TryGetProperty("trackName", out var tn) ? tn.GetString() : null;
                if (string.IsNullOrWhiteSpace(trackName)) continue;

                var artistName = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                var albumName = item.TryGetProperty("collectionName", out var cn) ? cn.GetString() ?? "" : "";
                var genre = item.TryGetProperty("primaryGenreName", out var gn) ? gn.GetString() ?? "Tamil" : "Tamil";
                var trackId = item.TryGetProperty("trackId", out var tid) ? tid.ToString() : $"{trackName}|{artistName}";
                var trackViewUrl = item.TryGetProperty("trackViewUrl", out var tvu) ? tvu.GetString() : null;
                var previewUrl = item.TryGetProperty("previewUrl", out var pvu) ? pvu.GetString() : null;
                var art100 = item.TryGetProperty("artworkUrl100", out var au) ? au.GetString() : null;
                var highResArt = !string.IsNullOrWhiteSpace(art100) ? art100.Replace("100x100bb", "600x600bb") : null;

                double? durationSec = null;
                if (item.TryGetProperty("trackTimeMillis", out var ttm) && ttm.TryGetDouble(out var ms))
                    durationSec = Math.Round(ms / 1000.0, 2);

                DateTime? releaseDate = null;
                int? releaseYear = null;
                if (item.TryGetProperty("releaseDate", out var rd) && DateTime.TryParse(rd.GetString(), out var parsedDate))
                {
                    releaseDate = parsedDate;
                    releaseYear = parsedDate.Year;
                }

                tracks.Add(new DiscoveredMetadataItem
                {
                    ExternalSourceId = $"itunes:{trackId}",
                    SourceName = "iTunes Official Music Catalog",
                    SourceUrl = trackViewUrl ?? $"https://music.apple.com/in/album/{collectionId}",
                    Title = trackName.Trim(),
                    MovieName = albumName.Trim(),
                    AlbumName = albumName.Trim(),
                    Singer = artistName.Trim(),
                    MusicDirector = !string.IsNullOrWhiteSpace(albumArtist) ? albumArtist.Trim() : artistName.Trim(),
                    Language = string.IsNullOrWhiteSpace(language) ? "Tamil" : language,
                    ReleaseYear = releaseYear,
                    ReleaseDate = releaseDate,
                    Genre = genre,
                    ArtworkUrl = highResArt,
                    AuthorizedAudioSourceUrl = null,
                    ProviderStreamingUrl = trackViewUrl ?? previewUrl,
                    EstimatedDuration = durationSec,
                    IsDistributionAuthorized = false,
                    IsDownloadPermitted = false,
                    LicenseStatus = "MetadataAndStreamOnly",
                    LicenseReference = "Official iTunes track metadata & streaming link; attach your licensed audio file or URL to import."
                });
            }

            return tracks;
        }
    }
}
