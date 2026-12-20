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
        Task<AlbumDiscoveryResponse> DiscoverAlbumsAsync(DiscoveryQuery query, CancellationToken ct = default);
        Task<DiscoveryExecutionSummary> LoadAlbumTracksAsync(LoadAlbumTracksRequest request, string adminIdentity, CancellationToken ct = default);
        Task<DiscoveredSong> RegisterAuthorizedSongAsync(RegisterAuthorizedSongRequest request, string adminIdentity, CancellationToken ct = default);
    }

    public class MusicDiscoveryService : IMusicDiscoveryService
    {
        private readonly MusicDbContext _context;
        private readonly IEnumerable<IMusicDiscoveryProvider> _providers;
        private readonly IDuplicateDetectionService _duplicateDetection;
        private readonly IAiMetadataEnrichmentService _metadataEnrichment;
        private readonly ILogger<MusicDiscoveryService> _logger;

        public MusicDiscoveryService(
            MusicDbContext context,
            IEnumerable<IMusicDiscoveryProvider> providers,
            IDuplicateDetectionService duplicateDetection,
            IAiMetadataEnrichmentService metadataEnrichment,
            ILogger<MusicDiscoveryService> logger)
        {
            _context = context;
            _providers = providers;
            _duplicateDetection = duplicateDetection;
            _metadataEnrichment = metadataEnrichment;
            _logger = logger;
        }

        public async Task EnsureDefaultProvidersSeededAsync(CancellationToken ct = default)
        {
            // Remove all providers other than MassTamilan cleanly (preserving discovered songs safely)
            var nonMassTamilanProviders = await _context.MusicProviderConfigs
                .Where(p => !p.ProviderKey.Contains("masstamilan"))
                .ToListAsync(ct);

            bool changed = false;
            if (nonMassTamilanProviders.Count > 0)
            {
                var removeIds = nonMassTamilanProviders.Select(p => p.Id).ToList();
                var linkedDiscovered = await _context.DiscoveredSongs
                    .Where(d => d.ProviderConfigId.HasValue && removeIds.Contains(d.ProviderConfigId.Value))
                    .ToListAsync(ct);

                foreach (var d in linkedDiscovered)
                {
                    d.ProviderConfigId = null;
                }

                _context.MusicProviderConfigs.RemoveRange(nonMassTamilanProviders);
                changed = true;
            }

            var hasMassTamilan = await _context.MusicProviderConfigs
                .AnyAsync(p => p.ProviderKey == "masstamilan-reference" || p.ProviderKey.Contains("masstamilan"), ct);

            if (!hasMassTamilan)
            {
                _context.MusicProviderConfigs.Add(new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "MassTamilan (Metadata Reference)",
                    ProviderKey = "masstamilan-reference",
                    ProviderType = MusicProviderType.DiscoveryReference,
                    BaseUrl = "https://www.masstamilan.dev",
                    ApiEndpoint = "",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = true,
                    WrittenAuthorizationRef = null,
                    LicenseNotes = "Public metadata reference only subject to terms and written authorization. Audio link extraction and downloads are strictly disabled.",
                    Priority = 1
                });
                changed = true;
            }

            // Clean up stale un-imported non-MassTamilan discovered songs (e.g., previously cached iTunes/Apple Music rows)
            var staleAppleOrRemoved = await _context.DiscoveredSongs
                .Where(d => !d.PublishedSongId.HasValue &&
                            d.Status != ImportSongStatus.Published &&
                            d.Status != ImportSongStatus.PendingApproval &&
                            (
                                (d.SourceUrl != null && (d.SourceUrl.Contains("apple.com") || d.SourceUrl.Contains("itunes.apple.com") || d.SourceUrl.Contains("audius.co") || d.SourceUrl.Contains("musicbrainz.org") || d.SourceUrl.Contains("archive.org"))) ||
                                (d.ProviderStreamingUrl != null && (d.ProviderStreamingUrl.Contains("apple.com") || d.ProviderStreamingUrl.Contains("itunes.apple.com"))) ||
                                d.SourceName.Contains("iTunes") ||
                                d.SourceName.Contains("Audius") ||
                                d.SourceName.Contains("MusicBrainz") ||
                                d.SourceName.Contains("Internet Archive")
                            ))
                .ToListAsync(ct);

            if (staleAppleOrRemoved.Count > 0)
            {
                var staleIds = staleAppleOrRemoved.Select(s => s.Id).ToList();
                var staleJobs = await _context.ImportJobs
                    .Where(j => j.DiscoveredSongId.HasValue && staleIds.Contains(j.DiscoveredSongId.Value))
                    .ToListAsync(ct);
                foreach (var j in staleJobs) j.DiscoveredSongId = null;

                _context.DiscoveredSongs.RemoveRange(staleAppleOrRemoved);
                changed = true;
            }

            if (changed)
            {
                await _context.SaveChangesAsync(ct);
            }
        }

        public async Task<DiscoveryExecutionSummary> DiscoverAndStoreAsync(
            DiscoveryQuery query,
            string adminIdentity,
            CancellationToken ct = default)
        {
            await EnsureDefaultProvidersSeededAsync(ct);

            var page = Math.Max(1, query.Page);
            var pageSize = Math.Clamp(query.PageSize > 0 ? query.PageSize : query.Limit, 1, 50);

            var summary = new DiscoveryExecutionSummary
            {
                Page = page,
                PageSize = pageSize
            };

            if (Uri.TryCreate(query.Query?.Trim(), UriKind.Absolute, out var queryUri) &&
                (queryUri.Scheme == Uri.UriSchemeHttp || queryUri.Scheme == Uri.UriSchemeHttps))
            {
                var (hasSlug, slugTitle, slugYear, slugGenre) = DiscoveryQueryHelper.ParseMetadataFromUrlSlug(queryUri);
                if (hasSlug)
                {
                    var refConfig = await _context.MusicProviderConfigs
                        .FirstOrDefaultAsync(p => p.IsEnabled && p.IsDiscoveryAllowed, ct);

                    var slugItem = new DiscoveredMetadataItem
                    {
                        ExternalSourceId = queryUri.ToString(),
                        SourceName = queryUri.Host.Contains("masstamilan", StringComparison.OrdinalIgnoreCase)
                            ? "MassTamilan (Metadata Reference)"
                            : $"Reference URL ({queryUri.Host})",
                        SourceUrl = queryUri.ToString(),
                        Title = slugTitle,
                        MovieName = slugTitle,
                        AlbumName = slugTitle,
                        Singer = query.Singer ?? string.Empty,
                        MusicDirector = query.MusicDirector ?? string.Empty,
                        Language = query.Language ?? "Tamil",
                        ReleaseYear = slugYear,
                        Genre = slugGenre,
                        ProviderStreamingUrl = queryUri.ToString(),
                        IsDistributionAuthorized = false,
                        IsDownloadPermitted = false,
                        LicenseStatus = "MetadataAndStreamOnly",
                        LicenseReference = "Staged from unique song URL slug; attach licensed audio file to import."
                    };

                    var staged = await UpsertDiscoveredItemAsync(refConfig, slugItem, summary, adminIdentity, ct);
                    staged.Status = ImportSongStatus.MetadataRetrieved;
                    await _context.SaveChangesAsync(ct);

                    summary.TotalPages = 1;
                    summary.Songs = new List<DiscoveredSong> { staged };
                    summary.ProviderMessages.Add($"Staged '{slugTitle}'{(slugYear.HasValue ? $" ({slugYear})" : "")} from unique URL slug ({queryUri.Host}). Click 'Attach Audio' to supply a licensed audio file.");
                    return summary;
                }
            }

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

            var allDiscoveredForQuery = new List<DiscoveredSong>();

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
                    var entity = await UpsertDiscoveredItemAsync(config, item, summary, adminIdentity, ct);
                    allDiscoveredForQuery.Add(entity);
                }
            }

            await _context.SaveChangesAsync(ct);

            summary.TotalPages = Math.Max(1, (int)Math.Ceiling(allDiscoveredForQuery.Count / (double)pageSize));
            summary.Songs = allDiscoveredForQuery
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return summary;
        }

        public async Task<AlbumDiscoveryResponse> DiscoverAlbumsAsync(DiscoveryQuery query, CancellationToken ct = default)
        {
            await EnsureDefaultProvidersSeededAsync(ct);

            var rawQuery = DiscoveryQueryHelper.BuildEffectiveSearchTerm(new DiscoveryQuery
            {
                Query = query.Query,
                Title = query.Title,
                Artist = query.Artist,
                Singer = query.Singer,
                MovieName = query.MovieName,
                Album = query.Album,
                MusicDirector = query.MusicDirector,
                Language = query.Language
            }, string.Empty);

            var (normalized, hints) = DiscoveryQueryHelper.NormalizeQuery(query.Query ?? rawQuery);
            var effectiveQuery = string.IsNullOrWhiteSpace(normalized) ? rawQuery : normalized;

            var response = new AlbumDiscoveryResponse
            {
                OriginalQuery = query.Query ?? rawQuery,
                NormalizedQuery = effectiveQuery,
                DetectedSourceHints = hints,
                BrowserReferenceLinks = DiscoveryQueryHelper.BuildBrowserReferenceLinks(effectiveQuery, hints)
            };

            var cleanedQuery = new DiscoveryQuery
            {
                Query = effectiveQuery,
                MovieName = query.MovieName,
                Album = query.Album,
                Artist = query.Artist,
                Singer = query.Singer,
                MusicDirector = query.MusicDirector,
                ReleaseYear = query.ReleaseYear,
                Language = query.Language,
                Page = 1,
                PageSize = 15,
                Limit = 15
            };

            var configs = await _context.MusicProviderConfigs
                .Where(p => p.IsEnabled && p.IsDiscoveryAllowed)
                .OrderBy(p => p.Priority)
                .ToListAsync(ct);

            var albums = new List<AlbumDiscoveryItem>();

            foreach (var cfg in configs)
            {
                var adapter = _providers.FirstOrDefault(p => p.CanHandle(cfg));
                if (adapter == null) continue;

                try
                {
                    var batch = await adapter.DiscoverAsync(cfg, cleanedQuery, ct);
                    if (!string.IsNullOrWhiteSpace(batch.Message))
                        response.ProviderMessages.Add(batch.Message);

                    foreach (var item in batch.Items)
                    {
                        var albName = !string.IsNullOrWhiteSpace(item.AlbumName) ? item.AlbumName : item.Title;
                        albums.Add(new AlbumDiscoveryItem
                        {
                            AlbumKey = item.ExternalSourceId ?? $"{cfg.ProviderKey}:{albName}",
                            ProviderKey = cfg.ProviderKey,
                            SourceName = cfg.Name,
                            SourceUrl = item.SourceUrl ?? cfg.BaseUrl,
                            Title = albName,
                            Artist = !string.IsNullOrWhiteSpace(item.MusicDirector) ? item.MusicDirector : item.Singer,
                            ReleaseYear = item.ReleaseYear,
                            TrackCount = 0,
                            Genre = item.Genre,
                            ArtworkUrl = item.ArtworkUrl,
                            Language = item.Language,
                            CanLoadTracksDirectly = true,
                            IsDownloadPermitted = false,
                            LicenseStatus = item.LicenseStatus
                        });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Album search failed for {Provider}", cfg.Name);
                    response.ProviderMessages.Add($"{cfg.Name} album search failed: {ex.Message}");
                }
            }

            response.Albums = albums
                .GroupBy(a => $"{a.SourceName}|{a.Title.Trim().ToLowerInvariant()}|{a.ReleaseYear}")
                .Select(g => g.First())
                .Take(24)
                .ToList();

            return response;
        }

        public async Task<DiscoveryExecutionSummary> LoadAlbumTracksAsync(
            LoadAlbumTracksRequest request,
            string adminIdentity,
            CancellationToken ct = default)
        {
            await EnsureDefaultProvidersSeededAsync(ct);

            var summary = new DiscoveryExecutionSummary { Page = 1, PageSize = 50 };
            var albumTerm = (request.AlbumTitle ?? request.AlbumKey).Trim();

            var matching = await _context.DiscoveredSongs
                .Where(d => d.AlbumName.Contains(albumTerm) ||
                            d.MovieName.Contains(albumTerm) ||
                            (d.ExternalSourceId != null && d.ExternalSourceId == request.AlbumKey))
                .OrderBy(d => d.Title)
                .Take(50)
                .ToListAsync(ct);

            summary.Songs = matching;
            summary.TotalDiscovered = matching.Count;
            summary.TotalPages = 1;
            summary.ProviderMessages.Add($"Loaded {matching.Count} stored track(s) matching '{albumTerm}'.");
            return summary;
        }

        private async Task<DiscoveredSong> UpsertDiscoveredItemAsync(
            MusicProviderConfig? config,
            DiscoveredMetadataItem item,
            DiscoveryExecutionSummary summary,
            string adminIdentity,
            CancellationToken ct)
        {
            summary.TotalDiscovered++;

            var existingDiscovered = await _context.DiscoveredSongs
                .FirstOrDefaultAsync(d =>
                    (item.ExternalSourceId != null && d.SourceName == item.SourceName && d.ExternalSourceId == item.ExternalSourceId) ||
                    (d.Title == item.Title && d.MovieName == item.MovieName && d.Singer == item.Singer), ct);

            var dupCheck = await _duplicateDetection.CheckCatalogDuplicateAsync(
                item.Title,
                !string.IsNullOrWhiteSpace(item.Singer) ? item.Singer : item.MusicDirector,
                !string.IsNullOrWhiteSpace(item.MovieName) ? item.MovieName : item.AlbumName,
                null,
                item.EstimatedDuration,
                null,
                ct);

            if (dupCheck.IsDuplicate)
                summary.AlreadyInCatalogDuplicates++;

            if (existingDiscovered == null)
            {
                existingDiscovered = new DiscoveredSong
                {
                    Id = Guid.NewGuid(),
                    ProviderConfigId = config?.Id,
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
                    ProviderStreamingUrl = item.ProviderStreamingUrl,
                    PlaybackType = string.IsNullOrWhiteSpace(item.PlaybackType) ? "R2Audio" : item.PlaybackType,
                    ExternalVideoId = item.ExternalVideoId,
                    IsEmbedPublishPermitted = item.IsEmbedPublishPermitted,
                    AudioFormat = item.AudioFormat,
                    EstimatedDuration = item.EstimatedDuration,
                    IsDistributionAuthorized = item.IsDistributionAuthorized,
                    IsDownloadPermitted = item.IsDownloadPermitted || (item.IsDistributionAuthorized && !string.IsNullOrWhiteSpace(item.AuthorizedAudioSourceUrl)),
                    LicenseStatus = item.LicenseStatus,
                    LicenseReference = item.LicenseReference,
                    IsDuplicate = dupCheck.IsDuplicate,
                    DuplicateSongId = dupCheck.ExistingSongId,
                    DuplicateReason = dupCheck.Reason,
                    DiscoveredByAdmin = adminIdentity,
                    DiscoveredAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _metadataEnrichment.OrganizeAndValidate(existingDiscovered);
                existingDiscovered.Status = DetermineInitialStatus(existingDiscovered);

                if (!string.IsNullOrEmpty(existingDiscovered.ValidationErrors))
                    summary.ValidationFailed++;

                _context.DiscoveredSongs.Add(existingDiscovered);
                summary.NewlySaved++;

                _context.LicenseRecords.Add(new LicenseRecord
                {
                    Id = Guid.NewGuid(),
                    DiscoveredSongId = existingDiscovered.Id,
                    ProviderName = existingDiscovered.SourceName,
                    LicenseType = existingDiscovered.IsDownloadPermitted
                        ? "LicensedDistribution"
                        : existingDiscovered.IsEmbedPublishPermitted
                            ? (existingDiscovered.PlaybackType == "ExternalStream" ? "OfficialExternalStream" : "YouTubeOfficialEmbed")
                            : "MetadataAndStreamOnly",
                    LicenseReference = existingDiscovered.LicenseReference,
                    AuthorizedDownloadUrl = existingDiscovered.AuthorizedAudioSourceUrl,
                    ProviderStreamingUrl = existingDiscovered.ProviderStreamingUrl,
                    IsDownloadPermitted = existingDiscovered.IsDownloadPermitted,
                    IsRedistributionPermitted = existingDiscovered.IsDistributionAuthorized && existingDiscovered.IsDownloadPermitted,
                    VerifiedByAdmin = existingDiscovered.IsDistributionAuthorized ? adminIdentity : null,
                    VerifiedAt = existingDiscovered.IsDistributionAuthorized ? DateTime.UtcNow : null,
                    Notes = existingDiscovered.IsDownloadPermitted
                        ? "Authorized download permitted by provider."
                        : existingDiscovered.IsEmbedPublishPermitted
                            ? "Full playback via official provider stream or embed (no audio download)."
                            : "Download/redistribution not permitted; streaming/provider link stored."
                });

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
                        : "Discovered, metadata organized, and license evaluated."
                });
            }
            else
            {
                existingDiscovered.IsDuplicate = dupCheck.IsDuplicate;
                existingDiscovered.DuplicateSongId = dupCheck.ExistingSongId;
                existingDiscovered.DuplicateReason = dupCheck.Reason;
                if (string.IsNullOrWhiteSpace(existingDiscovered.ProviderStreamingUrl))
                    existingDiscovered.ProviderStreamingUrl = item.ProviderStreamingUrl;
                if (string.IsNullOrWhiteSpace(existingDiscovered.ArtworkUrl))
                    existingDiscovered.ArtworkUrl = item.ArtworkUrl;
                _metadataEnrichment.OrganizeAndValidate(existingDiscovered);
                existingDiscovered.UpdatedAt = DateTime.UtcNow;
            }

            if ((existingDiscovered.IsDistributionAuthorized && existingDiscovered.IsDownloadPermitted) || existingDiscovered.IsEmbedPublishPermitted)
                summary.AuthorizedForImport++;
            else if (!string.IsNullOrWhiteSpace(existingDiscovered.ProviderStreamingUrl))
                summary.StreamOnlyCount++;
            else
                summary.PendingRightsVerification++;

            return existingDiscovered;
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
                IsDownloadPermitted = hasAuthorizedSource,
                LicenseStatus = hasAuthorizedSource ? "Authorized" : "AwaitingLicenseValidation",
                LicenseReference = request.LicenseReference.Trim(),
                IsDuplicate = dupCheck.IsDuplicate,
                DuplicateSongId = dupCheck.ExistingSongId,
                DuplicateReason = dupCheck.Reason,
                DiscoveredByAdmin = adminIdentity,
                DiscoveredAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _metadataEnrichment.OrganizeAndValidate(entity);
            entity.Status = hasAuthorizedSource ? ImportSongStatus.AudioAvailable : ImportSongStatus.AwaitingLicenseValidation;

            _context.DiscoveredSongs.Add(entity);
            _context.LicenseRecords.Add(new LicenseRecord
            {
                Id = Guid.NewGuid(),
                DiscoveredSongId = entity.Id,
                ProviderName = entity.SourceName,
                LicenseType = hasAuthorizedSource ? "OwnerOrAdminSuppliedLicense" : "AwaitingValidation",
                LicenseReference = entity.LicenseReference,
                AuthorizedDownloadUrl = entity.AuthorizedAudioSourceUrl,
                IsDownloadPermitted = hasAuthorizedSource,
                IsRedistributionPermitted = hasAuthorizedSource,
                VerifiedByAdmin = hasAuthorizedSource ? adminIdentity : null,
                VerifiedAt = hasAuthorizedSource ? DateTime.UtcNow : null
            });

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
                    : "Registered track awaiting license validation."
            });

            await _context.SaveChangesAsync(ct);
            return entity;
        }

        private static ImportSongStatus DetermineInitialStatus(DiscoveredSong song)
        {
            if (!string.IsNullOrEmpty(song.ValidationErrors))
                return ImportSongStatus.Discovered;

            if (song.IsEmbedPublishPermitted &&
                (!string.IsNullOrWhiteSpace(song.ExternalVideoId) || !string.IsNullOrWhiteSpace(song.ProviderStreamingUrl)))
                return ImportSongStatus.AudioAvailable;

            if (!song.IsDistributionAuthorized || !song.IsDownloadPermitted || string.IsNullOrWhiteSpace(song.AuthorizedAudioSourceUrl))
                return ImportSongStatus.AwaitingLicenseValidation;

            return ImportSongStatus.AudioAvailable;
        }
    }
}
