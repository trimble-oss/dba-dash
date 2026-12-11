using DBADashCoreGUI;
using DBADash;
using DBADash.InstanceMetadata;
using DBADash.Messaging;
using DBADashGUI;
using DBADashGUI.Theme;
using Humanizer;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static DBADash.DBADashConnection;
using Control = System.Windows.Forms.Control;
using Font = System.Drawing.Font;
using SortOrder = System.Windows.Forms.SortOrder;

namespace DBADashServiceConfig
{
    public partial class ServiceConfig : Form, IThemedControl
    {
        private static string FatalErrorFilePath => Path.Combine(AppContext.BaseDirectory, "Logs", "FatalError.txt");
        private const string AiServiceName = "DBADashAI";
        private Label lblAiServiceStatus;
        private LinkLabel lnkInstallAi;
        private LinkLabel lnkStartAi;
        private LinkLabel lnkStopAi;
        private LinkLabel lnkRefreshAi;
        private TabPage tabAiService;
        private bool IsAdmin;

        public ServiceConfig()
        {
            InitializeComponent();
            this.ApplyTheme();
            CustomCollectionsNew = new();
            WireEvents();
        }

        private void WireEvents()
        {
            chkAllowAdhocXE.CheckedChanged += (_, _) =>
            {
                collectionConfig.AllowAdhocXE = chkAllowAdhocXE.Checked;
                UpdateXEMaxDurationEnabled();
                SetJson();
            };

            // Wire up XE max duration control (expects a DurationDropDown named xeMaxDuration in the designer)
            try
            {
                if (xeMaxDuration != null)
                {
                    // DurationDropDown doesn't expose a ValueChanged event, use Validated to capture edits
                    xeMaxDuration.Validated += (_, _) =>
                    {
                        if (IsSetFromJson) return;
                        // DurationDropDown.Value is in minutes (decimal?) — store seconds in config
                        var minutes = xeMaxDuration.Value ?? 0m;
                        collectionConfig.AdhocXEMaxDurationSeconds = Convert.ToInt32(minutes * 60m);
                        SetJson();
                    };

                    // initialise control from current config
                    try
                    {
                        xeMaxDuration.Value = collectionConfig.AdhocXEMaxDurationSeconds / 60m;
                        UpdateXEMaxDurationEnabled();
                    }
                    catch
                    {
                        // ignore any conversion errors during init
                    }
                }
            }
            catch
            {
                // Defensive: if control does not exist on older builds, ignore
            }

            // The connection strings tab first - the shared options tabs are added when the control is created
            tabSrcOptions.TabPages.Remove(tabGeneral);
            tabSrcOptions.TabPages.Insert(0, tabGeneral);
            tabSrcOptions.SelectedTab = tabGeneral;
            tabSrcOptions.ShowCustomCollections = true;
            tabSrcOptions.ShowApplyToAll = true;
            tabSrcOptions.ShowDefaultsLinks = true;
            tabSrcOptions.CustomCollectionsClick += BttnCustomCollectionsNew_Click;
            tabSrcOptions.ApplyDeadlockConfigurationToAll += ApplyDeadlockConfigToAll;
            tabSrcOptions.ApplyQueryStatsConfigurationToAll += ApplyQueryStatsConfigToAll;
        }

        /// <summary>Checks the options on the Add New Connection tabs, showing the first problem.</summary>
        private bool ValidateNewConnectionOptions()
        {
            if (tabSrcOptions.ValidateOptions())
            {
                return true;
            }

            tab1.SelectedTab = tabSource;
            return false;
        }

        private bool IsDeadlockCollectionScheduled(DBADashSource src) =>
            SourceConnectionAdder.IsDeadlockCollectionScheduled(collectionConfig, src);

        private static void SetDefaultDeadlockSchedule(DBADashSource src) =>
            SourceConnectionAdder.SetDefaultDeadlockSchedule(src);

        /// <summary>
        /// The XE max-duration cap applies to both ad-hoc XE traces and watching existing sessions, so the control is
        /// editable whenever ad-hoc tracing or the watch-sessions list is enabled.
        /// </summary>
        private void UpdateXEMaxDurationEnabled()
        {
            if (xeMaxDuration != null)
            {
                xeMaxDuration.Enabled = chkAllowAdhocXE.Checked
                                        || !string.IsNullOrWhiteSpace(txtWatchXESessions.Text);
            }
        }

        private string originalJson = "";
        private CollectionConfig collectionConfig = new();
        private bool isInstalled;
        private DateTime lastUserActivity = DateTime.Now;
        private DateTime lastServiceActivity = DateTime.Now;
        private DateTime lastFatalErrorPrompt = DateTime.MinValue;

        private string[] NewSourceConnections =>
            txtSource.Text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

        private Dictionary<string, CustomCollection> CustomCollectionsNew
        {
            get => tabSrcOptions.CustomCollections;
            set => tabSrcOptions.CustomCollections = value;
        }

        private async void BttnAdd_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtSource.Text))
            {
                MessageBox.Show(
                    "Please click the connect button or enter a list of connection strings for the SQL instances you want to monitor",
                    "Enter Source", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!ValidateNewConnectionOptions())
            {
                return;
            }

            try
            {
                await AddInstance();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error adding instance");
            }
        }

        private List<DBADashSource> GetNewSourceConnections()
        {
            var options = tabSrcOptions.Options;
            return NewSourceConnections.Select(src => src.Trim()).Where(src => !string.IsNullOrEmpty(src))
                .Select(options.CreateSource).ToList();
        }

        /// <summary>
        /// Checks each new connection (connects to it), shows what was found so the user can decide what to do with each
        /// one, then adds them.
        /// </summary>
        private async Task AddInstance()
        {
            var sources = GetNewSourceConnections();
            if (sources.Count == 0) return;
            var skipDeadlocksOnAzureDB = tabSrcOptions.Options.SkipDeadlocksOnAzureDB;

            var checks = new List<SourceConnectionCheck>();
            UseWaitCursor = true;
            bttnAdd.Enabled = false;
            try
            {
                var checkRepository = RepoDbVersionStatus?.VersionStatus == DBValidations.DBVersionStatusEnum.OK;
                // Connections are checked a few at a time - an unreachable instance takes the connect timeout to fail
                using var throttle = new SemaphoreSlim(8);
                checks.AddRange(await Task.WhenAll(sources.Select(async src =>
                {
                    await throttle.WaitAsync();
                    try
                    {
                        var check = await SourceConnectionAdder.CheckAsync(collectionConfig, src, skipDeadlocksOnAzureDB: skipDeadlocksOnAzureDB);
                        if (checkRepository && !check.IsInvalid)
                        {
                            check.IsDeletedInRepository = await IsInstanceDeletedAsync(check.RepositoryConnectionID);
                        }
                        return check;
                    }
                    finally
                    {
                        throttle.Release();
                    }
                })));
            }
            finally
            {
                UseWaitCursor = false;
                bttnAdd.Enabled = true;
            }

            using var review = new AddConnectionsReviewDialog(checks, $"this computer as {Environment.UserDomainName}\\{Environment.UserName}");
            if (review.ShowDialog(this) != DialogResult.OK) return;

            var schemaSnapshotDBs = tabSrcOptions.Options.SchemaSnapshotDBs;
            if (!string.IsNullOrEmpty(schemaSnapshotDBs) && collectionConfig.SchemaSnapshotOptions == null)
            {
                collectionConfig.SchemaSnapshotOptions = new SchemaSnapshotDBOptions();
            }

            var decisions = review.Decisions;
            for (var i = 0; i < sources.Count; i++)
            {
                if (decisions[i] == null) continue;
                // Two entries for the same instance both looked new when checked - the second must see the first
                await SourceConnectionAdder.RefreshExistingAsync(collectionConfig, sources[i], checks[i]);
                var result = SourceConnectionAdder.Apply(collectionConfig, sources[i], checks[i], decisions[i]);
                if (result.Outcome != SourceConnectionAddOutcomes.Skipped && review.RestoreDeleted && checks[i].IsDeletedInRepository)
                {
                    RestoreInstance(result.Source.ConnectionID);
                }
            }

            SetJson();
            SetConnectionCount();
            SetDgv();
            RefreshEncryption();
        }

        /// <summary>True if the instance is marked deleted in any of the SQL destinations.</summary>
        private async Task<bool> IsInstanceDeletedAsync(string connectionID)
        {
            try
            {
                foreach (var dest in collectionConfig.SQLDestinations)
                {
                    if (await SourceConnectionAdder.IsInstanceDeletedAsync(connectionID, dest.ConnectionString))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                // Only a warning - adding the connection doesn't depend on it
                Serilog.Log.Warning(ex, "Error checking whether {ConnectionID} is deleted in the repository", connectionID);
            }
            return false;
        }

        private void RestoreInstance(string connectionID)
        {
            if (string.IsNullOrEmpty(connectionID)) return;
            foreach (var dest in collectionConfig.SQLDestinations)
            {
                try
                {
                    SharedData.RestoreInstance(connectionID, dest.ConnectionString);
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex, $"Error restoring {connectionID} in the repository database");
                }
            }
        }

        private DBValidations.DBVersionStatus RepoDbVersionStatus;

        private async Task ValidateDestinationAsync()
        {
            errorProvider1.SetError(txtDestination, null);
            lblServerNameWarning.Visible = false;
            InvokeSetStatus(lblVersionInfo, "Validating...", DashColors.TrimbleBlue, FontStyle.Regular);
            _ = Task.Run(async () =>
            {
                DBADashConnection dest = new(txtDestination.Text);
                if (!string.IsNullOrEmpty(txtDestination.Text))
                {
                    try
                    {
                        if (dest.Type == ConnectionType.Invalid)
                        {
                            throw new ArgumentException("Invalid connection string, directory or S3 path");
                        }

                        await CollectionConfig.ValidateDestinationAsync(dest);
                    }
                    catch (Exception ex)
                    {
                        this.Invoke(() => { errorProvider1.SetError(txtDestination, ex.Message); });
                    }
                    await UpdateDBVersionStatusAsync();
                }
            });
        }

        private static void InvokeSetStatus(Control statusControl, string status, Color color, FontStyle style)
        {
            if (statusControl.InvokeRequired)
            {
                statusControl.Invoke(() => InvokeSetStatus(statusControl, status, color, style));
                return;
            }
            statusControl.Text = status;
            statusControl.ForeColor = color;
            statusControl.Font = new Font(statusControl.Font, style);
            statusControl.Visible = status != string.Empty;
        }

        private static void InvokeSetVisible(Control control, bool isVisible)
        {
            if (control.InvokeRequired)
            {
                control.Invoke(() => InvokeSetVisible(control, isVisible));
                return;
            }
            control.Visible = isVisible;
        }

        private static void InvokeEnable(Control control, bool isEnabled)
        {
            if (control.InvokeRequired)
            {
                control.Invoke(() => InvokeEnable(control, isEnabled));
                return;
            }
            control.Enabled = isEnabled;
        }

        private void UpdateDeployDatabaseLinkState()
        {
            var canDeploy = RepoDbVersionStatus?.VersionStatus is DBValidations.DBVersionStatusEnum.CreateDB
                or DBValidations.DBVersionStatusEnum.OK
                or DBValidations.DBVersionStatusEnum.UpgradeRequired;
            InvokeEnable(lnkDeployDatabase, canDeploy);
        }

        private async Task UpdateDBVersionStatusAsync()
        {
            var dest = collectionConfig.DestinationConnection;

            if (collectionConfig.Destination == "")
            {
                RepoDbVersionStatus = null;
                InvokeSetStatus(lblVersionInfo, "Please start by setting the destination connection for your DBA Dash repository database.", DashColors.Information, FontStyle.Bold);
                UpdateDeployDatabaseLinkState();
                return;
            }
            if (dest.Type == ConnectionType.Invalid)
            {
                RepoDbVersionStatus = null;
                InvokeSetStatus(lblVersionInfo, "Invalid connection string, directory or S3 path", DashColors.Fail, FontStyle.Regular);
                UpdateDeployDatabaseLinkState();
                return;
            }
            if (dest.Type != ConnectionType.SQL)
            {
                RepoDbVersionStatus = null;
                InvokeSetStatus(lblVersionInfo, string.Empty, DashColors.TrimbleBlue, FontStyle.Regular);
                UpdateDeployDatabaseLinkState();
                return;
            }

            try
            {
                try
                {
                    if (string.IsNullOrEmpty(dest.MasterConnection().ConnectionInfo.ServerName))
                    {
                        InvokeSetStatus(lblServerNameWarning, lblServerNameWarning.Text, lblServerNameWarning.ForeColor, lblServerNameWarning.Font.Style);
                        InvokeSetVisible(lblServerNameWarning, true);
                    }
                }
                catch
                {
                    // Ignore error.  We might not be able to connect to master database
                }

                RepoDbVersionStatus = await DBValidations.VersionStatusAsync(dest.ConnectionString);

                switch (RepoDbVersionStatus?.VersionStatus)
                {
                    case null:
                        InvokeSetStatus(lblVersionInfo, "???", DashColors.Fail, FontStyle.Bold);
                        UpdateDeployDatabaseLinkState();
                        break;

                    case DBValidations.DBVersionStatusEnum.CreateDB:
                        InvokeSetStatus(lblVersionInfo,
                            "Start service to create repository database or click Deploy to create manually.",
                            DashColors.Warning, FontStyle.Bold);
                        UpdateDeployDatabaseLinkState();
                        return;

                    case DBValidations.DBVersionStatusEnum.OK:
                        InvokeSetStatus(lblVersionInfo,
                            "Repository database version check successful. DacVersion/DB Version: " +
                            RepoDbVersionStatus.DACVersion, DashColors.Success, FontStyle.Regular);
                        UpdateDeployDatabaseLinkState();
                        break;

                    case DBValidations.DBVersionStatusEnum.AppUpgradeRequired:
                        InvokeSetStatus(lblVersionInfo,
                            $"Repository database version {RepoDbVersionStatus.DBVersion} is newer than dac version {RepoDbVersionStatus.DACVersion}.  Please update this app.",
                            DashColors.Warning, FontStyle.Bold);
                        UpdateDeployDatabaseLinkState();
                        break;

                    case DBValidations.DBVersionStatusEnum.UpgradeRequired:
                        InvokeSetStatus(lblVersionInfo,
                            $"Repository database version {RepoDbVersionStatus.DBVersion}  requires upgrade to {RepoDbVersionStatus.DACVersion}.  Database will be upgraded on service start.",
                            DashColors.Warning, FontStyle.Bold);
                        UpdateDeployDatabaseLinkState();
                        break;

                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
            catch (Exception ex)
            {
                InvokeSetStatus(lblVersionInfo, ex.Message, DashColors.Fail, FontStyle.Regular);
                UpdateDeployDatabaseLinkState();
            }
        }

        private async void BttnSave_Click(object sender, EventArgs e)
        {
            try
            {
                await collectionConfig.ValidateDestinationAsync();
            }
            catch (Exception ex)
            {
                if (CommonShared.ShowExceptionDialog(ex, "Error validating destination", default, TaskDialogIcon.Error, "Continue to save?", new TaskDialogButtonCollection()
                    {
                        TaskDialogButton.Yes,
                        TaskDialogButton.No
                    }) == TaskDialogButton.No) return;
            }
            SaveChanges();
        }

        private bool PromptSaveAs()
        {
            var sfd = new System.Windows.Forms.SaveFileDialog()
            {
                Filter = "Json File|*.json",
                Title = "Save As",
                FileName = BasicConfig.JsonConfigPath,
            };
            if (sfd.ShowDialog() != DialogResult.OK) return false;
            try
            {
                // As Save writes it - the JSON tab shows an encrypted config decrypted, without what's needed to decrypt its secrets
                File.WriteAllText(sfd.FileName, collectionConfig.Serialize(collectionConfig.EncryptionOption));
                MessageBox.Show("Config saved to " + sfd.FileName, "Save", MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return true;
            }
            catch (Exception ex2)
            {
                CommonShared.ShowExceptionDialog(ex2, "Error saving config file: ");
            }
            return false;
        }

        private bool SaveChanges()
        {
            try
            {
                if (!ValidateAiServiceUrl())
                {
                    tab1.SelectedTab = tabAiService;
                    txtAiServiceUrl.Focus();
                    return false;
                }

                ApplyAiSettingsToConfig();
                SetJson();
                collectionConfig.Save();
                originalJson = txtJson.CurrentText;
                UpdateSaveButton();
                MessageBox.Show("Config saved.  Restart service to apply changes.", "Save", MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                if (CommonShared.ShowExceptionDialog(ex, "You don't have access to update the config file.",
                        default, TaskDialogIcon.ShieldErrorRedBar, "Would you like to save the changes to an alternative location?\nNote: The config file needs to be located in the application folder.", new TaskDialogButtonCollection()
                        {
                            TaskDialogButton.Yes,
                            TaskDialogButton.No
                        }) == TaskDialogButton.No) return false;
                return PromptSaveAs();
            }
            catch (Exception ex)
            {
                if (CommonShared.ShowExceptionDialog(ex, ex.Message,
                        default, TaskDialogIcon.Error, "Would you like to save the changes to an alternative location?\nNote: The config file needs to be located in the application folder.", new TaskDialogButtonCollection()
                        {
                            TaskDialogButton.Yes,
                            TaskDialogButton.No
                        }) == TaskDialogButton.No) return false;
                return PromptSaveAs();
            }
        }

        private async void ServiceConfig_Load(object sender, EventArgs e)
        {
            IsAdmin = CommonShared.IsRunningAsAdmin();
            bttnRestartAsAdmin.Visible = !IsAdmin;
            grpService.Enabled = IsAdmin;
            grpService.Text = IsAdmin ? "Service" : "Service (Controls disabled.  Please run as Administrator)";
            InitializeAiServiceControls();
            _ = RefreshAiServiceStatusAsync();

            cboDeleteAction.SelectedIndex = 0;
            dgvConnections.ColumnHeaderMouseClick += dgvConnections_ColumnHeaderMouseClick;
            dgvConnections.CellValidating += DgvConnections_CellValidating;

            await AboutHelper.CheckForIncompleteUpgrade();
            if (Upgrade.IsUpgradeIncomplete) return;

            dgvConnections.AutoGenerateColumns = false;
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                Name = "ConnectionString",
                DataPropertyName = "ConnectionString",
                HeaderText = "Connection String",
                Width = 300
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                Name = "ConnectionID",
                DataPropertyName = "ConnectionID",
                HeaderText = "Connection ID",
                ToolTipText =
                    "The ConnectionID is used to uniquely identify the SQL Instance in the repository database.  The ConnectionID is automatically assigned to @@SERVERNAME but you can override this with a custom value.  If you change the ConnectionID for an existing server it will appear as a new instance in the repository database."
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                Name = "ConnectionIDPrefix",
                DataPropertyName = "ConnectionIDPrefix",
                HeaderText = "Connection ID Prefix",
                ToolTipText =
                    "S3 and folder sources only.  Added to the ConnectionID of every instance imported from this source, e.g. CustomerA: to import SRV-SQL01 as CustomerA:SRV-SQL01.  " +
                    "Use it when services that write to different paths could collect instances with the same ConnectionID, so they aren't merged into one instance in the repository.  " +
                    "The remote services keep their own ConnectionIDs.\r\n" +
                    "Adding or changing the prefix for a source that's already imported makes its instances appear as new instances in the repository database.\r\n" +
                    "Messages from the GUI can be sent to instances imported from an S3 source with a prefix, but not from a folder source."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "NoWMI", HeaderText = "No WMI" });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            { DataPropertyName = "SlowQueryThresholdMs", HeaderText = "Slow Query Threshold (ms)" });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "QueryStatsTopN",
                HeaderText = "Query Stats Top N",
                ToolTipText =
                    "0 - statement level query stats collection is switched off for this connection, and the default.\r\n" +
                    "Any other value - the number of query families kept per ranking measure each collection.  Seven measures are ranked and the results combined, so the number of queries stored is usually close to this but can reach seven times it, plus any query kept for one slow execution.\r\n" +
                    "Everything below the cut is rolled up rather than discarded, so the totals for an interval stay correct whatever this is set to.  Raising it buys detail, not accuracy.\r\n" +
                    "Reading sys.dm_exec_query_stats walks the plan cache, so the cost of the collection depends on the size of that cache rather than on this value."
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "QueryStatsPlansPerCollection",
                HeaderText = "Query Stats Plans",
                ToolTipText =
                    "0 - query stats collects no plans.  Plans can still be fetched from the plan cache from the grid, with messaging enabled.\r\n" +
                    "Any other value - the most plans one collection fetches, for the plan shapes of the queries it stored.  50 by default.\r\n" +
                    "Each plan shape's plan is sent once a day rather than every collection, so once the plans in use have been sent a collection only fetches the ones that are new.  The cap bites after a restart, and the heaviest plans are fetched first."
            });
            //  Free text rather than a dropdown: any session name is valid, and a combo column throws a
            //  DataError the moment the bound value isn't one of its items - which is exactly the case for a
            //  session the DBA created themselves.  The tooltip carries the three choices instead.
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "DeadlockXESessionName",
                HeaderText = "Deadlock XE Session",
                ToolTipText =
                    "Blank - deadlock collection is switched off for this connection.\r\n" +
                    $"{DBADashSource.ManagedDeadlockXESessionName} - created, started and read by DBA Dash.  Fastest to read.\r\n" +
                    $"{DBADashSource.SystemHealthXESessionName} - read only, nothing to deploy, covers deadlocks from before collection was enabled, but costs seconds per collection.\r\n" +
                    "Any other name - a session you create and manage.  DBA Dash reads it and never alters it.\r\n" +
                    "On Azure SQL Database the session is database scoped and reads from a ring buffer.  system_health doesn't exist there.\r\n" +
                    $"On Azure SQL Managed Instance {DBADashSource.ManagedDeadlockXESessionName} reads from a ring buffer, as an event file there needs blob storage."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn
            {
                DataPropertyName = "FlushDeadlockXERingBuffer",
                HeaderText = "Flush Deadlock Ring Buffer",
                ToolTipText =
                    "Empty the deadlock session's ring buffer after each collection by stopping and starting it.\r\n" +
                    "A ring buffer read costs what the buffer holds, not what is new in it - roughly half a second for a full one against thirty milliseconds for an empty one.\r\n" +
                    "Can lose a deadlock that has fired but not yet reached the target when the session stops.\r\n" +
                    $"Only applies to the {DBADashSource.ManagedDeadlockXESessionName} session with a ring buffer target (Azure SQL Database and Managed Instance).  A session you manage is never stopped."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn
            {
                DataPropertyName = "BackfillDeadlocksFromSystemHealth",
                HeaderText = "Backfill Deadlocks",
                ToolTipText =
                    $"After the first deadlock collection, read {DBADashSource.SystemHealthXESessionName} once in the background for the deadlocks from before the dedicated session started.\r\n" +
                    "Read once - later collections read the configured session only.\r\n" +
                    $"No effect when the session is {DBADashSource.SystemHealthXESessionName} or blank, or on Azure SQL Database."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "UseDualEventSession", HeaderText = "Use Dual Event Session" });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "PersistXESessions", HeaderText = "Persist XE Sessions" });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            { DataPropertyName = "SchemaSnapshotDBs", HeaderText = "Schema Snapshot DBs" });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "SlowQuerySessionMaxMemoryKB",
                HeaderText = "Slow Query Session Max Memory (KB)",
                ToolTipText = "Max amount of memory to allocate for event buffering."
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "SlowQueryTargetMaxMemoryKB",
                HeaderText = "Slow Query Target Max Memory (KB)",
                ToolTipText = "Max memory target parameter for ring_buffer"
            });
            dgvConnections.Columns.Add(new DataGridViewComboBoxColumn()
            {
                DataPropertyName = "SlowQueryCaptureMode",
                HeaderText = "Slow Query Capture Mode",
                DataSource = Enum.GetValues(typeof(DBADashSource.SlowQueryCaptureModes)),
                ValueType = typeof(DBADashSource.SlowQueryCaptureModes),
                ToolTipText = SourceConnectionOptionsTabs.SlowQueryCaptureModeToolTip
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "SlowQueryXESessionName",
                HeaderText = "Slow Query XE Session",
                ToolTipText = "The session read in ExistingSession mode.  Read only - DBA Dash never alters it."
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "SlowQueryEventFileMaxSizeMB",
                HeaderText = "Slow Query Event File Size (MB)",
                ToolTipText = $"Size of each event file in EventFile mode.  Default {DBADashSource.DefaultSlowQueryEventFileMaxSizeMB}MB."
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "SlowQueryEventFileMaxRolloverFiles",
                HeaderText = "Slow Query Event File Count",
                ToolTipText = $"Number of event files kept in EventFile mode.  Default {DBADashSource.DefaultSlowQueryEventFileMaxRolloverFiles}."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "KeepSlowQueryXESessionRunning",
                HeaderText = "Keep Slow Query XE Session Running",
                ToolTipText = SourceConnectionOptionsTabs.KeepSlowQuerySessionToolTip
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "CollectSessionWaits",
                HeaderText = "Collect Session Waits",
                ToolTipText = "Collect Session Waits for Running Queries (sys.dm_exec_session_wait_stats)"
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "CollectTaskWaits",
                HeaderText = "Collect Task Waits",
                ToolTipText = "Collect Task Waits for Running Queries (sys.dm_os_waiting_tasks)"
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "CollectCursors",
                HeaderText = "Cursors",
                ToolTipText = "sys.dm_exec_cursors capture for Running Queries.  Enable if your application uses cursors and you need to identify the SQL query associated with the cursor."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "CollectTempDB",
                HeaderText = "Collect TempDB",
                ToolTipText = "Collect TempDB allocations"
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "PlanCollectionEnabled", HeaderText = "Running Query Plan Collection" });
            // A cleared threshold cell is null rather than DBNull, which the nullable properties take as "not used"
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "PlanCollectionCPUThreshold",
                HeaderText = "Plan Collection CPU Threshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null }
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "PlanCollectionDurationThreshold",
                HeaderText = "Plan Collection Duration Threshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null }
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "PlanCollectionCountThreshold",
                HeaderText = "Plan Collection Count Threshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null }
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "PlanCollectionMemoryGrantThreshold",
                HeaderText = "Plan Collection Memory Grant Threshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null }
            });
            const string livePlanNote = "  Only applies when running query plan collection is on, to queries whose plans meet its threshold too.";
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            {
                DataPropertyName = "LivePlanCaptureEnabled",
                HeaderText = "Live Plan Capture",
                ToolTipText = "Keep the operator counters of long running queries, so their plans can be viewed with how far each operator had got." + livePlanNote
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "LivePlanCaptureCPUThreshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null },
                HeaderText = "Live Plan Capture CPU Threshold",
                ToolTipText = "Capture a query whose CPU time is at least this many ms.  Blank to not use it." + livePlanNote
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "LivePlanCaptureDurationThreshold",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null },
                HeaderText = "Live Plan Capture Duration Threshold",
                ToolTipText = "Capture a query that isn't blocked and has been running for at least this many ms.  Blank to not use it." + livePlanNote
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "LivePlanCaptureMaxPerCollection",
                DefaultCellStyle = new DataGridViewCellStyle { DataSourceNullValue = null },
                HeaderText = "Live Plan Capture Max Per Collection",
                ToolTipText = $"The most queries captured in one running queries collection, highest CPU first.  Blank for the default ({LiveProfileThreshold.DefaultMaxPerCollection})."
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "ScriptAgentJobs", HeaderText = "Script Agent Jobs" });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "HasCustomSchedule", HeaderText = "Custom Schedule" });
            dgvConnections.Columns.Add(new DataGridViewComboBoxColumn()
            {
                DataPropertyName = "IOCollectionLevel",
                HeaderText = "IO Collection Level",
                DataSource = Enum.GetValues(typeof(DBADashSource.IOCollectionLevels))
            });
            dgvConnections.Columns.Add(new DataGridViewCheckBoxColumn()
            { DataPropertyName = "WriteToSecondaryDestinations", HeaderText = "Write to Secondary Destinations" });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "TableSizeCollectionThresholdMB",
                HeaderText = "Table Size Threshold MB",
                ToolTipText = "Only collect tables that are larger then the specified threshold"
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "TableSizeDatabases",
                HeaderText = "Table Size Databases",
                ToolTipText =
                    "Comma separated list of databases to collect table size. \ndb1,db2\t\t=Databases db1 & db2\n*,-db1\t\t=All databases except db1"
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "TableSizeMaxTableThreshold",
                HeaderText = "Table Size Max Tables",
                ToolTipText = "Skip table size collection if database has a large number of tables"
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "TableSizeMaxDatabaseThreshold",
                HeaderText = "Table Size Max Databases",
                ToolTipText = "Skip table size collection if instance has a large number of databases"
            });
            dgvConnections.Columns.Add(new DataGridViewTextBoxColumn()
            {
                DataPropertyName = "IndexDatabases",
                HeaderText = "Index Databases",
                ToolTipText =
                    "Comma separated list of databases the index collections (MissingIndexes, IndexDefinitions, IndexUsage) cover.  Blank for all.\ndb1,db2\t\t=Databases db1 & db2\n*,-db1\t\t=All databases except db1\nSales*\t\t=Databases starting Sales (% also matches any characters)"
            });
            dgvConnections.Columns.Add(new DataGridViewLinkColumn()
            {
                Name = "Schedule",
                HeaderText = "Schedule",
                Text = "Schedule",
                UseColumnTextForLinkValue = true,
                LinkColor = DashColors.LinkColor
            });
            dgvConnections.Columns.Add(new DataGridViewLinkColumn()
            {
                Name = "CustomCollections",
                HeaderText = "Custom Collections",
                Text = "View/Edit",
                LinkColor = DashColors.LinkColor
            });
            dgvConnections.Columns.Add(new DataGridViewLinkColumn()
            {
                Name = "PerfmonCounters",
                HeaderText = "Perfmon Counters",
                Text = "View/Edit",
                LinkColor = DashColors.LinkColor
            });
            dgvConnections.Columns.Add(new DataGridViewLinkColumn()
            {
                Name = "Edit",
                HeaderText = "Copy Connection",
                Text = "Copy",
                UseColumnTextForLinkValue = true,
                LinkColor = DashColors.LinkColor
            });
            dgvConnections.Columns.Add(new DataGridViewLinkColumn()
            {
                Name = "Delete",
                HeaderText = "Delete",
                Text = "Delete",
                UseColumnTextForLinkValue = true,
                LinkColor = DashColors.LinkColor
            });

            // A code editor rather than a text box: JSON highlighting, and Ctrl+F (or the right click menu) to find in a long config.
            txtJson.Mode = DBADashGUI.SchemaCompare.CodeEditor.CodeEditorModes.Json;
            txtJson.ShowLineNumbers = true;
            txtJson.TextChanged += TxtJson_TextChanged;

            if (BasicConfig.ConfigExists)
            {
                try
                {
                    SetOriginalJson();

                    if (!originalJson.Like("%Trust%Server%Certificate%") &&
                        collectionConfig.SourceConnections.Count > 0)
                    {
                        if (MessageBox.Show(
                                "Encryption is applied by default to your SQL Server connections with Microsoft.Data.SqlClient 4.0.  Connections might fail if the server certificate is not trusted.  Apply Trust Server Certificate?",
                                "Trust Server Certificate", MessageBoxButtons.YesNo, MessageBoxIcon.Question) ==
                            DialogResult.Yes)
                        {
                            ApplyTrustServerCertificate();
                            SaveChanges();
                        }
                    }
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex, "Error reading ServiceConfig.json: ");
                    tab1.SelectedTab = tabJson; // Set tab to Json to allow user to correct error in Json
                }
            }
            else
            {
                numIdentityCollectionThreshold.Value = DBCollector.DefaultIdentityCollectionThreshold;
                numIdentityCollectionThreshold.Enabled = false;
                chkDefaultIdentityCollection.Checked = true;
            }

            SetConnectionCount();
            SubscribeActivityEvents(this);
            await ValidateDestinationAsync();
            RefreshEncryption();
            dgvConnections.ApplyTheme();
            _ = Task.Run(AutoRefreshServiceStatus);
            UpdatePerformanceCountersLabel();
            AddPerfmonCountersButton();
            CheckWriteAccessToConfig();
        }

        private void CheckWriteAccessToConfig()
        {
            pnlConfigFileAccessWarning.Visible = !CommonShared.HasWriteAccess(BasicConfig.JsonConfigPath);
        }

        private void SubscribeActivityEvents(Control parent)
        {
            parent.MouseMove += UpdateActivityTime;

            //// Recursively subscribe for child controls
            foreach (Control c in parent.Controls)
            {
                SubscribeActivityEvents(c);
            }
        }

        private void UpdateActivityTime(object sender, EventArgs e)
        {
            lastUserActivity = DateTime.Now;
        }

        private void dgvConnections_ColumnHeaderMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            DataGridViewColumn column = dgvConnections.Columns[e.ColumnIndex];
            if (dgvConnections.DataSource != null)
            {
                ListSortDirection direction;
                if (column.HeaderCell.SortGlyphDirection == SortOrder.Ascending ||
                    column.HeaderCell.SortGlyphDirection == SortOrder.None)
                {
                    direction = ListSortDirection.Descending;
                }
                else
                {
                    direction = ListSortDirection.Ascending;
                }
                foreach (DataGridViewColumn col in dgvConnections.Columns)
                {
                    col.HeaderCell.SortGlyphDirection = SortOrder.None;
                }

                if (column.DataPropertyName == "ConnectionString")
                {
                    collectionConfig.SourceConnections = direction == ListSortDirection.Ascending
                        ? collectionConfig.SourceConnections.OrderBy(c => c.ConnectionString).ToList()
                        : collectionConfig.SourceConnections.OrderByDescending(c => c.ConnectionString).ToList();
                }
                else if (column.DataPropertyName == "ConnectionID")
                {
                    collectionConfig.SourceConnections = direction == ListSortDirection.Ascending
                        ? collectionConfig.SourceConnections.OrderBy(c => c.ConnectionID).ToList()
                        : collectionConfig.SourceConnections.OrderByDescending(c => c.ConnectionID).ToList();
                }
                else if (column.Name == "SnapshotAge")
                {
                    collectionConfig.SourceConnections = direction == ListSortDirection.Ascending
                        ? collectionConfig.SourceConnections.OrderBy(c =>
                           !string.IsNullOrEmpty(c.ConnectionID) && SnapshotDates.ContainsKey(c.ConnectionID)
                                ? SnapshotDates[c.ConnectionID]
                                : DateTime.MinValue).ToList()
                        : collectionConfig.SourceConnections.OrderByDescending(c =>
                            !string.IsNullOrEmpty(c.ConnectionID) && SnapshotDates.ContainsKey(c.ConnectionID)
                                ? SnapshotDates[c.ConnectionID]
                                : DateTime.MinValue).ToList();
                }
                else if (column.Name == "ConnectionStatus")

                {
                    collectionConfig.SourceConnections = direction == ListSortDirection.Ascending
                        ? collectionConfig.SourceConnections.OrderBy(c =>
                            ConnectionStatuses.ContainsKey(c.ConnectionString)
                                ? ConnectionStatuses[c.ConnectionString].statusValue
                                : 2).ToList()
                        : collectionConfig.SourceConnections.OrderByDescending(c =>
                            ConnectionStatuses.ContainsKey(c.ConnectionString)
                                ? ConnectionStatuses[c.ConnectionString].statusValue
                                : 2).ToList();
                }
                else
                {
                    return;
                }

                setDgv();
                column.HeaderCell.SortGlyphDirection = direction == ListSortDirection.Descending
                    ? SortOrder.Descending
                    : SortOrder.Ascending;
            }
        }

        private void SetOriginalJson()
        {
            try
            {
                var cfg = BasicConfig.Load<CollectionConfig>();
                originalJson = cfg.Serialize();
                txtJson.Text = originalJson;
            }
            catch
            {
                if (BasicConfig.IsConfigFileEncrypted())
                {
                    if (ShowPassword())
                    {
                        // Loads the config itself
                        SetOriginalJson();
                    }
                    else
                    {
                        Application.Exit();
                    }
                    return;
                }
            }

            SetFromJson(originalJson);
            PromptForUnreadableSecrets();
        }

        /// <summary>
        /// Passwords that can't be decrypted here - the config was copied from another machine or exported without them -
        /// are listed to be entered again.  Entered passwords show as an unsaved change.
        /// </summary>
        private void PromptForUnreadableSecrets()
        {
            var unreadable = collectionConfig.GetSecrets().Where(s => !s.IsReadable).ToList();
            if (unreadable.Count == 0) return;
            using var frm = new ReEnterPasswordsDialog { Secrets = unreadable };
            if (frm.ShowDialog(Visible ? this : null) != DialogResult.OK || frm.UpdatedCount == 0) return;
            // The destination text box still has the password that couldn't be decrypted
            txtDestination.Text = collectionConfig.Destination;
            SetJson();
            UpdateSaveButton();
            MessageBox.Show($"{frm.UpdatedCount} password(s) updated.  Save the config to keep them.", "Re-enter Passwords", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private bool ShowPassword()
        {
            string password = "";
            if (CommonShared.ShowInputDialog(ref password, "Enter password to decrypt config", '*') == DialogResult.OK)
            {
                try
                {
                    BasicConfig.Load<CollectionConfig>(password);
                    EncryptedConfig.SetPassword(password, false);
                    return true;
                }
                catch
                {
                    if (MessageBox.Show("Invalid Password", "Error", MessageBoxButtons.RetryCancel) ==
                        DialogResult.Retry)
                    {
                        return ShowPassword();
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            return false;
        }

        private void ApplyTrustServerCertificate()
        {
            if (collectionConfig.DestinationConnection.Type == ConnectionType.SQL)
            {
                collectionConfig.DestinationConnection.EncryptedConnectionString =
                    AddTrustServerCertificate(collectionConfig.DestinationConnection.EncryptedConnectionString);
                txtDestination.Text = collectionConfig.DestinationConnection.EncryptedConnectionString;
            }

            foreach (var dest in collectionConfig.SecondaryDestinationConnections.Where(dest =>
                         dest.Type == ConnectionType.SQL))
            {
                dest.EncryptedConnectionString = AddTrustServerCertificate(dest.EncryptedConnectionString);
            }

            foreach (var src in collectionConfig.SourceConnections.Where(src =>
                         src.SourceConnection.Type == ConnectionType.SQL))
            {
                src.SourceConnection.EncryptedConnectionString =
                    AddTrustServerCertificate(src.SourceConnection.EncryptedConnectionString);
            }
        }

        private static string AddTrustServerCertificate(string connectionString)
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                TrustServerCertificate = true,
                Encrypt = true
            };
            return builder.ConnectionString;
        }

        private void SetConnectionCount()
        {
            var cnt = collectionConfig.SourceConnections.Count;
            lnkSourceConnections.Text = "Source Connections: " + cnt;
            if (cnt == 0)
            {
                lnkSourceConnections.Text += ".  (Add source connections to monitor)";
                lnkSourceConnections.LinkColor = DashColors.Warning;
            }
            else
            {
                lnkSourceConnections.LinkColor = DashColors.Success;
            }
            UpdateThreadCount();
        }

        private bool IsSetFromJson;

        private void SetFromJson(string json)
        {
            IsSetFromJson = true;
            try
            {
                collectionConfig = CollectionConfig.Deserialize(json);
                txtDestination.Text = collectionConfig.DestinationConnection.EncryptedConnectionString;
                chkScanAzureDB.Checked = collectionConfig.ScanForAzureDBs;
                chkMonitorReadReplicas.Checked = collectionConfig.MonitorReadReplicas;
                chkScanEvery.Checked = collectionConfig.ScanForAzureDBsInterval > 0;
                durationAzureDBScan.TotalSeconds = collectionConfig.ScanForAzureDBsInterval;
                lnkAutoUpgradeDB.Visible = !collectionConfig.AutoUpdateDatabase;
                chkLogInternalPerfCounters.Checked = collectionConfig.LogInternalPerformanceCounters;
                chkDefaultIdentityCollection.Checked = !collectionConfig.IdentityCollectionThreshold.HasValue;
                numIdentityCollectionThreshold.Value = collectionConfig.IdentityCollectionThreshold ??
                                                       DBCollector.DefaultIdentityCollectionThreshold;
                numBackupRetention.Value = collectionConfig.ConfigBackupRetentionDays;
                UpdateSummaryRefreshCronLabel();
                chkEnableMessaging.Checked = collectionConfig.EnableMessaging;
                txtSQS.Text = collectionConfig.ServiceSQSQueueUrl;
                chkAllowPlanForcing.Checked = collectionConfig.AllowPlanForcing;
                chkAllowKillSession.Checked = collectionConfig.AllowKillSession;
                chkAllowScheduleChanges.Checked = collectionConfig.AllowScheduleChanges;
                chkAllowConnectionChanges.Checked = collectionConfig.AllowConnectionChanges;
                chkAllowAdhocXE.Checked = collectionConfig.AllowAdhocXE;
                txtManageXESessions.Text = collectionConfig.ManageXESessions;
                txtWatchXESessions.Text = collectionConfig.WatchXESessions;
                // DurationDropDown.Value is in minutes; AdhocXEMaxDurationSeconds is stored in seconds.
                xeMaxDuration.Value = collectionConfig.AdhocXEMaxDurationSeconds / 60m;
                UpdateXEMaxDurationEnabled();
                txtAllowScripts.Text = collectionConfig.AllowedScripts;
                txtAllowedJobs.Text = collectionConfig.AllowedJobs;
                chkProcessAlerts.Checked = collectionConfig.ProcessAlerts;
                chkAlertPollingFrequency.Checked = collectionConfig.AlertProcessingFrequencySeconds != null;
                numAlertPollingFrequency.Value = collectionConfig.AlertProcessingFrequencySeconds ?? CollectionConfig.DefaultAlertProcessingFrequencySeconds;
                numAlertPollingFrequency.Enabled = collectionConfig.AlertProcessingFrequencySeconds != null &&
                                                   collectionConfig.ProcessAlerts;
                chkAlertPollingFrequency.Enabled = collectionConfig.ProcessAlerts;
                chkAlertStartupDelay.Checked = collectionConfig.AlertProcessingStartupDelaySeconds != null;
                numAlertStartupDelay.Value = collectionConfig.AlertProcessingStartupDelaySeconds ??
                                             CollectionConfig.DefaultAlertProcessingStartupDelaySeconds;
                numAlertStartupDelay.Enabled = collectionConfig.AlertProcessingStartupDelaySeconds != null && collectionConfig.ProcessAlerts;
                chkAlertStartupDelay.Enabled = collectionConfig.ProcessAlerts;
                txtAllowedCustomProcs.Text = collectionConfig.AllowedCustomProcs;
                chkAWS.Checked =
                    collectionConfig.EnabledMetadataProviders.Contains(InstanceMetadataProviders.Providers.AWS);
                chkAzure.Checked =
                    collectionConfig.EnabledMetadataProviders.Contains(InstanceMetadataProviders.Providers.Azure);
                chkGeneric.Checked =
                    collectionConfig.EnabledMetadataProviders.Contains(InstanceMetadataProviders.Providers.Generic);
                chkSchedulerThreads.Checked = collectionConfig.SchedulerThreads > 0;
                numSchedulerThreads.Value = collectionConfig.GetSchedulerThreadCount();
                chkQueueBasedScheduling.CheckState = !collectionConfig.UseQueueBasedScheduling.HasValue ? CheckState.Indeterminate : collectionConfig.UseQueueBasedScheduling.Value ? CheckState.Checked : CheckState.Unchecked;
                numSchedulerThreads.Enabled = chkSchedulerThreads.Checked && chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
                chkSchedulerThreads.Enabled = chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
                numLowMaxThreadPct.Enabled = collectionConfig.LowPriorityQueueMaxThreadPercentage.HasValue && chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
                chkLowPriorityMaxThreadPct.Enabled = chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
                chkLowPriorityMaxThreadPct.Checked = collectionConfig.LowPriorityQueueMaxThreadPercentage.HasValue;
                numLowMaxThreadPct.Value = Convert.ToInt32(collectionConfig.GetLowPriorityQueueMaxThreadPercentage() * 100);
                grpMessaging.Enabled = collectionConfig.EnableMessaging;
                grpXE.Enabled = collectionConfig.EnableMessaging;
                string upgradeCheckSchedule;
                try
                {
                    upgradeCheckSchedule = string.IsNullOrEmpty(collectionConfig.UpgradeCheckCron) ? string.Empty : CronExpressionDescriptor.ExpressionDescriptor.GetDescription(collectionConfig.UpgradeCheckCron);
                }
                catch (Exception)
                {
                    upgradeCheckSchedule = "Invalid Cron Expression";
                }
                lnkAutomaticUpdates.Text = string.IsNullOrEmpty(upgradeCheckSchedule) ? "Configure Automatic Updates..." : $"Automatic Update Checks: {upgradeCheckSchedule}";
                chkUpgradeAllowPreRelease.Checked = collectionConfig.UpgradeAllowPreRelease;
                UpdateThreadCount();
                UpdateSummaryRefreshCronLabel();
                setDgv();
                RefreshEncryption();
                UpdateCustomCollectionCount();
                LoadAiSettings();
            }
            finally
            {
                IsSetFromJson = false;
            }
        }

        private void UpdateThreadCount()
        {
            numThreads.Value = collectionConfig.GetThreadCount();
            numThreads.Enabled = collectionConfig.ServiceThreads > 0;
            chkThreads.Checked = collectionConfig.ServiceThreads > 0;
        }

        private void UpdateCustomCollectionCount()
        {
            bttnCustomCollections.Text = $"Custom Collections ({collectionConfig.CustomCollections.Count})";
            bttnCustomCollections.Font = collectionConfig.CustomCollections.Count > 0
                ? new Font(bttnCustomCollections.Font, FontStyle.Bold)
                : new Font(bttnCustomCollections.Font, FontStyle.Regular);
            toolTip1.SetToolTip(bttnCustomCollections,
                collectionConfig.CustomCollections.Count > 0
                    ? string.Join(", ", collectionConfig.CustomCollections.Keys.OrderBy(k => k))
                    : "No Custom Collections Defined");
        }

        private void SetJson()
        {
            if (IsSetFromJson) return;
            // Serializing can re-protect the destination password (e.g. after the encryption option changes).  Keep the text
            // box showing it, or DestinationChangedAsync would set the old value back.
            var destinationInSync = txtDestination.Text == collectionConfig.Destination;
            txtJson.Text = collectionConfig.Serialize();
            if (destinationInSync)
            {
                txtDestination.Text = collectionConfig.Destination;
            }
        }

        private void setDgv()
        {
            dgvConnections.DataSource = new BindingSource() { DataSource = collectionConfig.SourceConnections };
            ApplySearch();
        }

        private void SetDgv()
        {
            setDgv();
        }

        private string lastStatus = string.Empty;
        private const string NotInstalled = "Not Installed";

        private async Task AutoRefreshServiceStatus()
        {
            while (true)
            {
                // Only refresh service status if there has been user activity within the last 5min & selected tab is tab with service control/status
                var isServiceTabSelected = tab1.Invoke(new Func<bool>(() => tab1.SelectedTab == tabDest || tab1.SelectedTab == tabAiService));
                if (DateTime.Now.Subtract(lastUserActivity).TotalMinutes < 5 && isServiceTabSelected)
                {
                    await RefreshServiceStatusAsync();
                    if (RepoDbVersionStatus?.VersionStatus is DBValidations.DBVersionStatusEnum.CreateDB
                        or DBValidations.DBVersionStatusEnum.UpgradeRequired)
                    {
                        try
                        {
                            await UpdateDBVersionStatusAsync();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(ex);
                        }
                    }
                }
                // ReSharper disable once InlineOutVariableDeclaration
                // Use a short 5 second delay between refreshes if the app is loaded within the last 2min or the user has started/stopped or installed the service.
                // Otherwise use a longer 30 second delay between iterations
                await Task.Delay(DateTime.Now.Subtract(lastServiceActivity).TotalMinutes < 2 ? 5000 : 30000);
            }
            // ReSharper disable once FunctionNeverReturns
        }

        private async Task RefreshServiceStatusAsync()
        {
            if (!IsAdmin)
            {
                await RefreshAiServiceStatusAsync();
                return;
            }
            try
            {
                using var service = new ServiceController(collectionConfig.ServiceName);
                var serviceInfoFromPath = ServiceTools.GetServiceInfoFromPath();
                var serviceInfoFromName = ServiceTools.GetServiceInfoFromName(collectionConfig.ServiceName);
                var pathOfServiceFromName = serviceInfoFromName?.PathName;
                var warningText = string.Empty;
                var status = service.Status;
                if (!string.IsNullOrEmpty(pathOfServiceFromName) && !pathOfServiceFromName.Contains(ServiceTools.ServicePath,
                        StringComparison.CurrentCultureIgnoreCase))
                {
                    warningText = $"Warning service with name {collectionConfig.ServiceName} is installed at a different location: {pathOfServiceFromName}";
                }
                else if (serviceInfoFromPath != null &&
                         !string.Equals(serviceInfoFromPath.Name, collectionConfig.ServiceName, StringComparison.CurrentCultureIgnoreCase))
                {
                    warningText =
                        $"Warning: Service name from path {serviceInfoFromPath.Name} does not match the service name {collectionConfig.ServiceName} in ServiceConfig.json.";
                }
                string serviceAccount = serviceInfoFromName?.AccountName ?? serviceInfoFromPath?.AccountName;
                serviceAccount = string.IsNullOrEmpty(serviceAccount) ? "???" : serviceAccount;
                var runningAsText = $"Running As: {serviceAccount}";

                this.Invoke(() =>
                {
                    if (service.Status.ToString() != lastStatus || lblServiceWarning.Text != warningText || runningAsText != lblRunningAs.Text)
                    {
                        lblServiceWarning.Visible = !string.IsNullOrEmpty(warningText);
                        lblServiceWarning.Text = warningText;
                        isInstalled = true;
                        lblServiceStatus.Text =
                            "Service Status: " + Enum.GetName(typeof(ServiceControllerStatus), status);
                        lblServiceStatus.ForeColor = status switch
                        {
                            ServiceControllerStatus.Running => Color.Green,
                            ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending
                                or ServiceControllerStatus.Paused => Color.Red,
                            _ => Color.Orange
                        };
                        lnkStart.Enabled = (status == ServiceControllerStatus.Stopped);
                        lnkStop.Enabled = (status == ServiceControllerStatus.Running);
                        lnkInstall.Font = new Font(lnkInstall.Font, FontStyle.Regular);
                        toolTip1.SetToolTip(lnkInstall, "Remove Windows service for DBA Dash agent");
                        lnkInstall.Text = "Uninstall service";
                        lastStatus = status.ToString();
                        lblRunningAs.Text = runningAsText;
                        lblRunningAs.Visible = true;
                    }
                });

                await ProcessFatalErrorAsync();
            }
            catch (Exception ex)
            {
                string status, warningText = string.Empty, warningToolTip = string.Empty;
                if (ex is InvalidOperationException && ex.Message.Contains("not found"))
                {
                    status = NotInstalled;
                }
                else
                {
                    status = "Error";
                    warningText = $"Error checking service {ex.Message}";
                    warningToolTip = ex.ToString();
                }

                if (lastStatus != status || lblServiceWarning.Text != warningText)
                {
                    this.Invoke(() =>
                    {
                        lblServiceWarning.Text = warningText;
                        toolTip1.SetToolTip(lblServiceWarning, warningToolTip);
                        lblServiceWarning.Visible = !(string.IsNullOrEmpty(warningText));
                        isInstalled = false;
                        lnkStart.Enabled = status != NotInstalled;
                        lnkStop.Enabled = status != NotInstalled;
                        lnkInstall.Enabled = true;
                        lnkInstall.Font = new Font(lnkInstall.Font, FontStyle.Bold);
                        lnkInstall.Text = "Install as service";
                        toolTip1.SetToolTip(lnkInstall, "Install DBA Dash agent as a Windows service");
                        lblServiceStatus.Text = "Service Status: " + status;
                        lblServiceStatus.ForeColor = Color.Brown;
                        lastStatus = NotInstalled;
                        lblRunningAs.Visible = false;
                    });
                }
            }
        }

        private void TxtJson_Validating(object sender, CancelEventArgs e)
        {
            errorProvider1.SetError(txtSource, null);
            DBADashConnection source = new(txtSource.Text);
            if (string.IsNullOrEmpty(txtJson.CurrentText))
            {
                collectionConfig = new CollectionConfig();
                return;
            }

            try
            {
                SetFromJson(txtJson.CurrentText);
            }
            catch (Exception ex)
            {
                errorProvider1.SetError(jsonHost, ex.Message);
                CommonShared.ShowExceptionDialog(ex, "SetFromJson error");
            }
        }

        private void ServiceConfig_FromClosing(object sender, FormClosingEventArgs e)
        {
            e.Cancel = !PromptSaveChanges();
        }

        private bool PromptSaveChanges()
        {
            if (originalJson == txtJson.CurrentText) return true;
            if (MessageBox.Show("Save Changes?", "Save", MessageBoxButtons.YesNo, MessageBoxIcon.Question) !=
                DialogResult.Yes) return true;
            return SaveChanges();
        }

        private async Task StartServiceAsync()
        {
            PromptSaveChanges();
            try
            {
                lastServiceActivity = DateTime.Now;
                using var service = new ServiceController(collectionConfig.ServiceName);
                service.Refresh();
                if (service.Status == ServiceControllerStatus.Stopped)
                {
                    service.Start();
                    System.Threading.Thread.Sleep(500);
                }
            }
            catch (Exception ex)
            {
                if (File.Exists(FatalErrorFilePath))
                {
                    await ProcessFatalErrorAsync();
                }
                else
                {
                    PromptError(ex);
                }
            }
            await RefreshServiceStatusAsync();
            await ValidateDestinationAsync();
        }

        private async Task ProcessFatalErrorAsync()
        {
            if (!File.Exists(FatalErrorFilePath)) return;

            var lastWrite = File.GetLastWriteTime(FatalErrorFilePath);
            if (lastFatalErrorPrompt >= lastWrite) return;
            if (this.InvokeRequired)
            {
                await this.InvokeAsync(async (CancellationToken _) =>
                {
                    await ProcessFatalErrorAsync();
                }, CancellationToken.None);
                return;
            }
            lastFatalErrorPrompt = lastWrite;
            var fatalError = File.ReadAllText(FatalErrorFilePath);
            if (fatalError.Contains(nameof(ConfigDecryptionError)))
            {
                if (MessageBox.Show(
                        "The service was unable to decrypt the config file, preventing it from starting.  Do you want to create a temporary key and retry?",
                        "Decryption Error", MessageBoxButtons.YesNo, MessageBoxIcon.Error) != DialogResult.Yes) return;
                try
                {
                    EncryptedConfig.CreateTemporaryKey();
                }
                catch (Exception ex)
                {
                    CommonShared.ShowExceptionDialog(ex, "Error creating temporary key");
                    return;
                }
                await StartServiceAsync();
            }
            else
            {
                CommonShared.ShowExceptionDialog($"Warning, there was fatal error last time the service started at {lastWrite}: ", fatalError.Split("\n")[0], fatalError, "Fatal error starting service", TaskDialogIcon.Warning);
            }
        }

        private static string GetMessages(Exception ex)
        {
            var sbError = new StringBuilder();
            sbError.Append(ex.Message);
            if (ex.InnerException != null)
            {
                sbError.AppendLine();
                sbError.AppendLine();
                sbError.Append(ex.InnerException.Message);
            }
            return sbError.ToString();
        }

        private static void PromptError(Exception ex)
        {
            var message = GetMessages(ex);
            CommonShared.ShowExceptionDialog(ex, message);
        }

        private async void BttnStop_Click(object sender, EventArgs e)
        {
            await StopServiceAsync();
        }

        private async Task StopServiceAsync()
        {
            try
            {
                lastServiceActivity = DateTime.Now;
                using var service = new ServiceController(collectionConfig.ServiceName);
                if (service.Status == ServiceControllerStatus.Running)
                {
                    service.Stop();
                    System.Threading.Thread.Sleep(500);
                }
            }
            catch (Exception ex)
            {
                PromptError(ex);
            }
            await RefreshServiceStatusAsync();
        }

        private async void BttnRefresh_Click(object sender, EventArgs e)
        {
            await RefreshServiceStatusAsync();
            await ValidateDestinationAsync();
        }

        private async void BttnUninstall_Click(object sender, EventArgs e)
        {
            await UninstallServiceAsync();
        }

        private async Task UninstallServiceAsync()
        {
            if (MessageBox.Show("Are you sure you want to remove the DBA Dash Windows service?", "Uninstall",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) == DialogResult.Yes)
            {
                try
                {
                    lastServiceActivity = DateTime.Now;
                    var result = ServiceTools.UninstallService(collectionConfig.ServiceName);
                    MessageBox.Show(result.Output, "Uninstall", MessageBoxButtons.OK,
                        result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
                }
                catch (Exception ex)
                {
                    PromptError(ex);
                }

                System.Threading.Thread.Sleep(500);
                await RefreshServiceStatusAsync();
            }
        }

        private void BttnCancel_Click(object sender, EventArgs e)
        {
            Close();
        }

        private async void TxtDestination_Validated(object sender, EventArgs e)
        {
            await DestinationChangedAsync();
        }

        private void TxtDestination_TextChanged(object sender, EventArgs e)
        {
            if (txtDestination.Text != collectionConfig.Destination)
            {
                RepoDbVersionStatus = null;
                InvokeEnable(lnkDeployDatabase, false);
            }
        }

        private async Task DestinationChangedAsync()
        {
            if (collectionConfig.Destination != txtDestination.Text)
            {
                try
                {
                    collectionConfig.Destination = txtDestination.Text;
                }
                catch (Exception ex)
                {
                    errorProvider1.SetError(txtDestination, ex.Message);
                    return;
                }

                SetJson();
                await ValidateDestinationAsync();
                RefreshEncryption();
            }
        }

        private void LoadConnectionForEdit(DBADashSource src)
        {
            if (src == null) return;
            txtSource.Text = src.ConnectionString;
            tabSrcOptions.LoadFromSource(src);
            SetAvailableOptionsForSource();
        }

        private async Task DeployDatabase()
        {
            var frm = new DBDeploy();
            var cn = new DBADashConnection(txtDestination.Text);
            if (cn.Type == ConnectionType.SQL)
            {
                frm.ConnectionString = cn.ConnectionString;
            }
            else
            {
                if (await SetDestinationAsync())
                {
                    cn = new DBADashConnection(txtDestination.Text);
                    frm.ConnectionString = cn.ConnectionString;
                }
                else
                {
                    return;
                }
            }

            frm.ShowDialog();
            if (frm.DatabaseName != cn.InitialCatalog())
            {
                if (MessageBox.Show("Update connection string?", "Update", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    var builder = new SqlConnectionStringBuilder(txtDestination.Text)
                    {
                        InitialCatalog = frm.DatabaseName
                    };
                    txtDestination.Text = builder.ConnectionString;
                    await DestinationChangedAsync();
                }
            }

            await ValidateDestinationAsync();
        }

        private async Task<bool> SetDestinationAsync()
        {
            var frm = new DBConnection();
            var cn = new DBADashConnection(txtDestination.Text);
            if (cn.Type == ConnectionType.SQL)
            {
                frm.ConnectionString = cn.ConnectionString;
            }
            else
            {
                var builder = new SqlConnectionStringBuilder()
                {
                    DataSource = Environment.MachineName,
                    InitialCatalog = "DBADashDB",
                    IntegratedSecurity = true,
                    Encrypt = true,
                };

                frm.ConnectionString = builder.ConnectionString;
            }

            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                var builder = new SqlConnectionStringBuilder(frm.ConnectionString);
                if (string.IsNullOrEmpty(builder.InitialCatalog))
                {
                    builder.InitialCatalog = "DBADashDB";
                }

                cn = new DBADashConnection(builder.ConnectionString);

                txtDestination.Text = cn.EncryptedConnectionString;
                await DestinationChangedAsync();
                return true;
            }

            return false;
        }

        private async void BttnConnect_Click(object sender, EventArgs e)
        {
            await SetDestinationAsync();
        }

        private void BttnConnectSource_Click(object sender, EventArgs e)
        {
            var frm = new DBConnection();
            var cn = new DBADashConnection(txtSource.Text);
            if (cn.Type == ConnectionType.SQL)
            {
                frm.ConnectionString = cn.ConnectionString;
            }

            frm.ValidateInitialCatalog = true;
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                cn = new DBADashConnection(frm.ConnectionString);
                txtSource.Text = cn.EncryptedConnectionString;
            }

            SetAvailableOptionsForSource();
        }

        private async void BttnScanNow_Click(object sender, EventArgs e)
        {
            List<DBADashSource> newDatabases;
            List<DBADashSource> newReplicas;
            bttnScanNow.Enabled = false;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                // The scan connects to each master, and to each candidate database when replica monitoring is on, so
                // run it off the UI thread to keep the form responsive.
                (newDatabases, newReplicas) = await Task.Run(() =>
                {
                    var databases = collectionConfig.GetNewAzureDBConnections();
                    // Probe for replicas of the databases found in this scan as well as of the configured sources - the
                    // service scans in that order too, so what's added here matches what the service would discover.
                    var replicas = collectionConfig.MonitorReadReplicas
                        ? collectionConfig.GetNewReadReplicaConnections(
                            collectionConfig.SourceConnections.Concat(databases).ToList())
                        : new List<DBADashSource>();
                    return (databases, replicas);
                });
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error scanning for Azure DBs:");
                return;
            }
            finally
            {
                Cursor.Current = Cursors.Default;
                bttnScanNow.Enabled = true;
            }

            if (newDatabases.Count + newReplicas.Count == 0)
            {
                MessageBox.Show(
                    collectionConfig.MonitorReadReplicas
                        ? "No new Azure DB connections or read replicas found"
                        : "No new Azure DB connections found", "Scan", MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            var found = newReplicas.Count == 0
                ? $"Found {newDatabases.Count} new connections."
                : $"Found {newDatabases.Count} new Azure DB connections and {newReplicas.Count} read replicas.";
            if (MessageBox.Show(found + "  Add connections to config file?",
                    "Scan", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                collectionConfig.AddConnections(newDatabases);
                collectionConfig.AddConnections(newReplicas);
                SetJson();
                SetConnectionCount();
                SetDgv();
            }
        }

        private void ChkScanAzureDB_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.ScanForAzureDBs = chkScanAzureDB.Checked;
            SetJson();
        }

        private void ChkMonitorReadReplicas_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.MonitorReadReplicas = chkMonitorReadReplicas.Checked;
            SetJson();
        }

        private void ChkScanEvery_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            if (durationAzureDBScan.TotalSeconds == 0 && chkScanEvery.Checked)
            {
                durationAzureDBScan.TotalSeconds = 3600;
            }

            if (!chkScanEvery.Checked)
            {
                durationAzureDBScan.TotalSeconds = 0;
            }

            collectionConfig.ScanForAzureDBsInterval = Convert.ToInt32(durationAzureDBScan.TotalSeconds);
            SetJson();
        }

        private void UpdateAzureDBScanInterval(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            chkScanEvery.Checked = durationAzureDBScan.TotalSeconds > 0;
            collectionConfig.ScanForAzureDBsInterval = Convert.ToInt32(durationAzureDBScan.TotalSeconds);
            SetJson();
        }

        private void LnkCronBuilder_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var psi = new ProcessStartInfo("http://www.cronmaker.com/") { UseShellExecute = true };
            Process.Start(psi);
        }

        private async void BttnDestFolder_Click(object sender, EventArgs e)
        {
            using var fbd = new FolderBrowserDialog();
            if (fbd.ShowDialog() == DialogResult.OK)
            {
                txtDestination.Text = fbd.SelectedPath;
                await DestinationChangedAsync();
            }
        }

        private void BttnSrcFolder_Click_1(object sender, EventArgs e)
        {
            using (var fbd = new FolderBrowserDialog())
            {
                if (fbd.ShowDialog() == DialogResult.OK)
                {
                    txtSource.Text = fbd.SelectedPath;
                }
            }

            SetAvailableOptionsForSource();
        }

        private async void BttnS3_Click(object sender, EventArgs e)
        {
            var cfg = new CollectionConfig
            {
                AccessKey = collectionConfig.AccessKey,
                SecretKey = collectionConfig.SecretKey,
                AWSProfile = collectionConfig.AWSProfile
            };

            using var frm = new S3Browser()
            {
                AccessKey = cfg.AccessKey,
                SecretKey = cfg.GetSecretKey(),
                Folder = "DBADash_" + Environment.MachineName
            };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                txtDestination.Text = frm.AWSURL;
                await DestinationChangedAsync();
            }
        }

        private void BttnS3Src_Click(object sender, EventArgs e)
        {
            var cfg = new CollectionConfig
            {
                AccessKey = collectionConfig.AccessKey,
                SecretKey = collectionConfig.SecretKey,
                AWSProfile = collectionConfig.AWSProfile
            };
            using (var frm = new S3Browser()
            { AccessKey = cfg.AccessKey, SecretKey = cfg.GetSecretKey(), Folder = "DBADash_{HostName}" })
            {
                frm.ShowDialog();
                if (frm.DialogResult == DialogResult.OK)
                {
                    txtSource.Text = frm.AWSURL;
                }
            }

            SetAvailableOptionsForSource();
        }

        private void LnkSourceConnections_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            tab1.SelectedTab = tabSource;
        }

        private void LnkPermissions_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var psi = new ProcessStartInfo("https://github.com/DavidWiseman/DBADash/blob/develop/Docs/Security.md")
            { UseShellExecute = true };
            Process.Start(psi);
        }

        private void CboSource_Validated(object sender, EventArgs e)
        {
            SetAvailableOptionsForSource();
        }

        private void SetAvailableOptionsForSource()
        {
            var src = new DBADashSource(txtSource.Text);
            tabSrcOptions.SetSqlOptionsEnabled(src.SourceConnection.Type == ConnectionType.SQL);
        }

        private void ChkLogInternalPerfCounters_CheckedChanged(object sender, EventArgs e)
        {
            collectionConfig.LogInternalPerformanceCounters = chkLogInternalPerfCounters.Checked;
            SetJson();
        }

        private void BttnSchedule_Click(object sender, EventArgs e)
        {
            var frm = new ScheduleConfig()
            {
                ConfiguredSchedule = collectionConfig.CollectionSchedules
            };

            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                collectionConfig.CollectionSchedules = frm.ConfiguredSchedule;
                SetJson();
            }
        }

        private void Dgv_RowValidated(object sender, DataGridViewCellEventArgs e)
        {
            UpdateFromGrid();
        }

        private void UpdateFromGrid()
        {
            SetJson();
            SetConnectionCount();
            RefreshEncryption();
        }

        private async void DgvConnections_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == dgvConnections.Columns["Delete"].Index)
            {
                var src = (DBADashSource)dgvConnections.Rows[e.RowIndex].DataBoundItem;
                switch (PromptMarkDeleted(src))
                {
                    case DialogResult.OK:
                    case DialogResult.No:// Remove only
                        dgvConnections.Rows.RemoveAt(e.RowIndex);
                        break;

                    case DialogResult.Yes: // Remove and delete
                        DeleteInstance(src);
                        dgvConnections.Rows.RemoveAt(e.RowIndex);
                        break;

                    case DialogResult.Cancel:
                        return;
                }
                ApplySearch();
            }
            else if (e.RowIndex >= 0 && e.ColumnIndex == dgvConnections.Columns["Edit"].Index)
            {
                var src = (DBADashSource)dgvConnections.Rows[e.RowIndex].DataBoundItem;
                LoadConnectionForEdit(src);
            }
            else if (e.RowIndex >= 0 &&
                     dgvConnections.Columns[e.ColumnIndex].CellType == typeof(DataGridViewCheckBoxCell))
            {
                dgvConnections.EndEdit();
            }
            else if (e.RowIndex >= 0 && e.ColumnIndex == dgvConnections.Columns["Schedule"].Index)
            {
                var src = (DBADashSource)dgvConnections.Rows[e.RowIndex].DataBoundItem;
                if (src.SourceConnection.Type == ConnectionType.SQL)
                {
                    var frm = new ScheduleConfig()
                    {
                        ConfiguredSchedule = src.CollectionSchedules,
                        BaseSchedule = collectionConfig.GetSchedules()
                    };
                    frm.ShowDialog();
                    if (frm.DialogResult == DialogResult.OK)
                    {
                        src.CollectionSchedules = frm.ConfiguredSchedule;
                        dgvConnections.Refresh();
                    }
                }
                else
                {
                    MessageBox.Show("Custom schedule configuration is only available for SQL connections", "Schedule",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else if (e.RowIndex >= 0 && e.ColumnIndex == dgvConnections.Columns["CustomCollections"].Index)
            {
                var src = (DBADashSource)dgvConnections.Rows[e.RowIndex].DataBoundItem;
                if (src.SourceConnection.Type == ConnectionType.SQL)
                {
                    var frm = new ManageCustomCollections()
                    {
                        CustomCollections = src.CustomCollections,
                        ConnectionString = src.SourceConnection.ConnectionString
                    };
                    frm.ShowDialog();
                    if (frm.DialogResult == DialogResult.OK)
                    {
                        src.CustomCollections = frm.CustomCollections;
                        setDgv();
                    }
                }
                else
                {
                    MessageBox.Show("Custom collections are only available for SQL connections", "Custom Collections",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else if (e.RowIndex >= 0 && e.ColumnIndex == dgvConnections.Columns["PerfmonCounters"].Index)
            {
                var src = (DBADashSource)dgvConnections.Rows[e.RowIndex].DataBoundItem;
                if (src.SourceConnection.Type != ConnectionType.SQL)
                {
                    MessageBox.Show("Perfmon counters are only available for SQL connections", "Perfmon Counters",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else if (src.NoWMI)
                {
                    MessageBox.Show("Perfmon counter collection requires WMI, which is disabled for this connection (NoWMI).",
                        "WMI disabled", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                else
                {
                    // Resolve the WMI host without blocking the UI thread - GetInstanceHostAsync queries
                    // the instance (up to 5s) and must not freeze the config window.
                    var host = await GetInstanceHostAsync(src.SourceConnection);
                    var frm = new ManagePerfmonCounters()
                    {
                        // Preserve tri-state: null=inherit, empty=disabled, populated=custom.
                        Counters = src.PerfmonCounters == null ? null : new List<PerfmonCounter>(src.PerfmonCounters),
                        GlobalCounters = collectionConfig.PerfmonCounters ?? new List<PerfmonCounter>(),
                        ComputerName = host
                    };
                    if (frm.ShowDialog() == DialogResult.OK)
                    {
                        src.PerfmonCounters = frm.Counters; // null=inherit, empty=disabled, populated=custom
                        setDgv();
                    }
                }
            }

            UpdateFromGrid();
        }

        private void Dgv_UserDeletedRow(object sender, DataGridViewRowEventArgs e)
        {
            UpdateFromGrid();
        }

        private void Dgv_UserDeletingRow(object sender, DataGridViewRowCancelEventArgs e)
        {
            var src = (DBADashSource)e.Row.DataBoundItem;
            switch (PromptMarkDeleted(src))
            {
                case DialogResult.OK:
                case DialogResult.No:// Remove only
                    break;

                case DialogResult.Yes: // Remove and delete
                    DeleteInstance(src);
                    break;

                case DialogResult.Cancel:
                    e.Cancel = true;
                    break;
            }
        }

        private DialogResult PromptMarkDeleted(DBADashSource src)
        {
            if (!collectionConfig.SQLDestinations.Any() || src.ConnectionID == null)
            {
                if (cboDeleteAction.SelectedIndex > 0)
                {
                    return DialogResult.OK;
                }
                return MessageBox.Show(
                    @$"Remove connection '{src.ConnectionID ?? src.SourceConnection.DataSource()}' from configuration?",
                    @"Remove?", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            }

            switch (cboDeleteAction.SelectedIndex)
            {
                case 1:
                    return DialogResult.No;

                case 2:
                    return DialogResult.Yes;

                default:
                    {
                        var removeAndMarkDeleted =
                            new TaskDialogRadioButton($"Remove from config && mark deleted");
                        var removeOnly = new TaskDialogRadioButton("Remove from config only") { Checked = true };
                        var page = new TaskDialogPage
                        {
                            Heading =
                                $"Would you like to remove remove '{src.ConnectionID ?? src.SourceConnection.DataSource()}' from config only or also mark it deleted in the repository database?",
                            Caption = "Delete Connection",
                            Text =
                                "💡A connection marked deleted can be restored using the recycle bin folder in the DBA Dash GUI.",
                            Icon = TaskDialogIcon.Warning,
                            Buttons = new TaskDialogButtonCollection() { TaskDialogButton.OK, TaskDialogButton.Cancel },
                            SizeToContent = true,
                            RadioButtons = new TaskDialogRadioButtonCollection() { removeOnly, removeAndMarkDeleted }
                        };

                        if (TaskDialog.ShowDialog(page) != TaskDialogButton.OK) return DialogResult.Cancel;

                        return removeAndMarkDeleted.Checked ? DialogResult.Yes :
                            removeOnly.Checked ? DialogResult.No : DialogResult.Cancel;
                    }
            }
        }

        private void DeleteInstance(DBADashSource src)
        {
            var exceptions = new List<Exception>();
            var warnings = new List<string>();
            foreach (var dest in collectionConfig.SQLDestinations)
            {
                try
                {
                    SharedData.MarkInstanceDeleted(src.ConnectionID, dest.ConnectionString);
                }
                catch (SqlException ex) when (ex.Message == "Instance not found")
                {
                    warnings.Add(
                        $"Warning: Instance '{src.ConnectionID}' was not found in repository database '{dest.ConnectionForPrint}'.");
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }
            if (exceptions.Count > 0)
            {
                CommonShared.ShowExceptionDialog(new AggregateException(exceptions),
                    string.Join(Environment.NewLine, exceptions.Select(ex => ex.Message)).Truncate(500));
            }
            else if (warnings.Count > 0)
            {
                CommonShared.ShowExceptionDialog(null,
                    string.Join(Environment.NewLine, warnings).Truncate(500), "Warning", TaskDialogIcon.Warning);
            }
        }

        private void TxtSearch_TextChanged(object sender, EventArgs e)
        {
            ApplySearch();
        }

        private void ApplySearch()
        {
            CurrencyManager currencyManager1 = (CurrencyManager)BindingContext[dgvConnections.DataSource];
            currencyManager1.SuspendBinding();
            foreach (DataGridViewRow row in dgvConnections.Rows)
            {
                if (string.IsNullOrEmpty(txtSearch.Text) ||
                    (row.Cells["ConnectionString"].Value as string ?? "").Contains(txtSearch.Text,
                        StringComparison.CurrentCultureIgnoreCase) ||
                    (row.Cells["ConnectionID"].Value as string ?? "").Contains(txtSearch.Text,
                        StringComparison.CurrentCultureIgnoreCase))
                {
                    row.Visible = true;
                }
                else
                {
                    row.Visible = false;
                }
            }

            currencyManager1.ResumeBinding();
        }

        private void Dgv_RowsAdded(object sender, DataGridViewRowsAddedEventArgs e)
        {
            var hasStatus = dgvConnections.Columns.Contains("ConnectionStatus") && ConnectionStatuses != null;
            var hasSnapshotStatus = dgvConnections.Columns.Contains("SnapshotAge") && SnapshotDates != null;
            for (var i = e.RowIndex; i < e.RowIndex + e.RowCount; i++)
            {
                var src = (DBADashSource)dgvConnections.Rows[i].DataBoundItem;
                SetCellsReadOnly(i, src.SourceConnection.Type);
                if (src.SourceConnection.Type == ConnectionType.SQL)
                {
                    dgvConnections.Rows[i].Cells["CustomCollections"].Value =
                        src.CustomCollections == null || src.CustomCollections.Keys.Count == 0
                            ? "Add Collection"
                            : string.Join(", ", src.CustomCollections.Keys.OrderBy(key => key));
                    var perfmonCell = (DataGridViewLinkCell)dgvConnections.Rows[i].Cells["PerfmonCounters"];
                    if (src.NoWMI)
                    {
                        perfmonCell.Value = "WMI disabled";
                        perfmonCell.LinkColor = DashColors.NotApplicable;
                        perfmonCell.ActiveLinkColor = DashColors.NotApplicable;
                    }
                    else
                    {
                        perfmonCell.Value = src.PerfmonCounters == null ? "Inherit"     // use global list
                            : src.PerfmonCounters.Count == 0 ? "Disabled"               // collect none
                            : $"Custom ({src.PerfmonCounters.Count})";
                        perfmonCell.LinkColor = DashColors.LinkColor;
                        perfmonCell.ActiveLinkColor = DashColors.LinkColor;
                    }
                }
                var row = dgvConnections.Rows[i];
                if (hasStatus)
                {
                    var status = ConnectionStatuses.ContainsKey(src.ConnectionString) ? ConnectionStatuses[src.ConnectionString] : new("Unknown", DashColors.NotApplicable, 2);

                    row.Cells["ConnectionStatus"].Value = status.status;
                    row.Cells["ConnectionStatus"].Style.BackColor = status.statusColor;
                    row.Cells["ConnectionStatus"].Style.ForeColor = status.statusColor.ContrastColor();
                    row.Cells["ConnectionStatus"].Style.SelectionBackColor = status.statusColor.AdjustBasedOnLuminance();
                    row.Cells["ConnectionStatus"].Style.SelectionForeColor = status.statusColor.AdjustBasedOnLuminance().ContrastColor();
                }
                if (!hasSnapshotStatus || src.SourceConnection.Type != ConnectionType.SQL) continue;

                string value;
                Color primaryBackColor;
                var toolTipText = string.Empty;
                if (src.ConnectionID == null)
                {
                    value = "Skipped";
                    primaryBackColor = DashColors.NotApplicable;
                }
                else if (SnapshotDates.TryGetValue(src.ConnectionID, out var snapshotDate))
                {
                    var age = SnapshotDatesLastChecked - snapshotDate;
                    value = age.Humanize(3);
                    toolTipText =
                        snapshotDate.ToLocalTime().ToString(CultureInfo.CurrentCulture);
                    primaryBackColor = age.TotalDays > 7 ? DashColors.Fail :
                         age.TotalHours > 24 ? DashColors.Warning : DashColors.Success;
                }
                else
                {
                    value = "Not found";
                    primaryBackColor = DashColors.Warning;
                }
                row.Cells["SnapshotAge"].Value = value;
                row.Cells["SnapshotAge"].ToolTipText = toolTipText;
                row.Cells["SnapshotAge"].Style.BackColor = primaryBackColor;
                row.Cells["SnapshotAge"].Style.ForeColor = primaryBackColor.ContrastColor();
                row.Cells["SnapshotAge"].Style.SelectionBackColor = primaryBackColor.AdjustBasedOnLuminance();
                row.Cells["SnapshotAge"].Style.SelectionForeColor = primaryBackColor.AdjustBasedOnLuminance().ContrastColor();
            }
        }

        private void DgvConnections_CellValidating(object sender, DataGridViewCellValidatingEventArgs e)
        {
            if (dgvConnections.Columns[e.ColumnIndex].DataPropertyName != "ConnectionIDPrefix") return;
            var error = ConnectionIDPrefix.Validate(e.FormattedValue as string);
            dgvConnections.Rows[e.RowIndex].ErrorText = error ?? string.Empty;
            e.Cancel = error != null;
        }

        private void SetCellsReadOnly(int row, ConnectionType connectionType)
        {
            foreach (DataGridViewColumn col in dgvConnections.Columns)
            {
                var isReadOnly = col.DataPropertyName == "ConnectionIDPrefix"
                    ? !ConnectionIDPrefix.IsSupported(connectionType)
                    : connectionType != ConnectionType.SQL &&
                      !(col.DataPropertyName == "WriteToSecondaryDestinations" ||
                        col.Name is "Delete" or "Edit");

                dgvConnections.Rows[row].Cells[col.Index].ReadOnly = isReadOnly;
                dgvConnections.Rows[row].Cells[col.Index].Style.BackColor = isReadOnly ? Color.Silver : Color.White;
            }
        }

        private void TxtJson_TextChanged(object sender, EventArgs e)
        {
            UpdateSaveButton();
        }

        private void UpdateSaveButton()
        {
            bttnSave.Font = txtJson.CurrentText != originalJson
                ? new Font(bttnSave.Font, FontStyle.Bold)
                : new Font(bttnSave.Font, FontStyle.Regular);
        }

        private async void LnkStart_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            await StartServiceAsync();
        }

        private async void LnkStop_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            await StopServiceAsync();
        }

        private async void LnkRefresh_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            await RefreshServiceStatusAsync();
            await ValidateDestinationAsync(); // DB could be upgraded on service start so refresh destination
        }

        private async void LnkInstall_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (isInstalled)
            {
                await UninstallServiceAsync();
            }
            else
            {
                if (txtJson.CurrentText != originalJson)
                {
                    if (MessageBox.Show("Save changes to config", "Save", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        SaveChanges();
                    }
                }

                if (!BasicConfig.ConfigExists)
                {
                    MessageBox.Show("Please configure the service and save changes before installing as a service.",
                        "Warning", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    return;
                }

                var frm = new InstallService
                {
                    ServiceName = collectionConfig.ServiceName
                };
                frm.ShowDialog();
                lastServiceActivity = DateTime.Now;
                await RefreshServiceStatusAsync();
                await ValidateDestinationAsync(); // DB could be upgraded on service start so refresh destination
            }
        }

        private async void BttnViewServiceLog_Click(object sender, EventArgs e)
        {
            ServiceLog serviceLogForm = new();
            await serviceLogForm.ShowSingleInstanceAsync();
        }

        private void BttnAbout_Click(object sender, EventArgs e)
        {
            if (collectionConfig.DestinationConnection.Type == ConnectionType.SQL)
            {
                AboutHelper.ShowAbout(collectionConfig.DestinationConnection.ConnectionString, this, false, collectionConfig.UpgradeAllowPreRelease);
            }
            else
            {
                AboutHelper.ShowAbout(this, false, collectionConfig.UpgradeAllowPreRelease);
            }
        }

        private void ChkDefaultIdentityCollection_CheckedChanged(object sender, EventArgs e)
        {
            numIdentityCollectionThreshold.Enabled = !chkDefaultIdentityCollection.Checked;
            collectionConfig.IdentityCollectionThreshold = chkDefaultIdentityCollection.Checked
                ? null
                : (int)numIdentityCollectionThreshold.Value;
            SetJson();
        }

        private void NumIdentityCollectionThreshold_ValueChanged(object sender, EventArgs e)
        {
            collectionConfig.IdentityCollectionThreshold = chkDefaultIdentityCollection.Checked
                ? null
                : (int)numIdentityCollectionThreshold.Value;
            SetJson();
        }

        private async void BttnAWS_Click(object sender, EventArgs e)
        {
            var frm = new AWSCreds()
            {
                AWSAccessKey = collectionConfig.AccessKey,
                AWSSecretKey = collectionConfig.SecretKey,
                AWSProfile = collectionConfig.AWSProfile
            };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                collectionConfig.AWSProfile = frm.AWSProfile;
                collectionConfig.SecretKey = frm.AWSSecretKey;
                collectionConfig.AccessKey = frm.AWSAccessKey;
            }

            SetJson();
            RefreshEncryption();
        }

        private void BttnEncryption_Click(object sender, EventArgs e)
        {
            var frm = new EncryptionConfig()
            {
                EncryptionOption = collectionConfig.EncryptionOption,
                EncryptionPassword = collectionConfig.EncryptionOption == BasicConfig.EncryptionOptions.Encrypt
                    ? EncryptedConfig.GetPassword()
                    : null
            };
            frm.ShowDialog();
            if (frm.DialogResult == DialogResult.OK)
            {
                collectionConfig.EncryptionOption = frm.EncryptionOption;
                if (frm.EncryptionOption == BasicConfig.EncryptionOptions.Encrypt)
                {
                    EncryptedConfig.SetPassword(frm.EncryptionPassword, true);
                }
                else
                {
                    EncryptedConfig.ClearPassword();
                }

                SaveChanges();
                RefreshEncryption();
            }
        }

        private void RefreshEncryption()
        {
            lblEncryptionStatus.Text = collectionConfig.EncryptionOption == BasicConfig.EncryptionOptions.Encrypt
                ? "Encrypted"
                : "Not Encrypted";
            lblEncryptionStatus.ForeColor = collectionConfig.EncryptionOption == BasicConfig.EncryptionOptions.Encrypt
                ? DashColors.Success
                : collectionConfig.ContainsSensitive()
                    ? DashColors.Fail
                    : DashColors.Warning;
            tabJson.Text = collectionConfig.EncryptionOption == BasicConfig.EncryptionOptions.Encrypt
                ? "JSON (Decrypted)"
                : "JSON";
        }

        private void NumBackupRetention_ValueChanged(object sender, EventArgs e)
        {
            collectionConfig.ConfigBackupRetentionDays = (int)numBackupRetention.Value;
            SetJson();
        }

        private void LnkDeleteConfigBackups_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (MessageBox.Show("Delete ALL config file backups?", "Delete", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) ==
                DialogResult.Yes)
            {
                BasicConfig.ClearOldConfigBackups(0);
            }
        }

        private void LnkSummaryRefreshCron_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var defaultCron = string.IsNullOrEmpty(collectionConfig.SummaryRefreshCron) ? "120" : collectionConfig.SummaryRefreshCron;
            using var frm = new CronExpressionBuilder(defaultCron) { SupportsIntegerSeconds = true };
            if (frm.ShowDialog() == DialogResult.OK)
            {
                collectionConfig.SummaryRefreshCron = string.IsNullOrEmpty(frm.CronExpression) ? null : frm.CronExpression;
                UpdateSummaryRefreshCronLabel();
                SetJson();
            }
        }

        private void UpdateSummaryRefreshCronLabel()
        {
            string description;
            try
            {
                description = string.IsNullOrEmpty(collectionConfig.SummaryRefreshCron)
                    ? string.Empty
                    : CronParser.GetScheduleDescription(collectionConfig.SummaryRefreshCron);
            }
            catch
            {
                description = "Invalid Cron Expression";
            }
            lnkSummaryRefreshCron.Text = string.IsNullOrEmpty(description)
                ? "Configure Summary Refresh Schedule..."
                : description;
        }

        private void BttnExportConfig_Click(object sender, EventArgs e)
        {
            using var frm = new ExportConfigDialog { Config = collectionConfig };
            frm.ShowDialog(this);
        }

        private void BttnCustomCollections_Click(object sender, EventArgs e)
        {
            var connectionString = collectionConfig.SourceConnections
                .Where(c => c.SourceConnection.Type == ConnectionType.SQL)
                .Select(c => c.SourceConnection.ConnectionString).FirstOrDefault("");
            var dlg = new DBConnection() { ConnectionString = connectionString };
            dlg.ShowDialog();
            if (dlg.DialogResult != DialogResult.OK) return;

            var frm = new ManageCustomCollections()
            { CustomCollections = collectionConfig.CustomCollections, ConnectionString = dlg.ConnectionString };
            if (frm.ShowDialog() != DialogResult.OK) return;
            collectionConfig.CustomCollections = frm.CustomCollections;
            SetJson();
            UpdateCustomCollectionCount();
        }

        private void BttnCustomCollectionsNew_Click(object sender, EventArgs e)
        {
            var connectionString = NewSourceConnections[0];
            var src = new DBADashSource(connectionString);
            if (src.SourceConnection.Type == ConnectionType.SQL)
            {
                try
                {
                    src.SourceConnection.Validate();
                    connectionString = src.SourceConnection.ConnectionString;
                }
                catch
                {
                    var dlg = new DBConnection() { ConnectionString = connectionString };
                    dlg.ShowDialog();
                    if (dlg.DialogResult != DialogResult.OK) return;
                }
            }
            else
            {
                MessageBox.Show("Invalid connection type for custom collections", "Error", MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }

            var frm = new ManageCustomCollections()
            { CustomCollections = CustomCollectionsNew, ConnectionString = connectionString };
            if (frm.ShowDialog() != DialogResult.OK) return;
            CustomCollectionsNew = frm.CustomCollections;
        }

        private void DgvConnections_EditingControlShowing(object sender, DataGridViewEditingControlShowingEventArgs e)
        {
            if (e.Control is not TextBox textBox) return;
            textBox.KeyPress -= NumericKeyPress;
            if ((dgvConnections.CurrentCell.OwningColumn.ValueType == typeof(int) ||
                 dgvConnections.CurrentCell.OwningColumn.ValueType == typeof(int?)))
            {
                textBox.KeyPress += NumericKeyPress;
            }
        }

        private static void NumericKeyPress(object sender, KeyPressEventArgs e)
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar) && e.KeyChar != '-')
            {
                e.Handled = true; // Suppress the key press if it's not a digit or control character
            }
        }

        private async void ChkEnableMessaging_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.EnableMessaging = chkEnableMessaging.Checked;
            grpMessaging.Enabled = chkEnableMessaging.Checked;
            grpXE.Enabled = chkEnableMessaging.Checked;
            SetJson();

            if (chkEnableMessaging.Checked && collectionConfig.SourceConnections.Exists(src =>
                    string.IsNullOrEmpty(src.ConnectionID) && src.SourceConnection.Type == ConnectionType.SQL))
            {
                if (MessageBox.Show(
                        "Messaging requires an explicit ConnectionID to be defined in the config file. One or more connections do not have a ConnectionID defined.\nWould you like to automatically populate this now?\n\nNote:This might take a while depending on the number of connections and their availability.",
                        "Messaging", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    await PopulateConnectionIDAsync();
                }
            }
        }

        private async Task PopulateConnectionIDAsync()
        {
            var errors = new ConcurrentBag<Exception>();

            var tasks = collectionConfig.SourceConnections
                .Where(src => string.IsNullOrEmpty(src.ConnectionID) && src.SourceConnection.Type == ConnectionType.SQL)
                .Select(async src =>
                {
                    try
                    {
                        var collector = await DBCollector.CreateAsync(src, collectionConfig.ServiceName, true);
                        src.ConnectionID = await src.GetGeneratedConnectionIDAsync();
                    }
                    catch (Exception ex)
                    {
                        errors.Add(new Exception($"Error getting ConnectionID for {src.SourceConnection.ConnectionForPrint}: {ex.Message}", ex));
                    }
                });

            await Task.WhenAll(tasks);

            if (errors.Count > 0)
            {
                CommonShared.ShowExceptionDialog($"{errors.Count} errors occurred populating ConnectionID", string.Join("\n", errors.Select(e => e.Message)).Truncate(300), string.Join("\n", errors.Select(ex => ex.ToString())));
            }
            else
            {
                MessageBox.Show("ConnectionID populated successfully", "Messaging", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        public void ApplyTheme(BaseTheme theme)
        {
            foreach (Control c in Controls)
            {
                c.ApplyTheme(theme);
            }

            lblServerNameWarning.ForeColor = theme.WarningForeColor;
            lblServerNameWarning.BackColor = theme.WarningBackColor;
        }

        private void TxtSQS_Validated(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.ServiceSQSQueueUrl = txtSQS.Text;
            SetJson();
        }

        private void TxtSQS_Validating(object sender, CancelEventArgs e)
        {
            if (!string.IsNullOrEmpty(txtSQS.Text) &&
                !txtSQS.Text.StartsWith("https://sqs.", StringComparison.OrdinalIgnoreCase))
            {
                errorProvider1.SetError(txtSQS, "Invalid SQS Url");
            }
            else
            {
                errorProvider1.SetError(txtSQS, "");
            }
        }

        private void ChkAllowPlanForcing_CheckedChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowPlanForcing = chkAllowPlanForcing.Checked;
            SetJson();
        }

        private void ChkAllowKillSession_CheckedChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowKillSession = chkAllowKillSession.Checked;
            SetJson();
        }

        private void ChkAllowScheduleChanges_CheckedChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowScheduleChanges = chkAllowScheduleChanges.Checked;
            SetJson();
        }

        private void ChkAllowConnectionChanges_CheckedChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowConnectionChanges = chkAllowConnectionChanges.Checked;
            SetJson();
        }

        private Dictionary<string, DateTime> SnapshotDates = null;
        private ConcurrentDictionary<string, (string status, Color statusColor, int statusValue)> ConnectionStatuses;

        private async void bttnCheckConnections_Click(object sender, EventArgs e)
        {
            if (collectionConfig.SourceConnections.Where(src => src.SourceConnection.Type == ConnectionType.SQL)
                .Any(src => string.IsNullOrEmpty(src.ConnectionID)))
            {
                if (MessageBox.Show(
                        "One or more connections do not have a ConnectionID defined. Would you like to automatically populate this now?",
                        "Connection ID", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    await PopulateConnectionIDAsync();
                }
            }

            bttnCheckConnections.Text = "Checking...";
            bttnCheckConnections.Enabled = false;

            List<Task> tasks = new List<Task>();
            if (collectionConfig.DestinationConnection.Type == ConnectionType.SQL)
            {
                tasks.Add(TryGetLastSnapshotDates());
            }
            var connectionStatusTask = GetConnectionStatus();
            tasks.Add(connectionStatusTask);
            await Task.WhenAll(tasks);

            ConnectionStatuses = connectionStatusTask.Result;

            if (!dgvConnections.Columns.Contains("ConnectionStatus"))
            {
                dgvConnections.Columns.Insert(0,
                    new DataGridViewTextBoxColumn() { Name = "ConnectionStatus", HeaderText = "Connection Status" });
            }
            if (SnapshotDates != null && !dgvConnections.Columns.Contains("SnapshotAge"))
            {
                dgvConnections.Columns.Insert(1,
                    new DataGridViewTextBoxColumn() { Name = "SnapshotAge", HeaderText = "Last Snapshot Age" });
            }

            setDgv();

            bttnCheckConnections.Text = "Check Connections";
            bttnCheckConnections.Enabled = true;
        }

        private DateTime SnapshotDatesLastChecked = DateTime.MinValue;

        private async Task TryGetLastSnapshotDates()
        {
            try
            {
                SnapshotDates = await GetLastSnapshotDates();
                SnapshotDatesLastChecked = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error getting snapshot dates");
            }
        }

        private async Task<ConcurrentDictionary<string, (string status, Color statusColor, int statusValue)>> GetConnectionStatus()
        {
            var tasks = new List<Task>();
            ConcurrentDictionary<string, (string status, Color statusColor, int statusValue)> connectionStatus =
                new();

            foreach (var row in dgvConnections.Rows.Cast<DataGridViewRow>())
            {
                async Task CheckConnectionAsync()
                {
                    var src = (DBADashSource)row.DataBoundItem;
                    switch (src.SourceConnection.Type)
                    {
                        case ConnectionType.SQL:
                            try
                            {
                                await using var cn = new SqlConnection(src.SourceConnection.ConnectionString);
                                await cn.OpenAsync();
                                connectionStatus.TryAdd(src.ConnectionString,
                                    ("OK", DashColors.Success, 0));
                            }
                            catch (Exception ex)
                            {
                                connectionStatus.TryAdd(src.ConnectionString,
                                    ($"Error: {ex.Message}", DashColors.Fail, 99));
                            }

                            break;

                        case ConnectionType.Directory:
                            try
                            {
                                src.SourceConnection.Validate();
                                connectionStatus.TryAdd(src.ConnectionString,
                                    ("OK", DashColors.Success, 0));
                            }
                            catch (Exception ex)
                            {
                                connectionStatus.TryAdd(src.ConnectionString,
                                    ($"Error: {ex.Message}", DashColors.Fail, 99));
                            }

                            break;

                        default:
                            connectionStatus.TryAdd(src.ConnectionString,
                                ("N/A", DashColors.NotApplicable, 1));
                            break;
                    }
                }

                tasks.Add(CheckConnectionAsync());
            }
            await Task.WhenAll(tasks);
            return connectionStatus;
        }

        private async Task<Dictionary<string, DateTime>> GetLastSnapshotDates()
        {
            await using var cn = new SqlConnection(collectionConfig.DestinationConnection.ConnectionString);
            await cn.OpenAsync();
            await using var cmd = new SqlCommand("dbo.MaxCollectionDateByInstance_Get", cn) { CommandType = CommandType.StoredProcedure };
            await using var rdr = await cmd.ExecuteReaderAsync();
            var snapshotDates = new Dictionary<string, DateTime>();
            while (await rdr.ReadAsync())
            {
                snapshotDates.Add(rdr.GetString(0), rdr.GetDateTime(1));
            }
            return snapshotDates;
        }

        private void lnkAllowAll_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtAllowScripts.Text = "*";
        }

        private void lnkAllowNone_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtAllowScripts.Text = string.Empty;
        }

        private void lnkAllowExplicit_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtAllowScripts.Text = Enum.GetValues(typeof(ProcedureExecutionMessage.CommunityProcs)).Cast<DBADash.Messaging.ProcedureExecutionMessage.CommunityProcs>()
                .Select(c => c.ToString())
                .Aggregate((a, b) => a + "," + b);
        }

        private void TxtAllowScripts_TextChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowedScripts = txtAllowScripts.Text;
        }

        // Manage XE sessions: which existing sessions may be started/stopped.  "ALL (excluding system)" seeds the
        // default that protects the built-in health/telemetry sessions from being stopped.
        private void lnkManageXEAll_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtManageXESessions.Text = CollectionConfig.DefaultManageXESessions;
        }

        private void lnkManageXENone_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtManageXESessions.Text = string.Empty;
        }

        private void ManageXESessions_TextChanged(object sender, EventArgs e)
        {
            collectionConfig.ManageXESessions = txtManageXESessions.Text;
        }

        // Watch XE sessions: which existing sessions may be watched / viewed.  Governs watching independently of
        // manage and ad-hoc tracing.
        private void lnkWatchXEAll_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtWatchXESessions.Text = CollectionConfig.DefaultWatchXESessions;
        }

        private void lnkWatchXENone_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtWatchXESessions.Text = string.Empty;
        }

        private void WatchXESessions_TextChanged(object sender, EventArgs e)
        {
            collectionConfig.WatchXESessions = txtWatchXESessions.Text;
            UpdateXEMaxDurationEnabled();
        }

        private void ChkProcessNotifications_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.ProcessAlerts = chkProcessAlerts.Checked;
            numAlertPollingFrequency.Enabled = chkAlertPollingFrequency.Checked && chkProcessAlerts.Checked;
            numAlertStartupDelay.Enabled = chkAlertStartupDelay.Checked && chkProcessAlerts.Checked;
            chkAlertPollingFrequency.Enabled = chkProcessAlerts.Checked;
            chkAlertStartupDelay.Enabled = chkProcessAlerts.Checked;
            SetJson();
        }

        private void ChangeAlertPollingFrequency(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.AlertProcessingFrequencySeconds =
                chkAlertPollingFrequency.Checked && numAlertPollingFrequency.Value > 0 ? Convert.ToInt32(numAlertPollingFrequency.Value) : null;
            numAlertPollingFrequency.Enabled = chkAlertPollingFrequency.Checked && chkProcessAlerts.Checked;
            numAlertPollingFrequency.Value = chkAlertPollingFrequency.Checked
                ? numAlertPollingFrequency.Value
                : CollectionConfig.DefaultAlertProcessingFrequencySeconds;
            SetJson();
        }

        private void ChangeAlertStartupDelay(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.AlertProcessingStartupDelaySeconds =
                chkAlertStartupDelay.Checked && numAlertStartupDelay.Value > 0
                    ? Convert.ToInt32(numAlertStartupDelay.Value)
                    : null;
            numAlertStartupDelay.Value = chkAlertStartupDelay.Checked
                ? numAlertStartupDelay.Value
                : CollectionConfig.DefaultAlertProcessingStartupDelaySeconds;
            numAlertStartupDelay.Enabled = chkAlertStartupDelay.Checked && chkProcessAlerts.Checked;
            SetJson();
        }

        private void lnkAllowAllJobs_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtAllowedJobs.Text = "*";
        }

        private void lnkAllowNoJobs_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtAllowedJobs.Text = string.Empty;
        }

        private void AllowedJobs_TextChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowedJobs = txtAllowedJobs.Text;
        }

        private void bttnPermissionsHelper_Click(object sender, EventArgs e)
        {
            ShowPermissionsHelper(collectionConfig.SourceConnections);
        }

        private void ShowPermissionsHelper(List<DBADashSource> sourceConnections)
        {
            try
            {
                var frm = new PermissionsHelper() { Connections = sourceConnections, Config = collectionConfig };
                frm.ShowDialog();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading Permissions Helper");
            }
        }

        private void bttnCommunityTools_Click(object sender, EventArgs e) => ShowCommunityToolsDeploy();

        private void lnkDeployCommunityTools_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) => ShowCommunityToolsDeploy();

        private void ShowCommunityToolsDeploy()
        {
            try
            {
                using var frm = new CommunityToolsDeploy { Connections = collectionConfig.SourceConnections, Config = collectionConfig };
                frm.ShowDialog(this);
                if (frm.AllowedScriptsChanged)
                {
                    txtAllowScripts.Text = collectionConfig.AllowedScripts;
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error loading Community Tools");
            }
        }

        private void lnkGrant_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var connections = GetNewSourceConnections();
            if (connections.Count == 0)
            {
                MessageBox.Show(
                    "Enter a connection string then click this link to provision access to the service account. Or click the Permissions Helper button to provision access to existing connections", "Permissions Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ShowPermissionsHelper(GetNewSourceConnections());
        }

        private void bttnGrantAccessToServiceAccount_Click(object sender, EventArgs e)
        {
            ShowPermissionsHelper(collectionConfig.SourceConnections);
        }

        private void RestartAsAdmin_Click(object sender, EventArgs e)
        {
            try
            {
                PromptSaveChanges();
                CommonShared.RestartAsAdmin();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private void AllowedCustomProcs_TextChanged(object sender, EventArgs e)
        {
            collectionConfig.AllowedCustomProcs = txtAllowedCustomProcs.Text;
        }

        private void PerformanceCounters_Click(object sender, EventArgs e)
        {
            var connectionString = collectionConfig.SourceConnections.Where(src => src.SourceConnection.Type == ConnectionType.SQL)
                .Select(src => src.SourceConnection.ConnectionString).FirstOrDefault();

            var frm = new PerformanceCounters() { ConnectionString = connectionString };
            frm.ShowDialog();
            UpdatePerformanceCountersLabel();
        }

        private void UpdatePerformanceCountersLabel()
        {
            var isCustom = DBADash.PerformanceCounters.HasCustomPerformanceCounters();
            lblPerformanceCounters.Text = isCustom ? "Custom" : "Default";
            lblPerformanceCounters.Font =
                new Font(lblPerformanceCounters.Font, isCustom ? FontStyle.Bold : FontStyle.Regular);
        }

        /// <summary>
        /// Adds the global OS/perfmon counters button to the Performance Counters group box in code
        /// (the DMV counters button is Designer-defined; this sits alongside it).
        /// </summary>
        private void AddPerfmonCountersButton()
        {
            if (groupBox5.Controls.ContainsKey("bttnPerfmonCounters")) return;
            var bttn = new Button
            {
                Name = "bttnPerfmonCounters",
                Text = "Perfmon Counters (OS)",
                Location = new Point(580, 38),
                Size = new Size(200, 35),
                UseVisualStyleBackColor = true
            };
            bttn.Click += PerfmonCounters_Click;
            groupBox5.Controls.Add(bttn);
            bttn.ApplyTheme();
        }

        private void PerfmonCounters_Click(object sender, EventArgs e)
        {
            var frm = new ManagePerfmonCounters()
            {
                Counters = collectionConfig.PerfmonCounters == null
                    ? new List<PerfmonCounter>()
                    : new List<PerfmonCounter>(collectionConfig.PerfmonCounters),
                // The global list isn't tied to any instance - discover counter names from the local machine.
                ComputerName = "localhost"
            };
            if (frm.ShowDialog() != DialogResult.OK) return;
            collectionConfig.PerfmonCounters = frm.Counters;
            SetJson();
        }

        /// <summary>
        /// Default WMI host for an instance: the physical NetBIOS name the collector targets
        /// (SERVERPROPERTY('ComputerNamePhysicalNetBIOS')).  Falls back to the data source if the
        /// instance can't be queried.
        /// </summary>
        private static async Task<string> GetInstanceHostAsync(DBADashConnection cn)
        {
            if (cn == null) return string.Empty;
            try
            {
                await using var sqlCn = new SqlConnection(cn.ConnectionString);
                await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS NVARCHAR(128))", sqlCn) { CommandTimeout = 5 };
                await sqlCn.OpenAsync();
                if (await cmd.ExecuteScalarAsync() is string netbios && !string.IsNullOrEmpty(netbios)) return netbios;
            }
            catch
            {
                // Unreachable / permission - fall back to the data source below.
            }
            return DerivePerfmonHost(cn);
        }

        /// <summary>
        /// Best-effort default host for WMI discovery from a SQL connection's data source
        /// (strips the named instance / port; maps local aliases to the machine name).
        /// </summary>
        private static string DerivePerfmonHost(DBADashConnection cn)
        {
            var ds = cn?.DataSource();
            if (string.IsNullOrEmpty(ds)) return string.Empty;
            var host = ds.Split('\\')[0].Split(',')[0].Trim();
            if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
            if (host is "." or "(local)" or "localhost") host = Environment.MachineName;
            return host;
        }

        private void CustomCountersHelp_Click(object sender, LinkLabelLinkClickedEventArgs e)
        {
            CommonShared.OpenURL("https://dbadash.com/docs/help/os-performance-counters/");
        }

        private void CollectionTimeouts_Click(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var frm = new TimeoutConfig()
            {
                AddPartitionsTimeout = collectionConfig.AddPartitionsCommandTimeout,
                PurgeTimeout = collectionConfig.PurgeDataCommandTimeout,
                ImportTimeout = collectionConfig.ImportCommandTimeout
            };
            if (frm.ShowDialog() != DialogResult.OK) return;
            collectionConfig.AddPartitionsCommandTimeout = frm.AddPartitionsTimeout;
            collectionConfig.PurgeDataCommandTimeout = frm.PurgeTimeout;
            collectionConfig.ImportCommandTimeout = frm.ImportTimeout;
            SetJson();
        }

        private void Threads_CheckChanged(object sender, EventArgs e)
        {
            UpdateThreads();
        }

        private void SchedulerThreads_CheckChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.SchedulerThreads = chkSchedulerThreads.Checked ? (int)numSchedulerThreads.Value : -1;
            numSchedulerThreads.Enabled = chkSchedulerThreads.Checked;
            numSchedulerThreads.Value = collectionConfig.GetSchedulerThreadCount();
            SetJson();
        }

        private void UpdateThreads()
        {
            if (!IsSetFromJson)
            {
                collectionConfig.ServiceThreads = chkThreads.Checked ? (int)numThreads.Value : -1;
                numThreads.Enabled = chkThreads.Checked;
                SetJson();
            }
            if (!chkThreads.Checked)
            {
                numThreads.Value = collectionConfig.GetThreadCount();
            }
        }

        private void Threads_ValueChanged(object sender, EventArgs e)
        {
            UpdateThreads();
        }

        private void AWS_CheckedChanged(object sender, EventArgs e)
        {
            if (chkAWS.Checked)
            {
                collectionConfig.EnabledMetadataProviders.Add(InstanceMetadataProviders.Providers.AWS);
            }
            else
            {
                collectionConfig.EnabledMetadataProviders.Remove(InstanceMetadataProviders.Providers.AWS);
            }
            SetJson();
        }

        private void Azure_CheckedChanged(object sender, EventArgs e)
        {
            if (chkAzure.Checked)
            {
                collectionConfig.EnabledMetadataProviders.Add(InstanceMetadataProviders.Providers.Azure);
            }
            else
            {
                collectionConfig.EnabledMetadataProviders.Remove(InstanceMetadataProviders.Providers.Azure);
            }
            SetJson();
        }

        private void Generic_CheckedChanged(object sender, EventArgs e)
        {
            if (chkGeneric.Checked)
            {
                collectionConfig.EnabledMetadataProviders.Add(InstanceMetadataProviders.Providers.Generic);
            }
            else
            {
                collectionConfig.EnabledMetadataProviders.Remove(InstanceMetadataProviders.Providers.Generic);
            }
            SetJson();
        }

        private void QueueBasedScheduling_CheckStateChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            switch (chkQueueBasedScheduling.CheckState)
            {
                case CheckState.Checked:
                    collectionConfig.UseQueueBasedScheduling = true;
                    break;

                case CheckState.Unchecked:
                    collectionConfig.UseQueueBasedScheduling = false;
                    chkSchedulerThreads.Checked = false;
                    chkLowPriorityMaxThreadPct.Checked = false;
                    break;

                default:
                    collectionConfig.UseQueueBasedScheduling = null;
                    break;
            }
            numSchedulerThreads.Enabled = chkQueueBasedScheduling.CheckState != CheckState.Unchecked && chkSchedulerThreads.Checked;
            chkSchedulerThreads.Enabled = chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
            numLowMaxThreadPct.Enabled = collectionConfig.LowPriorityQueueMaxThreadPercentage.HasValue && chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
            chkLowPriorityMaxThreadPct.Enabled = chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
            numSchedulerThreads.Value = collectionConfig.GetSchedulerThreadCount();
            SetJson();
        }

        private void SchedulerThreads_ValueChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.SchedulerThreads = chkSchedulerThreads.Checked ? (int)numSchedulerThreads.Value : -1;
            SetJson();
        }

        private void LowPriorityMaxThreadPct_CheckChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            numLowMaxThreadPct.Enabled = chkLowPriorityMaxThreadPct.Checked && chkQueueBasedScheduling.CheckState != CheckState.Unchecked;
            collectionConfig.LowPriorityQueueMaxThreadPercentage = chkLowPriorityMaxThreadPct.Checked ? (double?)numLowMaxThreadPct.Value / 100 : null;
            numLowMaxThreadPct.Value = Convert.ToInt32(collectionConfig.GetLowPriorityQueueMaxThreadPercentage() * 100);
            SetJson();
        }

        private void LowMaxThreadPct_ValueChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.LowPriorityQueueMaxThreadPercentage = chkLowPriorityMaxThreadPct.Checked ? (double?)numLowMaxThreadPct.Value / 100 : null;
            SetJson();
        }

        private async Task RefreshAiServiceStatusAsync()
        {
            if (lblAiServiceStatus == null) return;

            try
            {
                using var service = new ServiceController(AiServiceName);
                var status = service.Status;
                this.Invoke(() =>
                {
                    lblAiServiceStatus.Text = "AI Service Status: " + status;
                    lblAiServiceStatus.ForeColor = status == ServiceControllerStatus.Running ? Color.Green : Color.Brown;
                    lnkStartAi.Enabled = status == ServiceControllerStatus.Stopped;
                    lnkStopAi.Enabled = status == ServiceControllerStatus.Running;
                    lnkInstallAi.Text = "Uninstall AI service";
                    toolTip1.SetToolTip(lnkInstallAi, "Remove Windows service for DBADashAI API");
                });
            }
            catch
            {
                this.Invoke(() =>
                {
                    lblAiServiceStatus.Text = "AI Service Status: Not Installed";
                    lblAiServiceStatus.ForeColor = Color.Brown;
                    lnkStartAi.Enabled = false;
                    lnkStopAi.Enabled = false;
                    lnkInstallAi.Text = "Install AI service";
                    toolTip1.SetToolTip(lnkInstallAi, "Install DBADashAI API as a Windows service");
                });
            }

            await Task.CompletedTask;
        }

        private async Task<(bool Success, string Output)> RunScCommandAsync(string args)
        {
            var output = new StringBuilder();
            using Process p = new();
            p.StartInfo = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            p.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) output.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) output.AppendLine(e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, output.ToString());
        }

        private string GetAiServiceDllPath() => Path.Combine(AppContext.BaseDirectory, "DBADashAI.dll");

        private static string GetDotnetExePath()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                var candidate = Path.Combine(dir.Trim(), "dotnet.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        }

        private bool IsAiServiceInstalled()
        {
            try
            {
                using var _ = new ServiceController(AiServiceName);
                return ServiceTools.GetServiceInfoFromName(AiServiceName) != null;
            }
            catch
            {
                return false;
            }
        }

        private const string DotNet10DownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";

        /// <summary>
        /// Verifies the required .NET runtime is available by running
        /// <c>dotnet DBADashAI.dll --check-runtime</c>, which exits immediately with
        /// code 0 if the runtime is satisfied, or code 150 if it is missing (the .NET
        /// host never reaches the app code in that case).
        /// Blocks installation and offers to open the download page if the runtime is missing.
        /// </summary>
        private async Task<bool> CheckAspNetCoreRuntimeAsync(string dotnetExe)
        {
            var dllPath = GetAiServiceDllPath();
            if (!File.Exists(dllPath))
                return true; // DLL existence is already checked before this call.

            try
            {
                var psi = new ProcessStartInfo(dotnetExe, $"\"{dllPath}\" --check-runtime")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                var errorOutput = await p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();

                if (p.ExitCode == 0)
                    return true;

                ShowRuntimeMissingDialog(p.ExitCode == 150 ? errorOutput.Trim() : null);
                return false;
            }
            catch
            {
                ShowRuntimeMissingDialog(null);
                return false;
            }
        }

        private static void ShowRuntimeMissingDialog(string hostErrorMessage)
        {
            var detail = string.IsNullOrWhiteSpace(hostErrorMessage)
                ? string.Empty
                : hostErrorMessage + "\n\n";

            var openUrl = new TaskDialogButton("Open Download Page");
            var cancel = new TaskDialogButton("Cancel");
            var page = new TaskDialogPage
            {
                Heading = "Required .NET Runtime Not Found",
                Text = $"{detail}The DBADashAI service requires the ASP.NET Core Runtime 10.x (x64).\n\n{DotNet10DownloadUrl}",
                Icon = TaskDialogIcon.Warning,
                Buttons = new TaskDialogButtonCollection { openUrl, cancel },
                SizeToContent = true,
            };
            var clicked = TaskDialog.ShowDialog(page);
            if (clicked == openUrl)
                Process.Start(new ProcessStartInfo(DotNet10DownloadUrl) { UseShellExecute = true });
        }

        private async Task InstallAiServiceAsync()
        {
            if (!IsAdmin)
            {
                MessageBox.Show("Run as Administrator to install services.", "AI Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var dllPath = GetAiServiceDllPath();
            if (string.IsNullOrEmpty(dllPath))
            {
                MessageBox.Show("DBADashAI.dll not found. Deploy DBADashAI next to this tool (DBADashAI\\DBADashAI.dll) or build DBADashAI first.", "AI Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var dotnetExe = GetDotnetExePath();
            if (!File.Exists(dotnetExe))
            {
                MessageBox.Show($"dotnet.exe not found at {dotnetExe}", "AI Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!await CheckAspNetCoreRuntimeAsync(dotnetExe))
                return;

            var binPath = $"\\\"{dotnetExe}\\\" \\\"{dllPath}\\\"";
            var aiDir = Path.GetDirectoryName(dllPath);

            var frm = new InstallService
            {
                ServiceName = AiServiceName,
                CustomBinPath = binPath,
                ServiceDescription = "DBA Dash AI API service",
                CustomAppBaseDirectory = aiDir
            };
            frm.ShowDialog();

            await Task.Delay(500);
            await RefreshAiServiceStatusAsync();
        }

        private async Task UninstallAiServiceAsync()
        {
            if (!IsAdmin)
            {
                MessageBox.Show("Run as Administrator to uninstall services.", "AI Service", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (MessageBox.Show("Remove DBADashAI Windows service?", "Uninstall AI Service", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            var svcCtrl = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == AiServiceName);
            if (svcCtrl != null)
            {
                if (svcCtrl.Status == ServiceControllerStatus.Running)
                {
                    svcCtrl.Stop();
                    svcCtrl.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
                svcCtrl.Dispose();
            }

            await Task.Delay(500);

            var deleteResult = await RunScCommandAsync($"delete {AiServiceName}");
            if (!deleteResult.Success)
            {
                MessageBox.Show($"sc.exe delete failed.\n\n{deleteResult.Output}", "Uninstall AI Service", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else
            {
                MessageBox.Show("AI service removed successfully.", "Uninstall AI Service", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            await Task.Delay(500);
            await RefreshAiServiceStatusAsync();
        }

        private async Task StartAiServiceAsync()
        {
            try
            {
                using var service = new ServiceController(AiServiceName);
                service.Refresh();
                if (service.Status == ServiceControllerStatus.Stopped)
                {
                    service.Start();
                    await Task.Delay(500);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex, "Error starting AI service");
            }
            await RefreshAiServiceStatusAsync();
        }

        private async Task StopAiServiceAsync()
        {
            try
            {
                using var service = new ServiceController(AiServiceName);
                service.Refresh();
                if (service.Status == ServiceControllerStatus.Running)
                {
                    service.Stop();
                    await Task.Delay(500);
                }
            }
            catch
            {
                // ignore if not installed
            }
            await RefreshAiServiceStatusAsync();
        }

        private void AutomaticUpdates_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            using var frm = new CronExpressionBuilder(collectionConfig.UpgradeCheckCron);
            if (frm.ShowDialog() == DialogResult.OK)
            {
                collectionConfig.UpgradeCheckCron = string.IsNullOrEmpty(frm.CronExpression) ? null : frm.CronExpression;

                if (!string.IsNullOrEmpty(collectionConfig.UpgradeCheckCron))
                {
                    WarnIfScheduleTooFrequent(collectionConfig.UpgradeCheckCron);
                }

                string description;
                try
                {
                    description = string.IsNullOrEmpty(collectionConfig.UpgradeCheckCron)
                        ? string.Empty
                        : CronExpressionDescriptor.ExpressionDescriptor.GetDescription(collectionConfig.UpgradeCheckCron);
                }
                catch
                {
                    description = "Invalid Cron Expression";
                }
                lnkAutomaticUpdates.Text = string.IsNullOrEmpty(description)
                    ? "Configure Automatic Updates..."
                    : $"Automatic Update Checks: {description}";
                SetJson();
            }
        }

        private static void WarnIfScheduleTooFrequent(string cronExpression)
        {
            try
            {
                if (!Quartz.CronExpression.TryParse(cronExpression, out _))
                {
                    return;
                }

                var cron = new Quartz.CronExpression(cronExpression);
                var now = DateTimeOffset.UtcNow;
                var next = cron.GetNextValidTimeAfter(now);
                var afterNext = next.HasValue ? cron.GetNextValidTimeAfter(next.Value) : null;

                if (next.HasValue && afterNext.HasValue)
                {
                    var interval = afterNext.Value - next.Value;
                    if (interval < TimeSpan.FromMinutes(10))
                    {
                        MessageBox.Show(
                            $"The schedule runs every {interval.Humanize()}. Running update checks more frequently than every 10 minutes may cause GitHub API rate limit issues. Consider using a less frequent schedule.",
                            "Warning",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }
                }
            }
            catch
            {
                // Unable to parse - validation will be handled elsewhere
            }
        }

        private void ChkUpgradeAllowPreRelease_CheckedChanged(object sender, EventArgs e)
        {
            if (IsSetFromJson) return;
            collectionConfig.UpgradeAllowPreRelease = chkUpgradeAllowPreRelease.Checked;
            SetJson();
        }

        private void AutoUpgradeDB_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (MessageBox.Show("Automatically upgrade the repository database on service startup when a new version is detected? (Recommended)\r\n\r\nThis option can be disabled again by editing \"AutoUpdateDatabase\" in the JSON tab.", "Automatic Database Upgrades", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            collectionConfig.AutoUpdateDatabase = true;
            lnkAutoUpgradeDB.Visible = false;
            SetJson();
        }

        private async void DeployDatabase_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (!lnkDeployDatabase.Enabled)
            {
                return;
            }

            await DeployDatabase();
        }

        /// <summary>Raised by the options tabs once the deadlock options are valid</summary>
        private async void ApplyDeadlockConfigToAll(object sender, EventArgs e)
        {
            if (collectionConfig?.SourceConnections is not { Count: > 0 })
            {
                MessageBox.Show("There are no source connections to apply the deadlock configuration to.",
                    "Apply Deadlock Configuration", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var sessionName = tabSrcOptions.DeadlockXESessionName;
            var backfill = tabSrcOptions.BackfillDeadlocksFromSystemHealth;
            // system_health doesn't exist on Azure SQL Database, so that mode can't be applied there
            var isSystemHealth = string.Equals(sessionName, DBADashSource.SystemHealthXESessionName,
                StringComparison.OrdinalIgnoreCase);
            // "Skip on Azure SQL DB" - only matters when deadlocks are being turned on
            var skipAzure = !isSystemHealth && tabSrcOptions.SkipDeadlocksOnAzureDB && !string.IsNullOrEmpty(sessionName);

            if (MessageBox.Show(
                    "Apply the deadlock configuration shown on the Deadlocks tab to all existing source connections?" +
                    (skipAzure ? "\r\n\r\nAzure SQL Database connections will be skipped (\"Skip on Azure SQL DB\" is checked)." : string.Empty),
                    "Apply Deadlock Configuration", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            var sqlSources = collectionConfig.SourceConnections
                .Where(src => src.SourceConnection is { Type: ConnectionType.SQL })
                .ToList();

            // system_health mode requires knowing whether each instance is Azure SQL Database (where the
            // session doesn't exist).  Detect the platform up front, off the UI thread and with bounded
            // concurrency, so an unreachable instance can't block the config window one timeout at a time.
            // To skip Azure SQL Database, only connections whose host could be an Azure SQL endpoint are connected to - the
            // rest aren't Azure SQL Database, so there's no need to wait on them.
            Dictionary<DBADashSource, bool?> azureStatus = null;
            if (isSystemHealth || skipAzure)
            {
                var toDetect = isSystemHealth
                    ? sqlSources
                    : sqlSources.Where(src => src.SourceConnection.IsConnectionInfoKnown ||
                                              DBADashConnection.IsPossiblyAzureSQLHost(src.SourceConnection.ConnectionString)).ToList();
                Cursor.Current = Cursors.WaitCursor;
                try
                {
                    azureStatus = await DetectAzureStatusAsync(toDetect);
                }
                finally
                {
                    Cursor.Current = Cursors.Default;
                }
            }

            var applied = 0;
            var skippedAzure = new List<string>();
            var detectionFailed = new List<string>();
            bool? deadlockScheduleApproval = null;

            foreach (var src in sqlSources)
            {
                if (isSystemHealth || skipAzure)
                {
                    // null => platform couldn't be determined.  Don't assume non-Azure, otherwise an Azure
                    // SQL Database with a transient/auth/timeout failure would be assigned a session that
                    // doesn't exist there (or that it was meant to skip).  Skip and report it instead.
                    // Not detected at all => its host isn't an Azure SQL endpoint, so it isn't Azure SQL Database.
                    var isAzure = azureStatus != null && azureStatus.TryGetValue(src, out var status) ? status : skipAzure ? false : null;

                    if (isAzure == null)
                    {
                        detectionFailed.Add(src.SourceConnection.ConnectionForPrint);
                        continue;
                    }

                    if (isAzure == true)
                    {
                        skippedAzure.Add(src.SourceConnection.ConnectionForPrint);
                        continue;
                    }
                }

                src.DeadlockXESessionName = sessionName;
                src.BackfillDeadlocksFromSystemHealth = backfill;

                // Setting a session name alone leaves the collection unscheduled, so offer to add the default schedule
                if (src.IsDeadlockCollectionEnabled && !IsDeadlockCollectionScheduled(src))
                {
                    deadlockScheduleApproval ??= MessageBox.Show(
                        "Deadlock collection doesn't have a schedule, so no deadlocks will be collected." +
                        "\r\n\r\nUse the default deadlock collection schedule (every 5 minutes) for these instances?" +
                        "\r\n\r\nThe schedule can be adjusted later on the Collection Schedule tab.",
                        "Deadlock Schedule", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

                    if (deadlockScheduleApproval == true)
                    {
                        SetDefaultDeadlockSchedule(src);
                    }
                }

                applied++;
            }

            if (applied > 0)
            {
                SetJson();
                dgvConnections.Refresh();
            }

            if (skippedAzure.Count > 0)
            {
                MessageBox.Show(
                    (isSystemHealth
                        ? $"{DBADashSource.SystemHealthXESessionName} doesn't exist on Azure SQL Database.  "
                        : "\"Skip on Azure SQL DB\" is checked on the Deadlocks tab.  Uncheck it to include them.  ") +
                    $"The following Azure SQL Database connection(s) were skipped:\r\n\r\n" +
                    string.Join("\r\n", skippedAzure),
                    "Apply Deadlock Configuration", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (detectionFailed.Count > 0)
            {
                MessageBox.Show(
                    "The platform couldn't be determined for the following connection(s), so the configuration " +
                    "wasn't applied to avoid setting a session that isn't supported on Azure SQL Database:\r\n\r\n" +
                    string.Join("\r\n", detectionFailed),
                    "Apply Deadlock Configuration", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            MessageBox.Show(
                $"Deadlock configuration applied to {applied} connection(s).",
                "Apply Deadlock Configuration", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ApplyQueryStatsConfigToAll(object sender, EventArgs e)
        {
            //  Not files or S3 paths: the collection reads the plan cache, so only a SQL connection has one
            var sqlSources = collectionConfig?.SourceConnections?
                .Where(src => src.SourceConnection is { Type: ConnectionType.SQL })
                .ToList();
            if (sqlSources is not { Count: > 0 })
            {
                MessageBox.Show("There are no SQL source connections to apply the query stats configuration to.",
                    "Apply Query Stats Configuration", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var topN = tabSrcOptions.QueryStatsTopN;
            var plans = tabSrcOptions.QueryStatsPlansPerCollection;
            var description = topN > 0
                ? $"Collect query stats with a top N of {topN} and up to {plans} plans per collection"
                : "Switch query stats collection off";

            if (MessageBox.Show(
                    $"{description} for all {sqlSources.Count} existing SQL source connection(s)?",
                    "Apply Query Stats Configuration", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            foreach (var src in sqlSources)
            {
                src.QueryStatsTopN = topN;
                src.QueryStatsPlansPerCollection = plans;
            }

            SetJson();
            dgvConnections.Refresh();

            MessageBox.Show(
                $"Query stats configuration applied to {sqlSources.Count} connection(s).",
                "Apply Query Stats Configuration", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>
        /// Determines whether each SQL source targets Azure SQL Database.  Instances whose metadata is
        /// already cached are answered without opening a connection; the rest are probed concurrently
        /// (bounded) off the UI thread.  A value of null indicates the platform couldn't be determined.
        /// </summary>
        private static async Task<Dictionary<DBADashSource, bool?>> DetectAzureStatusAsync(
            IEnumerable<DBADashSource> sqlSources)
        {
            const int maxConcurrency = 8;
            using var semaphore = new SemaphoreSlim(maxConcurrency);
            var results = new ConcurrentDictionary<DBADashSource, bool?>();

            var tasks = sqlSources.Select(async src =>
            {
                await semaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    results[src] = await src.SourceConnection.IsAzureDBAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Couldn't determine the platform (transient/auth/timeout/etc.)
                    results[src] = null;
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            return sqlSources.ToDictionary(
                src => src,
                src => results.TryGetValue(src, out var isAzure) ? isAzure : null);
        }
    }
}
