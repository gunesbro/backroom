using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.BuildingBlocks.Presentation.Authentication;
using Backroom.BuildingBlocks.Presentation.Errors;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// At most <see cref="SendRateLimitOptions.SendsPerWindow"/> sends (new messages and thread replies together) per account and
/// organization in <see cref="Window"/> (docs/contracts/phase-2.md, flow 2, "Rate limits"; <c>429 messaging.rate_limited</c> with
/// <c>Retry-After</c>). Refused requests and idempotent retries count too, so a client cannot loop around the limit. The counts are in
/// memory per instance (a distributed limiter comes with the deploy phase); the partition of an account that stops is released when
/// its window has passed.
/// </summary>
internal sealed class SendRateLimitPolicy(IOptions<SendRateLimitOptions> options) : IRateLimiterPolicy<string>
{
    public const string Name = "messaging-send";

    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private static readonly Error s_limited =
        Error.RateLimited("messaging.rate_limited", "Too many messages; try again in a few seconds.", Window);

    // Built once, so a send allocates no factory delegate of its own (the factory runs only when a partition is created).
    private readonly Func<string, SlidingWindowRateLimiterOptions> _limiterFactory = LimiterFactory(options.Value.SendsPerWindow);

    private static Func<string, SlidingWindowRateLimiterOptions> LimiterFactory(int permitLimit) =>
        _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = Window,
            SegmentsPerWindow = 5,
            QueueLimit = 0,
        };

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected { get; } = static async (context, _) =>
        await s_limited.ToProblem().ExecuteAsync(context.HttpContext);

    public RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // Authorization has run: the account is signed in.
        var account = httpContext.User.FindFirst(KeycloakClaims.Subject)?.Value;
        // The organization as a GUID, so every spelling of it shares one bucket; an unparsable one is answered 404 by the endpoint.
        if (string.IsNullOrEmpty(account) || !Guid.TryParse(httpContext.Request.RouteValues["orgId"]?.ToString(), out var organizationId))
        {
            return RateLimitPartition.GetNoLimiter(string.Empty);
        }

        return RateLimitPartition.GetSlidingWindowLimiter($"send:{organizationId:N}:{account}", _limiterFactory);
    }
}
