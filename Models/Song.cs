using System;
using System.Text.Json.Serialization;

namespace MusicPlatform.API.Models
{
    public class Song
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string Album { get; set; } = string.Empty;
        public string FileKey { get; set; } = string.Empty;
        public string ContentType { get; set; } = string.Empty;
        public double Duration { get; set; } // in seconds
        public long FileSize { get; set; } // in bytes
        public string? ArtworkUri { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        // Extended metadata & relationships (nullable/optional to preserve backward compatibility)
        public string? Singer { get; set; }
        public string? MusicDirector { get; set; }
        public string? Lyricist { get; set; }
        public string? MovieName { get; set; }
        public int? ReleaseYear { get; set; }
        public string? Genre { get; set; }
        public string? ChecksumSha256 { get; set; }
        public string? SourceName { get; set; }
        public string? LicenseStatus { get; set; }
        public bool IsPublished { get; set; } = true;
        public string PlaybackType { get; set; } = "R2Audio"; // "R2Audio" or "YouTubeEmbed"
        public string? ExternalVideoId { get; set; }

        public Guid? ArtistId { get; set; }
        public Guid? AlbumId { get; set; }
        public Guid? MovieId { get; set; }
        public Guid? GenreId { get; set; }

        [JsonIgnore]
        public ArtistEntity? ArtistProfile { get; set; }

        [JsonIgnore]
        public AlbumEntity? AlbumDetails { get; set; }

        [JsonIgnore]
        public Movie? MovieDetails { get; set; }

        [JsonIgnore]
        public Genre? GenreDetails { get; set; }
    }
}
