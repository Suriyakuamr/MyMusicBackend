using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MusicPlatform.API.Models
{
    public class ArtistEntity
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string NormalizedName { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public ICollection<Song> Songs { get; set; } = new List<Song>();
    }

    public class Movie
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string NormalizedTitle { get; set; } = string.Empty;
        public int? ReleaseYear { get; set; }
        public string Language { get; set; } = "Tamil";
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public ICollection<AlbumEntity> Albums { get; set; } = new List<AlbumEntity>();

        [JsonIgnore]
        public ICollection<Song> Songs { get; set; } = new List<Song>();
    }

    public class AlbumEntity
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string NormalizedTitle { get; set; } = string.Empty;
        public int? ReleaseYear { get; set; }
        public string? ArtworkUri { get; set; }
        public Guid? MovieId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public Movie? Movie { get; set; }

        [JsonIgnore]
        public ICollection<Song> Songs { get; set; } = new List<Song>();
    }

    public class Genre
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string NormalizedName { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public ICollection<Song> Songs { get; set; } = new List<Song>();
    }
}
