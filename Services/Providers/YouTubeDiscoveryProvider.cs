using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Official YouTube Data API v3 Music Discovery Provider (Free Tier: 10,000 units/day).
    /// Discovers embeddable music videos (videoCategoryId=10, videoEmbeddable=true) for legal playback
    /// inside the YouTube IFrame Player API. Never downloads or extracts YouTube audio streams.
    /// </summary>
    public class YouTubeDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<YouTubeDiscoveryProvider> _logger;

        public YouTubeDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<YouTubeDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderType == MusicProviderType.YouTubeOfficialApi ||
                   config.ProviderKey.Contains("youtube", StringComparison.OrdinalIgnoreCase);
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

            var envKeyName = string.IsNullOrWhiteSpace(config.CredentialEnvVarName) ? "YOUTUBE_API_KEY" : config.CredentialEnvVarName;
            var apiKey = Environment.GetEnvironmentVariable(envKeyName)
                ?? _configuration["YouTube:ApiKey"];

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                result.Message = $"{config.Name}: Set '{envKeyName}' in Azure App Service Environment Variables (free Google Cloud YouTube Data API v3 key) to search and play full songs via YouTube IFrame Player.";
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
                    termParts.Add(!string.IsNullOrWhiteSpace(query.Language) ? $"{query.Language} songs" : "Tamil songs");
                }

                var searchText = string.Join(" ", termParts);
                if (!searchText.Contains("song", StringComparison.OrdinalIgnoreCase) &&
                    !searchText.Contains("audio", StringComparison.OrdinalIgnoreCase) &&
                    !searchText.Contains("music", StringComparison.OrdinalIgnoreCase))
                {
                    searchText += " official audio song";
                }

                var maxResults = Math.Clamp(query.PageSize > 0 ? query.PageSize : query.Limit, 1, 25);
                var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://www.googleapis.com/youtube/v3" : config.BaseUrl.TrimEnd('/');

                var searchUrl = $"{baseUrl}/search?part=snippet&type=video&videoCategoryId=10&videoEmbeddable=true&maxResults={maxResults}&q={Uri.EscapeDataString(searchText)}&key={Uri.EscapeDataString(apiKey.Trim())}";

                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                using var searchResp = await client.GetAsync(searchUrl, ct);
                if (!searchResp.IsSuccessStatusCode)
                {
                    var errBody = await searchResp.Content.ReadAsStringAsync(ct);
                    result.Message = $"{config.Name} API returned HTTP {(int)searchResp.StatusCode}: {errBody}";
                    return result;
                }

                var searchJson = await searchResp.Content.ReadAsStringAsync(ct);
                using var searchDoc = JsonDocument.Parse(searchJson);
                if (!searchDoc.RootElement.TryGetProperty("items", out var searchItems) || searchItems.ValueKind != JsonValueKind.Array)
                {
                    result.Message = $"{config.Name} returned no items.";
                    return result;
                }

                var videoIds = new List<string>();
                foreach (var item in searchItems.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idObj) &&
                        idObj.TryGetProperty("videoId", out var vidEl))
                    {
                        var vid = vidEl.GetString();
                        if (!string.IsNullOrWhiteSpace(vid)) videoIds.Add(vid);
                    }
                }

                if (videoIds.Count == 0)
                {
                    result.Success = true;
                    result.Message = $"Retrieved 0 embeddable music videos from {config.Name}.";
                    return result;
                }

                // Fetch exact ISO durations and thumbnails via /videos endpoint (costs 1 unit total)
                var videosUrl = $"{baseUrl}/videos?part=snippet,contentDetails,status&id={Uri.EscapeDataString(string.Join(",", videoIds))}&key={Uri.EscapeDataString(apiKey.Trim())}";
                using var videosResp = await client.GetAsync(videosUrl, ct);
                var durations = new Dictionary<string, double>();
                var embeddableFlags = new Dictionary<string, bool>();

                if (videosResp.IsSuccessStatusCode)
                {
                    var videosJson = await videosResp.Content.ReadAsStringAsync(ct);
                    using var videosDoc = JsonDocument.Parse(videosJson);
                    if (videosDoc.RootElement.TryGetProperty("items", out var vItems) && vItems.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var vItem in vItems.EnumerateArray())
                        {
                            var vid = vItem.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                            if (string.IsNullOrWhiteSpace(vid)) continue;

                            if (vItem.TryGetProperty("contentDetails", out var cd) &&
                                cd.TryGetProperty("duration", out var durProp))
                            {
                                var isoDur = durProp.GetString();
                                if (!string.IsNullOrWhiteSpace(isoDur))
                                {
                                    try
                                    {
                                        durations[vid] = Math.Round(XmlConvert.ToTimeSpan(isoDur).TotalSeconds, 2);
                                    }
                                    catch { }
                                }
                            }

                            if (vItem.TryGetProperty("status", out var st) &&
                                st.TryGetProperty("embeddable", out var embProp))
                            {
                                embeddableFlags[vid] = embProp.GetBoolean();
                            }
                        }
                    }
                }

                foreach (var item in searchItems.EnumerateArray())
                {
                    var vid = item.GetProperty("id").GetProperty("videoId").GetString();
                    if (string.IsNullOrWhiteSpace(vid)) continue;
                    if (embeddableFlags.TryGetValue(vid, out var isEmb) && !isEmb) continue;

                    var snippet = item.GetProperty("snippet");
                    var rawTitle = WebUtility.HtmlDecode(snippet.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "").Trim();
                    var rawChannel = WebUtility.HtmlDecode(snippet.TryGetProperty("channelTitle", out var cEl) ? cEl.GetString() ?? "" : "").Trim();
                    var cleanChannel = CleanChannelTitle(rawChannel);

                    DateTime? publishedAt = null;
                    int? releaseYear = null;
                    if (snippet.TryGetProperty("publishedAt", out var pEl) && DateTime.TryParse(pEl.GetString(), out var pd))
                    {
                        publishedAt = pd;
                        releaseYear = pd.Year;
                    }

                    if (query.ReleaseYear.HasValue && releaseYear.HasValue && releaseYear.Value != query.ReleaseYear.Value)
                        continue;

                    string? thumbUrl = null;
                    if (snippet.TryGetProperty("thumbnails", out var thumbs))
                    {
                        foreach (var size in new[] { "high", "medium", "default" })
                        {
                            if (thumbs.TryGetProperty(size, out var tObj) && tObj.TryGetProperty("url", out var uEl))
                            {
                                thumbUrl = uEl.GetString();
                                if (!string.IsNullOrWhiteSpace(thumbUrl)) break;
                            }
                        }
                    }

                    var (parsedArtist, parsedTitle) = SplitArtistAndTitle(rawTitle, cleanChannel);
                    durations.TryGetValue(vid, out var durSec);

                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = $"yt:{vid}",
                        ExternalVideoId = vid,
                        PlaybackType = "YouTubeEmbed",
                        IsEmbedPublishPermitted = true,
                        SourceName = config.Name,
                        SourceUrl = $"https://www.youtube.com/watch?v={vid}",
                        Title = parsedTitle,
                        MovieName = string.IsNullOrWhiteSpace(query.MovieName) ? parsedTitle : query.MovieName.Trim(),
                        AlbumName = "YouTube Official Music",
                        Singer = parsedArtist,
                        MusicDirector = parsedArtist,
                        Language = query.Language ?? "Tamil",
                        ReleaseYear = releaseYear,
                        ReleaseDate = publishedAt,
                        Genre = query.Language ?? "Tamil",
                        ArtworkUrl = thumbUrl ?? $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg",
                        AuthorizedAudioSourceUrl = null, // Never download YouTube audio; strictly play via official YouTube IFrame Player
                        ProviderStreamingUrl = $"https://www.youtube.com/watch?v={vid}",
                        EstimatedDuration = durSec > 0 ? durSec : null,
                        IsDistributionAuthorized = true,
                        IsDownloadPermitted = false,
                        LicenseStatus = "YouTubeOfficialEmbed",
                        LicenseReference = "Official YouTube Data API v3 + IFrame Player API Embed"
                    });
                }

                result.Success = true;
                result.Message = $"Retrieved {result.Items.Count} embeddable full song(s) from {config.Name} (plays via official YouTube IFrame Player).";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying YouTube Data API v3");
                result.Message = $"{config.Name} failed: {ex.Message}";
                return result;
            }
        }

        private static string CleanChannelTitle(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel)) return "YouTube Music Artist";
            return channel
                .Replace(" - Topic", "", StringComparison.OrdinalIgnoreCase)
                .Replace("VEVO", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
        }

        private static (string Artist, string Title) SplitArtistAndTitle(string rawTitle, string fallbackArtist)
        {
            // Clean noisy video labels conservatively without inventing info
            var cleaned = Regex.Replace(rawTitle, @"\s*[\(\[](?:Official\s*(?:Music\s*)?(?:Video|Audio|Lyric(?:al)?\s*Video)|Lyrical|4K|HD|Full\s*Song)[\)\]]", "", RegexOptions.IgnoreCase).Trim();
            var parts = cleaned.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 1 && parts[1].Length > 1)
            {
                return (parts[0], parts[1]);
            }
            return (fallbackArtist, string.IsNullOrWhiteSpace(cleaned) ? rawTitle : cleaned);
        }
    }
}
