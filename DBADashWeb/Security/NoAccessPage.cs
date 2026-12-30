using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;
using System.Net;

namespace DBADashWeb.Security;

/// <summary>Tells someone who has signed in but has no access that this is what happened, whichever way they sign in.</summary>
public sealed class NoAccessPage(IOptions<SignInOptions> signIn, ILogger<NoAccessPage> logger) : IAuthorizationMiddlewareResultHandler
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
        if (context.User.Identity is AccessIdentity { IsUnknown: true })
        {
            await PlainPage.WriteAsync(context, StatusCodes.Status503ServiceUnavailable, "Try again later", "DBA Dash can't read who has access from its repository at the moment.  The details are in the web app's log.");
            return;
        }
        if (context.User.Identity is AccessIdentity { IsNotKerberos: true })
        {
            logger.LogWarning("{UserName} was refused from {Address}, as they signed in with NTLM and Authentication:KerberosOnly is set", name, context.Connection.RemoteIpAddress);
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "Kerberos is needed", "Your browser signed in with NTLM, which DBA Dash doesn't accept.  Use the address you were given for it, on a computer in the domain and not on the server itself.  If you did, ask whoever looks after DBA Dash to check that the address is set up for Kerberos.");
            return;
        }
        logger.LogWarning("{UserName} signed in from {Address} but has no access", name, context.Connection.RemoteIpAddress);
        // So that they get their groups again the next time, once they have been given access
        if (signIn.Value.IsOidc) await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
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
