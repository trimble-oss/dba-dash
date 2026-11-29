using System;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DBADash.SSMSExtension
{
    /// <summary>
    /// Finds and launches whichever DBA Dash app can open a plan, deadlock graph or result set, with it written
    /// to a temp file: the stand-alone DBADashVisualizer.exe, or the full DBADash.exe GUI someone may already
    /// have installed instead - both open a file the same way, with no repository connection needed
    /// (DBADashGUI's own Program.cs takes the same shortcut, straight to the viewer, for exactly this
    /// reason). Neither is assumed to be there; whichever is found first wins, and the choice is never
    /// hardcoded to just the one someone might not have.
    ///
    /// This extension can't reference either app's own code - they're different projects on a different
    /// .NET runtime (net472 here vs net10.0-windows there, a hard requirement of running in-process
    /// inside SSMS) - so it writes its own temp file and finds its own copy of the exe, matching DBA
    /// Dash's existing conventions rather than inventing new ones.
    /// </summary>
    internal static class VisualizerLauncher
    {
        private const string VisualizerExeName = "DBADashVisualizer.exe";
        private const string GuiExeName = "DBADash.exe";

        // The same registry contract DBADashGUI.ShellIntegration.FileAssociation already writes when the
        // user registers file associations from either app's own settings menu - reused here rather than
        // inventing a second way to record where either exe lives. Each app registers under its own
        // ProgIDs (see ViewerAppIdentity.RegistryName) so both can be offered side by side.
        private const string VisualizerQueryPlanProgIdCommandKey =
            @"Software\Classes\DBADashVisualizer.QueryPlan\shell\open\command";

        private const string VisualizerDeadlockProgIdCommandKey =
            @"Software\Classes\DBADashVisualizer.DeadlockGraph\shell\open\command";

        private const string GuiQueryPlanProgIdCommandKey =
            @"Software\Classes\DBADash.QueryPlan\shell\open\command";

        private const string GuiDeadlockProgIdCommandKey =
            @"Software\Classes\DBADash.DeadlockGraph\shell\open\command";

        // Where this extension remembers the exe's location once the user has located it once, for
        // when none of the above has ever been registered.
        private const string OwnSettingsKey = @"Software\DBADash\SSMSExtension";
        private const string OwnSettingsValue = "VisualizerPath";

        // This extension's own version, recorded under the same key just before each launch, so the app it hands
        // a file to can tell whether a newer extension is available (SsmsExtensionInstaller.IsNewerThan).  Recorded
        // at launch rather than once when SSMS loads the extension: side-by-side SSMS installs can each have a
        // different version, and it's the one that just handed over a file that matters.
        private const string OwnVersionValue = "ExtensionVersion";

        // The oldest DBA Dash this extension hands files to: the first release it shipped with, 4.20.  An older app -
        // which this extension can just as well find - predates what it hands over (results grids as .xml.gz, for
        // one), so rather than work out which files an older app might still manage, anything older is refused with
        // a message saying to update.  Compared with the exe's file version, which both apps take from
        // GlobalAssemblyInfo.cs's AssemblyVersion.
        private static readonly Version MinimumAppVersion = new(4, 20, 0);

        private const string ReleasesUrl = "https://github.com/trimble-oss/dba-dash/releases";

        public static void OpenPlan(string planXml)
        {
            Open(planXml, ".sqlplan", Encoding.Unicode); // SSMS itself writes .sqlplan as UTF-16.
        }

        // Shared with the app's PlanRequestFile. Scope the protected password, and the protected file, to this use.
        private static readonly byte[] PlanEntropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest");
        private static readonly byte[] PlanFileEntropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest.File");

        private const string PlanRequestExtension = ".dbadashplan";

        // A DBA Dash that reads a plan handed over with its connection ships DBADash.Scripting.dll beside its exe - it's
        // what scripts the tables.  An older one would refuse the file, so it's given the plain .sqlplan as before.
        // Checked by the file rather than the app's version so a build made between releases, which still has the last
        // release's version, gets it too.
        private const string PlanRequestMarkerFile = "DBADash.Scripting.dll";

        /// <summary>
        /// Opens a plan from a query window along with the window's connection, so the app can script the tables the plan
        /// reads from the instance (its PlanRequestFile reads this).  Protected the same way as
        /// <see cref="OpenLivePlan"/>: DPAPI for the current Windows user over the whole file, and a SQL login's password
        /// protected again inside it.  The plan is gzipped inside it.  Falls back to <see cref="OpenPlan(string)"/> - the
        /// plan alone - for an app too old to read it.
        /// </summary>
        public static void OpenPlan(string planXml, QueryWindowConnection connection, string title)
        {
            if (!SupportsPlanRequests())
            {
                OpenPlan(planXml);
                return;
            }

            var root = new XElement("DBADashPlan",
                new XAttribute("Version", 1),
                new XElement("ConnectionString", connection.ConnectionString));
            AddProtectedPassword(root, connection.Password, PlanEntropy);
            if (!string.IsNullOrEmpty(title)) root.Add(new XElement("Title", title));
            root.Add(new XElement("Plan", Compress(planXml)));

            WriteProtected(root, PlanFileEntropy, PlanRequestExtension);
        }

        /// <summary>True when the DBA Dash app that will be launched reads plan requests - see <see cref="PlanRequestMarkerFile"/>.</summary>
        private static bool SupportsPlanRequests()
        {
            var exePath = FindDBADashExe();
            var folder = exePath == null ? null : Path.GetDirectoryName(exePath);
            return folder != null && File.Exists(Path.Combine(folder, PlanRequestMarkerFile));
        }

        private static string Compress(string text)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                gzip.Write(bytes, 0, bytes.Length);
            }

            return Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        private static void AddProtectedPassword(XElement root, string password, byte[] entropy)
        {
            if (password == null) return;

            var plain = Encoding.UTF8.GetBytes(password);
            try
            {
                var protectedPassword = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
                root.Add(new XElement("Password", Convert.ToBase64String(protectedPassword)));
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>Protects the whole request with DPAPI for this user, writes it to a temp file and opens it.</summary>
        private static void WriteProtected(XElement root, byte[] fileEntropy, string extension)
        {
            byte[] plainFile;
            using (var buffer = new MemoryStream())
            {
                new XDocument(root).Save(buffer);
                plainFile = buffer.ToArray();
            }

            byte[] protectedFile;
            try
            {
                protectedFile = ProtectedData.Protect(plainFile, fileEntropy, DataProtectionScope.CurrentUser);
            }
            finally
            {
                Array.Clear(plainFile, 0, plainFile.Length);
            }

            OpenFile(SaveToTemp(extension, stream => stream.Write(protectedFile, 0, protectedFile.Length)));
        }

        public static void OpenDeadlock(string deadlockXml)
        {
            Open(deadlockXml, ".xdl", Encoding.UTF8);
        }

        /// <summary>
        /// Opens XML that isn't from one of SSMS's own graphical plan/deadlock controls - e.g. a plain
        /// XML results tab, such as sp_BlitzLock opens a deadlock graph in. Written with a generic .xml
        /// extension rather than guessing which one it is here: both apps' own file open already sniffs
        /// a bare .xml's content to pick the right viewer (ViewerApp.OpenFiles), so there's no reason to
        /// duplicate that logic in this net472 process instead of the app itself.
        /// </summary>
        public static void OpenXml(string xml)
        {
            Open(xml, ".xml", Encoding.UTF8);
        }

        // Shared with the app's LivePlanRequestFile. Scope the protected password, and the protected file, to this use.
        private static readonly byte[] LivePlanEntropy = Encoding.UTF8.GetBytes("DBADash.LivePlanRequest");
        private static readonly byte[] LivePlanFileEntropy = Encoding.UTF8.GetBytes("DBADash.LivePlanRequest.File");

        /// <summary>
        /// Asks the app to follow a running request's live plan over its own connection to the instance - the app's
        /// LivePlanRequestFile reads this.  The whole file is protected with DPAPI for the current Windows user, so nothing
        /// in it - the connection string included, whatever it holds - is written as plain text, and the app only accepts
        /// a file this user protected on this machine.  A SQL login's password is protected again inside it, so the app
        /// can read the rest without the password ever being a string.  The app deletes the file as soon as it has read it.
        /// An app older than this extension doesn't know the file and says it can't be opened; the sweep deletes it.
        /// </summary>
        public static void OpenLivePlan(QueryWindowConnection connection, int sessionId, DateTime? startTime, string title)
        {
            var root = new XElement("DBADashLivePlan",
                new XAttribute("Version", 2),
                new XElement("ConnectionString", connection.ConnectionString),
                new XElement("SessionId", sessionId));
            AddProtectedPassword(root, connection.Password, LivePlanEntropy);
            // The instance's local time, as the grid showed it - no offset, and read back without one.
            if (startTime is { } started) root.Add(new XElement("StartTime", started.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture)));
            if (!string.IsNullOrEmpty(title)) root.Add(new XElement("Title", title));

            WriteProtected(root, LivePlanFileEntropy, LivePlanExtension);
        }

        private const string LivePlanExtension = ".dbadashlive";

        /// <summary>
        /// Writes a result set read from SSMS's results grid (ResultsGridReader) to a temp file for
        /// <see cref="OpenFile"/>. DataTable XML with its schema, so the column types survive: it's one of the
        /// formats DBA Dash's own grid export saves and reads back (GridSerializer), and .NET Framework can write
        /// it with nothing extra. Gzipped - a result set can run to hundreds of MB of XML - and as .xml.gz rather
        /// than .xml, so the app opens it as a grid without having to tell it apart from a plan or deadlock
        /// graph saved as .xml. Doesn't touch the UI, so it can run on a background thread.
        ///
        /// Writing a large result set takes a while too, so <paramref name="cancellationToken"/> is checked on every
        /// write to the file - the wait dialog's Cancel stops it rather than being ignored until it's done - and the
        /// partial file is deleted.
        /// </summary>
        public static string SaveGridToTemp(DataTable table, CancellationToken cancellationToken)
        {
            return SaveToTemp(".xml.gz", stream =>
            {
                using var gzip = new GZipStream(new CancellableStream(stream, cancellationToken), CompressionLevel.Fastest);
                table.WriteXml(gzip, XmlWriteMode.WriteSchema);
            });
        }

        /// <summary>
        /// As <see cref="SaveGridToTemp(DataTable, CancellationToken)"/>, for all of a query's result sets at once: a
        /// DataSet of a table per result set, which the app opens on one tab with the tables listed down the side - the
        /// way it opens the DataSets the DBA Dash service saves.
        /// </summary>
        public static string SaveGridToTemp(DataSet dataSet, CancellationToken cancellationToken)
        {
            return SaveToTemp(".xml.gz", stream =>
            {
                using var gzip = new GZipStream(new CancellableStream(stream, cancellationToken), CompressionLevel.Fastest);
                dataSet.WriteXml(gzip, XmlWriteMode.WriteSchema);
            });
        }

        private static void Open(string xml, string extension, Encoding encoding)
        {
            OpenFile(SaveToTemp(extension, stream =>
            {
                using var writer = new StreamWriter(stream, encoding);
                writer.Write(xml);
            }));
        }

        /// <summary>
        /// Checks the DBA Dash app found is new enough for this extension, before doing work there'd be no app to
        /// hand to - reading a result set can take a while.  False, having told the user, if it isn't.  True when no
        /// app is found yet: <see cref="OpenFile"/> asks for one then, and checks whichever is picked.
        /// </summary>
        public static bool CheckAppVersion()
        {
            var exePath = FindDBADashExe();
            return exePath == null || CheckAppVersion(exePath);
        }

        private static bool CheckAppVersion(string exePath)
        {
            var appVersion = AppVersion(exePath);
            // A version that can't be read isn't a reason to refuse - the app gets its chance to open it.
            if (appVersion == null || appVersion >= MinimumAppVersion) return true;

            var result = MessageBox.Show(
                $"The DBA Dash app this extension found is too old for it:\n\n{exePath}\n" +
                $"Version {appVersion} - this extension needs {MinimumAppVersion.ToString(2)} or later.\n\n" +
                "Open the DBA Dash releases page to update?",
                "DBA Dash Visualizer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result == DialogResult.Yes)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(ReleasesUrl) { UseShellExecute = true })?.Dispose();
                }
                catch
                {
                    // No browser to open it in - the message already says what's needed.
                }
            }

            return false;
        }

        /// <summary>The exe's file version, or null if it can't be read.</summary>
        private static Version AppVersion(string exePath)
        {
            try
            {
                return Version.TryParse(FileVersionInfo.GetVersionInfo(exePath).FileVersion, out var version) ? version : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Opens a temp file written by this class in whichever DBA Dash app is found, asking the user
        /// to locate one if none is. Must be called on the UI thread, as it may prompt.</summary>
        public static void OpenFile(string tempFile)
        {
            var exePath = FindDBADashExe();
            if (exePath != null)
            {
                if (!CheckAppVersion(exePath)) return;
                if (LaunchApp(exePath, tempFile)) return;
            }

            var result = MessageBox.Show(
                "Neither DBA Dash Visualizer nor DBA Dash could be found.\n\n" +
                "Would you like to locate one? The path will be remembered for next time.",
                "DBA Dash Visualizer",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (result != DialogResult.Yes) return;

            var browsedPath = BrowseForApp();
            if (browsedPath == null) return;
            if (!CheckAppVersion(browsedPath)) return;

            if (!LaunchApp(browsedPath, tempFile))
            {
                MessageBox.Show($"Could not launch DBA Dash from:\n{browsedPath}",
                    "DBA Dash Visualizer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Writes the XML to a random-named file under %TEMP%. FileMode.CreateNew refuses to overwrite
        /// or follow a file already sitting at the path, closing the race a predictable name would
        /// leave open. Sweeps this extension's own stale temp files older than an hour on the way in,
        /// rather than deleting the file right after handing it to another process to open. A write that fails, or is
        /// cancelled, deletes its partial file.
        /// </summary>
        private static string SaveToTemp(string extension, Action<Stream> write)
        {
            SweepOldTempFiles();

            var fileName = "ssms_" + Path.GetFileNameWithoutExtension(Path.GetRandomFileName()) + extension;
            var path = Path.Combine(Path.GetTempPath(), fileName);
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                write(stream);
            }
            catch
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // Left for SweepOldTempFiles.
                }
                throw;
            }

            return path;
        }

        /// <summary>
        /// A write-only pass-through that throws once <see cref="CancellationToken"/> is cancelled, for a write -
        /// DataTable.WriteXml - that takes no token of its own. Doesn't close the stream it writes to: that's the
        /// caller's.
        /// </summary>
        private sealed class CancellableStream(Stream inner, CancellationToken cancellationToken) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                inner.Write(buffer, offset, count);
            }

            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        private static void SweepOldTempFiles()
        {
            try
            {
                // A live plan or plan request holds a protected password, and the app refuses one more than 10 minutes old anyway -
                // so one it never read (an app too old to know it, say) isn't left lying around for the hour.
                var cutoff = DateTime.UtcNow.AddHours(-1);
                var liveCutoff = DateTime.UtcNow.AddMinutes(-10);
                foreach (var pattern in new[] { "ssms_*.sqlplan", "ssms_*.xdl", "ssms_*.xml", "ssms_*.xml.gz", "ssms_*" + LivePlanExtension, "ssms_*" + PlanRequestExtension })
                {
                    var patternCutoff = pattern.EndsWith(LivePlanExtension, StringComparison.Ordinal) || pattern.EndsWith(PlanRequestExtension, StringComparison.Ordinal) ? liveCutoff : cutoff;
                    foreach (var path in Directory.GetFiles(Path.GetTempPath(), pattern))
                    {
                        try
                        {
                            if (File.GetLastWriteTimeUtc(path) < patternCutoff) File.Delete(path);
                        }
                        catch
                        {
                            // Still open, or access denied - leave it for next time.
                        }
                    }
                }
            }
            catch
            {
                // Cleanup is not worth failing the launch over.
            }
        }

        /// <summary>
        /// Finds DBADashVisualizer.exe or DBADash.exe. The remembered path goes first, ahead of even the
        /// registered file associations: it's either exactly what the user browsed to explicitly, or -
        /// now that SsmsExtensionInstaller.Install() writes it too - exactly the app they just used to
        /// install this extension in the first place, which says more about which copy they actually
        /// mean than a possibly older, unrelated "Open with" registration does. Never stale enough to
        /// cause trouble: RememberedPath only returns it while the file is still there, so an uninstalled
        /// or moved copy just falls through to the checks below instead of being trusted anyway.
        ///
        /// PATH is checked last and deliberately: any writable directory earlier on it would otherwise
        /// let something else hijack the launch by dropping its own DBADashVisualizer.exe/DBADash.exe
        /// there. The registry locations ahead of it are either DBA Dash's own registration or something
        /// the user pointed at explicitly, so both are trusted first.
        /// </summary>
        private static string FindDBADashExe()
        {
            return RememberedPath()
                   ?? ExeFromProgIdCommand(VisualizerQueryPlanProgIdCommandKey)
                   ?? ExeFromProgIdCommand(VisualizerDeadlockProgIdCommandKey)
                   ?? ExeFromProgIdCommand(GuiQueryPlanProgIdCommandKey)
                   ?? ExeFromProgIdCommand(GuiDeadlockProgIdCommandKey)
                   ?? DefaultVelopackInstallPath("DBADash_Visualizer", VisualizerExeName)
                   ?? DefaultVelopackInstallPath("DBADash_GUI", GuiExeName)
                   ?? FindOnPath(VisualizerExeName)
                   ?? FindOnPath(GuiExeName);
        }

        private static string ExeFromProgIdCommand(string commandKeyPath)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(commandKeyPath);
                var command = key?.GetValue("") as string;
                var exePath = ExeFromCommandLine(command);
                return exePath != null && File.Exists(exePath) ? exePath : null;
            }
            catch
            {
                return null;
            }
        }

        private static string ExeFromCommandLine(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            command = command.Trim();
            if (!command.StartsWith("\"")) return command.Split(' ')[0];
            var end = command.IndexOf('"', 1);
            return end > 1 ? command.Substring(1, end - 1) : null;
        }

        /// <summary>Where the setup program or .msi installs the app, from the packId/mainExe
        /// Pack-Installer.ps1 hands to Velopack: under LocalAppData for the user, or - from the .msi, for
        /// all users - wherever its Installed apps entry says, which is Program Files unless an admin chose
        /// otherwise. A copy of either app extracted from its zip can be anywhere, so for that there's only
        /// the registry and the remembered/browsed path.</summary>
        private static string DefaultVelopackInstallPath(string packId, string exeName)
        {
            var roots = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), packId),
                MsiInstallLocation(RegistryHive.CurrentUser, packId),
                MsiInstallLocation(RegistryHive.LocalMachine, packId),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), packId)
            };
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                var path = Path.Combine(root, "current", exeName);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        /// <summary>The install folder recorded in the Installed apps entry the Velopack .msi writes,
        /// "MSI:&lt;packId&gt;" - in HKLM for an install for all users, HKCU for one user.</summary>
        private static string MsiInstallLocation(RegistryHive hive, string packId)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\MSI:{packId}");
                return key?.GetValue("InstallLocation") as string;
            }
            catch
            {
                return null;
            }
        }

        private static string RememberedPath()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(OwnSettingsKey);
                var path = key?.GetValue(OwnSettingsValue) as string;
                return path != null && File.Exists(path) ? path : null;
            }
            catch
            {
                return null;
            }
        }

        private static string FindOnPath(string exeName)
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathVar)) return null;

            foreach (var dir in pathVar.Split(';'))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                    // Malformed PATH entry.
                }
            }

            return null;
        }

        private static bool LaunchApp(string exePath, string tempFile)
        {
            RecordOwnVersion();

            try
            {
                // No single-instance forwarding needed here: both apps already forward a second launch
                // into a new tab of their own running window via ViewerInstance, so a plain Process.Start
                // gets that behaviour for free regardless of which one this is.
                Process.Start(new ProcessStartInfo(exePath, "\"" + tempFile + "\"")
                {
                    UseShellExecute = false
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Best effort: without it, the app just takes this for an extension older than the ones that record their
        /// version, and offers the update it carries - the same as for one that's genuinely out of date.
        /// </summary>
        private static void RecordOwnVersion()
        {
            try
            {
                if (OwnVersion is not { } version) return;
                using var key = Registry.CurrentUser.CreateSubKey(OwnSettingsKey);
                key?.SetValue(OwnVersionValue, version);
            }
            catch
            {
                // Best effort - see summary above.
            }
        }

        /// <summary>
        /// This extension's version: Identity/@Version from source.extension.vsixmanifest, embedded in this assembly
        /// by the .csproj - the one place the version is set, and the number SSMS and VSIXInstaller compare - rather
        /// than read from the installed extension's folder, whose layout is SSMS's business.
        /// </summary>
        private static string OwnVersion => _ownVersion.Value;

        private static readonly Lazy<string> _ownVersion = new(() =>
        {
            try
            {
                using var stream = typeof(VisualizerLauncher).Assembly.GetManifestResourceStream("source.extension.vsixmanifest");
                if (stream == null) return null;

                var manifest = new XmlDocument();
                manifest.Load(stream);
                var ns = new XmlNamespaceManager(manifest.NameTable);
                ns.AddNamespace("vsx", "http://schemas.microsoft.com/developer/vsx-schema/2011");
                return manifest.SelectSingleNode("/vsx:PackageManifest/vsx:Metadata/vsx:Identity/@Version", ns)?.Value;
            }
            catch
            {
                return null;
            }
        });

        /// <summary>Prompts for either exe once, and remembers the choice for next time.</summary>
        private static string BrowseForApp()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Locate DBA Dash Visualizer or DBA Dash",
                Filter = $"DBA Dash|{VisualizerExeName};{GuiExeName}|All executables|*.exe",
                FileName = VisualizerExeName
            };

            if (dialog.ShowDialog() != DialogResult.OK || !File.Exists(dialog.FileName)) return null;

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(OwnSettingsKey);
                key?.SetValue(OwnSettingsValue, dialog.FileName);
            }
            catch
            {
                // Best effort - the launch this time still goes ahead either way.
            }

            return dialog.FileName;
        }
    }
}
