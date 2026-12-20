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
            if (Uri.TryCreate(rawOrCleanQuery?.Trim(), UriKind.Absolute, out var directUri) &&
                (directUri.Scheme == Uri.UriSchemeHttp || directUri.Scheme == Uri.UriSchemeHttps))
            {
                return new List<BrowserReferenceLink>
                {
                    new BrowserReferenceLink
                    {
                        Label = "Open Direct Song Page in Browser",
                        Url = directUri.ToString(),
                        SourceType = "ExternalBrowserReference",
                        PermissionNote = "Opens the exact unique song URL in your browser."
                    }
                };
            }

            var (clean, _) = NormalizeQuery(rawOrCleanQuery);
            var q = string.IsNullOrWhiteSpace(clean) ? "Tamil" : clean;
            var googleQuery = Uri.EscapeDataString($"site:masstamilan.dev {q}");
            var encoded = Uri.EscapeDataString(q);

            return new List<BrowserReferenceLink>
            {
                new BrowserReferenceLink
                {
                    Label = "Find Exact MassTamilan Page (Google)",
                    Url = $"https://www.google.com/search?q={googleQuery}",
                    SourceType = "ExternalBrowserReference",
                    PermissionNote = "Finds exact unique MassTamilan song/album URLs (including -indie-2026-songs slugs) without guessing paths."
                },
                new BrowserReferenceLink
                {
                    Label = "Search MassTamilan Directly",
                    Url = $"https://www.masstamilan.dev/search?keyword={encoded}",
                    SourceType = "ExternalBrowserReference",
                    PermissionNote = "Opens MassTamilan's direct keyword search in your browser."
                }
            };
        }

        public static (bool HasValidSlug, string Title, int? ReleaseYear, string? Genre) ParseMetadataFromUrlSlug(Uri targetUri)
        {
            if (targetUri == null)
                return (false, string.Empty, null, null);

            var segments = targetUri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return (false, string.Empty, null, null);

            var last = Uri.UnescapeDataString(segments[^1]).Trim();
            // Strip web file extension if present
            last = Regex.Replace(last, @"\.(html?|php|aspx)$", "", RegexOptions.IgnoreCase);
            if (string.IsNullOrWhiteSpace(last) ||
                last.Equals("search", StringComparison.OrdinalIgnoreCase) ||
                last.Equals("index", StringComparison.OrdinalIgnoreCase))
            {
                return (false, string.Empty, null, null);
            }

            var rawTokens = last.Split(new[] { '-', '_', '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (rawTokens.Length == 0)
                return (false, string.Empty, null, null);

            int? releaseYear = null;
            string? genre = null;
            var titleTokens = new List<string>();

            var descriptorTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "songs", "song", "download", "mp3", "indie", "tamil", "hindi",
                "telugu", "malayalam", "kannada", "album", "ost", "masstamilan"
            };

            foreach (var tok in rawTokens)
            {
                if (!releaseYear.HasValue && Regex.IsMatch(tok, @"^(19\d{2}|20\d{2})$") && int.TryParse(tok, out var yr))
                {
                    releaseYear = yr;
                    continue;
                }

                if (string.Equals(tok, "indie", StringComparison.OrdinalIgnoreCase))
                {
                    genre = "Indie";
                    continue;
                }

                if (descriptorTokens.Contains(tok))
                {
                    continue;
                }

                titleTokens.Add(tok);
            }

            if (titleTokens.Count == 0)
            {
                titleTokens.AddRange(rawTokens.Where(t => !Regex.IsMatch(t, @"^(19\d{2}|20\d{2})$")));
            }

            if (titleTokens.Count == 0)
                return (false, string.Empty, releaseYear, genre);

            var formattedWords = titleTokens.Select(w =>
                w.Length <= 1 ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());
            var title = string.Join(" ", formattedWords).Trim();
            return (!string.IsNullOrWhiteSpace(title), title, releaseYear, genre);
        }
    }
}
