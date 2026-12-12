using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Backroom.BuildingBlocks.Application.Accounts;
using Backroom.BuildingBlocks.Presentation.Errors;
using Backroom.BuildingBlocks.Presentation.Organizations;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Presentation;

public static partial class MessagingEndpoints
{
    // The Links tab (behind Features:RichText): read access as for history, newest first, keyset-paged.
    private static void MapLinkEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/links", ListLinksAsync).InOrganization();

    private static async Task<IResult> ListLinksAsync(
        Guid conversationId, string? before, int? limit, ICurrentAccount account, LinkTabService links, CancellationToken cancellationToken)
    {
        var result = await links.ListAsync(account.AccountId, conversationId, before, limit, cancellationToken);
        return result.ToHttpResult(page => TypedResults.Ok(new LinksResponse(
            [.. page.Links.Select(link => new LinkResponse(link.MessageId, link.Url, link.Host, link.AuthorAccountId, link.CreatedAt))], page.Next)));
    }
}
