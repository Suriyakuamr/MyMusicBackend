using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MusicPlatform.API.Models;
using MusicPlatform.API.Models.Dtos;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Providers
{
    /// <summary>
    /// Reads authorized licensed distribution catalogs and audio files from a configured
    /// local staging directory (MusicImport:AuthorizedStagingPath or AUTHORIZED_AUDIO_DIR)
    /// and retrieves authorized audio streams from licensed HTTPS partner APIs.
    /// </summary>
    public class LocalAuthorizedCatalogProvider : IMusicDiscoveryProvider, IAuthorizedAudioProvider
    {
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _env;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<LocalAuthorizedCatalogProvider> _logger;

        public LocalAuthorizedCatalogProvider(
            IConfiguration configuration,
            IWebHostEnvironment env,
            IHttpClientFactory httpClientFactory,
            ILogger<LocalAuthorizedCatalogProvider> logger)
        {
            _configuration = configuration;
            _env = env;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public string GetStagingRootPath()
        {
            var configured = Environment.GetEnvironmentVariable("AUTHORIZED_AUDIO_DIR")
                ?? _configuration["MusicImport:AuthorizedStagingPath"];

            if (!string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(configured);

            return Path.GetFullPath(Path.Combine(_env.ContentRootPath, "App_Data", "AuthorizedCatalog"));
        }

        public bool CanHandle(MusicProviderConfig config)
        {
            return config.ProviderType == MusicProviderType.LocalAuthorizedStaging;
        }

        public bool CanHandle(MusicProviderConfig? config, DiscoveredSong song)
        {
            return song.IsDistributionAuthorized && !string.IsNullOrWhiteSpace(song.AuthorizedAudioSourceUrl);
        }

        public async Task<DiscoveryBatchResult> DiscoverAsync(MusicProviderConfig config, DiscoveryQuery query, CancellationToken ct)
        {
            var result = new DiscoveryBatchResult
            {
                ProviderName = config.Name,
                Success = false
            };

            if (!config.IsEnabled || !config.IsDiscoveryAllowed)
            {
                result.Message = $"{config.Name} is disabled.";
                return result;
            }

            var rootPath = GetStagingRootPath();
            var catalogPath = Path.Combine(rootPath, "catalog.json");

            if (!File.Exists(catalogPath))
            {
                result.Success = true;
                result.Message = $"{config.Name}: No local authorized catalog manifest found at '{catalogPath}'. Place licensed tracks and catalog.json there or register authorized songs via the Admin panel.";
                return result;
            }

            try
            {
                var json = await File.ReadAllTextAsync(catalogPath, ct);
                var entries = JsonSerializer.Deserialize<List<LocalCatalogEntry>>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                }) ?? new List<LocalCatalogEntry>();

                foreach (var entry in entries)
                {
                    if (result.Items.Count >= query.Limit) break;
                    if (string.IsNullOrWhiteSpace(entry.Title)) continue;

                    if (query.ReleaseYear.HasValue && entry.ReleaseYear.HasValue && entry.ReleaseYear != query.ReleaseYear)
                        continue;

                    if (!string.IsNullOrWhiteSpace(query.MovieName) &&
                        !(entry.MovieName ?? entry.AlbumName ?? "").Contains(query.MovieName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrWhiteSpace(query.Singer) &&
                        !(entry.Singer ?? "").Contains(query.Singer, StringComparison.OrdinalIgnoreCase) &&
                        !(entry.MusicDirector ?? "").Contains(query.Singer, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrWhiteSpace(query.Query))
                    {
                        var q = query.Query.Trim();
                        bool isGeneric = q.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
                                         q.Equals("tamil", StringComparison.OrdinalIgnoreCase);
                        if (!isGeneric &&
                            !entry.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !(entry.MovieName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !(entry.Singer ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !(entry.MusicDirector ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    bool hasLicense = config.IsAudioDownloadAuthorized &&
                                      entry.IsDistributionAuthorized &&
                                      !string.IsNullOrWhiteSpace(entry.FileName);

                    result.Items.Add(new DiscoveredMetadataItem
                    {
                        ExternalSourceId = entry.Id ?? $"{entry.Title}|{entry.MovieName}|{entry.Singer}",
                        SourceName = config.Name,
                        SourceUrl = "local://authorized-catalog",
                        Title = entry.Title,
                        MovieName = entry.MovieName ?? entry.AlbumName ?? string.Empty,
                        AlbumName = entry.AlbumName ?? entry.MovieName ?? string.Empty,
                        Singer = entry.Singer ?? "Unknown Singer",
                        MusicDirector = entry.MusicDirector ?? entry.Singer ?? "Unknown Composer",
                        Lyricist = entry.Lyricist,
                        Language = entry.Language ?? "Tamil",
                        ReleaseYear = entry.ReleaseYear ?? DateTime.UtcNow.Year,
                        ReleaseDate = entry.ReleaseDate,
                        Genre = entry.Genre ?? "Tamil",
                        ArtworkUrl = entry.ArtworkFileName != null ? $"local://{entry.ArtworkFileName}" : entry.ArtworkUrl,
                        AuthorizedAudioSourceUrl = hasLicense ? $"local://{entry.FileName}" : null,
                        AudioFormat = Path.GetExtension(entry.FileName ?? ".mp3").TrimStart('.').ToLowerInvariant(),
                        EstimatedDuration = entry.Duration,
                        IsDistributionAuthorized = hasLicense,
                        LicenseStatus = hasLicense ? "Authorized" : "RightsVerificationPending",
                        LicenseReference = entry.LicenseReference ?? config.WrittenAuthorizationRef
                    });
                }

                result.Success = true;
                result.Message = $"Discovered {result.Items.Count} track(s) from {config.Name}.";
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading local authorized catalog at {Path}", catalogPath);
                result.Message = $"Error reading local authorized catalog: {ex.Message}";
                return result;
            }
        }

        public async Task<AuthorizedAudioResult> FetchAuthorizedAudioAsync(MusicProviderConfig? config, DiscoveredSong song, CancellationToken ct)
        {
            if (!song.IsDistributionAuthorized || string.IsNullOrWhiteSpace(song.AuthorizedAudioSourceUrl))
            {
                return new AuthorizedAudioResult
                {
                    Success = false,
                    ErrorMessage = "Distribution authorization is not verified or no authorized audio source URL is assigned."
                };
            }

            if (config != null && !config.IsAudioDownloadAuthorized)
            {
                return new AuthorizedAudioResult
                {
                    Success = false,
                    ErrorMessage = $"Provider '{config.Name}' is not authorized for audio downloads."
                };
            }

            var source = song.AuthorizedAudioSourceUrl.Trim();

            // 1. Local authorized staging file
            if (source.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
            {
                var relativeName = source.Substring("local://".Length).TrimStart('/', '\\');
                var rootPath = GetStagingRootPath();
                var fullPath = Path.GetFullPath(Path.Combine(rootPath, relativeName));

                // Prevent path traversal
                if (!fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
                {
                    return new AuthorizedAudioResult { Success = false, ErrorMessage = "Invalid local staging file path." };
                }

                if (!File.Exists(fullPath))
                {
                    return new AuthorizedAudioResult { Success = false, ErrorMessage = $"Authorized audio file not found at staging path: {relativeName}" };
                }

                var memory = new MemoryStream();
                await using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await fs.CopyToAsync(memory, ct);
                }
                memory.Position = 0;

                var ext = Path.GetExtension(fullPath).ToLowerInvariant();
                return new AuthorizedAudioResult
                {
                    Success = true,
                    AudioStream = memory,
                    FileName = Path.GetFileName(fullPath),
                    ContentType = MapContentType(ext),
                    FileSize = memory.Length
                };
            }

            // 2. Authorized HTTPS licensed provider API download
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return new AuthorizedAudioResult { Success = false, ErrorMessage = "Invalid authorized audio URL scheme." };
            }

            try
            {
                var client = _httpClientFactory.CreateClient("AuthorizedAudioClient");
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);

                if (config != null && !string.IsNullOrWhiteSpace(config.CredentialEnvVarName))
                {
                    var credential = Environment.GetEnvironmentVariable(config.CredentialEnvVarName);
                    if (!string.IsNullOrWhiteSpace(credential) && !string.IsNullOrWhiteSpace(config.AuthHeaderName))
                    {
                        if (config.AuthHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                        else
                            req.Headers.TryAddWithoutValidation(config.AuthHeaderName, credential);
                    }
                }

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return new AuthorizedAudioResult
                    {
                        Success = false,
                        ErrorMessage = $"Authorized provider returned HTTP {(int)resp.StatusCode}."
                    };
                }

                var maxBytes = _configuration.GetValue<long?>("MusicImport:MaxAudioFileBytes") ?? (100L * 1024 * 1024);
                if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
                {
                    return new AuthorizedAudioResult
                    {
                        Success = false,
                        ErrorMessage = $"File exceeds max allowed size ({maxBytes / (1024 * 1024)} MB)."
                    };
                }

                var memory = new MemoryStream();
                await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                    {
                        if (memory.Length + read > maxBytes)
                        {
                            memory.Dispose();
                            return new AuthorizedAudioResult
                            {
                                Success = false,
                                ErrorMessage = $"Audio stream exceeded max allowed size ({maxBytes / (1024 * 1024)} MB)."
                            };
                        }
                        await memory.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                }
                memory.Position = 0;

                var contentType = resp.Content.Headers.ContentType?.MediaType ?? MapContentType($".{song.AudioFormat ?? "mp3"}");
                var safeTitle = string.Concat(song.Title.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
                if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = song.Id.ToString("N");
                var ext = MapExtension(contentType, song.AudioFormat);

                return new AuthorizedAudioResult
                {
                    Success = true,
                    AudioStream = memory,
                    FileName = $"{safeTitle}{ext}",
                    ContentType = contentType,
                    FileSize = memory.Length
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error downloading authorized audio for song {SongId}", song.Id);
                return new AuthorizedAudioResult { Success = false, ErrorMessage = $"Provider download error: {ex.Message}" };
            }
        }

        private static string MapContentType(string ext) => ext switch
        {
            ".flac" => "audio/flac",
            ".wav" => "audio/wav",
            ".m4a" => "audio/mp4",
            ".ogg" => "audio/ogg",
            _ => "audio/mpeg"
        };

        private static string MapExtension(string contentType, string? fallbackFormat)
        {
            if (contentType.Contains("flac", StringComparison.OrdinalIgnoreCase)) return ".flac";
            if (contentType.Contains("wav", StringComparison.OrdinalIgnoreCase)) return ".wav";
            if (contentType.Contains("ogg", StringComparison.OrdinalIgnoreCase)) return ".ogg";
            if (contentType.Contains("mp4", StringComparison.OrdinalIgnoreCase) || contentType.Contains("aac", StringComparison.OrdinalIgnoreCase)) return ".m4a";
            if (!string.IsNullOrWhiteSpace(fallbackFormat))
            {
                var clean = fallbackFormat.Trim().TrimStart('.').ToLowerInvariant();
                if (clean is "mp3" or "flac" or "wav") return $".{clean}";
            }
            return ".mp3";
        }

        public class LocalCatalogEntry
        {
            public string? Id { get; set; }
            public string Title { get; set; } = string.Empty;
            public string? MovieName { get; set; }
            public string? AlbumName { get; set; }
            public string? Singer { get; set; }
            public string? MusicDirector { get; set; }
            public string? Lyricist { get; set; }
            public string? Language { get; set; }
            public int? ReleaseYear { get; set; }
            public DateTime? ReleaseDate { get; set; }
            public string? Genre { get; set; }
            public string? ArtworkUrl { get; set; }
            public string? ArtworkFileName { get; set; }
            public string? FileName { get; set; }
            public double? Duration { get; set; }
            public bool IsDistributionAuthorized { get; set; }
            public string? LicenseReference { get; set; }
        }
    }
}
