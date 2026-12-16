using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Official Internet Archive Open Audio API discovery provider.
    /// Queries Creative Commons items without invalid Lucene slashes and strictly verifies
    /// Public Domain / CC BY / CC BY-SA / CC0 license URLs before permitting download.
    /// </summary>
    public class InternetArchiveAudioDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<InternetArchiveAudioDiscoveryProvider> _logger;

        public InternetArchiveAudioDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<InternetArchiveAudioDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderKey.Contains("internet-archive", StringComparison.OrdinalIgnoreCase) ||
                   config.BaseUrl.Contains("archive.org", StringComparison.OrdinalIgnoreCase);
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
                if (!string.IsNullOrWhiteSpace(query.Query)) termParts.Add(query.Query.Trim());
                if (termParts.Count == 0)
                {
                    termParts.Add(!string.IsNullOrWhiteSpace(query.Language) ? query.Language.Trim() : "tamil");
                }

                // Remove generic filler words that narrow archive.org results unnecessarily
                var cleanedTerms = string.Join(" ", termParts)
                    .Replace("\"", "")
                    .Replace("open-source", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("open source", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("songs", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("song", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();

                if (string.IsNullOrWhiteSpace(cleanedTerms))
                    cleanedTerms = !string.IsNullOrWhiteSpace(query.Language) ? query.Language.Trim() : "tamil";

                // Clean wildcard query without slashes (slashes inside wildcards trigger Archive.org BACKEND_ERROR)
                var luceneQuery = $"mediatype:audio AND licenseurl:*creativecommons* AND ({cleanedTerms})";

                var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://archive.org" : config.BaseUrl.TrimEnd('/');
                var searchUrl = $"{baseUrl}/advancedsearch.php?q={Uri.EscapeDataString(luceneQuery)}&fl[]=identifier,title,creator,year,licenseurl&rows=20&page={Math.Max(1, query.Page)}&output=json";

                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                using var resp = await client.GetAsync(searchUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    result.Message = $"{config.Name} returned HTTP {(int)resp.StatusCode}.";
                    return result;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("response", out var responseEl) ||
                    !responseEl.TryGetProperty("docs", out var docsEl) ||
                    docsEl.ValueKind != JsonValueKind.Array)
                {
                    result.Message = $"{config.Name} returned unexpected JSON.";
                    return result;
                }

                var targetLimit = Math.Clamp(query.PageSize > 0 ? query.PageSize : query.Limit, 1, 25);
                var permittedDocs = new List<(string Identifier, string Title, string Creator, int? Year, string LicenseUrl)>();

                foreach (var archiveItem in docsEl.EnumerateArray())
                {
                    var identifier = archiveItem.TryGetProperty("identifier", out var idEl) ? idEl.GetString() : null;
                    var licenseUrl = archiveItem.TryGetProperty("licenseurl", out var licEl) ? licEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(identifier) || !IsPermittedOpenLicense(licenseUrl))
                        continue;

                    int? itemYear = null;
                    if (archiveItem.TryGetProperty("year", out var yEl))
                    {
                        if (yEl.ValueKind == JsonValueKind.Number && yEl.TryGetInt32(out var yi)) itemYear = yi;
                        else if (yEl.ValueKind == JsonValueKind.String && int.TryParse(yEl.GetString(), out var ys)) itemYear = ys;
                    }

                    if (query.ReleaseYear.HasValue && itemYear.HasValue && itemYear.Value != query.ReleaseYear.Value)
                        continue;

                    var itemTitle = archiveItem.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? identifier : identifier;
                    var itemCreator = ReadCreator(archiveItem);
                    permittedDocs.Add((identifier, itemTitle, itemCreator, itemYear, licenseUrl!));

                    if (permittedDocs.Count >= 6) break;
                }

                // Fetch file metadata for permitted items in parallel for speed
                var fileTasks = permittedDocs.Select(async item =>
                {
                    var tracks = new List<DiscoveredMetadataItem>();
                    try
                    {
                        var filesUrl = $"{baseUrl}/metadata/{Uri.EscapeDataString(item.Identifier)}/files";
                        using var filesResp = await client.GetAsync(filesUrl, ct);
                        if (!filesResp.IsSuccessStatusCode) return tracks;

                        var filesJson = await filesResp.Content.ReadAsStringAsync(ct);
                        using var filesDoc = JsonDocument.Parse(filesJson);
                        if (!filesDoc.RootElement.TryGetProperty("result", out var filesArr) || filesArr.ValueKind != JsonValueKind.Array)
                            return tracks;

                        string? itemThumb = null;
                        foreach (var f in filesArr.EnumerateArray())
                        {
                            var fName = f.TryGetProperty("name", out var fn) ? fn.GetString() : null;
                            if (string.IsNullOrWhiteSpace(fName)) continue;
                            if ((fName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                 fName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) &&
                                !fName.Contains("_spectrogram", StringComparison.OrdinalIgnoreCase))
                            {
                                itemThumb = $"{baseUrl}/download/{Uri.EscapeDataString(item.Identifier)}/{Uri.EscapeDataString(fName)}";
                                break;
                            }
                        }

                        foreach (var f in filesArr.EnumerateArray())
                        {
                            if (tracks.Count >= 5) break;

                            var fName = f.TryGetProperty("name", out var fn) ? fn.GetString() : null;
                            if (string.IsNullOrWhiteSpace(fName)) continue;

                            var ext = Path.GetExtension(fName).ToLowerInvariant();
                            if (ext is not (".mp3" or ".flac" or ".wav")) continue;

                            var trackTitle = f.TryGetProperty("title", out var ft) ? ft.GetString() : null;
                            var trackArtist = f.TryGetProperty("artist", out var fa) ? fa.GetString() : null;
                            var trackAlbum = f.TryGetProperty("album", out var fal) ? fal.GetString() : null;
                            var trackGenre = f.TryGetProperty("genre", out var fg) ? fg.GetString() : null;

                            double? lengthSec = null;
                            if (f.TryGetProperty("length", out var fl) && fl.ValueKind == JsonValueKind.String && double.TryParse(fl.GetString(), out var parsedLen))
                            {
                                lengthSec = Math.Round(parsedLen, 2);
                            }

                            var safeTitle = !string.IsNullOrWhiteSpace(trackTitle)
                                ? trackTitle.Trim()
                                : Path.GetFileNameWithoutExtension(fName).Trim();
                            var safeArtist = !string.IsNullOrWhiteSpace(trackArtist) && !trackArtist.Contains(".com", StringComparison.OrdinalIgnoreCase)
                                ? trackArtist.Trim()
                                : item.Creator;
                            var safeAlbum = !string.IsNullOrWhiteSpace(trackAlbum) ? trackAlbum.Trim() : item.Title.Trim();

                            var downloadUrl = $"{baseUrl}/download/{Uri.EscapeDataString(item.Identifier)}/{Uri.EscapeDataString(fName)}";
                            bool allowDownload = config.IsAudioDownloadAuthorized;

                            tracks.Add(new DiscoveredMetadataItem
                            {
                                ExternalSourceId = $"ia:{item.Identifier}:{fName}",
                                SourceName = config.Name,
                                SourceUrl = $"{baseUrl}/details/{item.Identifier}",
                                Title = safeTitle,
                                MovieName = safeAlbum,
                                AlbumName = safeAlbum,
                                Singer = safeArtist,
                                MusicDirector = safeArtist,
                                Language = query.Language ?? "Tamil",
                                ReleaseYear = item.Year,
                                Genre = !string.IsNullOrWhiteSpace(trackGenre) && trackGenre != "None" ? trackGenre : "Open Licensed Audio",
                                ArtworkUrl = itemThumb,
                                AuthorizedAudioSourceUrl = allowDownload ? downloadUrl : null,
                                ProviderStreamingUrl = $"{baseUrl}/details/{item.Identifier}",
                                AudioFormat = ext.TrimStart('.'),
                                EstimatedDuration = lengthSec,
                                IsDistributionAuthorized = allowDownload,
                                IsDownloadPermitted = allowDownload,
                                LicenseStatus = allowDownload ? "Authorized" : "MetadataAndStreamOnly",
                                LicenseReference = item.LicenseUrl
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Skipping archive item {Id} metadata lookup", item.Identifier);
                    }
                    return tracks;
                });

                var resolvedBatches = await Task.WhenAll(fileTasks);
                foreach (var trackList in resolvedBatches)
                {
                    foreach (var t in trackList)
                    {
                        if (result.Items.Count >= targetLimit) break;
                        result.Items.Add(t);
                    }
                }

                result.Success = true;
                result.Message = $"Retrieved {result.Items.Count} open-licensed downloadable track(s) from {config.Name}.";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying Internet Archive API");
                result.Message = $"{config.Name} failed: {ex.Message}";
                return result;
            }
        }

        private static bool IsPermittedOpenLicense(string? licenseUrl)
        {
            if (string.IsNullOrWhiteSpace(licenseUrl)) return false;
            var lower = licenseUrl.ToLowerInvariant();
            return lower.Contains("creativecommons.org/publicdomain/") ||
                   lower.Contains("creativecommons.org/licenses/by/") ||
                   lower.Contains("creativecommons.org/licenses/by-sa/") ||
                   lower.Contains("creativecommons.org/zero/");
        }

        private static string ReadCreator(JsonElement doc)
        {
            if (!doc.TryGetProperty("creator", out var el)) return "Open Archive Artist";
            if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? "Open Archive Artist";
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0)
            {
                return el[0].GetString() ?? "Open Archive Artist";
            }
            return "Open Archive Artist";
        }
    }
}
