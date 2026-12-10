using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Server.Api;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-02: Problem Details shapes for 400/404/409/412, cursors and ETags.</summary>
public sealed class ConventionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exceptions_map_to_problem_details()
    {
        await using var app = new OtomoAppFactory();
        app.ExtraServices = s => s.AddSingleton<IStartupFilter, ThrowingEndpointsStartupFilter>();
        using var client = await app.AuthenticatedClientAsync();

        await (await client.PostAsync("/api/test/concurrency", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        await (await client.PostAsync("/api/test/conflict", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "name_taken");
        await (await client.GetAsync("/api/test/nothing-here", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "not_found");

        var crash = await (await client.GetAsync("/api/test/crash", Ct)).ShouldBeProblemAsync(HttpStatusCode.InternalServerError, "internal_error");
        crash.Detail!.ShouldNotContain("secret internal detail");
    }

    [Fact]
    public async Task If_match_is_required_and_checked()
    {
        await using var app = new OtomoAppFactory();
        app.ExtraServices = s => s.AddSingleton<IStartupFilter, ThrowingEndpointsStartupFilter>();
        using var client = await app.AuthenticatedClientAsync();

        await (await client.PutAsync("/api/test/if-match", null, Ct)).ShouldBeProblemAsync((HttpStatusCode)428, "if_match_required");

        using var stale = new HttpRequestMessage(HttpMethod.Put, "/api/test/if-match");
        stale.Headers.TryAddWithoutValidation("If-Match", ETags.For(2));
        await (await client.SendAsync(stale, Ct)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");

        using var current = new HttpRequestMessage(HttpMethod.Put, "/api/test/if-match");
        current.Headers.TryAddWithoutValidation("If-Match", ETags.For(3));
        (await client.SendAsync(current, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public void Cursor_round_trips_and_rejects_garbage()
    {
        var id = Guid.CreateVersion7();
        var cursor = Cursor.From(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), id);
        Cursor.Decode(cursor.Encode()).ShouldBe(cursor);
        Should.Throw<Otomo.Core.OtomoException>(() => Cursor.Decode("%%%")).ErrorCode.ShouldBe("invalid_cursor");
    }

    [Fact]
    public void Page_request_builds_the_next_cursor_from_the_extra_row()
    {
        var page = PageRequest.From(2, null);
        var rows = new[] { 1, 2, 3 };
        var result = page.ToPage(rows, r => new Cursor(r, Guid.Empty), r => r * 10);
        result.Items.ShouldBe([10, 20]);
        Cursor.Decode(result.NextCursor!).SortKey.ShouldBe(2);
        page.ToPage(rows[..2], r => new Cursor(r, Guid.Empty), r => r).NextCursor.ShouldBeNull();
    }
}
