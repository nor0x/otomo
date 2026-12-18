using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>The shared implementations of <see cref="ILocalPreferences"/> and <see cref="ISecureTokenStore"/>.</summary>
public sealed class ProfilePlatformStorageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"otomo-prefs-{Guid.CreateVersion7():N}");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Json_file_preferences_keep_values_in_a_private_file_across_instances()
    {
        var path = Path.Combine(_folder, JsonFilePreferences.FileName);
        using (var preferences = new JsonFilePreferences(path, new EmbeddedServerFiles()))
        {
            (await preferences.GetAsync("a", Ct)).ShouldBeNull();
            await preferences.SetAsync("a", "1", Ct);
            await preferences.SetAsync("b", "two", Ct);
            await preferences.RemoveAsync("a", Ct);
        }

        using var next = new JsonFilePreferences(path, new EmbeddedServerFiles());
        (await next.GetAsync("a", Ct)).ShouldBeNull();
        (await next.GetAsync("b", Ct)).ShouldBe("two");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(_folder).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Directory.GetFiles(_folder).ShouldBe([path], "no temporary file is left");
    }

    [Fact]
    public async Task A_broken_preferences_file_counts_as_empty_and_is_replaced_on_the_next_write()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, JsonFilePreferences.FileName);
        await File.WriteAllTextAsync(path, "{ not json", Ct);
        using var preferences = new JsonFilePreferences(path, new EmbeddedServerFiles());

        (await preferences.GetAsync("a", Ct)).ShouldBeNull();
        await preferences.SetAsync("a", "1", Ct);

        (await File.ReadAllTextAsync(path, Ct)).ShouldBe("""{"a":"1"}""");
    }

    [Fact]
    public async Task Essentials_preferences_use_the_otomo_container()
    {
        var essentials = new FakeEssentialsPreferences();
        var preferences = new EssentialsPreferences(essentials);

        await preferences.SetAsync("otomo.profiles", "{}", Ct);
        (await preferences.GetAsync("otomo.profiles", Ct)).ShouldBe("{}");
        await preferences.RemoveAsync("otomo.profiles", Ct);
        (await preferences.GetAsync("otomo.profiles", Ct)).ShouldBeNull();

        essentials.SharedNames.ShouldAllBe(n => n == EssentialsPreferences.SharedName);
    }

    [Fact]
    public async Task Essentials_secure_storage_passes_values_through_and_reports_failures_without_them()
    {
        var essentials = new FakeEssentialsSecureStorage();
        var store = new EssentialsSecureStorage(essentials);

        await store.SetAsync("otomo.profile.p.token", "otd_secret", Ct);
        (await store.GetAsync("otomo.profile.p.token", Ct)).ShouldBe("otd_secret");
        await store.RemoveAsync("otomo.profile.p.token", Ct);
        (await store.GetAsync("otomo.profile.p.token", Ct)).ShouldBeNull();

        essentials.Fails = true;
        var failure = await Should.ThrowAsync<SecureStorageUnavailableException>(() => store.SetAsync("k", "otd_secret", Ct));
        failure.Message.ShouldBe("The platform's secure storage failed (InvalidOperationException).");
        await Should.ThrowAsync<SecureStorageUnavailableException>(() => store.GetAsync("k", Ct));
        await Should.ThrowAsync<SecureStorageUnavailableException>(() => store.RemoveAsync("k", Ct));
    }

    private sealed class FakeEssentialsPreferences : IPreferences
    {
        private readonly Dictionary<string, object?> _values = [];

        public List<string?> SharedNames { get; } = [];

        public bool ContainsKey(string key, string? sharedName = null) => _values.ContainsKey(key);

        public void Remove(string key, string? sharedName = null)
        {
            SharedNames.Add(sharedName);
            _values.Remove(key);
        }

        public void Clear(string? sharedName = null) => _values.Clear();

        public void Set<T>(string key, T value, string? sharedName = null)
        {
            SharedNames.Add(sharedName);
            _values[key] = value;
        }

        public T Get<T>(string key, T defaultValue, string? sharedName = null)
        {
            SharedNames.Add(sharedName);
            return _values.TryGetValue(key, out var value) ? (T)value! : defaultValue;
        }
    }

    private sealed class FakeEssentialsSecureStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = [];

        public bool Fails { get; set; }

        public Task<string?> GetAsync(string key)
        {
            Fail();
            return Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);
        }

        public Task SetAsync(string key, string value)
        {
            Fail();
            _values[key] = value;
            return Task.CompletedTask;
        }

        public bool Remove(string key)
        {
            Fail();
            return _values.Remove(key);
        }

        public void RemoveAll() => _values.Clear();

        private void Fail()
        {
            if (Fails)
            {
                throw new InvalidOperationException("Keystore broken: otd_secret");
            }
        }
    }
}
