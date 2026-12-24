using Hive.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hive.Infrastructure;

public sealed record SecretMetadata(string Id, string Name, string Kind, string? Description,
    DateTimeOffset CreatedAt, bool Revoked);

public sealed class VaultService(HiveDbContext db, SecretProtector protector,
    ILogger<VaultService> logger)
{
    public async Task<SecretMetadata> SetAsync(string name, string kind, string plaintext,
        string? description, CancellationToken ct)
    {
        var entity = await db.Secrets.FirstOrDefaultAsync(x => x.Name == name, ct)
            ?? new SecretEntity { Name = name, CreatedAt = DateTimeOffset.UtcNow };
        var encrypted = protector.Encrypt(plaintext);
        entity.Kind = kind;
        entity.Description = description;
        entity.Ciphertext = encrypted.Ciphertext;
        entity.Nonce = encrypted.Nonce;
        entity.Tag = encrypted.Tag;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        entity.RevokedAt = null;
        if (string.IsNullOrEmpty(entity.Id)) entity.Id = Guid.NewGuid().ToString("N");
        db.Secrets.Add(entity);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Secret {Name} stored; ciphertext is AES-GCM", name);
        return ToMetadata(entity);
    }

    public async Task<string?> ResolveAsync(string secretId, string principalId, string purpose, CancellationToken ct)
    {
        var entity = await db.Secrets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == secretId, ct);
        var granted = entity is not null && await db.SecretGrants.AnyAsync(x => x.SecretId == secretId &&
            x.PrincipalId == principalId && x.Purpose == purpose, ct);
        var allowed = entity is not null && entity.RevokedAt is null && granted;
        db.SecretAudits.Add(new SecretAuditEntity { SecretId = secretId, PrincipalId = principalId,
            Purpose = purpose, Allowed = allowed, At = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        if (!allowed) { logger.LogWarning("Denied secret {Id} for {Principal} purpose {Purpose}", secretId, principalId, purpose); return null; }
        return protector.Decrypt(entity!.Ciphertext, entity.Nonce, entity.Tag);
    }

    public async Task GrantAsync(string secretId, string principalId, string purpose, CancellationToken ct)
    {
        db.SecretGrants.Add(new SecretGrantEntity { SecretId = secretId, PrincipalId = principalId, Purpose = purpose });
        await db.SaveChangesAsync(ct);
    }

    public async Task RevokeAsync(string secretId, CancellationToken ct)
    {
        var entity = await db.Secrets.FirstAsync(x => x.Id == secretId, ct);
        entity.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<SecretMetadata>> ListAsync(CancellationToken ct) =>
        (await db.Secrets.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)).Select(ToMetadata).ToArray();

    public async Task<IReadOnlyList<SecretAuditEntity>> AuditAsync(CancellationToken ct) =>
        await db.SecretAudits.AsNoTracking().OrderByDescending(x => x.Id).Take(200).ToListAsync(ct);

    private static SecretMetadata ToMetadata(SecretEntity e) => new(e.Id, e.Name, e.Kind, e.Description,
        e.CreatedAt, e.RevokedAt is not null);
}
