using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;

namespace MusicPlatform.API.Services.Auth
{
    public class AdminAuthOptions : AuthenticationSchemeOptions
    {
        public const string SchemeName = "AdminAuthScheme";
    }

    public interface IAdminTokenService
    {
        bool ValidateCredentials(string username, string password);
        bool ValidateApiKey(string apiKey);
        string IssueToken(string adminUsername);
        bool TryValidateToken(string token, out string adminUsername);
    }

    public class AdminTokenService : IAdminTokenService
    {
        private readonly IConfiguration _configuration;

        public AdminTokenService(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        private string GetConfiguredApiKey()
        {
            return Environment.GetEnvironmentVariable("ADMIN_API_KEY")
                ?? _configuration["AdminAuth:ApiKey"]
                ?? string.Empty;
        }

        private string GetConfiguredUsername()
        {
            return Environment.GetEnvironmentVariable("ADMIN_USERNAME")
                ?? _configuration["AdminAuth:Username"]
                ?? "admin";
        }

        private string GetConfiguredPassword()
        {
            return Environment.GetEnvironmentVariable("ADMIN_PASSWORD")
                ?? _configuration["AdminAuth:Password"]
                ?? string.Empty;
        }

        private string GetSigningSecret()
        {
            return Environment.GetEnvironmentVariable("ADMIN_TOKEN_SECRET")
                ?? _configuration["AdminAuth:TokenSecret"]
                ?? GetConfiguredApiKey()
                ?? "MyMusicPlatform-Default-Local-Signing-Key";
        }

        public bool ValidateCredentials(string username, string password)
        {
            var expectedUser = GetConfiguredUsername();
            var expectedPass = GetConfiguredPassword();
            var configuredApiKey = GetConfiguredApiKey();

            if (!string.IsNullOrEmpty(expectedPass))
            {
                return string.Equals(username, expectedUser, StringComparison.OrdinalIgnoreCase) &&
                       CryptographicOperations.FixedTimeEquals(
                           Encoding.UTF8.GetBytes(password ?? string.Empty),
                           Encoding.UTF8.GetBytes(expectedPass));
            }

            // Allow logging in with configured API key as password if ADMIN_PASSWORD isn't separately set
            if (!string.IsNullOrEmpty(configuredApiKey) && !string.IsNullOrEmpty(password))
            {
                return string.Equals(username, expectedUser, StringComparison.OrdinalIgnoreCase) &&
                       ValidateApiKey(password);
            }

            return false;
        }

        public bool ValidateApiKey(string apiKey)
        {
            var configured = GetConfiguredApiKey();
            if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(apiKey))
                return false;

            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(apiKey.Trim()),
                Encoding.UTF8.GetBytes(configured.Trim()));
        }

        public string IssueToken(string adminUsername)
        {
            var expiresAtUnix = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
            var payload = $"{adminUsername}|{expiresAtUnix}";
            var payloadBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
            var signature = ComputeHmac(payloadBase64);
            return $"{payloadBase64}.{signature}";
        }

        public bool TryValidateToken(string token, out string adminUsername)
        {
            adminUsername = string.Empty;
            if (string.IsNullOrWhiteSpace(token)) return false;

            // Also accept raw API key in Bearer header for automation clients
            if (ValidateApiKey(token))
            {
                adminUsername = GetConfiguredUsername();
                return true;
            }

            var parts = token.Split('.');
            if (parts.Length != 2) return false;

            var payloadBase64 = parts[0];
            var providedSig = parts[1];
            var expectedSig = ComputeHmac(payloadBase64);

            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(providedSig),
                    Encoding.UTF8.GetBytes(expectedSig)))
            {
                return false;
            }

            try
            {
                var payload = Encoding.UTF8.GetString(Convert.FromBase64String(payloadBase64));
                var segments = payload.Split('|');
                if (segments.Length != 2) return false;

                if (!long.TryParse(segments[1], out var expiresAtUnix)) return false;
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresAtUnix) return false;

                adminUsername = segments[0];
                return !string.IsNullOrWhiteSpace(adminUsername);
            }
            catch
            {
                return false;
            }
        }

        private string ComputeHmac(string data)
        {
            var keyBytes = Encoding.UTF8.GetBytes(GetSigningSecret());
            using var hmac = new HMACSHA256(keyBytes);
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
            return Convert.ToBase64String(hash);
        }
    }

    public class AdminApiKeyAuthenticationHandler : AuthenticationHandler<AdminAuthOptions>
    {
        private readonly IAdminTokenService _tokenService;

        public AdminApiKeyAuthenticationHandler(
            IOptionsMonitor<AdminAuthOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            IAdminTokenService tokenService)
            : base(options, logger, encoder)
        {
            _tokenService = tokenService;
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // 1. Check X-Admin-Api-Key header
            if (Request.Headers.TryGetValue("X-Admin-Api-Key", out var apiKeyHeader))
            {
                var key = apiKeyHeader.ToString();
                if (_tokenService.ValidateApiKey(key))
                {
                    return Task.FromResult(CreateSuccessResult("admin-apikey"));
                }
                return Task.FromResult(AuthenticateResult.Fail("Invalid Admin API Key."));
            }

            // 2. Check Authorization: Bearer <token>
            if (Request.Headers.TryGetValue("Authorization", out var authHeader))
            {
                var value = authHeader.ToString();
                if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    var token = value.Substring("Bearer ".Length).Trim();
                    if (_tokenService.TryValidateToken(token, out var adminUsername))
                    {
                        return Task.FromResult(CreateSuccessResult(adminUsername));
                    }
                    return Task.FromResult(AuthenticateResult.Fail("Invalid or expired Admin Bearer token."));
                }
            }

            return Task.FromResult(AuthenticateResult.NoResult());
        }

        private AuthenticateResult CreateSuccessResult(string username)
        {
            var claims = new[]
            {
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, "Admin")
            };
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, Scheme.Name);
            return AuthenticateResult.Success(ticket);
        }
    }
}
