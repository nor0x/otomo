using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core.Abstractions;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Knowledge.Extraction;
using Otomo.Knowledge.Graph;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Context;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Knowledge;
using Otomo.Runtime.Tasks;
using Otomo.Runtime.Threads;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Runtime.Tools.Mcp;

namespace Otomo.Runtime;

public static class RuntimeServiceCollectionExtensions
{
    /// <summary>
    /// Registers the native agent runtime (spec 06): the thread submission router, the run, tool and title task definitions,
    /// the tool registry with the built-in tools, and the context builder. The host registers <see cref="IRuntimeStore"/>,
    /// the projection handler and, when it has one, its <see cref="IRuntimeEnvironment"/>.
    /// </summary>
    private static readonly Func<IServiceProvider, object> SessionSecretListener =
        sp => sp.GetRequiredService<SessionSecrets.SessionSecretStore>();

    public static IServiceCollection AddOtomoRuntime(this IServiceCollection services, Action<RuntimeOptions>? configure = null)
    {
        var options = services.AddOptions<RuntimeOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRuntimeEnvironment, NoSandboxEnvironment>();
        services.TryAddScoped<IAutoApprover, ModelAutoApprover>();
        services.TryAddScoped<IApprovalGate, PolicyApprovalGate>();
        services.TryAddSingleton<InputWaiters>();
        services.TryAddSingleton<InProcessInputs>();
        services.TryAddScoped<IMcpElicitation, McpElicitation>();
        services.TryAddScoped<IInputRequestService, InputRequestService>();
        services.AddOptions<SessionSecrets.SessionSecretOptions>();
        services.TryAddSingleton<SessionSecrets.SessionSecretStore>();
        services.TryAddSingleton<SessionSecrets.ISessionSecretStore>(sp => sp.GetRequiredService<SessionSecrets.SessionSecretStore>());
        services.TryAddSingleton<SessionSecrets.ISecretRedactor>(sp => sp.GetRequiredService<SessionSecrets.SessionSecretStore>());
        services.TryAddSingleton<SessionSecrets.IAgentSecretRedaction>(sp => sp.GetRequiredService<SessionSecrets.SessionSecretStore>());
        // A factory (the one store instance), which TryAddEnumerable can't tell apart: added once by hand.
        if (!services.Any(d => d.ServiceType == typeof(Otomo.Core.Abstractions.ISecretChangeListener) && d.ImplementationFactory == SessionSecretListener))
        {
            services.AddSingleton(typeof(Otomo.Core.Abstractions.ISecretChangeListener), SessionSecretListener);
        }
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.TryAddSingleton<PublicHttpFetcher>();
        services.TryAddSingleton<KnowledgeGraphLocks>();
        services.AddOptions<KnowledgeOptions>();
        services.AddOptions<Artifacts.ArtifactOptions>();
        services.TryAddScoped<Outputs.IOutputValidator, Outputs.OutputValidator>();
        services.TryAddSingleton<IDocumentExtractor, XbergDocumentExtractor>();

        services.TryAddSingleton<UpdatePlanTool>();
        services.TryAddSingleton<WaitTool>();
        services.TryAddSingleton<AskUserTool>();
        services.TryAddSingleton<RequestSecretTool>();
        services.TryAddSingleton<LoadSkillTool>();
        services.TryAddSingleton<WebFetchTool>();
        services.AddSingleton<IToolProvider, BuiltinToolProvider>();
        services.AddScoped<IToolProvider, SkillToolProvider>();
        services.TryAddSingleton<KnowledgeSearchTool>();
        services.TryAddSingleton<KnowledgeAddTool>();
        services.AddSingleton<IToolProvider, KnowledgeToolProvider>();
        services.AddScoped<IToolProvider, McpToolProvider>();
        services.TryAddSingleton<Browser.IBrowserLeaseService, Browser.BrowserLeaseService>();
        services.AddSingleton<IToolProvider, Tools.Browser.BrowserToolProvider>();
        services.TryAddScoped<IToolRegistry, ToolRegistry>();

        services.TryAddScoped<IContextBuilder>(sp => new ContextBuilder(sp.GetRequiredService<TimeProvider>(), sp.GetService<IFileService>()));
        services.TryAddScoped<RunContextLoader>();

        services.AddSubmissionRouter<ThreadSubmissionRouter>();
        services.AddDurableTask<RunTaskDefinition, RunState>();
        services.AddDurableTask<ToolTaskDefinition, ToolTaskState>();
        services.AddDurableTask<TitleTaskDefinition, TitleState>();
        services.AddDurableTask<KnowledgeIngestTaskDefinition, KnowledgeIngestState>();
        services.AddDurableTask<Artifacts.ArtifactPreviewTaskDefinition, Artifacts.ArtifactPreviewState>();
        services.AddDurableTask<KnowledgeReindexTaskDefinition, KnowledgeReindexState>();

        // Mentions (spec 23 §6.5): the mention task, which the thread router starts for messages to guests.
        services.AddDurableTask<Mentions.MentionTaskDefinition, Mentions.MentionState>();
        services.TryAddSingleton<Mentions.IMentionTaskStarter>(sp => sp.GetRequiredService<Mentions.MentionTaskDefinition>());

        // Jobs (spec 16); the host registers IJobStore.
        services.TryAddScoped<Jobs.IJobService, Jobs.JobService>();
        services.AddOptions<Jobs.JobOptions>();
        services.AddDurableTask<Jobs.JobRunTaskDefinition, Jobs.JobRunState>();
        services.AddDurableTask<Jobs.JobCronTaskDefinition, Jobs.JobCronState>();
        return services;
    }
}
