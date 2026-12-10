using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence.References;
using Otomo.Persistence.Secrets;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class SecretStoreTests : IDisposable
{
    private readonly string _keys = Directory.CreateTempSubdirectory("otomo-keys-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_keys, recursive: true);

    private DataProtectionSecretStore CreateStore(OtomoDbContext db, TestDatabase database) => new(
        db,
        new ServiceCollection().AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_keys)).Services
            .BuildServiceProvider().GetRequiredService<IDataProtectionProvider>(),
        new ReferenceGuard(db),
        database.Clock,
        NullLogger<DataProtectionSecretStore>.Instance);

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Create_then_reveal_returns_the_value_and_the_ciphertext_hides_it(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        const string value = "sk-test-0123456789abcdef";

        Guid id;
        await using (var db = database.CreateContext())
        {
            var secret = await CreateStore(db, database).CreateAsync("OPENAI_API_KEY", value, SecretKind.ApiKey, null, Ct);
            id = secret.Id;
            secret.Hint.ShouldBe("cdef");
        }

        await using (var db = database.CreateContext())
        {
            var stored = await db.Secrets.SingleAsync(Ct);
            Encoding.UTF8.GetString(stored.CipherText).ShouldNotContain(value);
            Convert.ToBase64String(stored.CipherText).ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));

            (await CreateStore(db, database).RevealAsync(id, "test", Ct)).ShouldBe(value);
            (await db.Secrets.SingleAsync(Ct)).LastUsedAt.ShouldNotBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Deleting_a_referenced_secret_is_rejected(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        await using var db = database.CreateContext();
        var store = CreateStore(db, database);
        var secret = await store.CreateAsync("GITHUB_TOKEN", "ghp_abcdefghijklmnop", SecretKind.Token, "GitHub", Ct);
        db.SandboxTemplates.Add(new SandboxTemplate { Name = "dev", BaseImage = "img", SecretEnvVars = new() { ["GITHUB_TOKEN"] = secret.Id } });
        await db.SaveChangesAsync(Ct);

        var error = await Should.ThrowAsync<OtomoException>(() => store.DeleteAsync(secret.Id, Ct));
        error.ErrorCode.ShouldBe("secret_in_use");
        error.StatusCode.ShouldBe(409);
        error.Message.ShouldContain("sandbox template dev");

        db.SandboxTemplates.RemoveRange(db.SandboxTemplates);
        await db.SaveChangesAsync(Ct);
        await store.DeleteAsync(secret.Id, Ct);
        (await db.Secrets.CountAsync(Ct)).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Duplicate_names_are_rejected(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        await using var db = database.CreateContext();
        var store = CreateStore(db, database);
        await store.CreateAsync("TOKEN", "value-1", SecretKind.Token, null, Ct);
        (await Should.ThrowAsync<OtomoException>(() => store.CreateAsync("TOKEN", "value-2", SecretKind.Token, null, Ct)))
            .ErrorCode.ShouldBe("already_exists");
    }
}
