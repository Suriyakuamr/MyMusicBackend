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
            var existingKeys = await _context.MusicProviderConfigs
                .Select(p => p.ProviderKey)
                .ToListAsync(ct);

            var defaults = new List<MusicProviderConfig>
            {
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "Audius Open Music (Zero-Key Full Stream)",
                    ProviderKey = "audius-open-api",
                    ProviderType = MusicProviderType.LicensedDiscoveryAndAudio,
                    BaseUrl = "https://api.audius.co",
                    ApiEndpoint = "/v1/tracks/search",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = false,
                    WrittenAuthorizationRef = "Audius Public Streaming API",
                    LicenseNotes = "Official zero-key public music streaming API. Plays full tracks directly via api.audius.co stream endpoints.",
                    Priority = 1
                },
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "YouTube Official Music (Free Tier IFrame)",
                    ProviderKey = "youtube-official-api",
                    ProviderType = MusicProviderType.YouTubeOfficialApi,
                    BaseUrl = "https://www.googleapis.com/youtube/v3",
                    ApiEndpoint = "/search",
                    CredentialEnvVarName = "YOUTUBE_API_KEY",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = false,
                    WrittenAuthorizationRef = "YouTube Data API v3 + Official IFrame Player API",
                    LicenseNotes = "Free tier (10,000 units/day). Searches official embeddable music videos and plays full songs via YouTube IFrame Player without downloading audio.",
                    Priority = 1
                },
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
                    Name = "Internet Archive (Open-Licensed Audio)",
                    ProviderKey = "internet-archive-open-audio",
                    ProviderType = MusicProviderType.LicensedDiscoveryAndAudio,
                    BaseUrl = "https://archive.org",
                    ApiEndpoint = "/advancedsearch.php",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = true,
                    RequiresWrittenAuthorization = false,
                    WrittenAuthorizationRef = "Creative Commons BY/BY-SA & Public Domain",
                    LicenseNotes = "Official Internet Archive audio strictly filtered to Public Domain and Creative Commons BY / BY-SA / CC0 licenses.",
                    Priority = 2
                },
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "iTunes Official Music Catalog",
                    ProviderKey = "itunes-official-api",
                    ProviderType = MusicProviderType.OfficialMetadataAndStreamOnly,
                    BaseUrl = "https://itunes.apple.com",
                    ApiEndpoint = "/search",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = false,
                    LicenseNotes = "Official Apple iTunes metadata and streaming/preview links. Audio download is disabled unless admin supplies a licensed audio file.",
                    Priority = 4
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
                    IsEnabled = false,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = true,
                    RequiresWrittenAuthorization = false,
                    LicenseNotes = "Creative Commons / Licensed API distribution. Set JAMENDO_CLIENT_ID environment variable and enable provider.",
                    Priority = 3
                },
                new MusicProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Name = "MusicBrainz Open Encyclopedia",
                    ProviderKey = "musicbrainz-open-api",
                    ProviderType = MusicProviderType.OfficialMetadataAndStreamOnly,
                    BaseUrl = "https://musicbrainz.org",
                    ApiEndpoint = "/ws/2/release/",
                    IsEnabled = true,
                    IsDiscoveryAllowed = true,
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = false,
                    LicenseNotes = "Open CC0 album & track metadata from MusicBrainz + Cover Art Archive. Audio upload/license supplied by admin.",
                    Priority = 4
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
                    IsAudioDownloadAuthorized = false,
                    RequiresWrittenAuthorization = true,
                    WrittenAuthorizationRef = null,
                    LicenseNotes = "Public metadata reference only subject to terms and written authorization. Audio link extraction and downloads are strictly disabled.",
                    Priority = 5
                }
            };

            bool added = false;
            foreach (var def in defaults)
            {
                if (!existingKeys.Contains(def.ProviderKey))
                {
                    _context.MusicProviderConfigs.Add(def);
                    added = true;
                }
            }

            if (added)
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
                .ToListAsync(ct);

            var albums = new List<AlbumDiscoveryItem>();

            var itunesProvider = _providers.OfType<ITunesSearchDiscoveryProvider>().FirstOrDefault();
            var itunesConfig = configs.FirstOrDefault(c => c.ProviderKey.Contains("itunes", StringComparison.OrdinalIgnoreCase));
            if (itunesProvider != null && itunesConfig != null)
            {
                try
                {
                    var found = await itunesProvider.DiscoverAlbumsAsync(itunesConfig, cleanedQuery, ct);
                    albums.AddRange(found);
                    response.ProviderMessages.Add($"iTunes: found {found.Count} matching album(s).");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Album search failed for iTunes");
                    response.ProviderMessages.Add($"iTunes album search failed: {ex.Message}");
                }
            }

            var mbProvider = _providers.OfType<MusicBrainzDiscoveryProvider>().FirstOrDefault();
            var mbConfig = configs.FirstOrDefault(c => c.ProviderKey.Contains("musicbrainz", StringComparison.OrdinalIgnoreCase));
            if (mbProvider != null && mbConfig != null)
            {
                try
                {
                    var found = await mbProvider.DiscoverAlbumsAsync(mbConfig, cleanedQuery, ct);
                    albums.AddRange(found);
                    response.ProviderMessages.Add($"MusicBrainz: found {found.Count} matching release(s).");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Album search failed for MusicBrainz");
                    response.ProviderMessages.Add($"MusicBrainz album search failed: {ex.Message}");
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
            var items = new List<DiscoveredMetadataItem>();
            MusicProviderConfig? sourceConfig = null;

            if (request.AlbumKey.StartsWith("itunes:", StringComparison.OrdinalIgnoreCase))
            {
                var itunesProvider = _providers.OfType<ITunesSearchDiscoveryProvider>().FirstOrDefault();
                sourceConfig = await _context.MusicProviderConfigs
                    .FirstOrDefaultAsync(c => c.ProviderKey.Contains("itunes"), ct);
                if (itunesProvider != null)
                {
                    items = await itunesProvider.GetAlbumTracksAsync(request.AlbumKey, request.Language ?? "Tamil", ct);
                    summary.ProviderMessages.Add($"Loaded {items.Count} track(s) from iTunes album lookup.");
                }
            }
            else if (request.AlbumKey.StartsWith("mb:", StringComparison.OrdinalIgnoreCase))
            {
                var mbProvider = _providers.OfType<MusicBrainzDiscoveryProvider>().FirstOrDefault();
                sourceConfig = await _context.MusicProviderConfigs
                    .FirstOrDefaultAsync(c => c.ProviderKey.Contains("musicbrainz"), ct);
                if (mbProvider != null)
                {
                    items = await mbProvider.GetReleaseTracksAsync(request.AlbumKey, request.Language ?? "Tamil", ct);
                    summary.ProviderMessages.Add($"Loaded {items.Count} track(s) from MusicBrainz release lookup.");
                }
            }

            var dummyConfig = sourceConfig ?? new MusicProviderConfig
            {
                Id = Guid.Empty,
                Name = items.FirstOrDefault()?.SourceName ?? "Album Discovery"
            };

            foreach (var item in items)
            {
                var entity = await UpsertDiscoveredItemAsync(
                    sourceConfig != null ? dummyConfig : null,
                    item,
                    summary,
                    adminIdentity,
                    ct);
                summary.Songs.Add(entity);
            }

            await _context.SaveChangesAsync(ct);
            summary.TotalDiscovered = summary.Songs.Count;
            summary.TotalPages = 1;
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
