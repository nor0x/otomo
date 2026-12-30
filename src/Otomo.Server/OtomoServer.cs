using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Durable.EntityFrameworkCore;
using Otomo.ExternalHarness;
using Otomo.Mcp;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Otomo.Providers;
using Otomo.Runtime;
using Otomo.Runtime.Skills;
using Otomo.Server.Agents;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Endpoints;
using Otomo.Server.Hosting;
using Otomo.Server.Knowledge;
using Otomo.Server.Mcp;
using Otomo.Server.Notifications;
using Otomo.Server.Observability;
using Otomo.Server.Providers;
using Otomo.Server.Realtime;
using Otomo.Server.Runtime;
using Otomo.Server.Sandboxes;
using Otomo.Server.Skills;
using Otomo.Speech;
using Scalar.AspNetCore;

namespace Otomo.Server;

/// <summary>
/// Composes the otomo server (spec 03 §5.1). <c>otomo-server</c> and the desktop app's embedded host both use it.
/// </summary>
public static class OtomoServer
{
    /// <summary>True while the build-time OpenAPI generator runs the app (spec 01 §5.4).</summary>
    public static bool IsGeneratingOpenApiDocument { get; } =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

    /// <summary>Origins of the native apps' web views (spec 21).</summary>
    private static readonly string[] NativeOrigins = ["https://0.0.0.1", "app://0.0.0.1"];

    public static WebApplicationBuilder CreateBuilder(string[] args, Action<OtomoHostOptions>? configure = null)
    {
        OtomoHostOptions? host = null;
        if (configure is not null)
        {
            host = new OtomoHostOptions();
            configure(host);
        }

        var builder = WebApplication.CreateBuilder(args);
        CommandLine.Apply(builder.Configuration, args, host);
        builder.WebHost.UseUrls((builder.Configuration["Otomo:Urls"] ?? new OtomoServerOptions().Urls).Split(';'));
        builder.AddOtomoLogging(writeFiles: !IsGeneratingOpenApiDocument);
        builder.AddOtomoTelemetry();
        AddServices(builder);
        return builder;
    }

    private static void AddServices(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddOptions<OtomoServerOptions>().Bind(builder.Configuration.GetSection(OtomoServerOptions.Section))
            // An empty value (e.g. `OTOMO__AUTH__SETUPTOKEN=` from a compose file) means "not set", never "the empty token".
            .PostConfigure(o =>
            {
                o.Auth.SetupToken = string.IsNullOrWhiteSpace(o.Auth.SetupToken) ? null : o.Auth.SetupToken;
                // D53: a server archive serves its bundled SPA unless a SPA root is configured (empty: no UI).
                o.SpaRoot ??= OtomoServerOptions.DefaultSpaRoot(o.Mode, AppContext.BaseDirectory);
            })
            .ValidateOnStart();
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            // Numbers are numbers: no "123" strings on input, and integer (not integer|string) in OpenAPI.
            o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
        });

        // Storage
        services.AddHttpContextAccessor();
        services.AddScoped<IWorkspaceContext, HttpWorkspaceContext>();
        services.AddSingleton(sp => new OtomoDataPaths(IsGeneratingOpenApiDocument
            ? Path.Combine(Path.GetTempPath(), "otomo-openapi")
            : sp.GetRequiredService<IOptions<OtomoServerOptions>>().Value.ResolveDataDir()));
        services.AddOtomoPersistence(builder.Configuration);

        // Model providers (spec 04)
        services.AddOtomoProviders(builder.Configuration);
        services.AddScoped<IProviderStore, EfProviderStore>();
        services.AddScoped<AgentService>();
        services.AddScoped<Otomo.Runtime.SessionSecrets.IAgentSecretEnv, AgentSecretEnvService>();
        services.AddScoped<Otomo.Runtime.SessionSecrets.IAgentSecretKeeper, AgentSecretKeeper>();
        services.AddScoped<AgentProfileService>();
        services.AddScoped<Otomo.Runtime.Inputs.IApprovalRuleStore, ApprovalRuleStore>();
        services.AddScoped<AgentPackageService>();
        services.AddScoped<SkillService>();
        services.AddScoped<McpServerService>();
        services.AddSingleton<McpServerStatus>();
        services.AddSingleton<McpOAuthService>();
        services.AddSingleton<IMcpClientPool>(sp =>
        {
            var pool = new McpClientPool(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<McpServerStatus>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
            // Stdio sessions live in the sandbox: they close when it stops (spec 13 §6.2).
            if (sp.GetService<SandboxManager>() is { } sandboxes)
            {
                sandboxes.StatusChanged += e =>
                {
                    if (e.AgentId is not null && e.Status is Core.SandboxStatus.Stopped or Core.SandboxStatus.Suspended or Core.SandboxStatus.Failed or Core.SandboxStatus.Deleting)
                    {
                        _ = pool.CloseAgentAsync(e.AgentId!.Value);
                    }
                };
            }
            return pool;
        });
        services.AddScoped<McpConnectionFactory>();
        services.AddScoped<IMcpConnectionFactory>(sp => sp.GetRequiredService<McpConnectionFactory>());
        services.AddHttpClient(McpOAuthService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
        services.AddScoped<McpDiscoveryService>();
        // otomo's own MCP server (spec 13 §6.5): users at /mcp, agents through the sandbox host bridge.
        services.AddSingleton<Otomo.Sandbox.Bridge.IBridgeRoute, McpBridgeRoute>();
        services.AddSingleton<Otomo.Sandbox.Bridge.IBridgeRoute, Artifacts.PublishBridgeRoute>();
        services.AddMcpServer().WithHttpTransport(o =>
        {
            o.Stateless = true;
            o.ConfigureSessionOptions = (http, options, _) =>
            {
                var user = http.User.GetUserId() ?? throw Core.OtomoException.Forbidden("unauthorized", "Sign in to use otomo's MCP server.");
                OtomoMcpServer.Configure(options, new OtomoMcpCaller.User(user));
                return Task.CompletedTask;
            };
        });
        services.AddScoped<ISeedContributor, BuiltInSkillSeed>();
        services.AddScoped<ISkillContent>(sp => sp.GetRequiredService<SkillService>());

        // Output types and artifacts (spec 14)
        services.AddScoped<Outputs.OutputTypeService>();
        services.AddScoped<Artifacts.ArtifactService>();
        services.AddScoped<Artifacts.OpenUiArtifactService>();
        services.AddScoped<Otomo.Runtime.Outputs.IOutputTemplateContent, Outputs.OutputTemplateContent>();
        services.AddScoped<ISeedContributor, Outputs.BuiltInOutputTypeSeed>();
        services.AddScoped<Otomo.Runtime.Artifacts.IArtifactStore, Artifacts.EfArtifactStore>();
        services.AddOptions<Otomo.Runtime.Artifacts.ArtifactOptions>().Bind(builder.Configuration.GetSection(Otomo.Runtime.Artifacts.ArtifactOptions.Section));
        services.AddScoped<AgentTemplates>();

        // Jobs (spec 16)
        services.AddScoped<Jobs.JobManagementService>();
        services.AddScoped<Jobs.IJobScheduler, Jobs.JobScheduler>();

        // Settings & customization (spec 20)
        services.AddScoped<Workspaces.WorkspaceSettingsService>();
        services.AddScoped<Preferences.PreferenceService>();
        services.AddScoped<SlashCommands.SlashCommandService>();
        services.AddScoped<Home.HomePackService>();
        if (builder.Configuration[Home.DirectoryHomePackFetcher.ConfigKey] is { Length: > 0 } homeFetchDir)
        {
            services.AddSingleton<Home.IHomePackFetcher>(new Home.DirectoryHomePackFetcher(homeFetchDir));
        }
        else
        {
            services.AddSingleton<Home.IHomePackFetcher, Home.PublicHomePackFetcher>();
        }
        services.AddSingleton<Home.HomeGallery>();
        services.AddSingleton<Home.HomePackDownloader>();
        services.AddScoped<Home.HomeDataService>();
        services.AddScoped<Workspaces.WorkspacePackageService>();
        services.AddSingleton<About.AboutService>();
        services.AddScoped<RunTraceService>();
        services.AddScoped<UsageReportService>();
        services.AddSingleton<UsageTotalsCache>();
        services.AddScoped<LogQueryService>();
        services.AddSingleton<ServerUptime>();
        services.AddScoped<DiagnosticsService>();
        services.AddScoped<Secrets.SecretService>();
        services.AddSingleton<Backups.BackupService>();
        services.AddHostedService<Backups.BackupWorker>();
        services.AddSingleton<Backups.BackupScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<Backups.BackupScheduler>());
        // The server update notice (spec 25 §6.1, D69): GitHub's releases, anonymously; never an update itself.
        services.AddHttpClient(Updates.ServerUpdateChecker.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<Updates.ServerUpdateChecker>();
        services.AddHostedService(sp => sp.GetRequiredService<Updates.ServerUpdateChecker>());
        services.AddSingleton<Auth.Reauthentication>();
        services.AddScoped<Otomo.Runtime.Jobs.IJobStore, Jobs.EfJobStore>();
        services.AddOptions<Otomo.Runtime.Jobs.JobOptions>().Bind(builder.Configuration.GetSection(Otomo.Runtime.Jobs.JobOptions.Section));

        // Sandboxes (spec 09)
        services.AddOtomoSandboxes(builder.Configuration);

        // Knowledge (spec 11)
        services.AddOtomoKnowledge(builder.Configuration);

        // Speech to text (spec 29)
        services.AddOtomoSpeech(builder.Configuration, sp => Path.Combine(sp.GetRequiredService<OtomoDataPaths>().Root, "speech", "models"));
        services.AddScoped<Speech.SpeechSettingsService>();

        // API conventions
        services.AddProblemDetails(o => o.CustomizeProblemDetails = Problems.Customize);
        services.AddExceptionHandler<OtomoExceptionHandler>();
        services.AddOpenApi();
        services.AddOtomoRateLimits();
        services.AddCors(o => o.AddDefaultPolicy(policy => policy
            .SetIsOriginAllowed(origin => IsAllowedOrigin(origin, builder.Configuration.GetSection("Otomo:Cors:AllowedOrigins").Get<string[]>()))
            .AllowAnyHeader()
            .AllowAnyMethod()
            // The native apps' pages are another origin: they read ETags for If-Match and file names of downloads.
            .WithExposedHeaders(Microsoft.Net.Http.Headers.HeaderNames.ETag, Microsoft.Net.Http.Headers.HeaderNames.ContentDisposition)));
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
        });

        // Auth
        services.AddIdentityCore<User>(o =>
            {
                o.Password.RequiredLength = 8;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Lockout.AllowedForNewUsers = true;
                o.Lockout.MaxFailedAccessAttempts = 10;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                o.User.RequireUniqueEmail = false; // the embedded owner has no email
                o.Stores.SchemaVersion = IdentitySchemaVersions.Version3; // passkeys (spec 03 API-11)
            })
            .AddEntityFrameworkStores<OtomoDbContext>()
            .AddSignInManager();
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = OtomoAuth.PolicyScheme;
                o.DefaultChallengeScheme = OtomoAuth.PolicyScheme;
            })
            .AddPolicyScheme(OtomoAuth.PolicyScheme, "otomo", o => o.ForwardDefaultSelector = SelectScheme)
            .AddScheme<AuthenticationSchemeOptions, DeviceTokenHandler>(OtomoAuth.DeviceScheme, null)
            .AddScheme<AuthenticationSchemeOptions, EmbeddedTokenHandler>(OtomoAuth.EmbeddedScheme, null)
            .AddIdentityCookies();
        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "otomo.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
            o.ExpireTimeSpan = TimeSpan.FromDays(14);
            o.SlidingExpiration = true;
            // An API answers with status codes, never with redirects to a login page.
            o.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });
        // Keep the fresh-authentication time (D35) when the security stamp check re-creates the cookie's principal.
        services.Configure<SecurityStampValidatorOptions>(o => o.OnRefreshingPrincipal = context =>
        {
            if (context.CurrentPrincipal?.FindFirst(Auth.Reauthentication.ConfirmedAtClaim) is { } confirmed
                && context.NewPrincipal?.Identity is System.Security.Claims.ClaimsIdentity identity)
            {
                identity.AddClaim(new System.Security.Claims.Claim(confirmed.Type, confirmed.Value));
            }
            return Task.CompletedTask;
        });
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        services.AddSingleton<SetupState>();
        services.AddSingleton<OperatorConsole>();
        services.AddSingleton<SpaContentSecurityPolicy>();
        services.AddSingleton<PairingService>();

        // Realtime
        services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddScoped<TopicAuthorizer>();
        services.AddScoped<IEventPublisher, HubEventPublisher>();

        // Health and background work. StartupService is registered first so it finishes before the others start.
        services.AddHealthChecks()
            .AddCheck<DatabaseReadyCheck>("database", tags: ["ready"])
            .AddCheck<DurableHarnessReadyCheck>("durable", tags: ["ready"]);
        if (!IsGeneratingOpenApiDocument)
        {
            services.AddHostedService<StartupService>();
        }

        // Logs in the database (spec 18 OB-02). The writer starts early, so it stops late and stores the last events.
        // The sink itself is always registered: DiagnosticsService needs it, and in Development the host validates every
        // service on build, also while `dotnet build` generates openapi.json. Only then is it kept out of the pipeline.
        services.AddOptions<OtomoLoggingOptions>().Bind(builder.Configuration.GetSection(OtomoLoggingOptions.Section));
        services.AddSingleton<DatabaseLogSink>();
        if (!IsGeneratingOpenApiDocument)
        {
            services.AddSingleton<Serilog.Core.ILogEventSink>(sp => sp.GetRequiredService<DatabaseLogSink>());
            services.AddHostedService<DatabaseLogWriter>();
            services.AddHostedService<RetentionService>();
        }

        // Durable harness (spec 07), after StartupService so the database is migrated before the scheduler starts.
        // `dotnet build` runs the app to write openapi.json; then the scheduler must not start or touch a database.
        services.AddEfDurableStorage<OtomoDbContext>();
        services.AddSingleton<EventBroadcaster>();
        services.AddSingleton<IOutboxListener>(sp => sp.GetRequiredService<EventBroadcaster>());
        services.AddSingleton<IEphemeralSink, HubEphemeralSink>();
        services.AddOtomoDurable(o =>
        {
            builder.Configuration.GetSection(DurableHarnessOptions.Section).Bind(o);
            o.AutoStart = !IsGeneratingOpenApiDocument;
        });

        // Native agent runtime (spec 06): router, run/tool/title tasks, projections and agent status events.
        services.AddSingleton<IRuntimeEnvironment, ServerRuntimeEnvironment>();
        services.AddOtomoRuntime(o => builder.Configuration.GetSection(RuntimeOptions.Section).Bind(o));
        services.AddOptions<Otomo.Runtime.SessionSecrets.SessionSecretOptions>()
            .Bind(builder.Configuration.GetSection(Otomo.Runtime.SessionSecrets.SessionSecretOptions.Section));
        services.AddScoped<IRuntimeStore, EfRuntimeStore>();
        services.AddScoped<IProjectionHandler<OtomoDbContext>, RuntimeProjectionHandler>();
        services.AddScoped<ThreadService>();
        // External CLI agents (spec 08): adapters, status checks, install and the terminals that start a command.
        services.AddOtomoExternalHarness();
        services.AddSingleton<TerminalLaunches>();
        services.AddSingleton<Otomo.Server.CliAccounts.CliAccountService>();
        services.AddSingleton<Otomo.ExternalHarness.ICliAccountRuntime, Otomo.Server.CliAccounts.CliAccountRuntime>();
        services.AddSingleton<Otomo.Server.CliAccounts.CliAccountChanges>();
        services.AddSingleton<Otomo.Server.CliAccounts.CliAccountBroadcaster>();
        services.AddSingleton<IOutboxListener>(sp => sp.GetRequiredService<Otomo.Server.CliAccounts.CliAccountBroadcaster>());
        services.AddHostedService(sp => sp.GetRequiredService<Otomo.Server.CliAccounts.CliAccountBroadcaster>());
        // The CLIs' newest versions from the npm registry (spec 28 §6.12); never an install itself.
        services.AddHttpClient(Otomo.Server.CliAccounts.CliReleaseFeed.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<Otomo.Server.CliAccounts.CliReleaseFeed>();
        services.AddHostedService(sp => sp.GetRequiredService<Otomo.Server.CliAccounts.CliReleaseFeed>());
        // Automatic CLI updates (spec 28 §6.13): one durable task per account, kept by the scheduler.
        services.AddDurableTask<Otomo.Server.CliAccounts.CliUpdateTaskDefinition, Otomo.Server.CliAccounts.CliUpdateState>();
        services.AddSingleton<Otomo.Server.CliAccounts.CliUpdateScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<Otomo.Server.CliAccounts.CliUpdateScheduler>());
        // Orchestration (spec 17)
        services.AddScoped<Orchestration.DelegationDirectory>();
        services.AddScoped<Otomo.Runtime.Tools.IToolProvider, Orchestration.DelegationToolProvider>();
        services.AddSingleton<Otomo.Runtime.Tools.IToolProvider, Orchestration.WorkspaceControlToolProvider>();
        services.AddSingleton<AgentStatusChanges>();
        services.AddSingleton<AgentStatusBroadcaster>();
        services.AddSingleton<IOutboxListener>(sp => sp.GetRequiredService<AgentStatusBroadcaster>());
        services.AddSingleton<Mcp.CommitPulse>();
        services.AddSingleton<IOutboxListener>(sp => sp.GetRequiredService<Mcp.CommitPulse>());

        // Notifications (spec 15 §6.5): settings, Web Push, webhook channels, presence and the dispatcher.
        services.Configure<NotificationOptions>(builder.Configuration.GetSection(NotificationOptions.Section));
        services.AddHttpClient(NotificationSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<PresenceTracker>();
        services.AddSingleton<VapidKeyStore>();
        services.AddScoped<NotificationSettingsStore>();
        services.AddScoped<NotificationSender>();
        services.AddSingleton<NotificationDispatcher>();
        services.AddSingleton<IOutboxListener>(sp => sp.GetRequiredService<NotificationDispatcher>());
        if (IsGeneratingOpenApiDocument)
        {
            return;
        }
        services.AddHostedService(sp => sp.GetRequiredService<EventBroadcaster>());
        services.AddHostedService(sp => sp.GetRequiredService<AgentStatusBroadcaster>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
        services.AddHostedService<ParentProcessWatcher>();
        services.AddHostedService<BlobGarbageCollectionService>();
        services.AddHostedService<ModelCatalogRefreshService>();
        services.AddOtomoSandboxWorkers();
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var app = builder.Build();
        _ = app.Services.GetRequiredService<ServerUptime>(); // uptime counts from here
        var options = app.Services.GetRequiredService<IOptions<OtomoServerOptions>>().Value;

        // Embedded mode never honors X-Forwarded-*: the embedded token is accepted only from loopback clients (D47).
        if (options.Proxy.Trusted && options.Mode != OtomoHostMode.Embedded)
        {
            app.UseForwardedHeaders();
        }
        app.UseOtomoSecurityHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (!string.IsNullOrWhiteSpace(options.SpaRoot))
        {
            app.UseOtomoSpa(options.SpaRoot);
        }
        app.UseRouting();
        app.UseCors();
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseMiddleware<CsrfHeaderMiddleware>();
        app.UseMiddleware<SetupGateMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();

        app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
        if (app.Environment.IsDevelopment() || options.Api.ExposeDocs)
        {
            app.MapScalarApiReference("/api/docs", o => o.WithOpenApiRoutePattern("/openapi/{documentName}.json").WithTitle("otomo API"))
                .AllowAnonymous();
        }
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();

        app.MapMetaEndpoints();
        app.MapAuthEndpoints();
        app.MapPasskeyEndpoints();
        app.MapDeviceEndpoints();
        app.MapFileEndpoints();
        app.MapProviderEndpoints();
        app.MapCliAccountEndpoints();
        app.MapAgentEndpoints();
        app.MapExternalCliEndpoints();
        app.MapThreadEndpoints();
        app.MapRunEndpoints();
        app.MapUsageEndpoints();
        app.MapLogEndpoints();
        app.MapWorkspaceEndpoints();
        app.MapPreferenceEndpoints();
        app.MapSlashCommandEndpoints();
        app.MapHomeEndpoints();
        app.MapSecretEndpoints();
        app.MapBackupEndpoints();
        app.MapSpeechEndpoints();
        app.MapAboutEndpoints();
        app.MapOpenUiEndpoints();
        app.MapServerUpdateEndpoints();
        app.MapInputRequestEndpoints();
        app.MapSessionSecretEndpoints();
        app.MapApprovalTestEndpoints();
        app.MapSkillEndpoints();
        app.MapKnowledgeEndpoints();
        app.MapOutputTypeEndpoints();
        app.MapJobEndpoints();
        app.MapWebhookEndpoints();
        app.MapArtifactEndpoints();
        app.MapMcpServerEndpoints();
        app.MapMcp("/mcp");
        app.MapNotificationEndpoints();
        app.MapNotificationSettingsEndpoints();
        app.MapSandboxTemplateEndpoints();
        app.MapSandboxEndpoints();
        app.MapDiagnosticsEndpoints();
        app.MapInternalEndpoints();
        app.MapHub<EventsHub>(EventsHub.Path, o => o.Transports = HttpTransportType.WebSockets);
        return app;
    }

    /// <summary>Cookies by default; bearer tokens pick the device or embedded handler by prefix (spec 03 §5.5).</summary>
    private static string SelectScheme(HttpContext context)
    {
        var token = AuthTokens.GetBearerToken(context);
        if (token is null)
        {
            return IdentityConstants.ApplicationScheme;
        }
        return token.StartsWith(OtomoAuth.EmbeddedTokenPrefix, StringComparison.Ordinal) ? OtomoAuth.EmbeddedScheme : OtomoAuth.DeviceScheme;
    }

    /// <summary>Native app origins and <c>Otomo:Cors:AllowedOrigins</c> (also used for WebSocket origin checks).</summary>
    internal static bool IsAllowedOrigin(string origin, string[]? configured) =>
        NativeOrigins.Concat(configured ?? []).Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);
}
