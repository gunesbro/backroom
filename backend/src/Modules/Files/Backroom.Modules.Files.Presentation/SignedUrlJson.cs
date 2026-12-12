using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Backroom.Modules.Files.Presentation;

/// <summary>
/// <c>200 { url, expiresAt }</c> for a client that asked for JSON (<c>Accept: application/json</c>) and fetches the object itself, so a browser's
/// script never has to follow a cross-origin redirect. The same signed URL and headers as <see cref="SignedUrlRedirect"/>: no cache keeps the answer, the URL is
/// never written to a log, and it is not sent on as a referrer.
/// </summary>
internal sealed class SignedUrlJson(Uri url, DateTimeOffset expiresAt) : IResult, IStatusCodeHttpResult
{
    public int? StatusCode => StatusCodes.Status200OK;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        response.Headers.CacheControl = "no-store";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        await JsonSerializer.SerializeAsync(response.Body, new Body(url.AbsoluteUri, expiresAt), s_options, httpContext.RequestAborted);
    }

    private static readonly JsonSerializerOptions s_options = new(JsonSerializerDefaults.Web);

    private sealed record Body(string Url, DateTimeOffset ExpiresAt);
}
