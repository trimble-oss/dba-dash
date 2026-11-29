using System.IO;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// A request from the SSMS extension to follow a running query's live plan: which session, the request's start time,
    /// and the connection the SSMS query window it came from was using.  Written to %TEMP% as ssms_*.dbadashlive and
    /// passed on the command line, the same way the extension hands over plans and grids.<br/>
    /// The whole file is protected with DPAPI for the current Windows user, so nothing in it - the connection string
    /// included, whatever it holds - is plain text on disk, and only a file this user protected on this machine is read
    /// at all.  A SQL login's password is protected again inside it, so it is never a string once read.  The file is
    /// deleted as soon as it has been read, and nothing from it is ever written to the command line.  See
    /// <see cref="SsmsRequestFile"/> for what is accepted.  The extension isn't a file association or in the Open dialog,
    /// as only a file the extension just wrote is ever accepted.
    /// </summary>
    public sealed class LivePlanRequestFile
    {
        public const string Extension = ".dbadashlive";

        private const string Kind = "live plan request";

        // Shared with the extension's VisualizerLauncher. Scope the protected password, and the protected file, to this use.
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DBADash.LivePlanRequest");
        private static readonly byte[] FileEntropy = Encoding.UTF8.GetBytes("DBADash.LivePlanRequest.File");

        internal const int CurrentVersion = 2;

        // A request is a few hundred bytes. Anything much bigger isn't one, and isn't read into memory to find out.
        private const long MaxFileLength = 64 * 1024;

        public string ConnectionString { get; private init; }

        /// <summary>The SQL login's password, read only, or null for Windows authentication.</summary>
        public SecureString Password { get; private init; }

        public int SessionId { get; private init; }

        /// <summary>The request's start time as SSMS showed it - the instance's local time.  Null to follow whatever the session is running.</summary>
        public DateTime? StartTime { get; private init; }

        /// <summary>Where it came from - the SSMS query window's document - for the tab.</summary>
        public string Title { get; private init; }

        public static bool IsRequestFile(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads the request and deletes the file.  Throws if it isn't a request the SSMS extension has just written.  A
        /// file anywhere else is refused without being touched - it isn't the extension's to delete - while one of the
        /// extension's is deleted whether or not it could be read, as it may hold a protected password.
        /// </summary>
        public static LivePlanRequestFile ReadAndDelete(string path) =>
            Parse(SsmsRequestFile.ReadAndDelete(path, FileEntropy, MaxFileLength, Kind));

        internal static LivePlanRequestFile Parse(XDocument document)
        {
            var root = document.Root;
            if (root?.Name.LocalName != "DBADashLivePlan") throw new InvalidDataException("Not a DBA Dash live plan request.");
            if ((int?)root.Attribute("Version") != CurrentVersion)
            {
                throw new InvalidDataException("This live plan request is from a different version of the SSMS extension.  Update DBA Dash and the extension to the same version.");
            }

            var connectionString = (string)root.Element("ConnectionString");
            if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidDataException("The live plan request has no connection.");

            var sessionId = (int?)root.Element("SessionId") ?? throw new InvalidDataException("The live plan request has no session.");

            return new LivePlanRequestFile
            {
                ConnectionString = connectionString,
                Password = SsmsRequestFile.UnprotectPassword((string)root.Element("Password"), Entropy, Kind),
                SessionId = sessionId,
                StartTime = (DateTime?)root.Element("StartTime"),
                Title = (string)root.Element("Title")
            };
        }
    }
}
