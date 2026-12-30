using System.Net;

namespace DBADashWeb.Security;

/// <summary>What applies to every request, before anyone signs in: HTTPS, requests from this site only, and headers that limit what a page can do.</summary>
public sealed class RequestProtection(RequestDelegate next, ILogger<RequestProtection> logger)
{
    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'self'; frame-ancestors 'none'";

    public async Task InvokeAsync(HttpContext context)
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

        if (!context.Request.IsHttps && !IsThisComputer(context))
        {
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "HTTPS is needed", "DBA Dash is only available over HTTPS.  Check the address starts with https://");
            return;
        }

        // Browsers send Windows sign-ins, and open web sockets, for a page on any site.  They say which site it was.
        if (context.Request.Headers.Origin is { Count: > 0 } origin && !IsThisSite(context.Request, origin.ToString()))
        {
            logger.LogWarning("Refused a request to {RequestPath} from another site", context.Request.Path.Value);
            await PlainPage.WriteAsync(context, StatusCodes.Status403Forbidden, "Not allowed", "This request came from another site.");
            return;
        }

        await next(context);
    }

    /// <summary>Without HTTPS nothing leaves the computer.  The address has to be local too, or a proxy on this computer would count.</summary>
    private static bool IsThisComputer(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address)
        && (string.Equals(context.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(context.Request.Host.Host.Trim('[', ']'), out var host) && IPAddress.IsLoopback(host)));

    private static bool IsThisSite(HttpRequest request, string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var site)
        && Uri.Compare(uri, site, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
