using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MusicPlatform.API.Data;
using MusicPlatform.API.Models;
using MusicPlatform.API.Services.Import;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace MusicPlatform.API.Controllers
{
    [ApiController]
    [Route("api/admin/providers")]
    [Authorize(Policy = "AdminOnly")]
    public class MusicProvidersController : ControllerBase
    {
        private readonly MusicDbContext _context;
        private readonly IMusicDiscoveryService _discoveryService;

        public MusicProvidersController(MusicDbContext context, IMusicDiscoveryService discoveryService)
        {
            _context = context;
            _discoveryService = discoveryService;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            await _discoveryService.EnsureDefaultProvidersSeededAsync();
            var providers = await _context.MusicProviderConfigs
                .OrderBy(p => p.Priority)
                .ThenBy(p => p.Name)
                .ToListAsync();
            return Ok(providers);
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] MusicProviderConfig request)
        {
            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.ProviderKey))
                return BadRequest("Provider Name and ProviderKey are required.");

            var exists = await _context.MusicProviderConfigs.AnyAsync(p => p.ProviderKey == request.ProviderKey.Trim());
            if (exists)
                return Conflict($"ProviderKey '{request.ProviderKey}' already exists.");

            request.Id = Guid.NewGuid();
            request.ProviderKey = request.ProviderKey.Trim();
            request.Name = request.Name.Trim();
            request.CreatedAt = DateTime.UtcNow;
            request.UpdatedAt = DateTime.UtcNow;

            // Safety guardrail: DiscoveryReference providers cannot have audio download authorized by mistake
            if (request.ProviderType == MusicProviderType.DiscoveryReference)
            {
                request.IsAudioDownloadAuthorized = false;
            }

            _context.MusicProviderConfigs.Add(request);
            await _context.SaveChangesAsync();
            return Ok(request);
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] MusicProviderConfig updated)
        {
            var existing = await _context.MusicProviderConfigs.FindAsync(id);
            if (existing == null) return NotFound("Provider not found.");

            existing.Name = string.IsNullOrWhiteSpace(updated.Name) ? existing.Name : updated.Name.Trim();
            existing.BaseUrl = string.IsNullOrWhiteSpace(updated.BaseUrl) ? existing.BaseUrl : updated.BaseUrl.Trim();
            existing.ApiEndpoint = updated.ApiEndpoint;
            existing.AuthHeaderName = updated.AuthHeaderName;
            existing.CredentialEnvVarName = updated.CredentialEnvVarName;
            existing.IsEnabled = updated.IsEnabled;
            existing.IsDiscoveryAllowed = updated.IsDiscoveryAllowed;
            existing.IsAudioDownloadAuthorized = existing.ProviderType == MusicProviderType.DiscoveryReference
                ? false
                : updated.IsAudioDownloadAuthorized;
            existing.RequiresWrittenAuthorization = updated.RequiresWrittenAuthorization;
            existing.WrittenAuthorizationRef = updated.WrittenAuthorizationRef;
            existing.LicenseNotes = updated.LicenseNotes;
            existing.Priority = updated.Priority;
            existing.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            return Ok(existing);
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            var existing = await _context.MusicProviderConfigs.FindAsync(id);
            if (existing == null) return NotFound("Provider not found.");

            _context.MusicProviderConfigs.Remove(existing);
            await _context.SaveChangesAsync();
            return NoContent();
        }
    }
}
