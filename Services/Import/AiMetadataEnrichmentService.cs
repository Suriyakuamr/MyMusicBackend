using MusicPlatform.API.Models;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace MusicPlatform.API.Services.Import
{
    public interface IAiMetadataEnrichmentService
    {
        void OrganizeAndValidate(DiscoveredSong song);
    }

    /// <summary>
    /// Organizes and normalizes song metadata strictly from trusted provider strings.
    /// Never fabricates or invents missing metadata fields; records missing fields so admins
    /// can review and supply accurate values before publishing.
    /// </summary>
    public class AiMetadataEnrichmentService : IAiMetadataEnrichmentService
    {
        public void OrganizeAndValidate(DiscoveredSong song)
        {
            if (song == null) return;

            song.Title = CleanWhitespace(song.Title);
            song.Singer = CleanWhitespace(song.Singer);
            song.MusicDirector = CleanWhitespace(song.MusicDirector);
            song.MovieName = CleanWhitespace(song.MovieName);
            song.AlbumName = CleanWhitespace(song.AlbumName);
            song.Genre = string.IsNullOrWhiteSpace(song.Genre) ? null : CleanWhitespace(song.Genre);
            song.Lyricist = string.IsNullOrWhiteSpace(song.Lyricist) ? null : CleanWhitespace(song.Lyricist);

            // Extract embedded movie name if formatted like: 'Song Title (From "Movie Name")'
            if (!string.IsNullOrWhiteSpace(song.Title))
            {
                var fromMovieMatch = Regex.Match(
                    song.Title,
                    @"\(\s*From\s+[""']?([^""')]+)[""']?\s*\)",
                    RegexOptions.IgnoreCase);

                if (fromMovieMatch.Success)
                {
                    var extractedMovie = CleanWhitespace(fromMovieMatch.Groups[1].Value);
                    if (string.IsNullOrWhiteSpace(song.MovieName) ||
                        song.MovieName.Equals(song.Title, StringComparison.OrdinalIgnoreCase))
                    {
                        song.MovieName = extractedMovie;
                    }
                    if (string.IsNullOrWhiteSpace(song.AlbumName))
                    {
                        song.AlbumName = extractedMovie;
                    }
                    song.Title = CleanWhitespace(song.Title.Remove(fromMovieMatch.Index, fromMovieMatch.Length));
                }
            }

            // Mirror Album <-> Movie only when one is explicitly present from provider
            if (string.IsNullOrWhiteSpace(song.AlbumName) && !string.IsNullOrWhiteSpace(song.MovieName))
                song.AlbumName = song.MovieName;
            if (string.IsNullOrWhiteSpace(song.MovieName) && !string.IsNullOrWhiteSpace(song.AlbumName))
                song.MovieName = song.AlbumName;

            // Detect missing metadata honestly without inventing values
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(song.Title)) missing.Add("Title");
            if (string.IsNullOrWhiteSpace(song.Singer)) missing.Add("Singer");
            if (string.IsNullOrWhiteSpace(song.MusicDirector)) missing.Add("MusicDirector");
            if (string.IsNullOrWhiteSpace(song.AlbumName) && string.IsNullOrWhiteSpace(song.MovieName)) missing.Add("Album/Movie");
            if (!song.ReleaseYear.HasValue) missing.Add("ReleaseYear");
            if (string.IsNullOrWhiteSpace(song.Genre)) missing.Add("Genre");
            if (string.IsNullOrWhiteSpace(song.ArtworkUrl)) missing.Add("ArtworkUrl");

            song.MissingMetadataFields = missing.Count > 0 ? string.Join(", ", missing) : null;

            var mandatoryMissing = new List<string>();
            if (string.IsNullOrWhiteSpace(song.Title)) mandatoryMissing.Add("Title");
            if (string.IsNullOrWhiteSpace(song.Singer) && string.IsNullOrWhiteSpace(song.MusicDirector))
                mandatoryMissing.Add("Singer/Artist");

            song.ValidationErrors = mandatoryMissing.Count > 0
                ? $"Missing mandatory fields: {string.Join(", ", mandatoryMissing)}"
                : null;
        }

        private static string CleanWhitespace(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return Regex.Replace(value.Trim(), @"\s{2,}", " ");
        }
    }
}
