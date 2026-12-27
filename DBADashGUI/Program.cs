global using DBADashSharedGUI;
using DBADashGUI.Theme;
using CommandLine;
using DBADashGUI.Deadlocks;
using DBADashGUI.QueryPlans;
using DBADashGUI.ShellIntegration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.IO;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.Design;
using System.Drawing.Design;
using System.Windows.Forms;
using DBADash.Alert;
using DBADashGUI.DBADashAlerts;
using LiveChartsCore.SkiaSharpView;
using Serilog;
using Serilog.Formatting.Compact;
using DBADashGUI.Viewers;
using Velopack;

namespace DBADashGUI
{
    internal static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        private static void Main(string[] args)
        {
            // A copy from the setup program is started by its installer with a switch to install, update or uninstall it.
            // Velopack handles that and ends the process; for any other start, including a copy from the zip, it does
            // nothing.  It has to come first.
            VelopackApp.Build()
                .OnBeforeUninstallFastCallback(_ => RemoveRegistrations())
                .Run();

            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            AddEditors();
            Common.IsApplicationRunning = true;
            // Default export file names use the time zone the user has chosen in the app.
            CommonShared.AppNow = () => DateHelper.AppNow;
            Charts.ChartFonts.GetAxisLabelSize = () => DBADashUser.ChartAxisLabelFontSize;
            Charts.ChartFonts.GetAxisNameSize = () => DBADashUser.ChartAxisNameFontSize;
            // The plan and deadlock viewers keep their settings with the GUI's, and offer what needs the repository.
            ViewerSettings.Store = new GuiViewerSettingsStore();
            ViewerSettings.ConnectDateTimeFormat();
            ViewerLauncher.DefaultHost = new DBADashViewerHost();
            if (Updates.GuiInstaller.IsInstalled)
            {
                // Upgrade in the About box installs the repository's version instead of running the upgrade script.
                About.InstalledUpgrade = async (owner, repositoryVersion) =>
                    await Updates.GuiInstaller.OfferRepositoryVersionAsync(owner,
                        System.Reflection.Assembly.GetEntryAssembly().GetName().Version, repositoryVersion)
                    == Updates.GuiInstaller.Outcome.Installing;
            }
            ConfigureLogging();
            ConfigureCharts();
            try
            {
                Run(args);
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        /// <summary>
        /// LiveCharts clips the labels it draws in tooltips and legends to a fixed width, and its default is
        /// narrow enough to cut a query to about a dozen characters - "INSERT INTO dbo." and no more, which
        /// looks like the data being truncated rather than the label being clipped.  Raised so a statement in
        /// a chart tooltip says which statement it is.  Applies to every chart in the app: a tooltip or legend
        /// entry is only as wide as its text, so this raises the ceiling rather than the height of anything
        /// that was already fitting.
        /// </summary>
        private static void ConfigureCharts()
        {
            try
            {
                LiveChartsCore.LiveCharts.Configure(settings =>
                {
                    settings.UseDefaults();
                    settings.MaxTooltipsAndLegendsLabelsWidth = 800;
                });
            }
            catch (Exception ex)
            {
                // A chart setting is never a reason not to start
                Log.Debug(ex, "Error configuring charts");
            }
        }

        /// <summary>Folder the GUI writes its log to - per user, as the GUI can run from a folder the user can't write to.</summary>
        private static string LogFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBADash", "Logs");

        /// <summary>
        /// Without this the Serilog calls made from the GUI go nowhere.  Kept to a small rolling file: the GUI has no
        /// console, and the log is only needed to diagnose something that failed without telling the user.
        /// </summary>
        private static void ConfigureLogging()
        {
            try
            {
                Log.Logger = new LoggerConfiguration()
                    .MinimumLevel.Information()
                    // Serilog's compact JSON - the Visualizer opens it as a grid that can be sorted and filtered
                    .WriteTo.File(new RenderedCompactJsonFormatter(), Path.Combine(LogFolder, "DBADashGUI-.json"),
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 7,
                        // Standalone deadlock viewers run as separate processes alongside the main GUI
                        shared: true)
                    .CreateLogger();
            }
            catch
            {
                // Logging is a diagnostic aid - never a reason not to start
            }
        }

        private static void Run(string[] args)
        {
            var result = Parser.Default.ParseArguments<CommandLineOptions>(args);
            result.WithParsed(o =>
       {
           try
           {
               // If the user has a saved theme in user settings, apply it immediately
               // so the app starts using the selected theme instead of briefly
               // showing the default (white) theme.
               var saved = Properties.Settings.Default.Theme as string;
               if (!string.IsNullOrEmpty(saved) && Enum.TryParse(saved, out ThemeType st))
               {
                   DBADashUser.SetTheme(st);
               }
           }
           catch
           {
               // ignore
           }
           if (o.RegisterFileAssociation || o.UnregisterFileAssociation)
           {
               SetFileAssociation(o.RegisterFileAssociation);
               return;
           }

           var files = o.Files?.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
           if (files is { Count: > 0 })
           {
               // Anything that isn't a file is more likely a mistyped switch than a graph or a plan - say
               // how to use the command line rather than report it as a file that couldn't be read.
               var missing = files.Where(f => !File.Exists(f)).ToList();
               if (missing.Count > 0)
               {
                   MessageBox.Show(
                       $"File not found:\n{string.Join("\n", missing)}\n\n{CommandLine.Text.HelpText.AutoBuild(result, h => h, e => e)}",
                       "DBA Dash", MessageBoxButtons.OK, MessageBoxIcon.Warning);
               }

               RunViewers(files.Except(missing));
               return;
           }

           FileAssociation.UpdateRegistrations();
           Application.Run(new Main(o));
       });
        }

        /// <summary>
        /// A file passed on the command line - typically from Explorer via a file association - opens just the
        /// viewer for it.  Neither a deadlock graph nor a query plan needs a repository connection, so there is no
        /// reason to make the user sit through the full GUI starting up to read one.  The process ends when the
        /// last window is closed.
        /// </summary>
        private static void RunViewers(IEnumerable<string> files) => ViewerApp.Run(files);

        /// <summary>
        /// On uninstall, takes out the Open with entries for .sqlplan and .xdl if they are for this copy.  The Start menu
        /// shortcut is the installer's, and it removes it.
        /// </summary>
        private static void RemoveRegistrations()
        {
            try
            {
                foreach (var association in FileAssociation.All)
                {
                    if (association.IsRegisteredToThisCopy) association.Unregister();
                }
            }
            catch (Exception)
            {
                // The uninstall carries on regardless: a stale Open with entry is harmless, a failed uninstall is not.
            }
        }

        private static void SetFileAssociation(bool register)
        {
            try
            {
                if (register)
                {
                    FileAssociation.RegisterAll();
                }
                else
                {
                    FileAssociation.UnregisterAll();
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error updating the file associations");
            }
        }

        public static void AddEditors()
        {
            TypeDescriptor.AddAttributes(typeof(DBADashTag),
                new EditorAttribute(typeof(TagSelect), typeof(UITypeEditor)));

            TypeDescriptor.AddAttributes(typeof(JsonString),
                new EditorAttribute(typeof(JsonStringEditor), typeof(UITypeEditor)));

            TypeDescriptor.AddAttributes(typeof(string),
                new EditorAttribute(typeof(MultilineStringEditor), typeof(UITypeEditor)));
        }
    }
}