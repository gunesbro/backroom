using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Backroom.BuildingBlocks.Presentation.Persistence;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The <c>409 messaging.read_state_stale</c> answer of an automatic read with an older version (docs/contracts/phase-2.md, flow 3). Unlike
/// every other error it is not a failure of the request: what was shown still moved <c>seen_seq</c> (owner decision 20), and that write and
/// its <c>SeenChanged</c> must be committed and published. It says so explicitly with <see cref="ICommitsOnErrorStatus"/>, which the
/// unit-of-work and live-event filters honour. Use it for this answer only (an architecture test checks it is the only one).
/// </summary>
internal sealed class StaleReadStateResult(ProblemHttpResult problem) : IResult, IStatusCodeHttpResult, ICommitsOnErrorStatus
{
    public int? StatusCode => problem.StatusCode;

    public Task ExecuteAsync(HttpContext httpContext) => problem.ExecuteAsync(httpContext);
}
