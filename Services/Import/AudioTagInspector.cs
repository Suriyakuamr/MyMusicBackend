using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicPlatform.API.Services.Import
{
    public class ExtractedAudioTags
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? Composer { get; set; }
        public string? Genre { get; set; }
        public int? ReleaseYear { get; set; }
    }

    /// <summary>
    /// Zero-dependency ID3v2 / ID3v1 metadata reader for MP3 files.
    /// Reads genuine embedded tags when present and never fabricates missing fields.
    /// </summary>
    public static class AudioTagInspector
    {
        public static ExtractedAudioTags ExtractTags(Stream stream)
        {
            var tags = new ExtractedAudioTags();
            if (stream == null || !stream.CanSeek || stream.Length < 128)
                return tags;

            var originalPos = stream.Position;
            try
            {
                stream.Position = 0;
                var header = new byte[10];
                if (stream.Read(header, 0, 10) == 10 &&
                    header[0] == 'I' && header[1] == 'D' && header[2] == '3' &&
                    header[3] >= 2 && header[3] <= 4)
                {
                    int versionMajor = header[3];
                    int flags = header[5];
                    int tagSize = ((header[6] & 0x7F) << 21) |
                                  ((header[7] & 0x7F) << 14) |
                                  ((header[8] & 0x7F) << 7) |
                                  (header[9] & 0x7F);

                    int readableSize = (int)Math.Min(tagSize, Math.Min(stream.Length - 10, 512 * 1024));
                    var tagBytes = new byte[readableSize];
                    int bytesRead = stream.Read(tagBytes, 0, readableSize);

                    int offset = 0;
                    // Skip extended header if bit 6 is set in v2.3/v2.4
                    if ((flags & 0x40) != 0 && versionMajor >= 3 && bytesRead >= 4)
                    {
                        int extSize = versionMajor == 4
                            ? ((tagBytes[0] & 0x7F) << 21) | ((tagBytes[1] & 0x7F) << 14) | ((tagBytes[2] & 0x7F) << 7) | (tagBytes[3] & 0x7F)
                            : (tagBytes[0] << 24) | (tagBytes[1] << 16) | (tagBytes[2] << 8) | tagBytes[3];
                        if (extSize > 0 && extSize < bytesRead)
                            offset = extSize + (versionMajor == 3 ? 4 : 0);
                    }

                    if (versionMajor >= 3)
                    {
                        ParseId3v23Or24Frames(tagBytes, offset, bytesRead, versionMajor, tags);
                    }
                }

                // ID3v1 fallback at tail (last 128 bytes starting with "TAG")
                if (stream.Length >= 128 &&
                    (string.IsNullOrWhiteSpace(tags.Title) || string.IsNullOrWhiteSpace(tags.Artist)))
                {
                    stream.Position = stream.Length - 128;
                    var tail = new byte[128];
                    if (stream.Read(tail, 0, 128) == 128 &&
                        tail[0] == 'T' && tail[1] == 'A' && tail[2] == 'G')
                    {
                        var v1Title = CleanTagString(Encoding.Latin1.GetString(tail, 3, 30));
                        var v1Artist = CleanTagString(Encoding.Latin1.GetString(tail, 33, 30));
                        var v1Album = CleanTagString(Encoding.Latin1.GetString(tail, 63, 30));
                        var v1Year = CleanTagString(Encoding.Latin1.GetString(tail, 93, 4));

                        if (string.IsNullOrWhiteSpace(tags.Title) && !string.IsNullOrWhiteSpace(v1Title))
                            tags.Title = v1Title;
                        if (string.IsNullOrWhiteSpace(tags.Artist) && !string.IsNullOrWhiteSpace(v1Artist))
                            tags.Artist = v1Artist;
                        if (string.IsNullOrWhiteSpace(tags.Album) && !string.IsNullOrWhiteSpace(v1Album))
                            tags.Album = v1Album;
                        if (!tags.ReleaseYear.HasValue && int.TryParse(v1Year, out var yr) && yr >= 1900 && yr <= 2100)
                            tags.ReleaseYear = yr;
                    }
                }
            }
            catch
            {
                // Ignore malformed tag headers safely
            }
            finally
            {
                stream.Position = originalPos;
            }

            return tags;
        }

        private static void ParseId3v23Or24Frames(byte[] buffer, int offset, int length, int versionMajor, ExtractedAudioTags tags)
        {
            while (offset + 10 <= length)
            {
                if (buffer[offset] == 0) break;

                var frameId = Encoding.ASCII.GetString(buffer, offset, 4);
                int frameSize = versionMajor == 4
                    ? ((buffer[offset + 4] & 0x7F) << 21) | ((buffer[offset + 5] & 0x7F) << 14) | ((buffer[offset + 6] & 0x7F) << 7) | (buffer[offset + 7] & 0x7F)
                    : (buffer[offset + 4] << 24) | (buffer[offset + 5] << 16) | (buffer[offset + 6] << 8) | buffer[offset + 7];

                offset += 10;
                if (frameSize <= 0 || offset + frameSize > length) break;

                if (frameId.StartsWith("T", StringComparison.Ordinal) && frameId != "TXXX")
                {
                    var value = DecodeTextFrame(buffer, offset, frameSize);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        switch (frameId)
                        {
                            case "TIT2": tags.Title ??= value; break;
                            case "TPE1": tags.Artist ??= value; break;
                            case "TALB": tags.Album ??= value; break;
                            case "TCOM": tags.Composer ??= value; break;
                            case "TCON": tags.Genre ??= CleanGenre(value); break;
                            case "TYER":
                            case "TDRC":
                                var yrMatch = Regex.Match(value, @"\b(19\d{2}|20\d{2})\b");
                                if (!tags.ReleaseYear.HasValue && yrMatch.Success && int.TryParse(yrMatch.Value, out var yr))
                                    tags.ReleaseYear = yr;
                                break;
                        }
                    }
                }

                offset += frameSize;
            }
        }

        private static string DecodeTextFrame(byte[] buffer, int offset, int size)
        {
            if (size <= 1) return string.Empty;
            byte encodingByte = buffer[offset];
            int textStart = offset + 1;
            int textLen = size - 1;

            Encoding enc = encodingByte switch
            {
                1 => Encoding.Unicode,
                2 => Encoding.BigEndianUnicode,
                3 => Encoding.UTF8,
                _ => Encoding.Latin1
            };

            // Strip UTF-16 BOM if present
            if (encodingByte == 1 && textLen >= 2)
            {
                if (buffer[textStart] == 0xFF && buffer[textStart + 1] == 0xFE)
                {
                    enc = Encoding.Unicode;
                    textStart += 2;
                    textLen -= 2;
                }
                else if (buffer[textStart] == 0xFE && buffer[textStart + 1] == 0xFF)
                {
                    enc = Encoding.BigEndianUnicode;
                    textStart += 2;
                    textLen -= 2;
                }
            }

            if (textLen <= 0) return string.Empty;
            var raw = enc.GetString(buffer, textStart, textLen);
            return CleanTagString(raw);
        }

        private static string CleanTagString(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return value.Replace("\0", "").Trim();
        }

        private static string CleanGenre(string value)
        {
            // Strip numeric ID3v1 genre code prefix like "(25)Soundtrack"
            return Regex.Replace(value, @"^\(\d+\)\s*", "").Trim();
        }
    }
}
