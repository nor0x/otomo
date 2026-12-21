using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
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
        HttpResponseMessage response = null!;
        await WaitUntilAsync(async () =>
        {
            // A backup that just ended cleans up before the next one may start.
            response = await client.PostAsJsonAsync("/api/backup", new { passphrase }, Ct);
            return response.StatusCode != HttpStatusCode.Conflict;
        }, "the previous backup to clean up");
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
    public async Task Backups_of_the_same_second_have_their_own_archives()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var folder = Path.Combine(app.DataDir, "backups");

        // The test clock stands still, so both are made in the same second.
        var first = await BackUpAsync(client, null);
        var second = await BackUpAsync(client, null);

        second.FileName.ShouldBe(first.FileName.Replace(".tar.gz", "-2.tar.gz", StringComparison.Ordinal));
        (await client.DeleteAsync($"/api/backup/{second.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        new FileInfo(Path.Combine(folder, first.FileName)).Length.ShouldBe(first.SizeBytes!.Value);
    }

    [Fact]
    public async Task Listing_backups_while_one_is_written_does_not_fail_it()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var service = app.Services.GetRequiredService<BackupService>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // Windows refuses to replace a metadata file that is being read.
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                service.List();
            }
        }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToList();
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await BackUpAsync(client, null); // fails unless the backup completes
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(readers);
        }
        service.List().Count.ShouldBe(5);
    }

    [Fact]
    public async Task Two_scheduler_checks_at_once_start_one_backup()
    {
        await using var app = Create(new ScriptedModels());
        var reveals = new HeldReveal();
        var configure = app.ExtraServices;
        app.ExtraServices = services =>
        {
            configure?.Invoke(services);
            reveals.Decorate(services);
        };
        var (client, _) = await SetUpAsync(app);
        var scheduler = app.Services.GetRequiredService<BackupScheduler>();
        await ScheduleAsync(client, app.Clock.GetUtcNow().AddMinutes(5), keep: 5);

        // This check found no backup for today and stops before it starts one. Another one (moving the clock also runs the
        // server's own) makes today's backup; then this one goes on.
        app.Clock.Advance(TimeSpan.FromMinutes(6));
        var held = reveals.HoldAsync(() => scheduler.TickAsync(Ct));
        await reveals.Held.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        reveals.ReleaseOthers();
        var made = await WaitForScheduledAsync(client, scheduler);
        await BackUpAsync(client, null); // the scheduled one has ended and freed its place
        reveals.ReleaseHeld();
        await held;

        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.Where(b => b.Scheduled).ShouldHaveSingleItem().Id.ShouldBe(made.Id);
        File.Exists(Path.Combine(app.DataDir, "backups", made.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task Scheduled_backups_run_daily_at_their_time_and_keep_the_last_n()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var scheduler = app.Services.GetRequiredService<BackupScheduler>();

        await ScheduleAsync(client, app.Clock.GetUtcNow().AddMinutes(5), keep: 1);
        (await client.GetStringAsync("/api/secrets", Ct)).ShouldContain(BackupEndpoints.PassphraseSecretName);

        await scheduler.TickAsync(Ct);
        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.ShouldBeEmpty();
        var manual = await BackUpAsync(client, null);

        app.Clock.Advance(TimeSpan.FromMinutes(6));
        var first = await WaitForScheduledAsync(client, scheduler);
        (first.Encrypted, first.IncludesKeys).ShouldBe((true, true));
        await scheduler.TickAsync(Ct); // already done today
        (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!.Count(b => b.Scheduled).ShouldBe(1);

        app.Clock.Advance(TimeSpan.FromDays(1));
        var second = await WaitForScheduledAsync(client, scheduler, except: first.Id);
        // Older backups go after the new one is recorded as completed.
        List<BackupDto> all = [];
        await WaitUntilAsync(async () =>
        {
            all = (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!;
            return all.TrueForAll(b => b.Id != first.Id);
        }, "the first scheduled backup to be pruned");
        all.Select(b => b.Id).ShouldBe([second.Id, manual.Id], ignoreOrder: true);

        // Saving the workspace's general settings keeps the schedule.
        var workspace = await client.GetAsync("/api/workspace", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(new { name = "Lab 2", settings = new { timeZone = "UTC", retentionDays = 30 } }) })
        {
            put.Headers.IfMatch.Add(workspace.Headers.ETag!);
            (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        (await client.GetFromJsonAsync<BackupScheduleDto>("/api/backup/schedule", OtomoJson.Options, Ct))!.Enabled.ShouldBeTrue();
    }

    /// <summary>Puts the workspace on UTC and schedules an encrypted daily backup at the time of <paramref name="at"/>.</summary>
    private static async Task ScheduleAsync(HttpClient client, DateTimeOffset at, int keep)
    {
        var workspace = await client.GetAsync("/api/workspace", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(new { name = "Lab", settings = new { timeZone = "UTC", retentionDays = 30 } }) })
        {
            put.Headers.IfMatch.Add(workspace.Headers.ETag!);
            (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        var current = await client.GetAsync("/api/backup/schedule", Ct);
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/backup/schedule") { Content = JsonContent.Create(new { enabled = true, time = $"{at:HH:mm}", keep, passphrase = Passphrase }) })
        {
            put.Headers.IfMatch.Add(current.Headers.ETag!);
            var saved = await client.SendAsync(put, Ct);
            var text = await saved.Content.ReadAsStringAsync(Ct);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, text);
            text.ShouldNotContain(Passphrase);
            var schedule = JsonSerializer.Deserialize<BackupScheduleDto>(text, OtomoJson.Options)!;
            (schedule.Enabled, schedule.Keep, schedule.HasPassphrase, schedule.TimeZone).ShouldBe((true, keep, true, "UTC"));
        }
    }

    /// <summary>
    /// Runs the scheduler's check until a scheduled backup ended: a check that meets a backup still ending leaves the
    /// backup to the next one.
    /// </summary>
    private static async Task<BackupDto> WaitForScheduledAsync(HttpClient client, BackupScheduler scheduler, Guid? except = null)
    {
        BackupDto? scheduled = null;
        await WaitUntilAsync(async () =>
        {
            await scheduler.TickAsync(Ct);
            scheduled = (await client.GetFromJsonAsync<List<BackupDto>>("/api/backup", OtomoJson.Options, Ct))!
                .Find(b => b.Scheduled && b.Id != except && b.Status != BackupStatus.Running);
            return scheduled is not null;
        }, "a scheduled backup to finish");
        scheduled!.Status.ShouldBe(BackupStatus.Completed, scheduled.Error);
        return scheduled;
    }

    /// <summary>
    /// Holds reads of the scheduled backup's passphrase, between a check finding no backup and starting one: the reads of
    /// one caller (<see cref="HoldAsync"/>) and those of everyone else are released separately.
    /// </summary>
    private sealed class HeldReveal
    {
        private readonly AsyncLocal<bool> _isHeldCaller = new();
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseOthers = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Held => _held.Task;

        public async Task HoldAsync(Func<Task> action)
        {
            _isHeldCaller.Value = true;
            await action();
        }

        public void ReleaseHeld() => _releaseHeld.TrySetResult();

        public void ReleaseOthers() => _releaseOthers.TrySetResult();

        public void Decorate(IServiceCollection services)
        {
            var descriptor = services.Last(d => d.ServiceType == typeof(ISecretStore));
            services.Remove(descriptor);
            services.AddScoped<ISecretStore>(sp => new Store((ISecretStore)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!), this));
        }

        private Task WaitAsync(CancellationToken ct)
        {
            if (!_isHeldCaller.Value)
            {
                return _releaseOthers.Task.WaitAsync(ct);
            }
            _held.TrySetResult();
            return _releaseHeld.Task.WaitAsync(ct);
        }

        private sealed class Store(ISecretStore inner, HeldReveal reveals) : ISecretStore
        {
            public Task<Secret> CreateAsync(string name, string value, SecretKind kind, string? description, CancellationToken ct) => inner.CreateAsync(name, value, kind, description, ct);
            public Task UpdateValueAsync(Guid secretId, string value, CancellationToken ct) => inner.UpdateValueAsync(secretId, value, ct);
            public Task DeleteAsync(Guid secretId, CancellationToken ct) => inner.DeleteAsync(secretId, ct);

            public async Task<string> RevealAsync(Guid secretId, string purpose, CancellationToken ct)
            {
                await reveals.WaitAsync(ct);
                return await inner.RevealAsync(secretId, purpose, ct);
            }
        }
    }
}
