using System.Text;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Outputs;
using Otomo.OpenUi;

namespace Otomo.Runtime.Artifacts;

/// <summary>
/// The checks of an <c>openui</c> artifact version (spec 27 §4.2, §5.4): <c>index.oui</c> and nothing but data files under
/// <c>data/</c> (<c>.json</c>, <c>.csv</c>, at most 20 of 5 MB each), and a program that validates in the artifact context.
/// Errors are <see cref="OtomoException"/> <c>ui_invalid</c> with feedback for the model, built from codes and names only.
/// </summary>
public static class OpenUiArtifacts
{
    public const int MaxDataFiles = 20;
    public const long MaxDataFileBytes = 5L * 1024 * 1024;
    public const string DataFolder = "data/";

    public static async Task<OpenUiVersionInfo> CheckAsync(IReadOnlyList<StoredArtifactFile> files, IBlobStore blobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(blobs);
        var entry = files.FirstOrDefault(f => f.Path == OutputKinds.OpenUiEntry)
            ?? throw Invalid("An openui artifact needs the program in index.oui: publish content, or a folder that has index.oui.");
        var data = files.Where(f => f.Path != OutputKinds.OpenUiEntry).ToList();
        if (data.FirstOrDefault(f => !IsDataFile(f.Path)) is { } other)
        {
            throw Invalid($"An openui artifact has only index.oui and .json or .csv files under data/; '{Safe(other.Path)}' is neither.");
        }
        if (data.Count > MaxDataFiles)
        {
            throw Invalid($"An openui artifact can have at most {MaxDataFiles} data files.");
        }
        if (data.FirstOrDefault(f => f.SizeBytes > MaxDataFileBytes) is { } big)
        {
            throw Invalid($"Data files can be at most {MaxDataFileBytes / 1024 / 1024} MB; '{Safe(big.Path)}' is larger.");
        }
        if (entry.SizeBytes > OpenUiLimits.ProgramBytes)
        {
            throw Invalid($"index.oui can be at most {OpenUiLimits.ProgramBytes / 1024} KB. Make the UI smaller or move data into data/ files.");
        }
        string program;
        await using (var stream = await blobs.OpenReadAsync(entry.BlobHash, ct))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            program = await reader.ReadToEndAsync(ct);
        }
        Validate(program, OpenUiContext.Artifact);
        var library = OpenUiLibrarySpec.Otomo;
        return new OpenUiVersionInfo(library.Id ?? "otomo", library.Version, library.LangVersion ?? "1.0");
    }

    /// <summary>Validates one program; throws <c>ui_invalid</c> with the feedback when it has errors.</summary>
    public static void Validate(string program, OpenUiContext context, IOpenUiValidator? validator = null)
    {
        var result = (validator ?? new OpenUiValidator()).Validate(program, context);
        if (!result.IsValid)
        {
            throw Invalid("The UI program is not valid; nothing was published.\n" + OpenUiFeedback.Format(result.Errors.Select(e => (0, e))));
        }
    }

    private static bool IsDataFile(string path) =>
        path.StartsWith(DataFolder, StringComparison.Ordinal) && path.Length > DataFolder.Length
        && (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));

    /// <summary>File names are the agent's own, but keep them short and printable in feedback.</summary>
    private static string Safe(string path) => new([.. path.Take(120).Select(c => char.IsControl(c) ? '?' : c)]);

    private static OtomoException Invalid(string message) => new("ui_invalid", message);
}
