using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Otomo.Server.Observability;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Collects every log event the server writes.</summary>
internal sealed class CollectingSink : ILogEventSink
{
    public ConcurrentQueue<LogEvent> Events { get; } = new();

    public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
}

internal static class LogEventExtensions
{
    public static object? Scalar(this LogEvent e, string name) =>
        e.Properties.TryGetValue(name, out var value) && value is ScalarValue scalar ? scalar.Value : null;
}

/// <summary>OB-01: Serilog setup, scopes inside runs, redaction.</summary>
public sealed class LoggingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Log_lines_written_inside_a_run_carry_the_agent_and_run_and_no_secrets()
    {
        var sink = new CollectingSink();
        var models = new ScriptedModels();
        models.Script(Turns.Tool("log_it"), Turns.Text("done"));
        var tool = new LambdaTool("log_it", (invocation, _) =>
        {
            var log = invocation.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Otomo.Runtime.TestTool");
            log.LogInformation("Calling the service as {User} with {ApiKey} and {Settings}", "bob", "sk-live-123",
                new Dictionary<string, string> { ["region"] = "eu", ["password"] = "hunter2" });
            return ValueTask.FromResult(ToolResult.Text("ok"));
        });
        await using var app = Create(models, [tool]);
        var extra = app.ExtraServices;
        app.ExtraServices = services =>
        {
            extra?.Invoke(services);
            services.AddSingleton<ILogEventSink>(sink);
        };
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "log something");
        await WaitForRunAsync(client, submitted.RunId, Otomo.Core.RunStatus.Completed);

        var e = sink.Events.Single(x => x.MessageTemplate.Text.StartsWith("Calling the service", StringComparison.Ordinal));
        e.Scalar(RuntimeLogScope.AgentId).ShouldBe(agentId);
        e.Scalar(RuntimeLogScope.RunId).ShouldBe(submitted.RunId);
        e.Scalar(RuntimeLogScope.ThreadId).ShouldBe(thread.Id);
        e.Scalar(RuntimeLogScope.WorkspaceId).ShouldBe(Otomo.Core.WellKnownIds.DefaultWorkspace);
        e.Scalar(RuntimeLogScope.ToolCallId).ShouldNotBeNull();
        e.Scalar("User").ShouldBe("bob");
        e.Properties.ShouldNotContainKey("ApiKey");
        var rendered = e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture);
        rendered.ShouldNotContain("sk-live-123");
        rendered.ShouldNotContain("hunter2");
        rendered.ShouldContain("eu");

        // The run's own phases log with the scope too (the model's lines go through Otomo.Runtime at Debug and above).
        sink.Events.Where(x => Equals(x.Scalar(RuntimeLogScope.RunId), submitted.RunId)).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("ApiKey", true)]
    [InlineData("api_key", true)]
    [InlineData("DeviceToken", true)]
    [InlineData("token", true)]
    [InlineData("ClientSecret", true)]
    [InlineData("Password", true)]
    [InlineData("VapidPrivateKey", true)]
    [InlineData("private_key", true)]
    [InlineData("OAuthAccessToken", true)]
    [InlineData("WebhookToken", true)]
    [InlineData("Authorization", true)]
    [InlineData("SecretEnv", true)]
    [InlineData("SecretHeaders", true)]
    [InlineData("BearerToken", true)]
    [InlineData("refresh_token", true)]
    [InlineData("code_verifier", true)]
    [InlineData("CodeVerifier", true)]
    [InlineData("client_secret", true)]
    [InlineData("OAuthCode", true)]
    [InlineData("InputTokens", false)]
    [InlineData("OutputTokenCount", false)]
    [InlineData("RunId", false)]
    [InlineData("TraceId", false)]
    public void Sensitive_names_are_recognized(string name, bool sensitive) => RedactingEnricher.IsSensitive(name).ShouldBe(sensitive);

    [Fact]
    public void Redaction_removes_sensitive_properties_also_inside_objects()
    {
        var e = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("x"),
        [
            new LogEventProperty("Password", new ScalarValue("p")),
            new LogEventProperty("InputTokens", new ScalarValue(12)),
            new LogEventProperty("Connection", new StructureValue(
            [
                new LogEventProperty("Name", new ScalarValue("openai")),
                new LogEventProperty("ApiKey", new ScalarValue("sk-1")),
                new LogEventProperty("Nested", new StructureValue([new LogEventProperty("refresh_token", new ScalarValue("r"))])),
            ])),
            new LogEventProperty("Headers", new SequenceValue([new DictionaryValue([new(new ScalarValue("Authorization-Token"), new ScalarValue("t"))])])),
        ]);

        new RedactingEnricher().Enrich(e, null!);

        e.Properties.Keys.ShouldBe(["InputTokens", "Connection", "Headers"], ignoreOrder: true);
        var connection = (StructureValue)e.Properties["Connection"];
        connection.Properties.Select(p => p.Name).ShouldBe(["Name", "Nested"]);
        ((StructureValue)connection.Properties[1].Value).Properties.ShouldBeEmpty();
        ((DictionaryValue)((SequenceValue)e.Properties["Headers"]).Elements[0]).Elements.ShouldBeEmpty();
    }

    [Fact]
    public void Levels_come_from_the_serilog_section_over_the_defaults()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:MinimumLevel:Default"] = "Warning",
            ["Serilog:MinimumLevel:Override:Otomo.Runtime"] = "Debug",
        }).Build();
        var levels = LevelMap.From(configuration);

        levels.Default.ShouldBe(LogEventLevel.Warning);
        levels.For("Otomo.Runtime.Tasks.RunTaskDefinition").ShouldBe(LogEventLevel.Debug);
        levels.For("Otomo.RuntimeX").ShouldBe(LogEventLevel.Warning);
        levels.For("Microsoft.AspNetCore.Routing").ShouldBe(LogEventLevel.Warning);
        levels.For("Microsoft.Hosting.Lifetime").ShouldBe(LogEventLevel.Information);
        levels.For((string?)null).ShouldBe(LogEventLevel.Warning);
        LevelMap.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Serilog:MinimumLevel"] = "Error" }).Build())
            .Default.ShouldBe(LogEventLevel.Error);
    }

    [Fact]
    public async Task The_server_writes_a_rolling_log_file_in_the_data_folder()
    {
        await using var app = new OtomoAppFactory(new Dictionary<string, string?> { ["Serilog:MinimumLevel:Default"] = "Information" });
        using var client = app.CreateWebClient();
        (await client.GetAsync("/api/meta", Ct)).EnsureSuccessStatusCode();
        await WaitUntilAsync(() => Task.FromResult(Directory.Exists(Path.Combine(app.DataDir, "logs"))
            && Directory.GetFiles(Path.Combine(app.DataDir, "logs"), "otomo-*.log").Length > 0), "the log file");
    }
}
