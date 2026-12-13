using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MusicPlatform.API.Services.Auth;
using System;

namespace MusicPlatform.API.Controllers
{
    [ApiController]
    [Route("api/admin/auth")]
    public class AdminAuthController : ControllerBase
    {
        private readonly IAdminTokenService _tokenService;

        public AdminAuthController(IAdminTokenService tokenService)
        {
            _tokenService = tokenService;
        }

        public class AdminLoginRequest
        {
            public string Username { get; set; } = "admin";
            public string Password { get; set; } = string.Empty;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        public IActionResult Login([FromBody] AdminLoginRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new { message = "Username and password/API key are required." });
            }

            if (_tokenService.ValidateCredentials(request.Username, request.Password) ||
                _tokenService.ValidateApiKey(request.Password))
            {
                var adminUser = string.IsNullOrWhiteSpace(request.Username) ? "admin" : request.Username.Trim();
                var token = _tokenService.IssueToken(adminUser);
                return Ok(new
                {
                    token,
                    username = adminUser,
                    expiresInHours = 12
                });
            }

            return Unauthorized(new { message = "Invalid admin credentials or API key." });
        }

        [HttpGet("status")]
        [Authorize(Policy = "AdminOnly")]
        public IActionResult Status()
        {
            return Ok(new
            {
                authenticated = true,
                username = User.Identity?.Name ?? "admin",
                timestamp = DateTime.UtcNow
            });
        }
    }
}
