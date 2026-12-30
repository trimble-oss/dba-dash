using DBADashWeb.Data;
using DBADashWeb.Reports;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using Microsoft.JSInterop;

namespace DBADashWeb.Components;

/// <summary>What to tell someone about an error.  The details are only for the log, as they can name things the person can't see.</summary>
public sealed class PageErrors(ILogger<PageErrors> logger)
{
    /// <summary>Null if there is nobody to tell: the page was closed</summary>
    public string? Describe(Exception exception)
    {
        switch (exception)
        {
            case SessionEndedException:
                return exception.Message + "  Continue to sign in again.";
            case InstanceAccessException or ReportException or AccessChangeException or MessageException or AccessUnavailableException:
                return exception.Message;
            case SqlException { Number: 229 or 230 }:
                logger.LogWarning(exception, "Permission denied in the repository");
                return "You don't have permission to see this.";
            case SqlException { Number: 2812 }:
                logger.LogError(exception, "A procedure isn't in the repository");
                return "The repository doesn't have something this needs.  It might not be the same version as the web app.";
            case SqlException { Number: -2 }:
                logger.LogWarning(exception, "Query timed out");
                return "This took too long to load.  Try fewer instances or a shorter date range.";
            case SqlException { Number: >= 50000 }:
                return exception.Message; // Written by the procedure for whoever runs it
            case JSDisconnectedException or ObjectDisposedException:
                return null;
            default:
                var reference = Guid.NewGuid().ToString("N")[..8];
                logger.LogError(exception, "Page error {ErrorReference}", reference);
                return $"Something went wrong.  The details are in the web app's log.  Reference: {reference}";
        }
    }
}
