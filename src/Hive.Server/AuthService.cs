using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Hive.Server;

public sealed class AuthService(HiveDbContext db, JwtOptions options)
{
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(30);

    public async Task<(string Access, string Refresh)?> LoginAsync(string username, string password, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username, ct);
        if (user is null || !Verify(password, user.PasswordHash)) return null;
        var now = DateTimeOffset.UtcNow;
        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.RefreshTokens.Add(new RefreshTokenEntity
        { TokenHash = Hash(refresh), UserId = user.Id, ExpiresAt = now.AddDays(30) });
        await db.SaveChangesAsync(ct);
        return (IssueToken(user.Id, user.Username, user.Role, now), refresh);
    }

    public async Task<(string Access, string Refresh)?> RefreshAsync(string refresh, CancellationToken ct)
    {
        var hash = Hash(refresh);
        var token = await db.RefreshTokens.FirstOrDefaultAsync(x => x.TokenHash == hash && x.RevokedAt == null && x.ExpiresAt > DateTimeOffset.UtcNow, ct);
        if (token is null) return null;
        var user = await db.Users.FirstAsync(x => x.Id == token.UserId, ct);
        token.RevokedAt = DateTimeOffset.UtcNow;
        var next = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.RefreshTokens.Add(new RefreshTokenEntity { TokenHash = Hash(next), UserId = user.Id, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
        await db.SaveChangesAsync(ct);
        return (IssueToken(user.Id, user.Username, user.Role, DateTimeOffset.UtcNow), next);
    }

    public async Task LogoutAsync(string refresh, CancellationToken ct)
    {
        var token = await db.RefreshTokens.FirstOrDefaultAsync(x => x.TokenHash == Hash(refresh), ct);
        if (token is not null) { token.RevokedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct); }
    }

    private string IssueToken(string id, string name, string role, DateTimeOffset now)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.Issuer, Audience = options.Audience,
            IssuedAt = now.UtcDateTime, NotBefore = now.UtcDateTime, Expires = now.Add(AccessLifetime).UtcDateTime,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.Key)), SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object> { [ClaimTypes.NameIdentifier] = id, [ClaimTypes.Name] = name, [ClaimTypes.Role] = role, [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString() }
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA256, 32);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    private static bool Verify(string password, string encoded)
    {
        var parts = encoded.Split('.');
        if (parts.Length != 3 || parts[0] != "v1") return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[1]), 210_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(parts[2]));
    }

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
