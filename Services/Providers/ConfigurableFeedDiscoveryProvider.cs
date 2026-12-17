using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Configurable HTTP/JSON discovery provider for licensed music APIs and partner catalogs.
    /// Administrators can register new providers via MusicProviderConfig without changing application code.
    /// </summary>
    public class ConfigurableFeedDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<ConfigurableFeedDiscoveryProvider> _logger;

        public ConfigurableFeedDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<ConfigurableFeedDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            if (config.ProviderKey.Contains("internet-archive", StringComparison.OrdinalIgnoreCase) ||
                config.BaseUrl.Contains("archive.org", StringComparison.OrdinalIgnoreCase) ||
                config.ProviderKey.Contains("audius", StringComparison.OrdinalIgnoreCase) ||
                config.BaseUrl.Contains("audius.co", StringComparison.OrdinalIgnoreCase))
                return false;

            if (config.ProviderType == MusicProviderType.LicensedDiscoveryAndAudio)
                return true;

            return config.ProviderType == MusicProviderType.DiscoveryReference &&
                   !config.ProviderKey.Contains("masstamilan", StringComparison.OrdinalIgnoreCase);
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
                string? credential = !string.IsNullOrWhiteSpace(config.CredentialEnvVarName)
                    ? Environment.GetEnvironmentVariable(config.CredentialEnvVarName)
                    : null;

                if (!string.IsNullOrWhiteSpace(config.CredentialEnvVarName) && string.IsNullOrWhiteSpace(credential))
                {
                    result.Message = $"{config.Name} skipped: environment variable '{config.CredentialEnvVarName}' is not set.";
                    return result;
                }

                var endpoint = string.IsNullOrWhiteSpace(config.ApiEndpoint)
                    ? config.BaseUrl
                    : $"{config.BaseUrl.TrimEnd('/')}/{config.ApiEndpoint.TrimStart('/')}";

                endpoint = endpoint
                    .Replace("{query}", Uri.EscapeDataString(query.Query ?? query.MovieName ?? query.Singer ?? "Tamil"))
                    .Replace("{limit}", query.Limit.ToString())
                    .Replace("{year}", (query.ReleaseYear ?? DateTime.UtcNow.Year).ToString())
                    .Replace("{credential}", Uri.EscapeDataString(credential ?? string.Empty));

                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);

                if (!string.IsNullOrWhiteSpace(credential) && !string.IsNullOrWhiteSpace(config.AuthHeaderName))
                {
                    if (config.AuthHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                    }
                    else
                    {
                        req.Headers.TryAddWithoutValidation(config.AuthHeaderName, credential);
                    }
                }

                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    result.Message = $"{config.Name} API returned HTTP {(int)resp.StatusCode}.";
                    return result;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);

                JsonElement arrayEl = default;
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = doc.RootElement;
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var propName in new[] { "results", "tracks", "songs", "items", "data" })
                    {
                        if (doc.RootElement.TryGetProperty(propName, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
                        {
                            arrayEl = candidate;
                            break;
                        }
                    }
                }

                if (arrayEl.ValueKind != JsonValueKind.Array)
                {
                    result.Message = $"{config.Name} returned an unexpected JSON structure.";
                    return result;
                }

                foreach (var el in arrayEl.EnumerateArray())
                {
                    if (result.Items.Count >= query.Limit) break;

                    var title = GetString(el, "title", "name", "track_name");
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    var singer = GetString(el, "singer", "artist", "artist_name", "performer") ?? "Unknown Artist";
                    var musicDirector = GetString(el, "musicDirector", "composer", "artist_name", "artist") ?? singer;
                    var album = GetString(el, "album", "album_name", "movie", "movieName") ?? title;
                    var movie = GetString(el, "movie", "movieName", "album", "album_name") ?? album;
                    var lyricist = GetString(el, "lyricist", "writer");
                    var genre = GetString(el, "genre", "tags") ?? "Tamil";
                    var artwork = GetString(el, "artworkUrl", "artwork", "album_image", "image");
                    var audioUrl = GetString(el, "audioUrl", "audio", "audiodownload", "stream_url");
                    var licenseUrl = GetString(el, "licenseUrl", "license_ccurl", "license");
                    var extId = GetString(el, "id", "externalId", "track_id") ?? $"{config.ProviderKey}:{title}:{singer}";

                    int? year = GetInt(el, "releaseYear", "year");
                    DateTime? releaseDate = null;
                    var releaseDateStr = GetString(el, "releasedate", "releaseDate");
                    if (DateTime.TryParse(releaseDateStr, out var dt))
                    {
                        releaseDate = dt;
                        year ??= dt.Year;
                    }

                    double? duration = GetDouble(el, "duration");

                    if (!MatchesQuery(query, title, movie, album, singer, musicDirector, year, releaseDate))
                        continue;

                    bool audioAllowed = config.IsAudioDownloadAuthorized &&
                                        !string.IsNullOrWhiteSpace(audioUrl) &&
                                        (config.ProviderType == MusicProviderType.LicensedDiscoveryAndAudio ||
                                         !string.IsNullOrWhiteSpace(licenseUrl));

                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = extId,
                        SourceName = config.Name,
                        SourceUrl = GetString(el, "shareurl", "sourceUrl", "url") ?? config.BaseUrl,
                        Title = title,
                        MovieName = movie,
                        AlbumName = album,
                        Singer = singer,
                        MusicDirector = musicDirector,
                        Lyricist = lyricist,
                        Language = GetString(el, "language") ?? query.Language ?? "Tamil",
                        ReleaseYear = year,
                        ReleaseDate = releaseDate,
                        Genre = genre,
                        ArtworkUrl = artwork,
                        AuthorizedAudioSourceUrl = audioAllowed ? audioUrl : null,
                        AudioFormat = GetString(el, "format") ?? "mp3",
                        EstimatedDuration = duration,
                        IsDistributionAuthorized = audioAllowed,
                        LicenseStatus = audioAllowed ? "Authorized" : "RightsVerificationPending",
                        LicenseReference = licenseUrl ?? config.WrittenAuthorizationRef ?? config.LicenseNotes
                    });
                }

                result.Success = true;
                result.Message = $"Discovered {result.Items.Count} track(s) from {config.Name}.";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error discovering from configurable feed {Provider}", config.Name);
                result.Message = $"{config.Name} failed: {ex.Message}";
                return result;
            }
        }

        private static bool MatchesQuery(
            DiscoveryQuery query,
            string title,
            string movie,
            string album,
            string singer,
            string musicDirector,
            int? year,
            DateTime? releaseDate)
        {
            if (query.ReleaseYear.HasValue && year.HasValue && year.Value != query.ReleaseYear.Value)
                return false;

            if (query.ThisWeekOnly && releaseDate.HasValue && releaseDate.Value < DateTime.UtcNow.AddDays(-7))
                return false;

            if (!string.IsNullOrWhiteSpace(query.MovieName) &&
                !movie.Contains(query.MovieName, StringComparison.OrdinalIgnoreCase) &&
                !album.Contains(query.MovieName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(query.Singer) &&
                !singer.Contains(query.Singer, StringComparison.OrdinalIgnoreCase) &&
                !musicDirector.Contains(query.Singer, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(query.MusicDirector) &&
                !musicDirector.Contains(query.MusicDirector, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(query.Query))
            {
                var q = query.Query.Trim();
                bool anyMatch = title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                movie.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                album.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                singer.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                musicDirector.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!anyMatch && !q.Equals("latest", StringComparison.OrdinalIgnoreCase) && !q.Equals("tamil", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }

        private static string? GetString(JsonElement el, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var s = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                }
                else if (el.TryGetProperty(key, out var numProp) && numProp.ValueKind == JsonValueKind.Number)
                {
                    return numProp.ToString();
                }
            }
            return null;
        }

        private static int? GetInt(JsonElement el, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (el.TryGetProperty(key, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)) return v;
                    if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var sv)) return sv;
                }
            }
            return null;
        }

        private static double? GetDouble(JsonElement el, params string[] keys)
        {
            foreach (var key in keys)
            {
                if (el.TryGetProperty(key, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v)) return v;
                    if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), out var sv)) return sv;
                }
            }
            return null;
        }
    }
}
