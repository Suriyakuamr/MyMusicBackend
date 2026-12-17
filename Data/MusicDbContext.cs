using Microsoft.EntityFrameworkCore;
using MusicPlatform.API.Models;

namespace MusicPlatform.API.Data
{
    public class MusicDbContext : DbContext
    {
        public MusicDbContext(DbContextOptions<MusicDbContext> options) : base(options)
        {
        }

        public DbSet<Song> Songs { get; set; } = null!;
        public DbSet<Playlist> Playlists { get; set; } = null!;

        // Normalized catalog entities
        public DbSet<ArtistEntity> Artists { get; set; } = null!;
        public DbSet<Movie> Movies { get; set; } = null!;
        public DbSet<AlbumEntity> Albums { get; set; } = null!;
        public DbSet<Genre> Genres { get; set; } = null!;

        // AI Music Import Assistant entities
        public DbSet<MusicProviderConfig> MusicProviderConfigs { get; set; } = null!;
        public DbSet<DiscoveredSong> DiscoveredSongs { get; set; } = null!;
        public DbSet<ImportJob> ImportJobs { get; set; } = null!;
        public DbSet<ImportJobItem> ImportJobItems { get; set; } = null!;
        public DbSet<ImportHistoryLog> ImportHistoryLogs { get; set; } = null!;
        public DbSet<LicenseRecord> LicenseRecords { get; set; } = null!;
        public DbSet<ChatSessionMessage> ChatSessionMessages { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Song>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Artist).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Album).HasMaxLength(200);
                entity.Property(e => e.FileKey).IsRequired().HasMaxLength(500);
                entity.Property(e => e.ContentType).IsRequired().HasMaxLength(100);
                entity.Property(e => e.ArtworkUri).IsRequired(false);
                entity.Property(e => e.Singer).HasMaxLength(250);
                entity.Property(e => e.MusicDirector).HasMaxLength(200);
                entity.Property(e => e.Lyricist).HasMaxLength(200);
                entity.Property(e => e.MovieName).HasMaxLength(200);
                entity.Property(e => e.Genre).HasMaxLength(100);
                entity.Property(e => e.ChecksumSha256).HasMaxLength(64);
                entity.Property(e => e.SourceName).HasMaxLength(150);
                entity.Property(e => e.LicenseStatus).HasMaxLength(100);
                entity.Property(e => e.IsPublished).HasDefaultValue(true);
                entity.Property(e => e.PlaybackType).HasMaxLength(30).HasDefaultValue("R2Audio");
                entity.Property(e => e.ExternalVideoId).HasMaxLength(50);

                entity.HasIndex(e => e.ChecksumSha256);
                entity.HasIndex(e => e.IsPublished);

                entity.HasOne(e => e.ArtistProfile)
                      .WithMany(a => a.Songs)
                      .HasForeignKey(e => e.ArtistId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.AlbumDetails)
                      .WithMany(a => a.Songs)
                      .HasForeignKey(e => e.AlbumId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.MovieDetails)
                      .WithMany(m => m.Songs)
                      .HasForeignKey(e => e.MovieId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.GenreDetails)
                      .WithMany(g => g.Songs)
                      .HasForeignKey(e => e.GenreId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<Playlist>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
                entity.HasMany(e => e.Songs)
                      .WithMany();
            });

            modelBuilder.Entity<ArtistEntity>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
                entity.Property(e => e.NormalizedName).IsRequired().HasMaxLength(200);
                entity.HasIndex(e => e.NormalizedName).IsUnique();
            });

            modelBuilder.Entity<Movie>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.NormalizedTitle).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Language).HasMaxLength(50);
                entity.HasIndex(e => e.NormalizedTitle);
            });

            modelBuilder.Entity<AlbumEntity>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.NormalizedTitle).IsRequired().HasMaxLength(200);
                entity.HasIndex(e => e.NormalizedTitle);
                entity.HasOne(e => e.Movie)
                      .WithMany(m => m.Albums)
                      .HasForeignKey(e => e.MovieId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<Genre>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.NormalizedName).IsRequired().HasMaxLength(100);
                entity.HasIndex(e => e.NormalizedName).IsUnique();
            });

            modelBuilder.Entity<MusicProviderConfig>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(150);
                entity.Property(e => e.ProviderKey).IsRequired().HasMaxLength(100);
                entity.Property(e => e.ProviderType).HasConversion<string>().HasMaxLength(60);
                entity.Property(e => e.BaseUrl).IsRequired().HasMaxLength(500);
                entity.Property(e => e.ApiEndpoint).HasMaxLength(500);
                entity.Property(e => e.AuthHeaderName).HasMaxLength(100);
                entity.Property(e => e.CredentialEnvVarName).HasMaxLength(150);
                entity.Property(e => e.WrittenAuthorizationRef).HasMaxLength(300);
                entity.HasIndex(e => e.ProviderKey).IsUnique();
            });

            modelBuilder.Entity<DiscoveredSong>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(250);
                entity.Property(e => e.MovieName).HasMaxLength(250);
                entity.Property(e => e.AlbumName).HasMaxLength(250);
                entity.Property(e => e.Singer).HasMaxLength(300);
                entity.Property(e => e.MusicDirector).HasMaxLength(250);
                entity.Property(e => e.Lyricist).HasMaxLength(250);
                entity.Property(e => e.Language).HasMaxLength(50);
                entity.Property(e => e.Genre).HasMaxLength(100);
                entity.Property(e => e.SourceName).IsRequired().HasMaxLength(150);
                entity.Property(e => e.ExternalSourceId).HasMaxLength(250);
                entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(50);
                entity.Property(e => e.LicenseStatus).HasMaxLength(100);
                entity.Property(e => e.FileChecksumSha256).HasMaxLength(64);
                entity.Property(e => e.ProviderStreamingUrl).HasMaxLength(1000);
                entity.Property(e => e.PlaybackType).HasMaxLength(30).HasDefaultValue("R2Audio");
                entity.Property(e => e.ExternalVideoId).HasMaxLength(50);
                entity.Property(e => e.MissingMetadataFields).HasMaxLength(500);
                entity.HasIndex(e => e.Status);
                entity.HasIndex(e => new { e.SourceName, e.ExternalSourceId });

                entity.HasOne(e => e.ProviderConfig)
                      .WithMany()
                      .HasForeignKey(e => e.ProviderConfigId)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<ImportJob>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.BatchName).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(40);
                entity.Property(e => e.CurrentStep).HasMaxLength(150);
                entity.Property(e => e.TriggeredByAdmin).HasMaxLength(150);
                entity.HasIndex(e => e.Status);

                entity.HasOne(e => e.DiscoveredSong)
                      .WithMany(d => d.ImportJobs)
                      .HasForeignKey(e => e.DiscoveredSongId)
                      .IsRequired(false)
                      .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<ImportJobItem>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(40);
                entity.Property(e => e.StageStatus).HasConversion<string>().HasMaxLength(50);
                entity.Property(e => e.CurrentStep).HasMaxLength(150);
                entity.HasIndex(e => e.Status);

                entity.HasOne(e => e.ImportJob)
                      .WithMany(j => j.Items)
                      .HasForeignKey(e => e.ImportJobId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(e => e.DiscoveredSong)
                      .WithMany(d => d.ImportJobItems)
                      .HasForeignKey(e => e.DiscoveredSongId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<LicenseRecord>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.ProviderName).IsRequired().HasMaxLength(150);
                entity.Property(e => e.LicenseType).IsRequired().HasMaxLength(80);
                entity.Property(e => e.LicenseReference).HasMaxLength(300);
                entity.Property(e => e.VerifiedByAdmin).HasMaxLength(150);
                entity.HasIndex(e => e.DiscoveredSongId);

                entity.HasOne(e => e.DiscoveredSong)
                      .WithMany(d => d.LicenseRecords)
                      .HasForeignKey(e => e.DiscoveredSongId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ImportHistoryLog>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.SongTitle).HasMaxLength(250);
                entity.Property(e => e.Action).IsRequired().HasMaxLength(80);
                entity.Property(e => e.AdminIdentity).IsRequired().HasMaxLength(150);
                entity.Property(e => e.SourceInfo).HasMaxLength(250);
                entity.Property(e => e.RightsVerificationStatus).HasMaxLength(100);
                entity.Property(e => e.FinalStatus).HasMaxLength(100);
                entity.HasIndex(e => e.Timestamp);
            });

            modelBuilder.Entity<ChatSessionMessage>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.SessionId).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Role).IsRequired().HasMaxLength(30);
                entity.Property(e => e.Intent).HasMaxLength(100);
                entity.Property(e => e.AdminIdentity).HasMaxLength(150);
                entity.HasIndex(e => new { e.SessionId, e.CreatedAt });
            });
        }
    }
}
