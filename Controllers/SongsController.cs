using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace MusicPlatform.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class SongsController : ControllerBase
    {
        private readonly MusicDbContext _context;
        private readonly IR2StorageService _storageService;
        private readonly IMemoryCache _cache;

        private static readonly string AllSongsCacheKey = "songs_list_all";
        private static string SongMetadataCacheKey(Guid id) => $"song_metadata_{id}";
        private static string SongAudioBytesCacheKey(Guid id) => $"song_audio_bytes_{id}";
        private static string SongAudioTypeCacheKey(Guid id) => $"song_audio_type_{id}";

        public SongsController(MusicDbContext context, IR2StorageService storageService, IMemoryCache cache)
        {
            _context = context;
            _storageService = storageService;
            _cache = cache;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            if (!_cache.TryGetValue(AllSongsCacheKey, out List<Song>? songs))
            {
                songs = await _context.Songs
                    .OrderByDescending(s => s.CreatedAt)
                    .ToListAsync();

                var cacheEntryOptions = new MemoryCacheEntryOptions()
                    .SetSlidingExpiration(TimeSpan.FromMinutes(15));

                _cache.Set(AllSongsCacheKey, songs, cacheEntryOptions);
            }

            return Ok(songs);
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(Guid id)
        {
            var cacheKey = SongMetadataCacheKey(id);
            if (!_cache.TryGetValue(cacheKey, out Song? song))
            {
                song = await _context.Songs.FindAsync(id);
                if (song == null)
                {
                    return NotFound();
                }

                var cacheEntryOptions = new MemoryCacheEntryOptions()
                    .SetSlidingExpiration(TimeSpan.FromMinutes(30));

                _cache.Set(cacheKey, song, cacheEntryOptions);
            }

            return Ok(song);
        }

        [HttpPost]
        [DisableRequestSizeLimit] // Allow large files
        public async Task<IActionResult> Upload([FromForm] string title, [FromForm] string artist, [FromForm] string? album, [FromForm] double? duration, [FromForm] string? artworkUri, IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest("No audio file provided.");
            }

            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
            {
                return BadRequest("Title and Artist are required fields.");
            }

            try
            {
                // Upload file to R2 storage
                using var stream = file.OpenReadStream();
                var fileKey = await _storageService.UploadFileAsync(stream, file.FileName, file.ContentType);

                // Create Song database record
                var song = new Song
                {
                    Id = Guid.NewGuid(),
                    Title = title,
                    Artist = artist,
                    Album = album ?? string.Empty,
                    FileKey = fileKey,
                    ContentType = file.ContentType,
                    Duration = duration ?? 0,
                    FileSize = file.Length,
                    ArtworkUri = artworkUri,
                    CreatedAt = DateTime.UtcNow
                };

                _context.Songs.Add(song);
                await _context.SaveChangesAsync();

                // Evict list cache
                _cache.Remove(AllSongsCacheKey);

                return CreatedAtAction(nameof(GetById), new { id = song.Id }, song);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }

        [HttpGet("{id}/stream")]
        public async Task<IActionResult> Stream(Guid id)
        {
            var audioBytesKey = SongAudioBytesCacheKey(id);
            var audioTypeKey = SongAudioTypeCacheKey(id);

            if (_cache.TryGetValue(audioBytesKey, out byte[]? cachedBytes) && 
                _cache.TryGetValue(audioTypeKey, out string? cachedType))
            {
                var cachedStream = new MemoryStream(cachedBytes!);
                return File(cachedStream, cachedType!, enableRangeProcessing: true);
            }

            // Retrieve song metadata (from cache if possible)
            var metadataKey = SongMetadataCacheKey(id);
            if (!_cache.TryGetValue(metadataKey, out Song? song))
            {
                song = await _context.Songs.FindAsync(id);
                if (song == null)
                {
                    return NotFound();
                }
                _cache.Set(metadataKey, song, TimeSpan.FromMinutes(30));
            }

            try
            {
                var (stream, contentType, contentLength) = await _storageService.GetFileStreamAsync(song!.FileKey);
                
                // Copy S3 network stream to MemoryStream to make it seekable.
                var memoryStream = new MemoryStream();
                using (stream)
                {
                    await stream.CopyToAsync(memoryStream);
                }
                var audioBytes = memoryStream.ToArray();
                memoryStream.Position = 0;

                // Cache audio bytes and content type
                var cacheEntryOptions = new MemoryCacheEntryOptions()
                    .SetAbsoluteExpiration(TimeSpan.FromHours(2));

                _cache.Set(audioBytesKey, audioBytes, cacheEntryOptions);
                _cache.Set(audioTypeKey, contentType, cacheEntryOptions);

                return File(memoryStream, contentType, enableRangeProcessing: true);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Error streaming audio: {ex.Message}");
            }
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            var song = await _context.Songs.FindAsync(id);
            if (song == null)
            {
                return NotFound();
            }

            try
            {
                await _storageService.DeleteFileAsync(song.FileKey);
                _context.Songs.Remove(song);
                await _context.SaveChangesAsync();

                // Evict cache entries
                _cache.Remove(AllSongsCacheKey);
                _cache.Remove(SongMetadataCacheKey(id));
                _cache.Remove(SongAudioBytesCacheKey(id));
                _cache.Remove(SongAudioTypeCacheKey(id));

                return NoContent();
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Error deleting song: {ex.Message}");
            }
        }
    }
}
