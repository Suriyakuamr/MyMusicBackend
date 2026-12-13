using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using MusicPlatform.API.Services.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Import
{
    public interface IMusicDiscoveryService
    {
        Task EnsureDefaultProvidersSeededAsync(CancellationToken ct = default);
        Task<DiscoveryExecutionSummary> DiscoverAndStoreAsync(DiscoveryQuery query, string adminIdentity, CancellationToken ct = default);
        Task<DiscoveredSong> RegisterAuthorizedSongAsync(RegisterAuthorizedSongRequest request, string adminIdentity, CancellationToken ct = default);
    }

    public class MusicDiscoveryService : IMusicDiscoveryService
    {
        private readonly MusicDbContext _context;
        private readonly IEnumerable<IMusicDiscoveryProvider> _providers;
        private readonly IDuplicateDetectionService _duplicateDetection;
        private readonly ILogger<MusicDiscoveryService> _logger;

        public MusicDiscoveryService(
            MusicDbContext context,
            IEnumerable<IMusicDiscoveryProvider> providers,
            IDuplicateDetectionService duplicateDetection,
            ILogger<MusicDiscoveryService> logger)
        {
            _context = context;
            _providers = providers;
            _duplicateDetection = duplicateDetection;
            _logger = logger;
        }

        public async Task EnsureDefaultProvidersSeededAsync(CancellationToken ct = default)
        {
            if (await _context.MusicProviderConfigs.AnyAsync(ct))
                return;

            var defaults = new List<MusicProviderConfig>
            {
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "Local Authorized Catalog",
                    ProviderKey = "local-authorized-catalog",
                    ProviderType = MusicProviderType.LocalAuthorizedStaging,
                    BaseUrl = "local://authorized-catalog",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = true,
                    RequiresWrittenAuthorization = false,
                    WrittenAuthorizationRef = "Platform Owner Master Rights",
                    LicenseNotes = "Licensed audio files and catalog.json stored in configured AuthorizedCatalog directory.",
                    Priority = 1
                },
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "MassTamilan (Metadata Reference)",
                    ProviderKey = "masstamilan-reference",
                    ProviderType = MusicProviderType.DiscoveryReference,
                    BaseUrl = "https://www.masstamilan.dev",
                    ApiEndpoint = "",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false, // Strictly metadata reference only
                    RequiresWrittenAuthorization = true,
                    WrittenAuthorizationRef = null, // Admin must provide authorization reference to enable live reference queries
                    LicenseNotes = "Public metadata reference only subject to terms and written authorization. Audio link extraction and downloads are strictly disabled.",
                    Priority = 5
                },
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "Jamendo Licensed Catalog API",
                    ProviderKey = "jamendo-cc-api",
                    ProviderType = MusicProviderType.LicensedDiscoveryAndAudio,
                    BaseUrl = "https://api.jamendo.com",
                    ApiEndpoint = "/v3.0/tracks/?client_id={credential}&format=json&limit={limit}&search={query}&audioformat=mp32",
                    CredentialEnvVarName = "JAMENDO_CLIENT_ID",
                    IsEnabled = false, // Enabled once JAMENDO_CLIENT_ID env var is configured
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = true,
                    RequiresWrittenAuthorization = false,
                    LicenseNotes = "Creative Commons / Licensed API distribution. Set JAMENDO_CLIENT_ID environment variable and enable provider.",
                    Priority = 3
                }
            };

            _context.MusicProviderConfigs.AddRange(defaults);
            await _context.SaveChangesAsync(ct);
        }

        public async Task<DiscoveryExecutionSummary> DiscoverAndStoreAsync(
            DiscoveryQuery query,
            string adminIdentity,
            CancellationToken ct = default)
        {
            await EnsureDefaultProvidersSeededAsync(ct);

            var summary = new DiscoveryExecutionSummary();
            var providersQuery = _context.MusicProviderConfigs
                .Where(p => p.IsEnabled && p.IsDiscoveryAllowed)
                .OrderBy(p => p.Priority)
                .AsQueryable();

            if (query.ProviderConfigId.HasValue)
            {
                providersQuery = providersQuery.Where(p => p.Id == query.ProviderConfigId.Value);
            }

            var configs = await providersQuery.ToListAsync(ct);
            if (configs.Count == 0)
            {
                summary.ProviderMessages.Add("No enabled discovery providers configured.");
                return summary;
            }

            foreach (var config in configs)
            {
                var adapter = _providers.FirstOrDefault(p => p.CanHandle(config));
                if (adapter == null)
                {
                    summary.ProviderMessages.Add($"No provider adapter found for '{config.Name}' ({config.ProviderType}).");
                    continue;
                }

                var batch = await adapter.DiscoverAsync(config, query, ct);
                if (!string.IsNullOrWhiteSpace(batch.Message))
                {
                    summary.ProviderMessages.Add(batch.Message);
                }

                foreach (var item in batch.Items)
                {
                    summary.TotalDiscovered++;

                    // Check if already in DiscoveredSongs table
                    var existingDiscovered = await _context.DiscoveredSongs
                        .FirstOrDefaultAsync(d =>
                            (item.ExternalSourceId != null && d.SourceName == item.SourceName && d.ExternalSourceId == item.ExternalSourceId) ||
                            (d.Title == item.Title && d.MovieName == item.MovieName && d.Singer == item.Singer), ct);

                    // Validate mandatory fields
                    var validationIssues = ValidateMandatoryFields(item);
                    if (!string.IsNullOrEmpty(validationIssues))
                    {
                        summary.ValidationFailed++;
                    }

                    // Check duplicate against main Songs catalog
                    var dupCheck = await _duplicateDetection.CheckCatalogDuplicateAsync(
                        item.Title,
                        !string.IsNullOrWhiteSpace(item.Singer) ? item.Singer : item.MusicDirector,
                        !string.IsNullOrWhiteSpace(item.MovieName) ? item.MovieName : item.AlbumName,
                        null,
                        null,
                        ct);

                    if (dupCheck.IsDuplicate)
                    {
                        summary.AlreadyInCatalogDuplicates++;
                    }

                    var initialStatus = DetermineInitialStatus(item, validationIssues);

                    if (existingDiscovered == null)
                    {
                        existingDiscovered = new DiscoveredSong
                        {
                            Id = Guid.NewGuid(),
                            ProviderConfigId = config.Id,
                            ExternalSourceId = item.ExternalSourceId,
                            SourceName = item.SourceName,
                            SourceUrl = item.SourceUrl,
                            Title = item.Title,
                            MovieName = item.MovieName,
                            AlbumName = item.AlbumName,
                            Singer = item.Singer,
                            MusicDirector = item.MusicDirector,
                            Lyricist = item.Lyricist,
                            Language = item.Language,
                            ReleaseYear = item.ReleaseYear,
                            ReleaseDate = item.ReleaseDate,
                            Genre = item.Genre,
                            ArtworkUrl = item.ArtworkUrl,
                            AuthorizedAudioSourceUrl = item.AuthorizedAudioSourceUrl,
                            AudioFormat = item.AudioFormat,
                            EstimatedDuration = item.EstimatedDuration,
                            Status = initialStatus,
                            IsDistributionAuthorized = item.IsDistributionAuthorized,
                            LicenseStatus = item.LicenseStatus,
                            LicenseReference = item.LicenseReference,
                            IsDuplicate = dupCheck.IsDuplicate,
                            DuplicateSongId = dupCheck.ExistingSongId,
                            DuplicateReason = dupCheck.Reason,
                            ValidationErrors = validationIssues,
                            DiscoveredByAdmin = adminIdentity,
                            DiscoveredAt = DateTime.UtcNow,
                            UpdatedAt = DateTime.UtcNow
                        };

                        _context.DiscoveredSongs.Add(existingDiscovered);
                        summary.NewlySaved++;

                        _context.ImportHistoryLogs.Add(new ImportHistoryLog
                        {
                            Id = Guid.NewGuid(),
                            DiscoveredSongId = existingDiscovered.Id,
                            SongTitle = existingDiscovered.Title,
                            Action = "Discovery",
                            AdminIdentity = adminIdentity,
                            SourceInfo = existingDiscovered.SourceName,
                            RightsVerificationStatus = existingDiscovered.LicenseStatus,
                            FinalStatus = existingDiscovered.Status.ToString(),
                            Details = dupCheck.IsDuplicate
                                ? $"Discovered with duplicate match: {dupCheck.Reason}"
                                : "Discovered and metadata checked."
                        });
                    }
                    else
                    {
                        // Refresh duplicate & metadata verification if not already uploaded
                        existingDiscovered.IsDuplicate = dupCheck.IsDuplicate;
                        existingDiscovered.DuplicateSongId = dupCheck.ExistingSongId;
                        existingDiscovered.DuplicateReason = dupCheck.Reason;
                        existingDiscovered.ValidationErrors = validationIssues;
                        existingDiscovered.UpdatedAt = DateTime.UtcNow;
                    }

                    if (existingDiscovered.IsDistributionAuthorized)
                        summary.AuthorizedForImport++;
                    else
                        summary.PendingRightsVerification++;

                    summary.Songs.Add(existingDiscovered);
                }
            }

            await _context.SaveChangesAsync(ct);
            return summary;
        }

        public async Task<DiscoveredSong> RegisterAuthorizedSongAsync(
            RegisterAuthorizedSongRequest request,
            string adminIdentity,
            CancellationToken ct = default)
        {
            var dupCheck = await _duplicateDetection.CheckCatalogDuplicateAsync(
                request.Title,
                !string.IsNullOrWhiteSpace(request.Singer) ? request.Singer : request.MusicDirector,
                !string.IsNullOrWhiteSpace(request.MovieName) ? request.MovieName : request.AlbumName,
                null,
                null,
                ct);

            var hasAuthorizedSource = !string.IsNullOrWhiteSpace(request.AuthorizedAudioSourceUrl) &&
                                      !string.IsNullOrWhiteSpace(request.LicenseReference);

            var entity = new DiscoveredSong
            {
                Id = Guid.NewGuid(),
                SourceName = request.SourceName,
                Title = request.Title.Trim(),
                MovieName = request.MovieName.Trim(),
                AlbumName = string.IsNullOrWhiteSpace(request.AlbumName) ? request.MovieName.Trim() : request.AlbumName.Trim(),
                Singer = request.Singer.Trim(),
                MusicDirector = string.IsNullOrWhiteSpace(request.MusicDirector) ? request.Singer.Trim() : request.MusicDirector.Trim(),
                Lyricist = request.Lyricist?.Trim(),
                Language = "Tamil",
                ReleaseYear = request.ReleaseYear ?? DateTime.UtcNow.Year,
                Genre = string.IsNullOrWhiteSpace(request.Genre) ? "Tamil" : request.Genre.Trim(),
                ArtworkUrl = request.ArtworkUrl?.Trim(),
                AuthorizedAudioSourceUrl = hasAuthorizedSource ? request.AuthorizedAudioSourceUrl.Trim() : null,
                IsDistributionAuthorized = hasAuthorizedSource,
                LicenseStatus = hasAuthorizedSource ? "Authorized" : "RightsVerificationPending",
                LicenseReference = request.LicenseReference.Trim(),
                Status = hasAuthorizedSource ? ImportSongStatus.MetadataVerified : ImportSongStatus.RightsVerificationPending,
                IsDuplicate = dupCheck.IsDuplicate,
                DuplicateSongId = dupCheck.ExistingSongId,
                DuplicateReason = dupCheck.Reason,
                DiscoveredByAdmin = adminIdentity,
                DiscoveredAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _context.DiscoveredSongs.Add(entity);
            _context.ImportHistoryLogs.Add(new ImportHistoryLog
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = entity.Id,
                SongTitle = entity.Title,
                Action = "Registered",
                AdminIdentity = adminIdentity,
                SourceInfo = entity.SourceName,
                RightsVerificationStatus = entity.LicenseStatus,
                FinalStatus = entity.Status.ToString(),
                Details = hasAuthorizedSource
                    ? $"Registered authorized track (License Ref: {entity.LicenseReference})."
                    : "Registered track pending rights verification."
            });

            await _context.SaveChangesAsync(ct);
            return entity;
        }

        private static string? ValidateMandatoryFields(DiscoveredMetadataItem item)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(item.Title)) missing.Add("Title");
            if (string.IsNullOrWhiteSpace(item.Singer) && string.IsNullOrWhiteSpace(item.MusicDirector))
                missing.Add("Singer/MusicDirector");
            if (string.IsNullOrWhiteSpace(item.MovieName) && string.IsNullOrWhiteSpace(item.AlbumName))
                missing.Add("Movie/Album");

            return missing.Count > 0 ? $"Missing mandatory fields: {string.Join(", ", missing)}" : null;
        }

        private static ImportSongStatus DetermineInitialStatus(DiscoveredMetadataItem item, string? validationIssues)
        {
            if (!string.IsNullOrEmpty(validationIssues))
                return ImportSongStatus.Discovered;

            if (!item.IsDistributionAuthorized || string.IsNullOrWhiteSpace(item.AuthorizedAudioSourceUrl))
                return ImportSongStatus.RightsVerificationPending;

            return ImportSongStatus.MetadataVerified;
        }
    }
}
