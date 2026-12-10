using Microsoft.AspNetCore.Http;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Server.Auth;

namespace Otomo.Server.Hosting;

/// <summary>
/// The workspace of the current request (spec 03 §6, item 6): in v1 always the default workspace,
/// with the signed-in user's ID. Outside a request (background work) the user is null.
/// </summary>
internal sealed class HttpWorkspaceContext(IHttpContextAccessor accessor) : IWorkspaceContext
{
    public Guid WorkspaceId => WellKnownIds.DefaultWorkspace;

    public Guid? UserId => accessor.HttpContext?.User.GetUserId();
}
