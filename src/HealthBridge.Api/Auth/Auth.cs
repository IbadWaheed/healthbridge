using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using HealthBridge.Audit;
using Microsoft.IdentityModel.Tokens;

namespace HealthBridge.Api.Auth;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Biller = "Biller";
    public const string FrontDesk = "FrontDesk";
}

public sealed class AuthOptions
{
    public string Issuer { get; set; } = "healthbridge";
    public string Audience { get; set; } = "healthbridge-api";
    /// <summary>At least 32 bytes. Set via user-secrets / environment. A random key is generated when empty.</summary>
    public string SigningKey { get; set; } = "";
    /// <summary>Enables the built-in demo accounts (admin, biller, frontdesk). Never enable in production.</summary>
    public bool EnableDemoUsers { get; set; }
    public string DemoPassword { get; set; } = "demo";
    public int TokenMinutes { get; set; } = 60;
}

public sealed record TokenRequest(string Username, string Password);
public sealed record TokenResponse(string AccessToken, DateTime ExpiresUtc, string Role);

public static class AuthSetup
{
    private static readonly Dictionary<string, string> DemoUsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["admin"] = Roles.Admin,
        ["biller"] = Roles.Biller,
        ["frontdesk"] = Roles.FrontDesk,
    };

    public static SymmetricSecurityKey ResolveKey(AuthOptions o, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(o.SigningKey))
        {
            log.LogWarning("Auth:SigningKey is not set; using a random key. Tokens will not survive a restart.");
            o.SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        }
        var bytes = Encoding.UTF8.GetBytes(o.SigningKey);
        if (bytes.Length < 32) throw new InvalidOperationException("Auth:SigningKey must be at least 32 bytes.");
        return new SymmetricSecurityKey(bytes);
    }

    public static void MapAuth(this WebApplication app, AuthOptions o, SymmetricSecurityKey key)
    {
        app.MapPost("/auth/token", (TokenRequest req, HttpContext ctx) =>
        {
            ctx.Items["audit:resourceId"] = req.Username; // record which account was attempted, even on failure

            // Demo-only identity store. A real deployment would use an identity provider (Entra ID, Auth0, ...).
            if (!o.EnableDemoUsers || !DemoUsers.TryGetValue(req.Username, out var role) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(req.Password), Encoding.UTF8.GetBytes(o.DemoPassword)))
                return Results.Unauthorized();

            var expires = DateTime.UtcNow.AddMinutes(o.TokenMinutes);
            var token = new JwtSecurityToken(o.Issuer, o.Audience,
                [
                    new Claim(JwtRegisteredClaimNames.Sub, req.Username.ToLowerInvariant()),
                    new Claim(ClaimTypes.Name, req.Username.ToLowerInvariant()),
                    new Claim(ClaimTypes.Role, role),
                ],
                expires: expires,
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return Results.Ok(new TokenResponse(new JwtSecurityTokenHandler().WriteToken(token), expires, role));
        })
        .AllowAnonymous()
        .WithTags("Auth")
        .WithSummary("Get a JWT for a demo user (admin, biller, frontdesk)")
        .Audited("Session", AuditAction.Login);
    }
}
