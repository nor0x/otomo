using System.Runtime.InteropServices;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

/// <summary>
/// <see cref="ISecureTokenStore"/> on the freedesktop.org Secret Service (GNOME Keyring, KWallet, KeePassXC …) through
/// libsecret (D41, spec 21 §4). libsecret is already a dependency of WebKitGTK 6.0, so the app needs nothing more at run
/// time than a Secret Service provider on the session bus.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Each value is an item in the default collection with the schema <see cref="SchemaName"/> and the attribute
/// <c>key</c> (<c>otomo.profile.&lt;id&gt;.token</c>), labelled "otomo: &lt;key&gt;".</item>
/// <item>libsecret's synchronous calls block on D-Bus, so they run on the thread pool, never on the GTK thread.</item>
/// <item>No provider, a locked collection whose unlock prompt cannot be shown, or any other libsecret error throws
/// <see cref="SecureStorageUnavailableException"/> with libsecret's message (which names no stored value). There is
/// no fallback to a file.</item>
/// <item>The returned secret's memory is wiped by <c>secret_password_free</c>; the managed copy is the token the
/// active connection keeps anyway.</item>
/// </list>
/// The struct layout below is the 64-bit one; the Linux head is built for linux-x64 and linux-arm64 only (D40).
/// </remarks>
public sealed partial class LinuxSecretStore : ISecureTokenStore
{
    public const string SchemaName = "io.otomo.app.Secret";
    public const string KeyAttribute = "key";

    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGLib = "libglib-2.0.so.0";

    // SecretSchema: name, flags, 32 × { name, type }, reserved int, 7 reserved pointers (libsecret/secret-schema.h).
    private const int AttributeSize = 16;
    private const int SchemaSize = 8 + 8 + (32 * AttributeSize) + 8 + (7 * 8);
    private const int SecretSchemaNone = 0;
    private const int SecretSchemaAttributeString = 0;

    private static readonly Lazy<nint> s_schema = new(CreateSchema, LazyThreadSafetyMode.ExecutionAndPublication);

    public Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Task.Run(() => Lookup(key), ct);
    }

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return Task.Run(() => Store(key, value), ct);
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Task.Run(() => Clear(key), ct);
    }

    private static string? Lookup(string key)
    {
        var schema = Schema();
        var attributes = Attributes(key);
        try
        {
            var secret = secret_password_lookupv_sync(schema, attributes, 0, out var error);
            ThrowIfError(error);
            if (secret == 0)
            {
                return null;
            }
            try
            {
                return Marshal.PtrToStringUTF8(secret);
            }
            finally
            {
                secret_password_free(secret);
            }
        }
        finally
        {
            g_hash_table_unref(attributes);
        }
    }

    private static void Store(string key, string value)
    {
        var schema = Schema();
        var attributes = Attributes(key);
        try
        {
            var stored = secret_password_storev_sync(schema, attributes, "default", $"otomo: {key}", value, 0, out var error);
            ThrowIfError(error);
            if (stored == 0)
            {
                throw new SecureStorageUnavailableException("The Secret Service did not store the value.");
            }
        }
        finally
        {
            g_hash_table_unref(attributes);
        }
    }

    private static void Clear(string key)
    {
        var schema = Schema();
        var attributes = Attributes(key);
        try
        {
            // FALSE without an error means there was nothing to remove.
            _ = secret_password_clearv_sync(schema, attributes, 0, out var error);
            ThrowIfError(error);
        }
        finally
        {
            g_hash_table_unref(attributes);
        }
    }

    private static nint Schema()
    {
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8)
        {
            throw new SecureStorageUnavailableException("The Secret Service store needs 64-bit Linux.");
        }
        try
        {
            return s_schema.Value;
        }
        catch (DllNotFoundException e)
        {
            throw new SecureStorageUnavailableException("libsecret is not installed.", e);
        }
    }

    /// <summary>The schema, allocated once for the process (libsecret keeps a pointer to it).</summary>
    private static nint CreateSchema()
    {
        // Loads libsecret (DllNotFoundException without it) before anything is allocated.
        NativeLibrary.Load(LibSecret);
        var schema = Marshal.AllocHGlobal(SchemaSize);
        Marshal.Copy(new byte[SchemaSize], 0, schema, SchemaSize);
        Marshal.WriteIntPtr(schema, 0, Marshal.StringToCoTaskMemUTF8(SchemaName));
        Marshal.WriteInt32(schema, 8, SecretSchemaNone);
        Marshal.WriteIntPtr(schema, 16, Marshal.StringToCoTaskMemUTF8(KeyAttribute));
        Marshal.WriteInt32(schema, 16 + 8, SecretSchemaAttributeString);
        // The second attribute's name stays NULL: the end of the list.
        return schema;
    }

    /// <summary>A <c>GHashTable</c> of <c>{ key: &lt;key&gt; }</c> that owns copies of its strings.</summary>
    private static nint Attributes(string key)
    {
        var glib = NativeLibrary.Load(LibGLib);
        var table = g_hash_table_new_full(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"),
            NativeLibrary.GetExport(glib, "g_free"), NativeLibrary.GetExport(glib, "g_free"));
        g_hash_table_insert(table, g_strdup(KeyAttribute), g_strdup(key));
        return table;
    }

    private static void ThrowIfError(nint error)
    {
        if (error == 0)
        {
            return;
        }
        var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
        g_error_free(error);
        throw new SecureStorageUnavailableException($"The Secret Service failed: {message}");
    }

    [LibraryImport(LibSecret, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint secret_password_lookupv_sync(nint schema, nint attributes, nint cancellable, out nint error);

    [LibraryImport(LibSecret, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int secret_password_storev_sync(nint schema, nint attributes, string collection, string label, string password, nint cancellable, out nint error);

    [LibraryImport(LibSecret)]
    private static partial int secret_password_clearv_sync(nint schema, nint attributes, nint cancellable, out nint error);

    [LibraryImport(LibSecret)]
    private static partial void secret_password_free(nint password);

    [LibraryImport(LibGLib)]
    private static partial nint g_hash_table_new_full(nint hashFunc, nint keyEqualFunc, nint keyDestroyFunc, nint valueDestroyFunc);

    [LibraryImport(LibGLib)]
    private static partial void g_hash_table_insert(nint table, nint key, nint value);

    [LibraryImport(LibGLib)]
    private static partial void g_hash_table_unref(nint table);

    [LibraryImport(LibGLib, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint g_strdup(string value);

    [LibraryImport(LibGLib)]
    private static partial void g_error_free(nint error);
}
