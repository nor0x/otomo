using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Persistence.References;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class ReferenceGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Deleting_a_skill_used_by_a_current_version_returns_in_use_with_agent_names(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await database.AddDefaultWorkspaceAsync();
        var skillId = Guid.CreateVersion7();
        await InterceptorAndFilterTests.AddAgentAsync(database, "Writer", new AgentConfig { SkillIds = [skillId] });
        await InterceptorAndFilterTests.AddAgentAsync(database, "Analyst", new AgentConfig { SkillIds = [skillId] });
        await InterceptorAndFilterTests.AddAgentAsync(database, "Other", new AgentConfig());

        await using var db = database.CreateContext();
        var guard = new ReferenceGuard(db);
        var error = await Should.ThrowAsync<OtomoException>(() => guard.EnsureUnreferencedAsync(ReferencedKind.Skill, skillId, Ct));

        error.ErrorCode.ShouldBe("in_use");
        error.StatusCode.ShouldBe(409);
        error.Details["agents"].ShouldBe(new[] { "Analyst", "Writer" });

        await guard.EnsureUnreferencedAsync(ReferencedKind.Skill, Guid.CreateVersion7(), Ct);
    }

    [Fact]
    public void Each_kind_is_found_in_the_config()
    {
        var id = Guid.CreateVersion7();
        var model = new ModelRef(id, "m");
        ReferenceGuard.References(new AgentConfig { McpServers = [new McpBinding(id)] }, ReferencedKind.McpServer, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { Knowledge = new() { KnowledgeBaseIds = [id] } }, ReferencedKind.KnowledgeBase, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { OutputTypeId = id }, ReferencedKind.OutputType, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { Model = new() { Fallbacks = [model] } }, ReferencedKind.ProviderConnection, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { Sandbox = new() { TemplateId = id } }, ReferencedKind.SandboxTemplate, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { Harness = new() { ExternalCli = new() { ApiKeySecretId = id } } }, ReferencedKind.Secret, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig { Delegation = new() { AllowedAgentIds = [id] } }, ReferencedKind.Agent, id).ShouldBeTrue();
        ReferenceGuard.References(new AgentConfig(), ReferencedKind.Skill, id).ShouldBeFalse();
    }
}
