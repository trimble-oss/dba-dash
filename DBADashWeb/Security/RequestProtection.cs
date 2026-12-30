namespace DBADashWeb.Security;

/// <summary>What applies to every request, before anyone signs in: HTTPS, requests from this site only, and headers that limit what a page can do.</summary>
public sealed class RequestProtection(RequestDelegate next, ILogger<RequestProtection> logger)
{
    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'self'; frame-ancestors 'none'";

    /// <summary>Limits what a page can do, and which sites can use it</summary>
    internal static void AddHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "same-origin"; // With no-referrer, browsers don't say which site a form is from, and it would be refused below
        headers["Permissions-Policy"] = "camera=(), geolocation=(), microphone=(), payment=(), usb=()";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.CacheControl = "no-store"; // Static files set their own
    }

    /// <summary>Browsers send Windows sign-ins, and open web sockets, for a page on any site.  They say which site it was.</summary>
    internal static bool IsFromAnotherSite(HttpRequest request) => request.Headers.Origin is { Count: > 0 } origin && !IsThisSite(request, origin.ToString());

    public async Task InvokeAsync(HttpContext context)
    {
        AddHeaders(context);

        if (!context.Request.IsHttps)
        {
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "HTTPS is needed", "DBA Dash is only available over HTTPS.  Check the address starts with https://");
            return;
        }

        if (IsFromAnotherSite(context.Request))
        {
            logger.LogWarning("Refused a request to {RequestPath} from another site, sent from {Address}", context.Request.Path.Value, context.Connection.RemoteIpAddress);
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "Not allowed", "This request came from another site.");
            return;
        }

        await next(context);
    }

    private static bool IsThisSite(HttpRequest request, string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var site)
        && Uri.Compare(uri, site, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
