using Microsoft.EntityFrameworkCore;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Import
{
    public interface IDuplicateDetectionService
    {
        Task<DuplicateCheckResult> CheckCatalogDuplicateAsync(
            string title,
            string singerOrArtist,
            string movieOrAlbum,
            string? checksumSha256 = null,
            Guid? excludeSongId = null,
            CancellationToken ct = default);

        Task<DuplicateCheckResult> CheckCatalogDuplicateAsync(
            string title,
            string singerOrArtist,
            string movieOrAlbum,
            string? checksumSha256,
            double? durationSeconds,
            Guid? excludeSongId = null,
            CancellationToken ct = default);
    }

    public class DuplicateDetectionService : IDuplicateDetectionService
    {
        private readonly MusicDbContext _context;

        public DuplicateDetectionService(MusicDbContext context)
        {
            _context = context;
        }

        public Task<DuplicateCheckResult> CheckCatalogDuplicateAsync(
            string title,
            string singerOrArtist,
            string movieOrAlbum,
            string? checksumSha256 = null,
            Guid? excludeSongId = null,
            CancellationToken ct = default)
        {
            return CheckCatalogDuplicateAsync(title, singerOrArtist, movieOrAlbum, checksumSha256, null, excludeSongId, ct);
        }

        public async Task<DuplicateCheckResult> CheckCatalogDuplicateAsync(
            string title,
            string singerOrArtist,
            string movieOrAlbum,
            string? checksumSha256,
            double? durationSeconds,
            Guid? excludeSongId = null,
            CancellationToken ct = default)
        {
            // 1. Exact binary checksum match (strongest duplicate signal)
            if (!string.IsNullOrWhiteSpace(checksumSha256))
            {
                var checksumMatch = await _context.Songs
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s =>
                        s.ChecksumSha256 == checksumSha256 &&
                        (!excludeSongId.HasValue || s.Id != excludeSongId.Value), ct);

                if (checksumMatch != null)
                {
                    return new DuplicateCheckResult
                    {
                        IsDuplicate = true,
                        ExistingSongId = checksumMatch.Id,
                        ExistingTitle = checksumMatch.Title,
                        ExistingArtist = checksumMatch.Artist,
                        ExistingAlbum = checksumMatch.Album,
                        Reason = $"Exact audio file checksum match with existing song '{checksumMatch.Title}' (ID: {checksumMatch.Id})."
                    };
                }
            }

            // 2. Normalized metadata match (Title + Singer/Artist + Movie/Album)
            var normTitle = Normalize(title);
            var normArtist = Normalize(singerOrArtist);
            var normAlbum = Normalize(movieOrAlbum);

            if (string.IsNullOrEmpty(normTitle))
            {
                return new DuplicateCheckResult { IsDuplicate = false };
            }

            var candidates = await _context.Songs
                .AsNoTracking()
                .Where(s => !excludeSongId.HasValue || s.Id != excludeSongId.Value)
                .ToListAsync(ct);

            foreach (var s in candidates)
            {
                var existingTitle = Normalize(s.Title);
                var existingArtist = Normalize(!string.IsNullOrWhiteSpace(s.Singer) ? s.Singer : s.Artist);
                var existingDirector = Normalize(s.MusicDirector);
                var existingAlbum = Normalize(!string.IsNullOrWhiteSpace(s.MovieName) ? s.MovieName : s.Album);

                bool titleExactOrContained = existingTitle == normTitle ||
                                             (existingTitle.Length >= 5 && normTitle.Length >= 5 &&
                                              (existingTitle.Contains(normTitle) || normTitle.Contains(existingTitle)));

                if (!titleExactOrContained) continue;

                bool artistMatches = string.IsNullOrEmpty(normArtist) ||
                                     existingArtist == normArtist ||
                                     existingArtist.Contains(normArtist) ||
                                     normArtist.Contains(existingArtist) ||
                                     (!string.IsNullOrEmpty(existingDirector) && existingDirector == normArtist);

                bool albumMatches = string.IsNullOrEmpty(normAlbum) ||
                                    string.IsNullOrEmpty(existingAlbum) ||
                                    existingAlbum == normAlbum ||
                                    existingAlbum.Contains(normAlbum) ||
                                    normAlbum.Contains(existingAlbum);

                bool durationMismatch = durationSeconds.HasValue && durationSeconds.Value > 0 && s.Duration > 0 &&
                                        Math.Abs(durationSeconds.Value - s.Duration) > 4.0;

                if (artistMatches && albumMatches && !durationMismatch)
                {
                    var matchBasis = existingTitle == normTitle ? "title" : "normalized title";
                    if (durationSeconds.HasValue && durationSeconds.Value > 0 && s.Duration > 0)
                        matchBasis += $" + duration (~{Math.Round(s.Duration)}s)";

                    return new DuplicateCheckResult
                    {
                        IsDuplicate = true,
                        ExistingSongId = s.Id,
                        ExistingTitle = s.Title,
                        ExistingArtist = s.Artist,
                        ExistingAlbum = s.Album,
                        Reason = $"Matching {matchBasis}, artist/singer, and movie/album already exists in catalog (ID: {s.Id})."
                    };
                }
            }

            return new DuplicateCheckResult { IsDuplicate = false };
        }

        public static string Normalize(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;
            var sb = new StringBuilder(input.Length);
            foreach (var ch in input.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }
    }

    public static class AudioValidationHelper
    {
        public static async Task<string> ComputeSha256Async(Stream stream, CancellationToken ct = default)
        {
            stream.Position = 0;
            using var sha256 = SHA256.Create();
            var hash = await sha256.ComputeHashAsync(stream, ct);
            stream.Position = 0;
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static (bool IsValid, string DetectedFormat, string NormalizedContentType, string? ErrorMessage) ValidateAudioStream(
            Stream stream,
            string fileName,
            string contentType)
        {
            if (stream == null || stream.Length < 1024)
            {
                return (false, "unknown", contentType, "Audio file is empty or too small to be a valid audio track (< 1 KB).");
            }

            var header = new byte[Math.Min(16, stream.Length)];
            stream.Position = 0;
            int read = stream.Read(header, 0, header.Length);
            stream.Position = 0;

            if (read < 4)
            {
                return (false, "unknown", contentType, "Unable to read audio file header.");
            }

            // Reject accidental HTML / JSON error payloads
            var asciiPrefix = Encoding.ASCII.GetString(header).TrimStart();
            if (asciiPrefix.StartsWith("<!DOC", StringComparison.OrdinalIgnoreCase) ||
                asciiPrefix.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                asciiPrefix.StartsWith("{", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "invalid", contentType, "Downloaded payload appears to be HTML/JSON rather than an audio file.");
            }

            // Check magic bytes for supported formats: MP3, FLAC, WAV
            // 1. MP3: "ID3" or MPEG frame sync (0xFF 0xE0 mask)
            bool isMp3Magic = (header[0] == 0x49 && header[1] == 0x44 && header[2] == 0x33) ||
                              (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0);

            // 2. FLAC: "fLaC"
            bool isFlacMagic = header[0] == 0x66 && header[1] == 0x4C && header[2] == 0x61 && header[3] == 0x43;

            // 3. WAV: "RIFF....WAVE"
            bool isWavMagic = read >= 12 &&
                              header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
                              header[8] == 0x57 && header[9] == 0x41 && header[10] == 0x56 && header[11] == 0x45;

            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();

            if (isMp3Magic || ext == ".mp3" || contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase))
            {
                if (!isMp3Magic && ext != ".mp3")
                    return (false, "unknown", contentType, "Unsupported or corrupted MP3 stream.");
                return (true, "mp3", "audio/mpeg", null);
            }

            if (isFlacMagic || ext == ".flac" || contentType.Contains("flac", StringComparison.OrdinalIgnoreCase))
            {
                if (!isFlacMagic)
                    return (false, "unknown", contentType, "Invalid FLAC file header.");
                return (true, "flac", "audio/flac", null);
            }

            if (isWavMagic || ext == ".wav" || contentType.Contains("wav", StringComparison.OrdinalIgnoreCase))
            {
                if (!isWavMagic)
                    return (false, "unknown", contentType, "Invalid WAV RIFF/WAVE header.");
                return (true, "wav", "audio/wav", null);
            }

            return (false, ext.TrimStart('.'), contentType, $"Unsupported audio format '{ext}'. Supported formats: MP3, FLAC, WAV.");
        }
    }
}
