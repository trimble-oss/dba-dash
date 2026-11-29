using System.IO;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// A plan from an SSMS query window, handed over with the connection the window was using so the viewer's Tables tab
    /// can script the tables the plan reads from the instance (<see cref="DirectObjectScriptSource"/>).  Written to %TEMP%
    /// as ssms_*.dbadashplan by the extension's VisualizerLauncher, in place of the plain .sqlplan it writes for a plan
    /// with no connection behind it - a plan tab opened from a file, say.<br/>
    /// Protected the same way as <see cref="LivePlanRequestFile"/>, with entropy of its own: DPAPI for the current
    /// Windows user over the whole file, and the SQL login's password protected again inside it.  The plan is gzipped
    /// inside the XML, as plans can run to many MB.  Deleted as soon as it has been read.
    /// </summary>
    public sealed class PlanRequestFile
    {
        public const string Extension = ".dbadashplan";

        private const string Kind = "plan request";

        // Shared with the extension's VisualizerLauncher. Scope the protected password, and the protected file, to this use.
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest");
        private static readonly byte[] FileEntropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest.File");

        internal const int CurrentVersion = 1;

        // Plans of hundreds of MB exist, but not ones anybody opens in a viewer from SSMS.
        private const long MaxFileLength = 256L * 1024 * 1024;

        public string ConnectionString { get; private init; }

        /// <summary>The SQL login's password, read only, or null for Windows authentication.</summary>
        public SecureString Password { get; private init; }

        public string PlanXml { get; private init; }

        /// <summary>Where it came from - the SSMS query window's document - for the tab.</summary>
        public string Title { get; private init; }

        public static bool IsRequestFile(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);

        /// <summary>Reads the request and deletes the file - see <see cref="SsmsRequestFile"/> for what is accepted.</summary>
        public static PlanRequestFile ReadAndDelete(string path) =>
            Parse(SsmsRequestFile.ReadAndDelete(path, FileEntropy, MaxFileLength, Kind));

        internal static PlanRequestFile Parse(XDocument document)
        {
            var root = document.Root;
            if (root?.Name.LocalName != "DBADashPlan") throw new InvalidDataException("Not a DBA Dash plan request.");
            if ((int?)root.Attribute("Version") != CurrentVersion)
            {
                throw new InvalidDataException("This plan request is from a different version of the SSMS extension.  Update DBA Dash and the extension to the same version.");
            }

            var connectionString = (string)root.Element("ConnectionString");
            if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidDataException("The plan request has no connection.");

            var plan = (string)root.Element("Plan");
            if (string.IsNullOrEmpty(plan)) throw new InvalidDataException("The plan request has no plan.");

            return new PlanRequestFile
            {
                ConnectionString = connectionString,
                Password = SsmsRequestFile.UnprotectPassword((string)root.Element("Password"), Entropy, Kind),
                PlanXml = Decompress(plan),
                Title = (string)root.Element("Title")
            };
        }

        private static string Decompress(string base64)
        {
            try
            {
                using var compressed = new MemoryStream(Convert.FromBase64String(base64), writable: false);
                using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                throw new InvalidDataException("The plan request's plan could not be read.", ex);
            }
        }
    }
}
