using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The <c>409 messaging.read_state_stale</c> answer of an automatic read with an older version (docs/contracts/phase-2.md, flow 3). Unlike
/// every other error it is not a failure of the request: what was shown still moved <c>seen_seq</c> (owner decision 20), and that write and
/// its <c>SeenChanged</c> must be committed and published. So this result deliberately does not expose its status code
/// (<see cref="IStatusCodeHttpResult"/>), which the unit-of-work and live-event filters read to roll back; it writes the 409 when it runs.
/// Use it for this answer only.
/// </summary>
internal sealed class StaleReadStateResult(ProblemHttpResult problem) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext) => problem.ExecuteAsync(httpContext);
}
