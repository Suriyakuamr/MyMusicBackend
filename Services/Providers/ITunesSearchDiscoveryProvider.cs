using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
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
                var termParts = new System.Collections.Generic.List<string>();
                if (!string.IsNullOrWhiteSpace(query.Title)) termParts.Add(query.Title.Trim());
                if (!string.IsNullOrWhiteSpace(query.Artist)) termParts.Add(query.Artist.Trim());
                if (!string.IsNullOrWhiteSpace(query.Singer)) termParts.Add(query.Singer.Trim());
                if (!string.IsNullOrWhiteSpace(query.MovieName)) termParts.Add(query.MovieName.Trim());
                if (!string.IsNullOrWhiteSpace(query.Album)) termParts.Add(query.Album.Trim());
                if (!string.IsNullOrWhiteSpace(query.Query)) termParts.Add(query.Query.Trim());
                if (termParts.Count == 0)
                {
                    termParts.Add(!string.IsNullOrWhiteSpace(query.Language) ? $"{query.Language} songs" : "Tamil songs");
                }

                var searchTerm = string.Join(" ", termParts);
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
    }
}
