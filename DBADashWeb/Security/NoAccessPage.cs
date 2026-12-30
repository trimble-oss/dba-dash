using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using System.Net;

namespace DBADashWeb.Security;

/// <summary>Tells someone who has signed in but has no access that this is what happened, whichever way they sign in.</summary>
public sealed class NoAccessPage(ILogger<NoAccessPage> logger) : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler standard = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (!result.Forbidden)
        {
            await standard.HandleAsync(next, context, policy, result);
            return;
        }
        var name = context.User.Identity?.Name ?? string.Empty;
        logger.LogWarning("{UserName} signed in but has no access", name);
        await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "No access", $"You are signed in as {name}, but don't have access to DBA Dash.  Ask whoever looks after it to give you access.");
    }
}

/// <summary>A page of text, for before there is an app to show.</summary>
public static class PlainPage
{
    private static string Html(string title, string text, string? link = null, string? linkText = null) =>
        $"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>{WebUtility.HtmlEncode(title)} - DBA Dash</title><link rel="stylesheet" href="/app.css"></head>
        <body class="plain"><main><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p>{(link == null ? "" : $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(linkText)}</a></p>")}</main></body></html>
        """;

    public static IResult Result(string title, string text, string link, string linkText) => Results.Content(Html(title, text, link, linkText), "text/html; charset=utf-8");

    public static Task WriteAsync(HttpContext context, int status, string title, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(Html(title, text));
    }
}
