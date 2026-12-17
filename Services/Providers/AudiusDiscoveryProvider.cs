using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Official Audius Open Music Discovery Provider (Zero API Key Required).
    /// Searches public streamable tracks via api.audius.co and returns official Audius
    /// stream URLs (PlaybackType = ExternalStream) for instant in-app playback.
    /// </summary>
    public class AudiusDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<AudiusDiscoveryProvider> _logger;

        public AudiusDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<AudiusDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderKey.Contains("audius", StringComparison.OrdinalIgnoreCase) ||
                   config.BaseUrl.Contains("audius.co", StringComparison.OrdinalIgnoreCase);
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
                var termParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(query.Title)) termParts.Add(query.Title.Trim());
                if (!string.IsNullOrWhiteSpace(query.Artist)) termParts.Add(query.Artist.Trim());
                if (!string.IsNullOrWhiteSpace(query.Singer)) termParts.Add(query.Singer.Trim());
                if (!string.IsNullOrWhiteSpace(query.MovieName)) termParts.Add(query.MovieName.Trim());
                if (!string.IsNullOrWhiteSpace(query.Album)) termParts.Add(query.Album.Trim());
                if (!string.IsNullOrWhiteSpace(query.Query)) termParts.Add(query.Query.Trim());
                if (termParts.Count == 0)
                {
                    termParts.Add(!string.IsNullOrWhiteSpace(query.Language) ? query.Language.Trim() : "tamil");
                }

                var searchText = string.Join(" ", termParts).Trim();
                var limit = Math.Clamp(query.PageSize > 0 ? query.PageSize : query.Limit, 1, 25);
                var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://api.audius.co" : config.BaseUrl.TrimEnd('/');
                var url = $"{baseUrl}/v1/tracks/search?query={Uri.EscapeDataString(searchText)}&app_name=MelodyStream&limit={limit}";

                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    result.Message = $"{config.Name} returned HTTP {(int)resp.StatusCode}.";
                    return result;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
                {
                    result.Message = $"{config.Name} returned unexpected JSON.";
                    return result;
                }

                foreach (var item in dataEl.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

                    bool isStreamable = !item.TryGetProperty("is_streamable", out var stEl) || stEl.GetBoolean();
                    if (!isStreamable) continue;

                    string artist = "Audius Artist";
                    if (item.TryGetProperty("user", out var userEl) &&
                        userEl.TryGetProperty("name", out var uName))
                    {
                        artist = uName.GetString() ?? artist;
                    }

                    var genre = item.TryGetProperty("genre", out var gEl) ? gEl.GetString() ?? "Tamil" : "Tamil";
                    var permalink = item.TryGetProperty("permalink", out var pEl) ? pEl.GetString() : null;

                    double? durationSec = null;
                    if (item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dVal))
                    {
                        durationSec = dVal;
                    }

                    int? releaseYear = null;
                    DateTime? releaseDate = null;
                    if (item.TryGetProperty("release_date", out var rdEl) && DateTime.TryParse(rdEl.GetString(), out var parsedRd))
                    {
                        releaseDate = parsedRd;
                        releaseYear = parsedRd.Year;
                    }

                    if (query.ReleaseYear.HasValue && releaseYear.HasValue && releaseYear.Value != query.ReleaseYear.Value)
                        continue;

                    string? artworkUrl = null;
                    if (item.TryGetProperty("artwork", out var artEl) && artEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var sizeKey in new[] { "480x480", "1000x1000", "150x150" })
                        {
                            if (artEl.TryGetProperty(sizeKey, out var urlEl))
                            {
                                artworkUrl = urlEl.GetString();
                                if (!string.IsNullOrWhiteSpace(artworkUrl)) break;
                            }
                        }
                    }

                    var officialStreamUrl = $"{baseUrl}/v1/tracks/{Uri.EscapeDataString(id)}/stream?app_name=MelodyStream";

                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = $"audius:{id}",
                        PlaybackType = "ExternalStream",
                        IsEmbedPublishPermitted = true,
                        SourceName = config.Name,
                        SourceUrl = !string.IsNullOrWhiteSpace(permalink) ? $"https://audius.co{permalink}" : "https://audius.co",
                        Title = title.Trim(),
                        MovieName = title.Trim(),
                        AlbumName = "Audius Open Catalog",
                        Singer = artist.Trim(),
                        MusicDirector = artist.Trim(),
                        Language = query.Language ?? "Tamil",
                        ReleaseYear = releaseYear,
                        ReleaseDate = releaseDate,
                        Genre = genre,
                        ArtworkUrl = artworkUrl,
                        AuthorizedAudioSourceUrl = null, // Stream directly via Audius API without ripping copyrighted files
                        ProviderStreamingUrl = officialStreamUrl,
                        EstimatedDuration = durationSec,
                        IsDistributionAuthorized = true,
                        IsDownloadPermitted = false,
                        LicenseStatus = "AudiusOfficialStream",
                        LicenseReference = "Official Audius Open Music API Stream"
                    });
                }

                result.Success = true;
                result.Message = $"Retrieved {result.Items.Count} playable full track(s) from {config.Name} (zero API key required).";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying Audius Open Music API");
                result.Message = $"{config.Name} failed: {ex.Message}";
                return result;
            }
        }
    }
}
