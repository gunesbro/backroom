using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Backroom.BuildingBlocks.Application.Persistence;

namespace Backroom.BuildingBlocks.Presentation.Persistence;

public static class RepeatableReadEndpointExtensions
{
    /// <summary>
    /// Makes the endpoint's unit of work begin with <c>REPEATABLE READ</c>, so that every read of the request sees one snapshot of the
    /// database (a full sync snapshot). Add it <b>before</b> the filter that begins the unit of work (<c>InOrganization()</c> or
    /// <c>WithUnitOfWork()</c>): the isolation level is fixed by the first statement of the transaction.
    /// </summary>
    public static TBuilder WithRepeatableRead<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(static (context, next) =>
        {
            context.HttpContext.RequestServices.GetRequiredService<UnitOfWorkIsolation>().RepeatableRead = true;
            return next(context);
        });
    }
}
