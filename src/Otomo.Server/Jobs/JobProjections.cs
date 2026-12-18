using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;

namespace Otomo.Server.Jobs;

/// <summary>Applies the job projections (spec 16) inside the durable commit's transaction.</summary>
internal static class JobProjections
{
    public static async Task<bool> TryApplyAsync(object change, OtomoDbContext db, CancellationToken ct)
    {
        switch (change)
        {
            case JobRunCreated c:
                db.JobRuns.Add(new JobRun
                {
                    Id = c.JobRunId,
                    JobId = c.JobId,
                    TriggerId = c.TriggerId,
                    TriggerKind = c.TriggerKind,
                    OccurrenceKey = c.OccurrenceKey,
                    Status = c.Status,
                    Input = c.Input is null ? null : JsonSerializer.SerializeToElement(c.Input, OtomoJson.Options),
                    CompletedAt = c.Status.IsTerminal() ? c.At : null,
                    ErrorMessage = Cut(c.ErrorMessage),
                    CreatedAt = c.At,
                });
                return true;

            case JobRunChanged c:
                if (await db.JobRuns.FindAsync([c.JobRunId], ct) is { } run)
                {
                    run.Status = c.Status ?? run.Status;
                    run.Attempt = c.Attempt ?? run.Attempt;
                    run.ThreadId = c.ThreadId ?? run.ThreadId;
                    run.RunId = c.RunId ?? run.RunId;
                    run.StartedAt = c.StartedAt ?? run.StartedAt;
                    run.CompletedAt = c.CompletedAt ?? run.CompletedAt;
                    run.ErrorMessage = c.ErrorMessage is null ? run.ErrorMessage : Cut(c.ErrorMessage);
                }
                return true;

            case JobTriggerScheduled c:
                if (await db.JobTriggers.FindAsync([c.TriggerId], ct) is { } scheduled)
                {
                    scheduled.NextFireAt = c.NextFireAt;
                    scheduled.DurableTaskId = c.DurableTaskId;
                }
                return true;

            case JobTriggerFired c:
                if (await db.JobTriggers.FindAsync([c.TriggerId], ct) is { } fired)
                {
                    fired.LastFiredAt = c.FiredAt;
                    fired.NextFireAt = c.NextFireAt;
                }
                return true;

            default:
                return false;
        }
    }

    private static string? Cut(string? message) => message is { Length: > 2000 } ? message[..2000] : message;
}
