using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Server.Backups;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 20 ST-08: backups (SQLite online backup, encryption with the passphrase, keys only with one), offline restore
/// into a new data folder, fresh authentication for downloads (D35) and scheduled backups.
/// </summary>
public sealed class BackupTests
{
    private const string Passphrase = "correct horse battery staple";
    private const string SecretValue = "sk-backup-round-trip-4242";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<BackupDto> BackUpAsync(HttpClient client, string? passphrase)
    {
        var response = await client.PostAsJsonAsync("/api/backup", new { passphrase }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var id = (await response.Content.ReadFromJsonAsync<BackupStarted>(OtomoJson.Options, Ct))!.BackupId;
        return await WaitAsync(client, id);
    }

    private static async Task<BackupDto> WaitAsync(HttpClient client, Guid id)
    {
        for (var i = 0; i < 300; i++)
        {
            var backup = (await client.GetFromJsonAsync<BackupDto>($"/api/backup/{id}", OtomoJson.Options, Ct))!;
            if (backup.Status != BackupStatus.Running)
            {
                backup.Status.ShouldBe(BackupStatus.Completed, backup.Error);
                return backup;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("The backup did not finish.");
    }

    private static async Task<Guid> CreateSecretAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/secrets", new { name = "Round trip", value = SecretValue }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetGuid();
    }

    private static async Task<int> RestoreAsync(string archive, string dataDir, string? passphrase, bool force, StringWriter error)
    {
        List<string> args = [archive, "--data-dir", dataDir];
        if (passphrase is not null)
        {
            var file = Path.Combine(Path.GetTempPath(), $"otomo-passphrase-{Guid.CreateVersion7():N}");
            await File.WriteAllTextAsync(file, passphrase + "\n", Ct);
            args.AddRange(["--passphrase-file", file]);
        }
        if (force)
        {
            args.Add("--force");
        }
        return await RestoreCommand.RunAsync(args, TextWriter.Null, error, Ct);
    }

    private static List<string> EntryNames(Stream gzipped)
    {
        using var gzip = new GZipStream(gzipped, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var names = new List<string>();
        while (tar.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }
        return names;
    }

    [Fact]
    public async Task A_backup_restores_into_a_new_data_dir_with_the_same_agents_and_readable_secrets()
    {
        var restored = Directory.CreateTempSubdirectory("otomo-restore-").FullName;
        try
        {
            string archive;
            Guid secretId;
            await using (var app = Create(new ScriptedModels()))
            {
                var (client, _) = await SetUpAsync(app, name: "Survivor");
                secretId = await CreateSecretAsync(client);
                var backup = await BackUpAsync(client, Passphrase);
                (backup.Encrypted, backup.IncludesKeys, backup.Scheduled, backup.DatabaseProvider).ShouldBe((true, true, false, "Sqlite"));
                backup.SizeBytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
                archive = Path.Combine(Path.GetTempPath(), backup.FileName);
                File.Copy(Path.Combine(app.DataDir, "backups", backup.FileName), archive);
                BackupCrypto.IsEncrypted(archive).ShouldBeTrue();
                (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.ShouldHaveSingleItem().Id.ShouldBe(backup.Id);
            }

            var error = new StringWriter();
            (await RestoreAsync(archive, restored, Passphrase, force: false, error)).ShouldBe(0, error.ToString());
            File.Exists(Path.Combine(restored, "otomo.db")).ShouldBeTrue();
            Directory.EnumerateFiles(Path.Combine(restored, "keys")).ShouldNotBeEmpty();
            Directory.EnumerateDirectories(restored, ".restore-*").ShouldBeEmpty();
            File.Delete(archive);

            await using var second = new OtomoAppFactory(new() { ["Otomo:DataDir"] = restored });
            var signedIn = second.CreateWebClient();
            (await signedIn.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NoContent);
            var agents = await signedIn.GetStringAsync("/api/agents", Ct);
            agents.ShouldContain("Survivor");
            await using var scope = second.Services.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<ISecretStore>().RevealAsync(secretId, "test", Ct)).ShouldBe(SecretValue);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(restored, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_passphrase_the_archive_has_no_keys_and_a_wrong_passphrase_fails_cleanly()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        await CreateSecretAsync(client);

        var plain = await BackUpAsync(client, null);
        (plain.Encrypted, plain.IncludesKeys).ShouldBe((false, false));
        var plainPath = Path.Combine(app.DataDir, "backups", plain.FileName);
        BackupCrypto.IsEncrypted(plainPath).ShouldBeFalse();
        await using (var file = File.OpenRead(plainPath))
        {
            var names = EntryNames(file);
            names.ShouldContain("manifest.json");
            names.ShouldContain("otomo.db");
            names.ShouldNotContain(n => n.StartsWith("keys", StringComparison.Ordinal));
        }
        await (await client.PostAsJsonAsync("/api/backup", new { passphrase = "short" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "weak_passphrase");

        var encrypted = await BackUpAsync(client, Passphrase);
        var encryptedPath = Path.Combine(app.DataDir, "backups", encrypted.FileName);
        var target = Directory.CreateTempSubdirectory("otomo-restore-").FullName;
        try
        {
            var error = new StringWriter();
            (await RestoreAsync(encryptedPath, target, "not the passphrase", force: false, error)).ShouldBe(1);
            error.ToString().ShouldContain("passphrase is wrong");
            Directory.EnumerateFileSystemEntries(target).ShouldBeEmpty();

            error = new StringWriter();
            (await RestoreAsync(encryptedPath, target, null, force: false, error)).ShouldBe(1);
            error.ToString().ShouldContain("encrypted");

            // A damaged archive fails the same way and leaves nothing behind.
            var damaged = Path.Combine(target, "..", $"damaged-{Guid.CreateVersion7():N}");
            var bytes = await File.ReadAllBytesAsync(encryptedPath, Ct);
            bytes[^20] ^= 0xFF;
            await File.WriteAllBytesAsync(damaged, bytes, Ct);
            (await RestoreAsync(damaged, target, Passphrase, force: false, new StringWriter())).ShouldBe(1);
            Directory.EnumerateFileSystemEntries(target).ShouldBeEmpty();
            File.Delete(damaged);

            // A data folder in use is refused without --force.
            (await RestoreAsync(plainPath, target, null, force: false, new StringWriter())).ShouldBe(0);
            error = new StringWriter();
            (await RestoreAsync(plainPath, target, null, force: false, error)).ShouldBe(1);
            error.ToString().ShouldContain("not empty");
            (await RestoreAsync(encryptedPath, target, Passphrase, force: true, new StringWriter())).ShouldBe(0);
            Directory.EnumerateFiles(Path.Combine(target, "keys")).ShouldNotBeEmpty();
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
        (await RestoreCommand.RunAsync(["only-an-archive"], TextWriter.Null, TextWriter.Null, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task Downloads_need_a_fresh_authentication()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var backup = await BackUpAsync(client, Passphrase);
        var url = $"/api/backup/{backup.Id}/download";

        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
        await (await client.PostAsJsonAsync("/api/auth/confirm", new { password = "wrong password" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");
        var confirmed = await client.PostAsJsonAsync("/api/auth/confirm", new { password = OtomoAppFactory.OwnerPassword }, Ct);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(Ct));
        (await confirmed.Content.ReadFromJsonAsync<AuthConfirmedDto>(OtomoJson.Options, Ct))!.FreshUntil.ShouldBe(app.Clock.GetUtcNow() + TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(2));

        var download = await client.GetAsync(url, Ct);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentDisposition!.FileName!.Trim('"').ShouldBe(backup.FileName);
        (await download.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(await File.ReadAllBytesAsync(Path.Combine(app.DataDir, "backups", backup.FileName), Ct));

        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");

        // Device tokens are confirmed per device.
        var (device, _, _) = await app.DeviceClientAsync(setUp: false);
        await (await device.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
        (await device.PostAsJsonAsync("/api/auth/confirm", new { password = OtomoAppFactory.OwnerPassword }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await device.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.DeleteAsync($"/api/backup/{backup.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.ShouldBeEmpty();
        Directory.EnumerateFiles(Path.Combine(app.DataDir, "backups")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Scheduled_backups_run_daily_at_their_time_and_keep_the_last_n()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var scheduler = app.Services.GetRequiredService<BackupScheduler>();

        // The workspace runs on UTC; the backup is due five minutes from now.
        var workspace = await client.GetAsync("/api/workspace", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(new { name = "Lab", settings = new { timeZone = "UTC", retentionDays = 30 } }) })
        {
            put.Headers.IfMatch.Add(workspace.Headers.ETag!);
            (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        var at = app.Clock.GetUtcNow().AddMinutes(5);
        var current = await client.GetAsync("/api/backup/schedule", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/backup/schedule") { Content = JsonContent.Create(new { enabled = true, time = $"{at:HH:mm}", keep = 1, passphrase = Passphrase }) })
        {
            put.Headers.IfMatch.Add(current.Headers.ETag!);
            var saved = await client.SendAsync(put, Ct);
            var text = await saved.Content.ReadAsStringAsync(Ct);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, text);
            text.ShouldNotContain(Passphrase);
            var schedule = JsonSerializer.Deserialize<BackupScheduleDto>(text, OtomoJson.Options)!;
            (schedule.Enabled, schedule.Keep, schedule.HasPassphrase, schedule.TimeZone).ShouldBe((true, 1, true, "UTC"));
        }
        (await client.GetStringAsync("/api/secrets", Ct)).ShouldContain(BackupEndpoints.PassphraseSecretName);

        await scheduler.TickAsync(Ct);
        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.ShouldBeEmpty();
        var manual = await BackUpAsync(client, null);

        app.Clock.Advance(TimeSpan.FromMinutes(6));
        await scheduler.TickAsync(Ct);
        var first = await WaitForScheduledAsync(client, 1);
        (first.Encrypted, first.IncludesKeys).ShouldBe((true, true));
        await scheduler.TickAsync(Ct); // already done today
        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.Count(b => b.Scheduled).ShouldBe(1);

        app.Clock.Advance(TimeSpan.FromDays(1));
        await scheduler.TickAsync(Ct);
        var second = await WaitForScheduledAsync(client, 1, except: first.Id);
        var all = (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!;
        all.Select(b => b.Id).ShouldBe([second.Id, manual.Id], ignoreOrder: true);

        // Saving the workspace's general settings keeps the schedule.
        workspace = await client.GetAsync("/api/workspace", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(new { name = "Lab 2", settings = new { timeZone = "UTC", retentionDays = 30 } }) })
        {
            put.Headers.IfMatch.Add(workspace.Headers.ETag!);
            (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        (await client.GetFromJsonAsync<BackupScheduleDto>("/api/backup/schedule", OtomoJson.Options, Ct))!.Enabled.ShouldBeTrue();
    }

    private static async Task<BackupDto> WaitForScheduledAsync(HttpClient client, int count, Guid? except = null)
    {
        for (var i = 0; i < 300; i++)
        {
            var scheduled = (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!
                .Where(b => b.Scheduled && b.Id != except && b.Status != BackupStatus.Running).ToList();
            if (scheduled.Count >= count)
            {
                scheduled[0].Status.ShouldBe(BackupStatus.Completed, scheduled[0].Error);
                return scheduled[0];
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException("No scheduled backup finished.");
    }
}
