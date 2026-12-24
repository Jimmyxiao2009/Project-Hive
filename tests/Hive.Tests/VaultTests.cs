using Hive.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hive.Tests;

public class VaultTests
{
    [Fact]
    public void EncryptionRoundTripAndTamperDetection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hive-vault-" + Guid.NewGuid());
        try
        {
            var protector = new SecretProtector(dir, NullLogger<SecretProtector>.Instance);
            var encrypted = protector.Encrypt("sk-private");
            Assert.Equal("sk-private", protector.Decrypt(encrypted.Ciphertext, encrypted.Nonce, encrypted.Tag));
            var cipher = Convert.FromBase64String(encrypted.Ciphertext); cipher[0] ^= 1;
            Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => protector.Decrypt(Convert.ToBase64String(cipher), encrypted.Nonce, encrypted.Tag));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task VaultEnforcesGrantAndAuditsDeniedReads()
    {
        var options = new DbContextOptionsBuilder<HiveDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new HiveDbContext(options); await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var dir = Path.Combine(Path.GetTempPath(), "hive-vault-" + Guid.NewGuid());
        try
        {
            var vault = new VaultService(db, new SecretProtector(dir, NullLogger<SecretProtector>.Instance), NullLogger<VaultService>.Instance);
            var secret = await vault.SetAsync("github", "token", "ghp_secret", null, CancellationToken.None);
            Assert.Null(await vault.ResolveAsync(secret.Id, "worker", "tool", CancellationToken.None));
            await vault.GrantAsync(secret.Id, "worker", "tool", CancellationToken.None);
            Assert.Equal("ghp_secret", await vault.ResolveAsync(secret.Id, "worker", "tool", CancellationToken.None));
            Assert.Null(await vault.ResolveAsync(secret.Id, "worker", "model", CancellationToken.None));
            Assert.Equal(3, await db.SecretAudits.CountAsync());
            Assert.DoesNotContain("ghp_secret", (await vault.ListAsync(CancellationToken.None)).Serialize());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
