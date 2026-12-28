using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Runtime.SessionSecrets;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Observability;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>SS-04: session secret values are replaced with <c>[secret:NAME]</c> before output is stored, shown or logged (spec 30 §6.6).</summary>
public sealed class SessionSecretRedactionServerTests
{
    private const string Marker = "[secret:GITHUB_TOKEN]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A random value per test run, so it can only be found where the code put it.
    private static readonly string Value = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    // `echo $GITHUB_TOKEN | base64`: the value plus a newline, encoded.
    private static readonly string Base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Value + "\n"));

    private static readonly object Ask = new { name = "GITHUB_TOKEN", reason = "I need a token to call the API.", allowedHosts = new[] { "api.github.com" } };

    [Fact]
    public async Task Tool_output_progress_arguments_and_logs_show_the_marker_instead_of_the_value()
    {
        var models = new ScriptedModels();
        // The model echoes the value back in its arguments too (as if it had seen it somewhere).
        models.Script(Turns.Tool("request_secret", Ask), Turns.Tool("echo_secret", new { note = $"token {Value}" }), Turns.Text("Done."));
        var sink = new CollectingSink();
        var events = new RecordingEventPublisher();
        string? argumentsSeen = null;
        var tool = new LambdaTool("echo_secret", (invocation, _) =>
        {
            argumentsSeen = invocation.Arguments.GetRawText();
            var store = invocation.Host.Services.GetRequiredService<ISessionSecretStore>();
            store.TryGet(invocation.ThreadId, invocation.AgentId, "GITHUB_TOKEN", out var secret).ShouldBeTrue();
            var value = secret.Reveal();
            invocation.Host.ReportProgress($"working with {value}");
            invocation.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Otomo.Runtime.TestTool")
                .LogWarning(new InvalidOperationException($"refused {value}"), "Called with {Header} after {Reason}", $"Bearer {value}", "a retry");
            return ValueTask.FromResult(new ToolResult(ToolResultStatus.Ok,
            [
                ToolContent.FromText($"$ echo $GITHUB_TOKEN\n{value}\n$ echo $GITHUB_TOKEN | base64\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(value + "\n"))}"),
                ToolContent.FromJson(JsonSerializer.SerializeToElement(new { headers = new { authorization = $"token {value}" } })),
            ]));
        }, ToolRisk.ReadOnly);
        await using var app = Create(models, [tool]);
        var extra = app.ExtraServices;
        app.ExtraServices = services =>
        {
            extra?.Invoke(services);
            services.AddSingleton<ILogEventSink>(sink);
            services.Replace(ServiceDescriptor.Singleton<IEventPublisher>(events));
        };
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Call the API")).RunId;
        InputRequestDto? pending = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={thread.Id}", OtomoJson.Options, Ct))!;
            pending = page.Items.Count > 0 ? page.Items[0] : null;
            return pending is not null;
        }, "a pending request");
        (await client.PostAsJsonAsync($"/api/input-requests/{pending!.Id}/secret", new { value = Value }, OtomoJson.Options, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        // What the tool ran with and what the model saw next.
        argumentsSeen.ShouldNotBeNull();
        argumentsSeen.ShouldNotContain(Value);
        argumentsSeen.ShouldContain(Marker);
        var context = models.For(ModelId).Requests[2];
        var output = context.Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        output.ShouldContain($"$ echo $GITHUB_TOKEN\n{Marker}");
        output.ShouldContain($"authorization\":\"token {Marker}");
        output.ShouldNotContain(Value);
        output.ShouldNotContain(Base64.TrimEnd('='));
        var calls = context.Messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).ToList();
        calls.ShouldNotBeEmpty();
        calls.ShouldAllBe(c => !JsonSerializer.Serialize(c.Arguments, OtomoJson.Options).Contains(Value, StringComparison.Ordinal));

        // The thread, the event stream and the logs.
        var entries = JsonSerializer.Serialize(await EntriesAsync(client, thread.Id), OtomoJson.Options);
        entries.ShouldNotContain(Value);
        entries.ShouldNotContain(Base64.TrimEnd('='));
        entries.ShouldContain(Marker);
        lock (events.Events)
        {
            events.Events.ShouldAllBe(e => !JsonSerializer.Serialize(e.Data, e.Data.GetType(), OtomoJson.Options).Contains(Value, StringComparison.Ordinal));
            events.Events.ShouldContain(e => e.Type == "toolCall.progress"
                && JsonSerializer.Serialize(e.Data, e.Data.GetType(), OtomoJson.Options).Contains(Marker, StringComparison.Ordinal));
        }
        var logged = sink.Events.Single(e => e.MessageTemplate.Text.StartsWith("Called with", StringComparison.Ordinal));
        logged.RenderMessage(System.Globalization.CultureInfo.InvariantCulture).ShouldBe($"Called with \"Bearer {Marker}\" after \"a retry\"");
        sink.Events.ShouldAllBe(e => !e.RenderMessage(null).Contains(Value, StringComparison.Ordinal));
        logged.Exception!.ToString().ShouldBe($"System.InvalidOperationException: refused {Marker}");
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            return await db.LogEvents.AnyAsync(e => e.Message.StartsWith("Called with"), Ct);
        }, "the stored log line");
        await using (var db = app.CreateDbContext())
        {
            var row = await db.LogEvents.SingleAsync(e => e.Message.StartsWith("Called with"), Ct);
            row.Message.ShouldContain(Marker);
            row.Exception.ShouldBe($"System.InvalidOperationException: refused {Marker}");
        }
        SessionSecretServerTests.FilesContaining(app.DataDir, Value).ShouldBeEmpty();
        SessionSecretServerTests.FilesContaining(app.DataDir, Base64.TrimEnd('=')).ShouldBeEmpty();
    }

    private sealed class OneSecret(string value) : ISecretRedactor
    {
        private readonly SecretPattern[] patterns = [.. SecretRedaction.PatternsOf(value, 8).Select(p => new SecretPattern(p, "GITHUB_TOKEN"))];

        public string Redact(Guid threadId, string text) => SecretRedaction.Apply(text, patterns);

        public JsonElement Redact(Guid threadId, JsonElement json) => SecretRedaction.Apply(json, patterns);

        public string RedactAll(string text) => SecretRedaction.Apply(text, patterns);
    }

    [Fact]
    public void The_enricher_redacts_strings_inside_objects_and_the_sink_redacts_templates_and_exceptions()
    {
        var redactor = new OneSecret(Value);
        var e = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Error, new InvalidOperationException($"failed with {Value}"),
            new MessageTemplateParser().Parse("Request {Url} {Request}"),
        [
            new LogEventProperty("Url", new ScalarValue($"https://api.example.com/?key={Uri.EscapeDataString(Value)}")),
            new LogEventProperty("Count", new ScalarValue(3)),
            new LogEventProperty("Request", new StructureValue(
            [
                new LogEventProperty("Body", new ScalarValue($"{{\"token\":\"{Value}\"}}")),
                new LogEventProperty("Parts", new SequenceValue([new ScalarValue(Base64)])),
                new LogEventProperty("Map", new DictionaryValue([new(new ScalarValue("k"), new ScalarValue(Value))])),
            ])),
        ]);

        new SessionSecretEnricher(redactor).Enrich(e, null!);

        var rendered = e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture);
        rendered.ShouldNotContain(Value);
        rendered.ShouldNotContain(Base64.TrimEnd('='));
        rendered.ShouldContain($"key={Marker}");
        ((ScalarValue)e.Properties["Count"]).Value.ShouldBe(3);
        var row = DatabaseLogSink.ToRow(SessionSecretSink.Redacted(e, redactor));
        row.Message.ShouldNotContain(Value);
        row.Exception!.ShouldStartWith($"System.InvalidOperationException: failed with {Marker}");
        row.Properties!.Value.GetRawText().ShouldNotContain(Value);
        SessionSecretSink.Redacted(e, redactor).Exception!.Message.ShouldNotContain(Value);

        // A value written into the template itself.
        var formatted = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse($"Using {Value} for {{Count}}"),
            [new LogEventProperty("Count", new ScalarValue(2))]);
        var collected = new CollectingSink();
        new SessionSecretSink(collected, redactor).Emit(formatted);
        collected.Events.Single().RenderMessage(System.Globalization.CultureInfo.InvariantCulture).ShouldBe($"Using {Marker} for 2");

        // Nothing to redact: the same event.
        var clean = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, new InvalidOperationException("plain"), new MessageTemplateParser().Parse("plain"), []);
        SessionSecretSink.Redacted(clean, redactor).ShouldBeSameAs(clean);
    }
}
