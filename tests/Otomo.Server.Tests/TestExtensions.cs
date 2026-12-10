using System.Net;
using Shouldly;

namespace Otomo.Server.Tests;

internal static class TestExtensions
{
    public static async Task<ProblemResponse> ShouldBeProblemAsync(this HttpResponseMessage response, HttpStatusCode status, string errorCode)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, text);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json", text);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemResponse>())!;
        problem.ErrorCode.ShouldBe(errorCode, text);
        problem.Status.ShouldBe((int)status);
        return problem;
    }
}
