using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Providers;
using Otomo.Server.Workspaces;
using Otomo.Speech;

namespace Otomo.Server.Speech;

/// <summary>What <c>PUT /api/speech/settings</c> saves (spec 28 §5.2).</summary>
public sealed record SpeechSettingsRequest(SpeechMode Mode, string? LocalModel, ModelRef? HostedModel, string? Language);

/// <summary>The speech settings with their readiness (spec 28 §5.2).</summary>
public sealed record SpeechSettingsDto(
    SpeechMode Mode, string LocalModel, ModelRef? HostedModel, string? Language,
    bool Ready, string? NotReadyReason, string? NotReadyMessage, bool LocalAvailable, int MaxAudioSeconds);

/// <summary>
/// The workspace's speech settings (spec 28 §4.1, §6.1): a part of <see cref="WorkspaceSettings"/> saved with the
/// workspace's ETag, like the backup schedule (spec 20).
/// </summary>
public sealed class SpeechSettingsService(
    OtomoDbContext db, WorkspaceSettingsService workspaces, ISpeechTranscriber transcriber, ILocalSpeechEngine engine,
    LocalSpeechModelCatalog catalog, IOptions<SpeechOptions> options)
{
    public async Task<(Workspace Workspace, SpeechSettingsDto Dto)> GetAsync(CancellationToken ct)
    {
        var workspace = await workspaces.GetAsync(ct);
        return (workspace, await ToDtoAsync(workspace.Settings.Speech, ct));
    }

    public async Task<SpeechSettings> GetSettingsAsync(CancellationToken ct) => (await workspaces.GetAsync(ct)).Settings.Speech;

    /// <summary>Validates and saves; <paramref name="ifMatch"/> is the workspace stamp the client saw. Readiness is not validated.</summary>
    public async Task<(Workspace Workspace, SpeechSettingsDto Dto)> SaveAsync(SpeechSettingsRequest request, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = await ValidateAsync(request, ct);
        var workspace = await workspaces.GetAsync(ct, tracking: true);
        db.Entry(workspace).Property(w => w.ConcurrencyStamp).OriginalValue = ifMatch;
        workspace.Settings = workspace.Settings with { Speech = settings };
        db.Entry(workspace).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);
        return (workspace, await ToDtoAsync(settings, ct));
    }

    public async Task<SpeechSettingsDto> ToDtoAsync(SpeechSettings settings, CancellationToken ct)
    {
        var readiness = await transcriber.CheckAsync(settings, ct);
        return new SpeechSettingsDto(settings.Mode, settings.LocalModel, settings.HostedModel, settings.Language,
            readiness.Ready, readiness.Reason, readiness.Message, engine.IsAvailable, options.Value.MaxAudioSeconds);
    }

    private async Task<SpeechSettings> ValidateAsync(SpeechSettingsRequest request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Mode))
        {
            throw OtomoException.Validation("invalid_speech_mode", "The speech mode must be Off, Local or Hosted.");
        }
        var localModel = string.IsNullOrWhiteSpace(request.LocalModel) ? SpeechSettings.DefaultLocalModel : request.LocalModel.Trim();
        if (catalog.Find(localModel) is null)
        {
            throw OtomoException.Validation("speech_model_unknown", $"There is no local speech model '{localModel}'.");
        }
        var language = string.IsNullOrWhiteSpace(request.Language) ? null : request.Language.Trim();
        if (language is not null && (language.Length != 2 || !language.All(char.IsAsciiLetterLower)))
        {
            throw OtomoException.Validation("invalid_language", "The language must be an ISO 639-1 code such as en or de.");
        }
        ModelRef? hosted = null;
        if (request.HostedModel is { } model)
        {
            var modelId = model.ModelId?.Trim() ?? "";
            if (modelId.Length is 0 or > 200)
            {
                throw OtomoException.Validation("invalid_model_id", "The transcription model needs an ID of at most 200 characters.");
            }
            var connection = await db.ProviderConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == model.ConnectionId, ct)
                ?? throw OtomoException.Validation("provider_not_found", "The transcription model's provider connection does not exist.");
            if (!SpeechSupport.Offers(connection.Kind))
            {
                throw SpeechSupport.NotSupported(connection.Name);
            }
            hosted = new ModelRef(connection.Id, modelId);
        }
        if (request.Mode == SpeechMode.Hosted && hosted is null)
        {
            throw OtomoException.Validation("speech_model_missing", "Choose a provider connection and a transcription model.");
        }
        return new SpeechSettings { Mode = request.Mode, LocalModel = localModel, HostedModel = hosted, Language = language };
    }
}
