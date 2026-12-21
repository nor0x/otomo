using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;

namespace Otomo.Speech;

public enum LocalSpeechModelState { NotDownloaded, Downloading, Ready, Failed }

/// <summary>A catalog model and what is on disk (spec 29 §5.2 <c>LocalSpeechModelDto</c>).</summary>
public sealed record LocalSpeechModelStatus(LocalSpeechModel Model, LocalSpeechModelState State, long DownloadedBytes, string? Error);

/// <summary>The local models in <c>&lt;DataDir&gt;/speech/models/</c> and their downloads (spec 29 §5.4, §6.3). Singleton.</summary>
public interface ILocalSpeechModels
{
    IReadOnlyList<LocalSpeechModelStatus> List();

    /// <summary>Throws <c>speech_model_unknown</c> for an ID that is not in the catalog.</summary>
    LocalSpeechModelStatus Get(string id);

    /// <summary>Starts a download; does nothing while one runs or when the model is there.</summary>
    LocalSpeechModelStatus StartDownload(string id);

    /// <summary>Cancels a running download and deletes the file.</summary>
    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>The model's file, or null until it is downloaded.</summary>
    string? PathOf(string id);
}

/// <summary>
/// Downloads run in the background (not durable: a restart drops them, spec 29 §6.3) into <c>.part</c> files, are
/// checked against the catalog's size and SHA-256, then renamed. At most two run at once.
/// </summary>
public sealed class LocalSpeechModels : ILocalSpeechModels, IDisposable
{
    public const string HttpClientName = "otomo-speech-models";
    public const int MaxParallelDownloads = 2;
    private const string PartSuffix = ".part";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    private readonly LocalSpeechModelCatalog _catalog;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<LocalSpeechModels> _logger;
    private readonly SpeechOptions _options;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Download> _downloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _parallel = new(MaxParallelDownloads);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _cleaned;

    public LocalSpeechModels(IOptions<SpeechOptions> options, LocalSpeechModelCatalog catalog, IHttpClientFactory http, ILogger<LocalSpeechModels> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _catalog = catalog;
        _http = http;
        _logger = logger;
    }

    private string Folder => _options.ModelsDir;

    public IReadOnlyList<LocalSpeechModelStatus> List()
    {
        CleanOnce();
        return [.. _catalog.Models.Select(StatusOf)];
    }

    public LocalSpeechModelStatus Get(string id)
    {
        CleanOnce();
        return StatusOf(Require(id));
    }

    public string? PathOf(string id)
    {
        var model = _catalog.Find(id);
        if (model is null)
        {
            return null;
        }
        lock (_lock)
        {
            if (_downloads.ContainsKey(model.Id))
            {
                return null;
            }
        }
        var path = FilePath(model);
        return IsComplete(model, path) ? path : null;
    }

    public LocalSpeechModelStatus StartDownload(string id)
    {
        CleanOnce();
        var model = Require(id);
        lock (_lock)
        {
            if (_downloads.ContainsKey(model.Id) || IsComplete(model, FilePath(model)))
            {
                return StatusOf(model);
            }
            _failures.Remove(model.Id);
            var download = new Download(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
            _downloads[model.Id] = download;
            download.Task = Task.Run(() => RunAsync(model, download));
        }
        return StatusOf(model);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var model = Require(id);
        Download? download;
        lock (_lock)
        {
            _downloads.TryGetValue(model.Id, out download);
            _failures.Remove(model.Id);
        }
        if (download is not null)
        {
            try
            {
                await download.Cancellation.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // It finished meanwhile.
            }
            await download.Task!.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        TryDelete(FilePath(model));
        TryDelete(FilePath(model) + PartSuffix);
        _logger.LogInformation("Deleted the local speech model {SpeechModel}", model.Id);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        Task[] running;
        lock (_lock)
        {
            running = [.. _downloads.Values.Select(d => d.Task!)];
        }
        // Shutdown: give downloads a moment to delete their .part files.
        Task.WaitAll(running.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)).ToArray(), TimeSpan.FromSeconds(5));
        _shutdown.Dispose();
        _parallel.Dispose();
    }

    private async Task RunAsync(LocalSpeechModel model, Download download)
    {
        var ct = download.Cancellation.Token;
        var path = FilePath(model);
        var part = path + PartSuffix;
        string? error = null;
        try
        {
            await _parallel.WaitAsync(ct);
            try
            {
                error = await DownloadAsync(model, part, download, ct);
                if (error is null)
                {
                    File.Move(part, path, overwrite: true);
                    _logger.LogInformation("Downloaded the local speech model {SpeechModel} ({Bytes} bytes)", model.Id, model.SizeBytes);
                }
            }
            finally
            {
                _parallel.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("The download of the local speech model {SpeechModel} was cancelled", model.Id);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            error = ex is OperationCanceledException ? "The download stalled." : ex.Message;
            _logger.LogWarning(ex, "Could not download the local speech model {SpeechModel}", model.Id);
        }
        finally
        {
            if (error is not null || ct.IsCancellationRequested)
            {
                TryDelete(part);
            }
            lock (_lock)
            {
                _downloads.Remove(model.Id);
                if (error is not null)
                {
                    _failures[model.Id] = error;
                }
            }
            download.Cancellation.Dispose();
        }
    }

    /// <summary>Writes the file to <paramref name="part"/>; returns null when size and hash match, else the error.</summary>
    private async Task<string?> DownloadAsync(LocalSpeechModel model, string part, Download download, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var url = new Uri(_options.ModelBaseUrl.TrimEnd('/') + "/" + model.FileName);
        using var client = _http.CreateClient(HttpClientName);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            return $"The download failed with HTTP {(int)response.StatusCode}.";
        }
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, useAsync: true))
        {
            var buffer = new byte[81_920];
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                stall.CancelAfter(ReadTimeout);
                var read = await source.ReadAsync(buffer, stall.Token);
                if (read == 0)
                {
                    break;
                }
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                var total = Interlocked.Add(ref download.Bytes, read);
                if (total > model.SizeBytes)
                {
                    return "size_mismatch: the file is larger than expected.";
                }
            }
        }
        if (Interlocked.Read(ref download.Bytes) != model.SizeBytes)
        {
            return "size_mismatch: the file is smaller than expected.";
        }
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        return string.Equals(actual, model.Sha256, StringComparison.OrdinalIgnoreCase)
            ? null
            : "hash_mismatch: the file's SHA-256 is not the catalog's.";
    }

    private LocalSpeechModelStatus StatusOf(LocalSpeechModel model)
    {
        lock (_lock)
        {
            if (_downloads.TryGetValue(model.Id, out var download))
            {
                return new LocalSpeechModelStatus(model, LocalSpeechModelState.Downloading, Interlocked.Read(ref download.Bytes), null);
            }
            if (IsComplete(model, FilePath(model)))
            {
                return new LocalSpeechModelStatus(model, LocalSpeechModelState.Ready, model.SizeBytes, null);
            }
            return _failures.TryGetValue(model.Id, out var error)
                ? new LocalSpeechModelStatus(model, LocalSpeechModelState.Failed, 0, error)
                : new LocalSpeechModelStatus(model, LocalSpeechModelState.NotDownloaded, 0, null);
        }
    }

    private LocalSpeechModel Require(string id) =>
        _catalog.Find(id) ?? throw OtomoException.NotFound("speech_model_unknown", $"There is no local speech model '{id}'.");

    private string FilePath(LocalSpeechModel model) => Path.Combine(Folder, model.FileName);

    /// <summary>A file counts once its size matches; the hash was checked when it was downloaded (spec 29 §4.3).</summary>
    private static bool IsComplete(LocalSpeechModel model, string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == model.SizeBytes;
    }

    /// <summary>Leftover <c>.part</c> files of an earlier process are deleted once (spec 29 §6.3).</summary>
    private void CleanOnce()
    {
        lock (_lock)
        {
            if (_cleaned)
            {
                return;
            }
            _cleaned = true;
            if (Directory.Exists(Folder))
            {
                foreach (var part in Directory.EnumerateFiles(Folder, "*" + PartSuffix))
                {
                    TryDelete(part);
                }
            }
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Path}", path);
        }
    }

    private sealed class Download(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task? Task { get; set; }
        public long Bytes;
    }
}
