using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
namespace Esc.Panel.Data;
// Component only. Key storage, HTTPS, revocation and login endpoint are not implemented.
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
    public string Issue(Guid accountId, TimeSpan duration)
    {
        if (accountId == Guid.Empty || duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(15)) throw new ArgumentException("Invalid session parameters.");
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor {
            Issuer = issuer, Audience = audience, Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, accountId.ToString("D")), new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("D"))]),
            IssuedAt = now, NotBefore = now, Expires = now.Add(duration),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256)
        };
        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }
    public Guid? Validate(string? token)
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
            return subject.Length == 1 && Guid.TryParseExact(subject[0].Value, "D", out var id) && id != Guid.Empty ? id : null;
        } catch (SecurityTokenException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
