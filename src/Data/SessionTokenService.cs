using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
namespace Esc.Panel.Data;
public sealed record ValidatedSession(Guid AccountId, Guid SessionId);
public sealed record IssuedSession(string AccessToken, Guid SessionId, DateTime ExpiresUtc, DateTime TokenExpiresUtc);
// JWT verification is cryptographic only; API access also requires an active database session.
public sealed class SessionTokenService
{
    private readonly byte[] key;
    private readonly string issuer, audience;
    public SessionTokenService(byte[] signingKey, string issuer, string audience)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        if (signingKey.Length < 32 || string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience)) throw new ArgumentException("Token configuration is invalid.");
        key = (byte[])signingKey.Clone(); this.issuer = issuer; this.audience = audience;
    }
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);
    public string Issue(Guid accountId, TimeSpan duration) => IssueSession(accountId, duration).AccessToken;
    // The signed token lives for `duration` (the session's hard cap). `idle` is the session row's
    // sliding expiry, which the server extends and enforces; the token itself never changes.
    public IssuedSession IssueSession(Guid accountId, TimeSpan duration, TimeSpan? idle = null)
    {
        var window = idle ?? duration;
        if (accountId == Guid.Empty || duration <= TimeSpan.Zero || duration > MaxDuration || window <= TimeSpan.Zero || window > duration) throw new ArgumentException("Invalid session parameters.");
        var now = DateTime.UtcNow;
        var sessionId = Guid.NewGuid();
        var descriptor = new SecurityTokenDescriptor {
            Issuer = issuer, Audience = audience, Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, accountId.ToString("D")), new Claim(JwtRegisteredClaimNames.Jti, sessionId.ToString("D"))]),
            IssuedAt = now, NotBefore = now, Expires = now.Add(duration),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256)
        };
        return new(new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor), sessionId, now.Add(window), now.Add(duration));
    }
    public Guid? Validate(string? token) => ValidateSession(token)?.AccountId;
    public ValidatedSession? ValidateSession(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 8192) return null;
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        try {
            var principal = handler.ValidateToken(token, new TokenValidationParameters {
                ValidIssuer = issuer, ValidateIssuer = true, ValidAudience = audience, ValidateAudience = true,
                IssuerSigningKey = new SymmetricSecurityKey(key), ValidateIssuerSigningKey = true,
                RequireSignedTokens = true, RequireExpirationTime = true, ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero, ValidAlgorithms = [SecurityAlgorithms.HmacSha256], ValidTypes = ["JWT"]
            }, out _);
            var subject = principal.FindAll(JwtRegisteredClaimNames.Sub).ToArray();
            var session = principal.FindAll(JwtRegisteredClaimNames.Jti).ToArray();
            return subject.Length == 1 && session.Length == 1 && Guid.TryParseExact(subject[0].Value, "D", out var id) && id != Guid.Empty && Guid.TryParseExact(session[0].Value, "D", out var sid) && sid != Guid.Empty ? new ValidatedSession(id, sid) : null;
        } catch (SecurityTokenException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
