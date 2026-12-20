using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Import;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Compliant metadata-only reference adapter for MassTamilan.
    /// Respects robots.txt, written authorization requirements, and anti-bot protections.
    /// Never bypasses website restrictions and never extracts or downloads unauthorized audio links.
    /// </summary>
    public class MassTamilanReferenceDiscoveryProvider : IMusicDiscoveryProvider
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<MassTamilanReferenceDiscoveryProvider> _logger;

        public MassTamilanReferenceDiscoveryProvider(
            IHttpClientFactory httpClientFactory,
            ILogger<MassTamilanReferenceDiscoveryProvider> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderType == MusicProviderType.DiscoveryReference &&
                   config.ProviderKey.Contains("masstamilan", StringComparison.OrdinalIgnoreCase);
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
                result.Message = $"{config.Name} is currently disabled for discovery.";
                return result;
            }

            if (config.RequiresWrittenAuthorization && string.IsNullOrWhiteSpace(config.WrittenAuthorizationRef))
            {
                result.Message = $"{config.Name} requires written authorization / terms reference in Provider Settings before metadata discovery can run. Audio downloads remain strictly disabled unless linked to a licensed distribution source.";
                return result;
            }

            try
            {
                var client = _httpClientFactory.CreateClient("DiscoveryClient");
                var baseUri = new Uri(config.BaseUrl.TrimEnd('/') + "/");

                // 1. Check robots.txt compliance first (never bypass restrictions)
                var robotsResp = await client.GetAsync(new Uri(baseUri, "robots.txt"), ct);
                if (robotsResp.IsSuccessStatusCode)
                {
                    var robotsTxt = await robotsResp.Content.ReadAsStringAsync(ct);
                    if (IsRootDisallowed(robotsTxt))
                    {
                        result.Message = $"{config.Name}: Discovery skipped because robots.txt restricts automated crawling.";
                        return result;
                    }
                }

                // 2. Fetch publicly listed metadata page cleanly without bypassing any blocks/challenges
                var (cleanQuery, _) = DiscoveryQueryHelper.NormalizeQuery(
                    !string.IsNullOrWhiteSpace(query.MovieName) ? query.MovieName : query.Query);
                var targetPath = string.IsNullOrWhiteSpace(config.ApiEndpoint) ? "" : config.ApiEndpoint.TrimStart('/');
                if (!string.IsNullOrWhiteSpace(cleanQuery))
                {
                    targetPath = $"search?keyword={Uri.EscapeDataString(cleanQuery)}";
                }

                var pageUri = new Uri(baseUri, targetPath);
                using var response = await client.GetAsync(pageUri, ct);

                if (response.StatusCode == HttpStatusCode.Forbidden ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    response.StatusCode == (HttpStatusCode)429)
                {
                    _logger.LogWarning("Reference provider {Provider} returned HTTP {StatusCode}. Stopping without bypass.", config.Name, (int)response.StatusCode);
                    result.Message = $"{config.Name} returned HTTP {(int)response.StatusCode} (access restricted or rate-limited). Access restrictions are respected and never bypassed.";
                    return result;
                }

                if (!response.IsSuccessStatusCode)
                {
                    result.Message = $"{config.Name} returned HTTP {(int)response.StatusCode}.";
                    return result;
                }

                var html = await response.Content.ReadAsStringAsync(ct);

                if (html.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("g-recaptcha", StringComparison.OrdinalIgnoreCase))
                {
                    result.Message = $"{config.Name} presented a browser/bot verification challenge. Respecting site protection without bypassing.";
                    return result;
                }

                // 3. Parse only publicly listed album/song title metadata (never audio links)
                var parsedItems = ExtractPublicMetadataOnly(html, baseUri, query, config.Name);
                result.Items = parsedItems;
                result.Success = true;
                result.Message = $"Retrieved {parsedItems.Count} public metadata reference item(s) from {config.Name}. Audio requires separate authorized licensing verification.";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error querying metadata reference provider {Provider}", config.Name);
                result.Message = $"{config.Name} metadata reference check failed: {ex.Message}";
                return result;
            }
        }

        private static bool IsRootDisallowed(string robotsTxt)
        {
            bool inGlobalAgent = false;
            foreach (var rawLine in robotsTxt.Split('\n'))
            {
                var line = rawLine.Split('#')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (line.StartsWith("User-agent:", StringComparison.OrdinalIgnoreCase))
                {
                    var agent = line.Substring("User-agent:".Length).Trim();
                    inGlobalAgent = agent == "*";
                }
                else if (inGlobalAgent && line.StartsWith("Disallow:", StringComparison.OrdinalIgnoreCase))
                {
                    var disallowed = line.Substring("Disallow:".Length).Trim();
                    if (disallowed == "/") return true;
                }
            }
            return false;
        }

        private static List<DiscoveredMetadataItem> ExtractPublicMetadataOnly(
            string html,
            Uri baseUri,
            DiscoveryQuery query,
            string sourceName)
        {
            var items = new List<DiscoveredMetadataItem>();
            // Conservative metadata card matching for public listing titles and movie/year metadata only
            var cardRegex = new Regex(
                @"<a[^>]+href=[""']([^""']+)[""'][^>]*>\s*(?:<img[^>]+src=[""']([^""']+)[""'][^>]*>)?[\s\S]{0,400}?<h[23][^>]*>([^<]+)</h[23]>",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

            var matches = cardRegex.Matches(html);
            foreach (Match match in matches)
            {
                if (items.Count >= query.Limit) break;

                var href = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
                var imgSrc = WebUtility.HtmlDecode(match.Groups[2].Value).Trim();
                var rawTitle = WebUtility.HtmlDecode(match.Groups[3].Value).Trim();

                if (string.IsNullOrWhiteSpace(rawTitle)) continue;

                int? year = null;
                var yearMatch = Regex.Match(rawTitle, @"\b(19\d{2}|20\d{2})\b");
                if (yearMatch.Success && int.TryParse(yearMatch.Value, out var parsedYear))
                {
                    year = parsedYear;
                }

                if (query.ReleaseYear.HasValue && year.HasValue && year.Value != query.ReleaseYear.Value)
                {
                    continue;
                }

                var absSourceUrl = Uri.TryCreate(baseUri, href, out var u1) ? u1.ToString() : null;
                var absArtworkUrl = !string.IsNullOrWhiteSpace(imgSrc) && Uri.TryCreate(baseUri, imgSrc, out var u2)
                    ? u2.ToString()
                    : null;

                items.Add(new DiscoveredMetadataItem
                {
                    ExternalSourceId = absSourceUrl ?? rawTitle,
                    SourceName = sourceName,
                    SourceUrl = absSourceUrl,
                    Title = rawTitle,
                    MovieName = rawTitle,
                    AlbumName = rawTitle,
                    Singer = query.Singer ?? "Pending Metadata Verification",
                    MusicDirector = query.MusicDirector ?? "Pending Metadata Verification",
                    Language = query.Language ?? "Tamil",
                    ReleaseYear = year ?? DateTime.UtcNow.Year,
                    Genre = "Tamil Soundtrack",
                    ArtworkUrl = absArtworkUrl,
                    AuthorizedAudioSourceUrl = null, // Never extract unauthorized audio links
                    IsDistributionAuthorized = false,
                    LicenseStatus = "RightsVerificationPending",
                    LicenseReference = "Metadata reference only - requires authorized audio license"
                });
            }

            return items;
        }
    }
}
