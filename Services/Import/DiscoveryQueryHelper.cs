using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MusicPlatform.API.Services.Import
{
    public static class DiscoveryQueryHelper
    {
        private static readonly string[] SourceHintTokens =
        {
            "masstamilan.dev",
            "masstamilan.com",
            "masstamilan",
            "itunes",
            "apple music",
            "audius",
            "youtube",
            "musicbrainz",
            "internet archive",
            "archive.org"
        };

        public static (string CleanQuery, List<string> DetectedSourceHints) NormalizeQuery(string? rawQuery)
        {
            var hints = new List<string>();
            if (string.IsNullOrWhiteSpace(rawQuery))
                return (string.Empty, hints);

            var working = rawQuery.Trim();

            foreach (var token in SourceHintTokens)
            {
                var pattern = $@"\b{Regex.Escape(token)}\b";
                if (Regex.IsMatch(working, pattern, RegexOptions.IgnoreCase))
                {
                    hints.Add(token);
                    working = Regex.Replace(working, pattern, " ", RegexOptions.IgnoreCase);
                }
            }

            // Strip trailing noise words when paired with explicit source hints like "Jailer 2 masstamilan songs download"
            working = Regex.Replace(working, @"\b(mp3|download|songs?\s+list|album\s+songs?)\b", " ", RegexOptions.IgnoreCase);
            working = Regex.Replace(working, @"\s{2,}", " ").Trim();

            if (string.IsNullOrWhiteSpace(working))
                working = rawQuery.Trim();

            return (working, hints.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }

        public static string BuildEffectiveSearchTerm(DiscoveryQuery query, string defaultFallback = "Tamil songs")
        {
            var termParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(query.Title)) termParts.Add(NormalizeQuery(query.Title).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.Artist)) termParts.Add(NormalizeQuery(query.Artist).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.Singer)) termParts.Add(NormalizeQuery(query.Singer).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.MovieName)) termParts.Add(NormalizeQuery(query.MovieName).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.Album)) termParts.Add(NormalizeQuery(query.Album).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.MusicDirector)) termParts.Add(NormalizeQuery(query.MusicDirector).CleanQuery);
            if (!string.IsNullOrWhiteSpace(query.Query)) termParts.Add(NormalizeQuery(query.Query).CleanQuery);

            var distinctParts = termParts
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctParts.Count == 0)
            {
                return !string.IsNullOrWhiteSpace(query.Language)
                    ? $"{query.Language.Trim()} songs"
                    : defaultFallback;
            }

            return string.Join(" ", distinctParts).Trim();
        }

        public static List<BrowserReferenceLink> BuildBrowserReferenceLinks(string rawOrCleanQuery, IReadOnlyList<string>? hints = null)
        {
            var (clean, parsedHints) = NormalizeQuery(rawOrCleanQuery);
            var effectiveHints = hints != null && hints.Count > 0 ? hints : parsedHints;
            var q = string.IsNullOrWhiteSpace(clean) ? "Tamil" : clean;
            var encoded = Uri.EscapeDataString(q);

            var links = new List<BrowserReferenceLink>
            {
                new BrowserReferenceLink
                {
                    Label = "Open on Apple Music / iTunes",
                    Url = $"https://music.apple.com/in/search?term={encoded}",
                    SourceType = "OfficialCatalog",
                    PermissionNote = "Official catalog & metadata reference; attach your licensed audio file or URL to import."
                },
                new BrowserReferenceLink
                {
                    Label = "Open on MusicBrainz (Open Encyclopedia)",
                    Url = $"https://musicbrainz.org/search?query={encoded}&type=release",
                    SourceType = "OpenMetadata",
                    PermissionNote = "Open metadata catalog (CC0 metadata)."
                },
                new BrowserReferenceLink
                {
                    Label = "Open on Audius (Open Streaming)",
                    Url = $"https://audius.co/search/{encoded}",
                    SourceType = "OpenStreaming",
                    PermissionNote = "Official zero-key streaming catalog."
                },
                new BrowserReferenceLink
                {
                    Label = "Search YouTube Official Music",
                    Url = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(q + " official audio song")}",
                    SourceType = "OfficialEmbed",
                    PermissionNote = "Paste any official YouTube track link back into the Import Center to play via YouTube IFrame Player."
                }
            };

            if (effectiveHints.Any(h => h.Contains("masstamilan", StringComparison.OrdinalIgnoreCase)) ||
                q.Contains("tamil", StringComparison.OrdinalIgnoreCase) ||
                effectiveHints.Count == 0)
            {
                links.Add(new BrowserReferenceLink
                {
                    Label = "Open MassTamilan Reference Search in Browser",
                    Url = $"https://www.masstamilan.dev/search?keyword={encoded}",
                    SourceType = "ExternalBrowserReference",
                    PermissionNote = "Opens in your browser for reference only. Only import audio you hold distribution rights for."
                });
            }

            return links;
        }
    }
}
