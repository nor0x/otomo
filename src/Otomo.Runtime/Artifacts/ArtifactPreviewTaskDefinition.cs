using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Outputs;
using Otomo.Durable;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Runtime.Artifacts;

/// <summary>State of <c>otomo.artifact.preview</c>: the office file of one version.</summary>
public sealed class ArtifactPreviewState
{
    public Guid ArtifactId { get; set; }
    public Guid VersionId { get; set; }
    public Guid AgentId { get; set; }
    public Guid? ThreadId { get; set; }
    public int VersionNumber { get; set; }
    public string Title { get; set; } = "";
    public OutputKind Kind { get; set; }

    /// <summary>The office file's path in the version and its blob.</summary>
    public string Path { get; set; } = "";
    public string BlobHash { get; set; } = "";
    public long SizeBytes { get; set; }

    /// <summary>The preview file's ID, chosen when the task starts so a rerun creates the same file.</summary>
    public Guid PreviewFileId { get; set; }
}

/// <summary>
/// <c>otomo.artifact.preview</c> (spec 14 §5.4): a PDF preview of a Docx/Xlsx/Pptx version. The conversion runs inside
/// the agent's sandbox, never in the server: when the sandbox has the <c>office-convert</c> capability, the file is
/// copied to <c>~/.otomo/preview/&lt;versionId&gt;/</c> and converted with <c>soffice --headless --convert-to pdf</c>
/// (with its own profile, so parallel conversions do not share one). The PDF is checked to start with <c>%PDF</c>,
/// stored as a blob (memoized, so a rerun does not convert again) and projected as the version's preview; an
/// <c>artifact.updated</c> event tells open UIs. Every failure is logged and ends the task: the UI then offers download only.
/// The conversion output is untrusted, like the file: it is only stored and served, never read as instructions.
/// </summary>
public sealed partial class ArtifactPreviewTaskDefinition(ILogger<ArtifactPreviewTaskDefinition> log) : TaskDefinition<ArtifactPreviewState>
{
    public const string KindName = "otomo.artifact.preview";
    public const string Capability = "office-convert";
    public const string PreviewRoot = "/home/agent/.otomo/preview";

    /// <summary>Office files above this are not converted.</summary>
    public const long MaxInputBytes = 100L * 1024 * 1024;

    /// <summary>Previews above this are not stored.</summary>
    public const long MaxPreviewBytes = 100L * 1024 * 1024;

    public const int ConvertTimeoutSeconds = 180;

    public override string Name => KindName;

    public override string InitialPhase => "convert";

    /// <summary>LibreOffice takes a while to start and convert a large deck.</summary>
    public override TimeSpan LeaseDuration => TimeSpan.FromMinutes(4);

    public override IReadOnlyDictionary<string, PhaseHandler<ArtifactPreviewState>> Phases => field ??= new Dictionary<string, PhaseHandler<ArtifactPreviewState>>
    {
        ["convert"] = ConvertAsync,
    };

    /// <summary>The preview task for a version, or null when its kind has no preview or it has no office file.</summary>
    public static ArtifactPreviewState? StateFor(PreparedVersion version, PublishContext context, int versionNumber)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(context);
        if (!OutputKinds.IsOffice(version.Kind))
        {
            return null;
        }
        var mime = OutputKinds.MimeTypeOf(version.Kind);
        var file = version.Files.FirstOrDefault(f => f.Path == version.EntryPath && f.MimeType == mime) ?? version.Files.FirstOrDefault(f => f.MimeType == mime);
        return file is null ? null : new ArtifactPreviewState
        {
            ArtifactId = version.ArtifactId,
            VersionId = version.VersionId,
            AgentId = context.AgentId,
            ThreadId = context.ThreadId,
            VersionNumber = versionNumber,
            Title = version.Title,
            Kind = version.Kind,
            Path = file.Path,
            BlobHash = file.BlobHash,
            SizeBytes = file.SizeBytes,
            PreviewFileId = Guid.CreateVersion7(),
        };
    }

    private async Task<PhaseOutcome<ArtifactPreviewState>> ConvertAsync(TaskContext<ArtifactPreviewState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        using var scope = log.BeginScope(new Dictionary<string, object> { ["ArtifactId"] = s.ArtifactId, ["VersionId"] = s.VersionId, ["AgentId"] = s.AgentId });
        if (s.SizeBytes > MaxInputBytes)
        {
            LogSkipped("the file is too large");
            return PhaseOutcome<ArtifactPreviewState>.Complete(s);
        }
        if (ctx.Services.GetService<ISandboxManager>() is not { } manager)
        {
            LogSkipped("this server has no sandbox provider");
            return PhaseOutcome<ArtifactPreviewState>.Complete(s);
        }
        BlobRef? pdf;
        try
        {
            pdf = await ctx.MemoAsync("pdf", c => ConvertInSandboxAsync(ctx.Services, manager, s, c), ct);
        }
        catch (OtomoException ex)
        {
            LogFailed(ex.ErrorCode);
            return PhaseOutcome<ArtifactPreviewState>.Complete(s);
        }
        if (pdf is null)
        {
            return PhaseOutcome<ArtifactPreviewState>.Complete(s);
        }
        var name = System.IO.Path.GetFileNameWithoutExtension(s.Path[(s.Path.LastIndexOf('/') + 1)..]);
        ctx.Tx.Project(new ArtifactPreviewStored(s.ArtifactId, s.VersionId, s.PreviewFileId, pdf.Sha256, (name.Length == 0 ? "preview" : name) + ".pdf", pdf.SizeBytes));
        var data = new ArtifactEventData(s.ArtifactId, s.VersionId, s.VersionNumber, s.Title, s.Kind, s.AgentId, s.ThreadId);
        ctx.Tx.Emit(RuntimeTopics.Workspace, ArtifactEvents.Updated, data);
        if (s.ThreadId is { } threadId)
        {
            ctx.Tx.Emit(RuntimeTopics.Thread(threadId), ArtifactEvents.Updated, data);
        }
        LogStored(pdf.SizeBytes);
        return PhaseOutcome<ArtifactPreviewState>.Complete(s);
    }

    /// <summary>The stored PDF, or null when the sandbox cannot convert or the conversion produced no PDF.</summary>
    private async Task<BlobRef?> ConvertInSandboxAsync(IServiceProvider services, ISandboxManager manager, ArtifactPreviewState s, CancellationToken ct)
    {
        var session = await manager.GetSessionAsync(s.AgentId, ct);
        var health = await session.HealthAsync(ct);
        if (!health.Capabilities.Contains(Capability, StringComparer.Ordinal))
        {
            LogSkipped("the sandbox image has no office-convert capability");
            return null;
        }
        var blobs = services.GetRequiredService<IBlobStore>();
        var folder = $"{PreviewRoot}/{s.VersionId:N}";
        var extension = OutputKinds.Name(s.Kind);
        // Fixed names inside a folder of our own: nothing from the artifact reaches the command line.
        var input = $"{folder}/input.{extension}";
        try
        {
            await using (var content = await blobs.OpenReadAsync(s.BlobHash, ct))
            {
                await session.WriteFileAsync(input, content, null, ct);
            }
            var result = await session.ExecAsync(new ExecRequest
            {
                Command = $"soffice --headless --norestore -env:UserInstallation=file://{folder}/profile --convert-to pdf --outdir {folder} {input}",
                Cwd = folder,
                TimeoutSeconds = ConvertTimeoutSeconds,
                MaxOutputBytes = 16 * 1024,
            }, ct);
            if (result.TimedOut || result.ExitCode != 0)
            {
                LogConversionFailed(result.ExitCode, result.TimedOut);
                return null;
            }
            var output = $"{folder}/input.pdf";
            FileStat stat;
            try
            {
                stat = await session.StatAsync(output, ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
            {
                LogConversionFailed(result.ExitCode, timedOut: false);
                return null;
            }
            if (stat.Type != FileTypes.File || stat.Size > MaxPreviewBytes)
            {
                LogSkipped("the preview is not a regular file or too large");
                return null;
            }
            var pdf = await session.ReadFileAsync(output, 0, MaxPreviewBytes, ct);
            if (!pdf.Data.AsSpan().StartsWith("%PDF-"u8))
            {
                LogSkipped("the conversion output is not a PDF");
                return null;
            }
            return await blobs.PutAsync(new MemoryStream(pdf.Data, writable: false), ct);
        }
        finally
        {
            try
            {
                await session.DeleteFileAsync(folder, recursive: true, CancellationToken.None);
            }
            catch (OtomoException)
            {
                // Best effort: the folder is the sandbox's scratch space.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No preview for the artifact version: {Reason}")]
    private partial void LogSkipped(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The artifact preview failed ({ErrorCode})")]
    private partial void LogFailed(string errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LibreOffice could not convert the artifact (exit code {ExitCode}, timed out: {TimedOut})")]
    private partial void LogConversionFailed(int exitCode, bool timedOut);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stored the artifact preview ({SizeBytes} bytes)")]
    private partial void LogStored(long sizeBytes);
}
