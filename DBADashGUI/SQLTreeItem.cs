using DBADash;
using DBADashGUI.AgentJobs;
using DBADashGUI.CommunityTools;
using DBADashGUI.CustomReports;
using DBADashGUI.DBADashAlerts;
using DBADashGUI.Properties;
using Microsoft.SqlServer.Management.Common;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DBADashGUI
{
    public class SQLTreeItem : TreeNode
    {
        private readonly Dictionary<string, object> _attributes;

        public Dictionary<string, object> Attributes => _attributes;

        public enum TreeType
        {
            DummyNode,
            Folder,
            DBADashRoot,
            Instance,
            Database,
            AggregateFunction,
            CLRAssembly,
            CLRProcedure,
            CLRScalarFunction,
            CLRTableFunction,
            DatabaseTrigger,
            InlineFunction,
            Role,
            ScalarFunction,
            Schema,
            SequenceObject,
            ServiceBrokerBinding,
            ServiceBrokerContract,
            ServiceBrokerMessageType,
            ServiceBrokerPriorities,
            ServiceBrokerQueue,
            ServiceBrokerRoute,
            ServiceBrokerService,
            StoredProcedure,
            Synonym,
            Table,
            TableFunction,
            UserDefinedDataType,
            UserDefinedTableType,
            UserDefinedType,
            View,
            XMLSchemaCollection,
            Trigger,
            CLRTrigger,
            Configuration,
            AzureInstance,
            AzureDatabase,
            AgentJobs,
            AgentJob,
            HADR,
            DBAChecks,
            Tags,
            AgentJobStep,
            InstanceFolder,
            DatabasesFolder,
            Storage,
            Drive,
            ReportsFolder,
            CustomReport,
            ElasticPool,
            SystemReport,
            RecycleBin,
            CommunityToolsFolder,
            CommunityTool,
            CustomToolsFolder,
            CustomTool,
            DirectSystemReport,
            DatabaseExtendedProperties,
            ExtendedEvents,
            DeadlocksFolder,
            /// <summary>Elastic jobs of an elastic job agent - under the Azure DB that is its job database</summary>
            ElasticJobs
        }

        private DatabaseEngineEdition _engineEdition = DatabaseEngineEdition.Unknown;

        public DatabaseEngineEdition EngineEdition
        {
            get
            {
                if (_engineEdition == DatabaseEngineEdition.Unknown && Type != TreeType.DBADashRoot && Parent != null)
                {
                    _engineEdition = SQLTreeItemParent.EngineEdition;
                }
                return _engineEdition;
            }
            set
            {
                _engineEdition = value;
                SetIcon();
            }
        }

        public string FriendlyFullPath => Type == TreeType.Drive ? FullPath[..^Text.Length].Replace("\\", " \\ ") + DriveName : FullPath.Replace("\\", " \\ ");

        private DBADashContext InternalContext;
        public SQLTreeItem SQLTreeItemParent => Parent.AsSQLTreeItem();
        private bool IsChildOfInstanceOrAzureDB => (InstanceID > 0 && !IsInstanceOrAzureDB) || Type == TreeType.ElasticPool;
        private bool IsChildOfInstanceOrAzureInstance => InstanceID > 0 && !IsInstanceOrAzureInstance;
        private bool IsInstanceOrAzureDB => Type == TreeType.Instance || Type == TreeType.AzureDatabase;
        private bool IsInstanceOrAzureInstance => Type == TreeType.Instance || Type == TreeType.AzureInstance;

        public string DriveName;

        public string ElasticPoolName { get; set; }

        /// <summary>
        /// Databases an Azure server node covers, where that's not every database on the server.  When the tree is
        /// grouped by a tag that varies by database, the server appears in several folders, each with only its own
        /// databases.  Null for all databases on the server.
        /// </summary>
        public HashSet<int> AzureInstanceIDsScope { get; set; }

        public CustomReport Report;

        /// <summary>
        /// Report node shown even though the report's visibility rules don't match this location, because Show Hidden
        /// is enabled.  Displayed in gray so a report whose rules no longer match any instance (e.g. a tag was removed)
        /// can still be reached to fix its rules.
        /// </summary>
        public bool IsHiddenByVisibilityRules { get; private set; }

        public static readonly Color HiddenByVisibilityRulesColor = Color.Gray;

        /// <summary>
        /// The reports a folder node shows as tabs rather than as children - see
        /// <see cref="AddDeadlocksFolder"/>.  The folder itself holds no report, so this is where the set
        /// the tabs are built from lives.
        /// </summary>
        public List<CustomReport> FolderReports;

        public DBADashContext Context
        {
            get
            {
                if (InternalContext != null) return InternalContext;
                InternalContext = new DBADashContext()
                {
                    ObjectID = ObjectID,
                    ObjectName = ObjectName,
                    SchemaName = SchemaName,
                    InstanceID = InstanceID,
                    DatabaseID = DatabaseID,
                    JobID = JobID,
                    JobStepID = JobStepID,
                    Type = Type,
                    DatabaseName = DatabaseName,
                    ParentType = Parent == null ? TreeType.DBADashRoot : SQLTreeItemParent.Type,
                    DriveName = DriveName,
                    Report = Report,
                    ElasticPoolName = ElasticPoolName,
                    TreeLevel = Level
                };
                switch (Type)
                {
                    case TreeType.AzureInstance:
                        InternalContext.AzureInstanceIDsWithHidden = AzureInstanceIDsScope?.ToHashSet() ??
                            CommonData.Instances.Rows.Cast<DataRow>().Where(r => (string)r["Instance"] == ObjectName && (int)r["EngineEdition"] == 5)
                         .Select(r => (int)r["InstanceID"]).ToHashSet();

                        break;

                    case TreeType.DBADashRoot or TreeType.InstanceFolder:
                        {
                            foreach (SQLTreeItem itm in Nodes) // Look down the tree for Instance/AzureDB nodes
                            {
                                if (itm.InstanceID > 0) // We have an instance to add
                                {
                                    if (itm.Type == TreeType.AzureDatabase)
                                    {
                                        InternalContext.AzureInstanceIDsWithHidden.Add(itm.instanceID);
                                    }
                                    else
                                    {
                                        InternalContext.RegularInstanceIDsWithHidden.Add(itm.instanceID);
                                    }
                                }
                                else if (itm.Type is TreeType.AzureInstance or TreeType.InstanceFolder)
                                {
                                    // We need to get the InstanceIDs from next level down

                                    InternalContext.AzureInstanceIDsWithHidden.UnionWith(itm.Context.AzureInstanceIDsWithHidden);
                                    InternalContext.RegularInstanceIDsWithHidden.UnionWith(itm.Context.RegularInstanceIDsWithHidden);
                                }
                            }

                            break;
                        }
                    // Return a list with a single ID of the AzureDB
                    case TreeType.AzureDatabase:
                        InternalContext.AzureInstanceIDsWithHidden.Add(instanceID);
                        break;
                    // Return a list with a single ID of the Instance
                    case TreeType.Instance:
                        InternalContext.RegularInstanceIDsWithHidden.Add(instanceID);
                        break;

                    // An agent's elastic jobs - its job database only, also where the node is under the Azure server
                    case TreeType.ElasticJobs when instanceID > 0:
                        InternalContext.AzureInstanceIDsWithHidden.Add(instanceID);
                        break;

                    case TreeType.ElasticPool:
                        InternalContext.AzureInstanceIDsWithHidden = Parent?.Nodes.Cast<SQLTreeItem>().Where(n => n.Type == TreeType.AzureDatabase && string.Equals(n.ElasticPoolName, ElasticPoolName, StringComparison.InvariantCultureIgnoreCase)).Select(n => n.InstanceID).ToHashSet();
                        break;

                    default:
                        InternalContext.AzureInstanceIDsWithHidden = Parent.AsSQLTreeItem().AzureInstanceIDsWithHidden;
                        InternalContext.RegularInstanceIDsWithHidden = Parent.AsSQLTreeItem().RegularInstanceIDsWithHidden;
                        break;
                }

                InternalContext.InstanceName = Type switch
                {
                    TreeType.Instance or TreeType.AzureInstance => ObjectName,
                    TreeType.DBADashRoot => string.Empty,
                    _ => Parent?.AsSQLTreeItem().Context.InstanceName ?? string.Empty
                };
                if (Type is TreeType.ElasticPool or TreeType.AzureInstance or TreeType.AzureDatabase)
                {
                    InternalContext.MasterInstanceID = CommonData.Instances.Rows.Cast<DataRow>()
                        .Where(r => string.Equals((string)r["Instance"], InstanceName, StringComparison.InvariantCultureIgnoreCase) && string.Equals((string)r["AzureDBName"].DBNullToNull(), "master", StringComparison.InvariantCultureIgnoreCase))
                        .Select(r => (int)r["InstanceID"])
                        .FirstOrDefault(0);
                }
                else
                {
                    InternalContext.MasterInstanceID = 0;
                }
                return InternalContext;
            }
        }

        public Guid JobID => Type switch
        {
            TreeType.AgentJob => (Guid)Tag,
            TreeType.AgentJobStep => (Guid)Parent.Tag,
            _ => Guid.Empty
        };

        public int JobStepID => Type == TreeType.AgentJobStep ? (int)Tag : -1;

        /// <summary>
        /// Return a list of instance IDs associated with the current node in the tree.  Includes AzureDB.
        /// </summary>
        public HashSet<int> InstanceIDs => Context.InstanceIDs;

        /// <summary>
        /// Return a list of instance IDs associated with the current node in the tree.  Includes AzureDB.
        /// </summary>
        public HashSet<int> InstanceIDsWithHidden => Context.AzureInstanceIDsWithHidden;

        /// <summary>
        /// Return a list of instance IDs associated with the current node in the tree.  Excludes AzureDB.
        /// </summary>
        public HashSet<int> RegularInstanceIDs => Context.RegularInstanceIDs;

        public HashSet<int> RegularInstanceIDsWithHidden => Context.RegularInstanceIDsWithHidden;

        /// <summary>
        /// Return a list of AzureDB instance IDs associated with the current node in the tree.
        /// </summary>
        public HashSet<int> AzureInstanceIDs => Context.AzureInstanceIDs;

        public HashSet<int> AzureInstanceIDsWithHidden => Context.AzureInstanceIDsWithHidden;

        public int MasterInstanceID => Context.MasterInstanceID;

        public string FullName() => string.IsNullOrEmpty(_schemaName) ? _objectName : _schemaName + "." + _objectName;

        public SQLTreeItem(string objectName, TreeType type, Dictionary<string, object> attributes = null, string schemaName = null) : base()
        {
            _schemaName = schemaName;
            _objectName = objectName;
            Text = objectName;
            Type = type;
            _attributes = attributes;
            SetIcon();
            switch (type)
            {
                case TreeType.DBADashRoot or TreeType.Instance or TreeType.InstanceFolder or TreeType.AzureInstance:
                    AddFindDatabase();
                    break;

                case TreeType.AgentJob:
                    AddAgentJobContextMenuItems();
                    break;

                case TreeType.DatabasesFolder or TreeType.AgentJobs:
                    AddFilterContextMenu();
                    break;
            }
        }

        public SQLTreeItem(string objectName, string schemaName, string type)
        {
            Type = type switch
            {
                "P" => TreeType.StoredProcedure,
                "V" => TreeType.View,
                "IF" => TreeType.InlineFunction,
                "U" => TreeType.Table,
                "TF" => TreeType.TableFunction,
                "FN" => TreeType.ScalarFunction,
                "AF" => TreeType.AggregateFunction,
                "DTR" => TreeType.DatabaseTrigger,
                "CLR" => TreeType.CLRAssembly,
                "FT" => TreeType.CLRTableFunction,
                "FS" => TreeType.CLRScalarFunction,
                "TYP" => TreeType.UserDefinedDataType,
                "TT" => TreeType.UserDefinedTableType,
                "UTY" => TreeType.UserDefinedType,
                "XSC" => TreeType.XMLSchemaCollection,
                "SO" => TreeType.SequenceObject,
                "PC" => TreeType.CLRProcedure,
                "TR" => TreeType.Trigger,
                "TA" => TreeType.CLRTrigger,
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
            _objectName = objectName;
            _schemaName = schemaName;
            Text = FullName();
            SetIcon();
        }

        private bool isVisibleInSummary;

        public bool IsVisibleInSummary
        { get => isVisibleInSummary; set { isVisibleInSummary = value; SetIcon(); } }

        private DateTime? collectionsPausedUntilUtc;
        private string pausedSuffix = string.Empty;

        /// <summary>
        /// When scheduled collections for the instance are paused until (UTC), or null.  Shown on the node - a suffix,
        /// colour and tooltip - so a paused instance stands out in the tree.  See <see cref="UpdatePausedIndicator"/>.
        /// </summary>
        public DateTime? CollectionsPausedUntilUtc
        {
            get => collectionsPausedUntilUtc;
            set
            {
                collectionsPausedUntilUtc = value;
                UpdatePausedIndicator();
            }
        }

        /// <summary>Shows or clears the paused indicator.  Called periodically so it disappears when the pause ends.</summary>
        public void UpdatePausedIndicator()
        {
            var baseText = pausedSuffix.Length > 0 && Text.EndsWith(pausedSuffix) ? Text[..^pausedSuffix.Length] : Text;
            if (collectionsPausedUntilUtc > DateTime.UtcNow)
            {
                pausedSuffix = $" (paused until {CollectionDates.PauseCollections.FormatPausedUntil(collectionsPausedUntilUtc.Value)})";
                ForeColor = DashColors.Warning;
                ToolTipText = CollectionDates.PauseCollections.PausedToolTip(collectionsPausedUntilUtc.Value);
            }
            else
            {
                collectionsPausedUntilUtc = null;
                pausedSuffix = string.Empty;
                ForeColor = Color.Empty;
                ToolTipText = string.Empty;
            }
            var newText = baseText + pausedSuffix;
            if (Text != newText) Text = newText;
        }

        private string instanceName;
        private int instanceID;

        public int InstanceID
        {
            get => instanceID > 0 ? instanceID : Parent == null ? 0 : SQLTreeItemParent.InstanceID;
            set => instanceID = value;
        }

        public TreeType Type;

        public string InstanceName => Context.InstanceName;

        public string _objectName;
        public string _schemaName;
        private int _databaseID = -1;
        private string databaseName;

        public string ObjectName
        { get => _objectName; set { _objectName = value; Name = FullName(); } }

        public string SchemaName
        { get => _schemaName; set { _schemaName = value; Name = FullName(); } }

        public long ObjectID { get; set; }

        public int DatabaseID
        {
            get
            {
                if (Type is TreeType.DBADashRoot or TreeType.Instance)
                {
                    return -1;
                }
                else if (_databaseID != -1)
                {
                    return _databaseID;
                }
                else
                {
                    _databaseID = SQLTreeItemParent.DatabaseID;
                    return _databaseID;
                }
            }
            set => _databaseID = value;
        }

        public string DatabaseName
        {
            get
            {
                switch (Type)
                {
                    case TreeType.DBADashRoot or TreeType.Instance or TreeType.AzureInstance:
                        return string.Empty;

                    case TreeType.Database or TreeType.AzureDatabase:
                        return databaseName;

                    default:
                        {
                            if (!string.IsNullOrEmpty(databaseName))
                            {
                                return databaseName;
                            }
                            else
                            {
                                databaseName = SQLTreeItemParent.DatabaseName;
                                return databaseName;
                            }
                        }
                }
            }
            set => databaseName = value;
        }

        private bool isReadOnlyReplica;

        /// <summary>
        /// Marks an Azure SQL Database node as a read-only (read replica) source so <see cref="SetIcon"/> selects the
        /// read-only icon.  Changing it re-evaluates the icon because the constructor runs SetIcon before this is known.
        /// </summary>
        public bool IsReadOnlyReplica
        {
            get => isReadOnlyReplica;
            set
            {
                if (isReadOnlyReplica == value) return;
                isReadOnlyReplica = value;
                SetIcon();
            }
        }

        private void SetIcon()
        {
            if (IsFiltered)
            {
                ImageIndex = 6; // FilterFolderOpened_16x.png
                SelectedImageIndex = ImageIndex;
                return;
            }
            switch (Type)
            {
                case TreeType.DBADashRoot:
                    ImageIndex = 0;
                    break;

                case TreeType.Instance:
                    if (EngineEdition == DatabaseEngineEdition.SqlManagedInstance)
                    {
                        ImageIndex = 18;
                    }
                    else if (IsVisibleInSummary)
                    {
                        ImageIndex = 1;
                    }
                    else
                    {
                        ImageIndex = 19;
                    }
                    break;

                case TreeType.Database:
                    ImageIndex = 2;
                    break;

                case TreeType.Table:
                    ImageIndex = 4;
                    break;

                case TreeType.StoredProcedure:
                case TreeType.InlineFunction:
                case TreeType.ScalarFunction:
                case TreeType.TableFunction:
                case TreeType.AggregateFunction:
                case TreeType.DatabaseTrigger:
                case TreeType.CLRAssembly:
                    ImageIndex = 5;
                    break;

                case TreeType.RecycleBin:
                case TreeType.Folder:
                case TreeType.DatabasesFolder:
                    ImageIndex = 3;
                    break;

                case TreeType.HADR:
                    ImageIndex = 23;
                    break;

                case TreeType.Configuration:
                    ImageIndex = 7;
                    break;

                case TreeType.AzureInstance:
                    ImageIndex = 8;
                    break;

                case TreeType.AzureDatabase:
                    // 9 = CloudDatabase (regular), 33 = ReadOnlyCloudDatabase (read replica).
                    ImageIndex = IsReadOnlyReplica ? 33 : 9;
                    break;

                case TreeType.AgentJobs or TreeType.ElasticJobs:
                    ImageIndex = 22;
                    break;

                case TreeType.DBAChecks:
                    ImageIndex = 10;
                    break;

                case TreeType.Tags:
                    ImageIndex = 11;
                    break;

                case TreeType.AgentJobStep:
                    var subsystem = (string)_attributes["subsystem"];
                    ImageIndex = subsystem switch
                    {
                        "CmdExec" => 12,
                        "PowerShell" => 15,
                        "Ssis" => 14,
                        "AnalysisQuery" => 13,
                        _ => 16
                    };
                    break;

                case TreeType.AgentJob:
                    ImageIndex = Attributes.Count > 0 && (bool)Attributes["enabled"] ? 5 : 17;
                    break;

                case TreeType.InstanceFolder:
                    ImageIndex = 20;
                    break;

                case TreeType.Storage:
                case TreeType.Drive:
                    ImageIndex = 21;
                    break;

                case TreeType.CustomReport:
                    ImageIndex = 24;
                    break;

                case TreeType.SystemReport:
                    ImageIndex = 27;
                    break;

                case TreeType.ReportsFolder:
                    ImageIndex = 25;
                    break;

                case TreeType.ElasticPool:
                    ImageIndex = 26;
                    break;

                case TreeType.CommunityToolsFolder:
                    ImageIndex = 29;
                    break;

                case TreeType.CommunityTool:
                    ImageIndex = 30;
                    break;

                case TreeType.CustomToolsFolder:
                    ImageIndex = 20;
                    break;

                case TreeType.CustomTool:
                    ImageIndex = 30;
                    break;

                case TreeType.DirectSystemReport:
                    ImageIndex = 31;
                    break;

                case TreeType.ExtendedEvents:
                    ImageIndex = 32; // EventLog_16x.png
                    break;

                case TreeType.DeadlocksFolder:
                    ImageIndex = 34; // Deadlock_16x.png
                    break;

                default:
                    ImageIndex = 5;
                    break;
            }
            SelectedImageIndex = ImageIndex;
        }

        private static SQLTreeItem NewFolder(string name, string tag, bool addDummyNode)
        {
            var n = new SQLTreeItem(name, TreeType.Folder)
            {
                Tag = tag
            };
            if (addDummyNode)
            {
                n.AddDummyNode();
            }
            return n;
        }

        public void AddDummyNode()
        {
            SQLTreeItem dummyNode = new("", TreeType.DummyNode);
            Nodes.Add(dummyNode);
            AddRefreshContextMenu();
        }

        /// <summary>
        /// Instances a top level Reports folder is for.  Reports that don't apply to any of these instances (see
        /// <see cref="CustomReport.AppliesToInstance"/>) are hidden.  Null at root/tag folder level where the report
        /// receives the applicable subset of instances in @InstanceIDs instead.
        /// </summary>
        private HashSet<int> ReportScopeInstanceIDs;

        /// <summary>True for the top level Reports folder (as opposed to a sub folder created from <see cref="CustomReport.Folder"/>)</summary>
        private bool IsReportsRoot => Type == TreeType.ReportsFolder && FolderReports != null;

        /// <summary>The top level Reports folder this node belongs to</summary>
        public SQLTreeItem ReportsRoot
        {
            get
            {
                var node = this;
                while (node != null && !node.IsReportsRoot) node = node.SQLTreeItemParent;
                return node;
            }
        }

        public static SQLTreeItem GetReportsFolder(IEnumerable<CustomReport> reports, IEnumerable<int> scopeInstanceIDs = null)
        {
            var reportsNode = new SQLTreeItem("Reports", TreeType.ReportsFolder)
            {
                FolderReports = reports.ToList(),
                ReportScopeInstanceIDs = scopeInstanceIDs?.ToHashSet()
            };
            reportsNode.PopulateReportsFolder();
            return reportsNode;
        }

        public void AddReportsFolder(IEnumerable<CustomReport> reports, IEnumerable<int> scopeInstanceIDs = null)
        {
            var reportsNode = GetReportsFolder(reports, scopeInstanceIDs);
            if (reportsNode.Nodes.Count > 0)
            {
                Nodes.Add(reportsNode);
            }
        }

        private bool ReportAppliesToScope(CustomReport report) =>
            ReportScopeInstanceIDs == null || !report.HasVisibilityRules || ReportScopeInstanceIDs.Any(report.AppliesToInstance);

        /// <summary>
        /// (Re)build the children of a top level Reports folder: sub folders (alphabetical) followed by reports, with
        /// reports placed in sub folders based on <see cref="CustomReport.Folder"/>.
        /// </summary>
        private void PopulateReportsFolder()
        {
            var expandedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectExpandedFolders(this, expandedFolders);
            Nodes.Clear();
            var folders = new Dictionary<string, SQLTreeItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var report in FolderReports)
            {
                if (!report.HasAccess()) continue;
                var isHidden = !ReportAppliesToScope(report);
                if (isHidden && !Common.ShowHidden) continue;
                var treeType = report is SystemReport ? TreeType.SystemReport :
                                                                    report is SystemDirectExecutionReport ? TreeType.DirectSystemReport : TreeType.CustomReport;
                var reportNode = new SQLTreeItem(report.ReportName, treeType) { Report = report, IsHiddenByVisibilityRules = isHidden };
                if (isHidden)
                {
                    reportNode.ForeColor = HiddenByVisibilityRulesColor;
                    reportNode.ToolTipText = "Hidden by the report's visibility rules.  Shown because Show Hidden is enabled.";
                }
                reportNode.AddReportContextMenu();
                GetReportSubFolder(report.Folder, folders).Nodes.Add(reportNode);
            }

            foreach (var folder in folders.Where(f => expandedFolders.Contains(f.Key)))
            {
                folder.Value.Expand();
            }
        }

        private static void CollectExpandedFolders(SQLTreeItem node, HashSet<string> expanded)
        {
            foreach (var child in node.Nodes.OfType<SQLTreeItem>().Where(n => n.Type == TreeType.ReportsFolder))
            {
                if (child.IsExpanded) expanded.Add(child.ReportFolderPath);
                CollectExpandedFolders(child, expanded);
            }
        }

        /// <summary>Folder path of a Reports sub folder relative to the top level Reports folder</summary>
        public string ReportFolderPath
        {
            get
            {
                var parts = new List<string>();
                for (var node = this; node is { IsReportsRoot: false, Type: TreeType.ReportsFolder }; node = node.SQLTreeItemParent)
                {
                    parts.Insert(0, node.Text);
                }
                return parts.Count == 0 ? null : string.Join(CustomReport.FolderSeparator, parts);
            }
        }

        private SQLTreeItem GetReportSubFolder(string folderPath, Dictionary<string, SQLTreeItem> folders)
        {
            folderPath = CustomReport.NormalizeFolder(folderPath);
            if (folderPath == null) return this;
            if (folders.TryGetValue(folderPath, out var existing)) return existing;

            var separatorIndex = folderPath.LastIndexOf(CustomReport.FolderSeparator);
            var parent = separatorIndex < 0 ? this : GetReportSubFolder(folderPath[..separatorIndex], folders);
            var name = folderPath[(separatorIndex + 1)..];
            var folderNode = new SQLTreeItem(name, TreeType.ReportsFolder);

            // Sub folders come first in alphabetical order, followed by reports
            var index = 0;
            while (index < parent.Nodes.Count && parent.Nodes[index] is SQLTreeItem { Type: TreeType.ReportsFolder } sibling
                   && string.Compare(sibling.Text, name, StringComparison.CurrentCultureIgnoreCase) < 0)
            {
                index++;
            }
            parent.Nodes.Insert(index, folderNode);
            folders[folderPath] = folderNode;
            return folderNode;
        }

        /// <summary>Find a sub folder by path under this top level Reports folder</summary>
        public SQLTreeItem FindReportFolderNode(string folderPath)
        {
            var node = this;
            foreach (var part in (CustomReport.NormalizeFolder(folderPath) ?? string.Empty).Split(CustomReport.FolderSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                node = node.Nodes.OfType<SQLTreeItem>().FirstOrDefault(n => n.Type == TreeType.ReportsFolder && string.Equals(n.Text, part, StringComparison.OrdinalIgnoreCase));
                if (node == null) return null;
            }
            return node;
        }

        /// <summary>Find the node for a report under this top level Reports folder</summary>
        public SQLTreeItem FindReportNode(CustomReport report) => FindReportNode(Nodes, r => ReferenceEquals(r, report));

        private static SQLTreeItem FindReportNode(TreeNodeCollection nodes, Func<CustomReport, bool> match)
        {
            foreach (var node in nodes.OfType<SQLTreeItem>())
            {
                if (node.Report != null && match(node.Report)) return node;
                if (node.Type != TreeType.ReportsFolder) continue;
                var found = FindReportNode(node.Nodes, match);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>
        /// The node for a system report in the Reports folder of this node, or of the nearest node above it that has the report (where it's
        /// hidden by its visibility rules here, say).  Sub folders are searched, so it's found where the report has been moved.  Null if the
        /// report isn't in the tree (no access).  An instance's Reports folder is only there once it's been expanded.
        /// </summary>
        public SQLTreeItem FindSystemReportNodeInScope(string qualifiedProcedureName)
        {
            bool Match(CustomReport r) => r is SystemReport && string.Equals(r.QualifiedProcedureName, qualifiedProcedureName, StringComparison.OrdinalIgnoreCase);
            for (var node = this; node != null; node = node.SQLTreeItemParent)
            {
                var found = node.Nodes.OfType<SQLTreeItem>().Where(n => n.IsReportsRoot)
                    .Select(reports => FindReportNode(reports.Nodes, Match))
                    .FirstOrDefault(n => n != null);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>
        /// Rebuild every Reports folder in the tree after a report's folder or visibility rules change.  Instance nodes
        /// that haven't been expanded yet will pick up the change when they are expanded.
        /// </summary>
        public static void RefreshReportsFolders(TreeNodeCollection nodes)
        {
            foreach (var node in nodes.OfType<SQLTreeItem>())
            {
                if (node.IsReportsRoot)
                {
                    node.PopulateReportsFolder();
                }
                else if (node.Type != TreeType.ReportsFolder)
                {
                    RefreshReportsFolders(node.Nodes);
                }
            }
        }

        /// <summary>Move to Folder option for report nodes when the user can organize reports</summary>
        private void AddReportContextMenu()
        {
            if (!CustomReports.CustomReports.CanOrganizeReports || Report == null) return;
            ContextMenuStrip = new ContextMenuStrip();
            var mnuMove = new ToolStripMenuItem("Move to Folder...") { Image = Properties.Resources.FolderOpened_16x };
            mnuMove.Click += (_, _) => ReportFolderDialog.MoveReport(Report);
            ContextMenuStrip.Items.Add(mnuMove);
        }

        /// <summary>
        /// Procedure names of the deadlock reports, which get their own tree folder rather than sitting in
        /// the flat Reports list.  Deadlock investigation is several related views of one subject, and a
        /// folder keeps them together instead of scattered alphabetically among unrelated reports.
        ///
        /// <para>The order is load bearing: it is the order of the tabs selecting the folder shows, so the
        /// charts come first and are what the folder opens on.  A picture of when and where the deadlocks
        /// are is the better first look; the signature grid is where you go once you know which one to
        /// chase.</para>
        /// </summary>
        public static readonly string[] DeadlockReportProcedures =
            { "DeadlockCharts_Get", "DeadlockSummary_Get" };

        /// <summary>
        /// The deadlock reports the current user may see, in <see cref="DeadlockReportProcedures"/> order.
        /// </summary>
        public static IEnumerable<CustomReport> DeadlockReports(IEnumerable<CustomReport> reports) =>
            (reports ?? Enumerable.Empty<CustomReport>())
            .Where(r => DeadlockReportProcedures.Contains(r.ProcedureName) && r.HasAccess())
            .OrderBy(r => Array.IndexOf(DeadlockReportProcedures, r.ProcedureName));

        /// <summary>
        /// Adds a Deadlocks folder holding the deadlock reports.  They are removed from the caller's
        /// report list by <see cref="ExcludeDeadlockReports"/> so nothing appears in two places.
        ///
        /// <para>The folder has no children: selecting it shows each of its reports as a tab, so a child
        /// per report would be a second way to reach what the folder already displays.</para>
        /// </summary>
        public void AddDeadlocksFolder(IEnumerable<CustomReport> reports)
        {
            var deadlockReports = DeadlockReports(reports).ToList();
            if (deadlockReports.Count == 0) return;

            Nodes.Add(new SQLTreeItem("Deadlocks", TreeType.DeadlocksFolder)
            {
                InstanceID = InstanceID,
                FolderReports = deadlockReports
            });
        }

        /// <summary>The reports that belong in the flat Reports folder - everything the Deadlocks folder didn't take.</summary>
        public static IEnumerable<CustomReport> ExcludeDeadlockReports(IEnumerable<CustomReport> reports) =>
            reports.Where(r => !DeadlockReportProcedures.Contains(r.ProcedureName));

        /// <param name="reports">The reports for the database's Reports folder.  All the database level reports when null.</param>
        public void AddDatabaseFolders(IEnumerable<CustomReport> reports = null)
        {
            var nTables = NewFolder("Tables", "U", true);
            var nViews = NewFolder("Views", "V", true);
            var nProgrammability = NewFolder("Programmability", null, false);
            var nStoredProcs = NewFolder("Stored Procedures", "P,PC", true);
            var nTableFunctions = NewFolder("Table Functions", "IF,TF,FT", true);
            var nScalarFunctions = NewFolder("Scalar Functions", "FN,FS", true);
            var nAggFunctions = NewFolder("Aggregate Functions", "AF", true);
            var nDBTriggers = NewFolder("Database Triggers", "DTR", true);
            var nAssemblies = NewFolder("Assemblies", "CLR", true);
            var nTypes = NewFolder("Types", "", false);
            var nTableTypes = NewFolder("User-Defined Table Types", "TT", true);
            var nDataTypes = NewFolder("User-Defined Data Types", "TYP", true);
            var nUserDefinedTypes = NewFolder("User-Defined Types", "UTY", true);
            var nXML = NewFolder("XML Schema Collections", "XSC", true);
            var nSeq = NewFolder("Sequences", "SO", true);
            var nTriggers = NewFolder("Triggers", "TA,TR", true);
            AddReportsFolder(reports ?? CustomReports.CustomReports.GetCustomReports().DatabaseLevelReports, new[] { InstanceID });
            AddCommunityTools();
            AddCustomToolsFolder();
            nTypes.Nodes.Add(nTableTypes);
            nTypes.Nodes.Add(nDataTypes);
            nTypes.Nodes.Add(nUserDefinedTypes);
            nTypes.Nodes.Add(nXML);
            nProgrammability.Nodes.Add(nStoredProcs);
            nProgrammability.Nodes.Add(nAggFunctions);
            nProgrammability.Nodes.Add(nTableFunctions);
            nProgrammability.Nodes.Add(nScalarFunctions);
            nProgrammability.Nodes.Add(nDBTriggers);
            nProgrammability.Nodes.Add(nTriggers);
            nProgrammability.Nodes.Add(nAssemblies);
            nStoredProcs.AddFilterContextMenu();
            nAggFunctions.AddFilterContextMenu();
            nTableFunctions.AddFilterContextMenu();
            nScalarFunctions.AddFilterContextMenu();
            nDBTriggers.AddFilterContextMenu();
            nTriggers.AddFilterContextMenu();
            nAssemblies.AddFilterContextMenu();
            nTableTypes.AddFilterContextMenu();
            nDataTypes.AddFilterContextMenu();
            nUserDefinedTypes.AddFilterContextMenu();
            nXML.AddFilterContextMenu();
            nViews.AddFilterContextMenu();
            nTables.AddFilterContextMenu();
            nTypes.AddFilterContextMenu();
            nSeq.AddFilterContextMenu();

            Nodes.Add(nTables);
            Nodes.Add(nViews);
            Nodes.Add(nProgrammability);

            Nodes.Add(nTypes);
            Nodes.Add(nSeq);
            var nExtendedProperties = new SQLTreeItem("Extended Properties", TreeType.DatabaseExtendedProperties);
            Nodes.Add(nExtendedProperties);
        }

        private void AddRefreshContextMenu()
        {
            ContextMenuStrip ??= new ContextMenuStrip();
            if (ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Any(mnu => mnu.Text == @"Refresh")) return;
            var mnuRefresh = new ToolStripMenuItem("Refresh") { Image = Resources._112_RefreshArrow_Green_16x16_72 };
            ContextMenuStrip.Items.Add(mnuRefresh);
            mnuRefresh.Click += MnuRefresh_Click;
        }

        private void AddFindDatabase()
        {
            ContextMenuStrip ??= new ContextMenuStrip();
            if (ContextMenuStrip.Items.Cast<ToolStripMenuItem>().Any(mnu => mnu.Text == @"Find Database")) return;
            var mnuFindDB = new ToolStripMenuItem("Find Database") { Image = Resources.Database_16x };
            ContextMenuStrip.Items.Add(mnuFindDB);
            mnuFindDB.Click += FindDatabase;
        }

        private void AddAgentJobContextMenuItems()
        {
            ContextMenuStrip ??= new ContextMenuStrip();
            if (ContextMenuStrip.Items.Cast<ToolStripMenuItem>().Any(mnu => mnu.Text == @"Start/Stop Job")) return;
            var mnuStartStop = new ToolStripMenuItem("Start/Stop Job") { Image = Resources.ProjectSystemModelRefresh_16x };
            var mnuInfo = new ToolStripMenuItem("Job Info", Resources.Information_blue_6227_16x16);
            var mnuConfigureThresholds =
                new ToolStripMenuItem("Configure Thresholds", Resources.SettingsOutline_16x);
            ContextMenuStrip.Items.AddRange(new ToolStripItem[] { mnuInfo, mnuConfigureThresholds, mnuStartStop, new ToolStripSeparator() });
            mnuStartStop.Click += StartStopJob_Click;
            mnuInfo.Click += JobInfo_Click;
            mnuConfigureThresholds.Click += ConfigureJobThresholds_Click;
        }

        private void ConfigureJobThresholds_Click(object sender, EventArgs e)
        {
            var frm = new AgentJobThresholdsConfig()
            {
                InstanceID = Context.InstanceID,
                JobID = Context.JobID,
                connectionString = Common.ConnectionString
            };
            frm.ShowSingleInstance();
        }

        private void JobInfo_Click(object sender, EventArgs e)
        {
            var frm = new JobInfoForm()
            {
                DBADashContext = Context
            };
            frm.ShowSingleInstance();
        }

        private void StartStopJob_Click(object sender, EventArgs e)
        {
            var frm = new JobExecutionDialog()
            {
                InstanceId = Context.InstanceID,
                JobId = Context.JobID,
                JobName = Context.ObjectName
            };
            frm.Show();
        }

        private void FindDatabase(object sender, EventArgs e)
        {
            var dbName = string.Empty;
            if (CommonShared.ShowInputDialog(ref dbName, "Find Database", default, "Enter database name") != DialogResult.OK || string.IsNullOrEmpty(dbName)) return;
            ShowFindDatabaseDialog(dbName);
        }

        private void ShowFindDatabaseDialog(string dbName)
        {
            var report = DatabaseFinderReport.Instance;
            var tempContext = Context.DeepCopy();
            tempContext.Report = report;
            var databaseFinderWidth = Convert.ToInt32(Math.Max(Main.MainFormInstance.Width * 0.7, 800));
            var databaseFinderHeight = Convert.ToInt32(Math.Max(Main.MainFormInstance.Height * 0.7, 600));
            var sqlParams = report.GetCustomSqlParameters();
            var pSearchString = sqlParams.First(p => p.Param.ParameterName == "@SearchString");
            pSearchString.UseDefaultValue = false;
            pSearchString.Param.Value = "%" + dbName + "%";
            CustomReportViewer databaseFinderDialog = new()
            {
                Context = tempContext,
                Width = databaseFinderWidth,
                Height = databaseFinderHeight,
                CustomParams = sqlParams
            };
            databaseFinderDialog.ShowSingleInstance();
        }

        private void MnuRefresh_Click(object sender, EventArgs e)
        {
            RefreshNode();
        }

        private void RefreshNode()
        {
            var isExpanded = IsExpanded;
            Nodes.Clear();
            unfilteredNodes.Clear(); // Cached children are stale - the filter is re-applied to the reloaded set
            AddDummyNode();
            Collapse();
            if (isExpanded)
            {
                Expand();
            }
        }

        private void AddFilterContextMenu()
        {
            ContextMenuStrip ??= new ContextMenuStrip();
            var mnuFilter = new ToolStripMenuItem("Filter") { Image = Resources.Filter_16x };
            mnuFilter.Click += MnuFilter_Click;
            var mnuClearFilter = new ToolStripMenuItem("Clear Filter") { Image = Resources.Eraser_16x };
            mnuClearFilter.Click += MnuClearFilter_Click;
            ContextMenuStrip.Items.AddRange(new ToolStripItem[] { mnuFilter, mnuClearFilter });
            ContextMenuStrip.Opening += (_, _) => mnuClearFilter.Visible = IsFiltered;
        }

        public void AddInstanceActionsContextMenu()
        {
            ContextMenuStrip ??= new ContextMenuStrip();

            // Allowed by its own role, so offered outside the admin-only Instance Actions to users who aren't admins
            var scheduleMenus = new List<ToolStripItem>();
            if (DBADashUser.AllowScheduleChanges)
            {
                var mnuPauseCollections = new ToolStripMenuItem("Pause/Resume Collections...") { Image = Resources.StopTime_16x };
                mnuPauseCollections.Click += MnuPauseCollections_Click;
                var mnuConfigureSchedule = new ToolStripMenuItem("Configure Schedule...") { Image = Resources.Time_16x };
                mnuConfigureSchedule.Click += (_, _) => ConfigureScheduleAsync(serviceLevel: false);
                var mnuConfigureServiceSchedule = new ToolStripMenuItem("Configure Service Schedule...");
                mnuConfigureServiceSchedule.Click += (_, _) => ConfigureScheduleAsync(serviceLevel: true);
                scheduleMenus.AddRange(new ToolStripItem[] { mnuPauseCollections, mnuConfigureSchedule, mnuConfigureServiceSchedule });
            }
            if (DBADashUser.ManageConnections)
            {
                var mnuEditConnection = new ToolStripMenuItem("Connection Options...") { Image = Resources.DatabaseSettings_16x };
                mnuEditConnection.Click += (_, _) =>
                {
                    try
                    {
                        Connections.EditConnectionOptionsDialog.Show(TreeView, Context);
                    }
                    catch (Exception ex)
                    {
                        CommonShared.ShowExceptionDialog(ex);
                    }
                };
                var mnuRemoveConnection = new ToolStripMenuItem("Remove Connection...") { Image = Resources.DeleteDatabase_16x };
                mnuRemoveConnection.Click += MnuRemoveConnection_Click;
                scheduleMenus.AddRange(new ToolStripItem[] { mnuEditConnection, mnuRemoveConnection });
            }
            if (!DBADashUser.IsAdmin)
            {
                ContextMenuStrip.Items.AddRange(scheduleMenus.ToArray());
                return;
            }

            var mnuInstanceActions = new ToolStripMenuItem("Instance Actions") { Image = Resources.DatabaseSettings_16x };

            var mnuAddAlertBlackout = new ToolStripMenuItem("Add Alert Blackout")
            { Image = Resources.NotificationAlertMute_16x };
            mnuAddAlertBlackout.Click += MnuAddAlertBlackout_Click;

            var mnuHidden = new ToolStripMenuItem("Hidden");
            mnuHidden.Checked = !IsVisibleInSummary;
            mnuHidden.CheckOnClick = true;
            mnuHidden.Click += HideInstance_Click;

            var mnuRename = new ToolStripMenuItem("Rename") { Image = Resources.Rename_16x };
            mnuRename.Click += MnuRename_Click;

            var mnuDelete = new ToolStripMenuItem("Delete") { Image = Resources.DeleteDatabase_16x };
            mnuDelete.Click += MnuDelete_Click;

            switch (Type)
            {
                case TreeType.Instance:
                    mnuInstanceActions.DropDownItems.AddRange(new ToolStripItem[] { mnuAddAlertBlackout, mnuHidden, mnuRename, mnuDelete });
                    break;

                case TreeType.AzureDatabase:
                    mnuInstanceActions.DropDownItems.AddRange(new ToolStripItem[] { mnuDelete });
                    break;
            }
            for (var i = scheduleMenus.Count - 1; i >= 0; i--)
            {
                mnuInstanceActions.DropDownItems.Insert(0, scheduleMenus[i]);
            }
            ContextMenuStrip.Items.Add(mnuInstanceActions);
        }

        private async void ConfigureScheduleAsync(bool serviceLevel)
        {
            try
            {
                var result = await CollectionDates.ConfigureSchedule.ConfigureAsync(TreeView, InstanceID, serviceLevel, (_, _, _) => { });
                if (result != null)
                {
                    MessageBox.Show(TreeView, result.Message, "Configure Schedule", MessageBoxButtons.OK, result.Icon);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private async void MnuPauseCollections_Click(object sender, EventArgs e)
        {
            try
            {
                var result = await CollectionDates.PauseCollections.PauseOrResumeAsync(TreeView, new[] { InstanceID }, (_, _, _) => { });
                if (result != null)
                {
                    MessageBox.Show(TreeView, result.Message, "Pause Collections", MessageBoxButtons.OK, result.Icon);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private async void MnuAddAlertBlackout_Click(object sender, EventArgs e)
        {
            var blackout = new BlackoutPeriod()
            {
                ApplyToInstance = InstanceName,
                ApplyToInstanceID = InstanceID,
                StartDate = DateHelper.AppNow,
                EndDate = DateHelper.AppNow.AddHours(1),
                TimeZone = DateHelper.AppTimeZone
            };
            await AlertConfig.EditBlackout(blackout);
        }

        private void HideInstance_Click(object sender, EventArgs e)
        {
            var mnu = (ToolStripMenuItem)sender;

            if (mnu.Checked && MessageBox.Show($@"Hide instance {InstanceName}?", @"Hide Instance", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.No)
            {
                mnu.Checked = false;
                return;
            }
            try
            {
                SharedData.UpdateShowInSummary(InstanceID, !mnu.Checked, Common.ConnectionString);
                switch (mnu.Checked)
                {
                    case true:
                        DBADashContext.HiddenInstanceIDs.Add(InstanceID);
                        break;

                    default:
                        DBADashContext.HiddenInstanceIDs.Remove(InstanceID);
                        break;
                }

                IsVisibleInSummary = !mnu.Checked;
                SetIcon();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private void MnuRename_Click(object sender, EventArgs e)
        {
            var name = InstanceName;
            var msg = $"Rename ConnectionID: {Context.ConnectionID}";
            if (CommonShared.ShowInputDialog(ref name, msg) != DialogResult.OK) return;
            try
            {
                SharedData.UpdateAlias(instanceID, ref name, Common.ConnectionString);
                Context.InstanceName = name;
                instanceName = name;
                Text = name;
                pausedSuffix = string.Empty;
                UpdatePausedIndicator();
                RefreshNode();
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private void MnuRemoveConnection_Click(object sender, EventArgs e)
        {
            try
            {
                if (Connections.RemoveConnectionDialog.Show(TreeView, Context))
                {
                    Parent?.Nodes.Remove(this);
                }
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        private void MnuDelete_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show($@"Are you sure you want to mark {Context.InstanceName} ({Context.ConnectionID}) deleted?", @"Mark Deleted?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) !=
                DialogResult.Yes) return;
            try
            {
                SharedData.MarkInstanceDeleted(InstanceID, Common.ConnectionString);
                Parent.Nodes.Remove(this);
            }
            catch (Exception ex)
            {
                CommonShared.ShowExceptionDialog(ex);
            }
        }

        /// <summary>
        /// Text the child nodes are filtered on (case-insensitive contains).  Empty when the node isn't filtered.
        /// </summary>
        public string FilterText { get; private set; } = string.Empty;

        public bool IsFiltered => !string.IsNullOrEmpty(FilterText);

        /// <summary>
        /// Filter was applied by a filtered parent folder (e.g. System Databases within Databases) rather than by the user
        /// on this node, so it is cleared again when the parent's filter changes.
        /// </summary>
        private bool isFilterInherited;

        /// <summary>
        /// The full set of child nodes while a filter is applied.  Empty when the node isn't filtered - Nodes is then the full set.
        /// </summary>
        private readonly List<SQLTreeItem> unfilteredNodes = new();

        /// <summary>
        /// Child nodes are being loaded - see BeginLoadChildren/ChildrenLoaded.  Nodes holds a Loading... placeholder.
        /// </summary>
        private bool isLoadingChildren;

        /// <summary>
        /// False if the children haven't been loaded yet (the node only holds the placeholder that triggers a lazy load
        /// on expand) or are still loading.
        /// </summary>
        private bool IsChildrenLoaded => !isLoadingChildren && !(Nodes.Count == 1 && Nodes[0] is SQLTreeItem { Type: TreeType.DummyNode });

        private void MnuFilter_Click(object sender, EventArgs e)
        {
            var filter = FilterText;
            if (CommonShared.ShowInputDialog(ref filter, "Filter", default, "Show items containing:") == DialogResult.OK)
            {
                Filter(filter);
            }
        }

        private void MnuClearFilter_Click(object sender, EventArgs e) => Filter(string.Empty);

        /// <summary>
        /// Show only the child nodes whose name contains <paramref name="filter"/>.  Child folders that have been loaded
        /// (e.g. System Databases) are searched too.  An empty filter shows all child nodes.
        /// </summary>
        public void Filter(string filter)
        {
            filter = filter?.Trim() ?? string.Empty;
            isFilterInherited = false;
            if (!IsChildrenLoaded)
            {
                // Children are loaded asynchronously on expand.  The filter is applied once they arrive - see ChildrenLoaded.
                FilterText = filter;
                SetIcon();
                Expand();
                return;
            }
            TreeView?.BeginUpdate();
            try
            {
                ApplyFilter(filter);
            }
            finally
            {
                TreeView?.EndUpdate();
            }
            if (IsFiltered) Expand();
        }

        /// <summary>
        /// Call before (re)loading the child nodes.  Any filter is applied once loading completes - see ChildrenLoaded.
        /// </summary>
        public void BeginLoadChildren()
        {
            isLoadingChildren = true;
            unfilteredNodes.Clear();
        }

        /// <summary>
        /// Call after the child nodes have been (re)loaded so any filter on this node is applied to the new set.
        /// </summary>
        public void ChildrenLoaded()
        {
            isLoadingChildren = false;
            unfilteredNodes.Clear();
            if (IsFiltered)
            {
                ApplyFilter(FilterText);
            }
        }

        /// <summary>
        /// Apply the filter to the child nodes.  Returns true if any child node is visible.
        /// </summary>
        private bool ApplyFilter(string filter)
        {
            if (unfilteredNodes.Count == 0)
            {
                unfilteredNodes.AddRange(Nodes.Cast<SQLTreeItem>());
            }
            FilterText = filter;
            var visible = new List<TreeNode>();
            var expand = new List<SQLTreeItem>();
            foreach (var n in unfilteredNodes)
            {
                if (!IsFiltered || n.Text.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
                {
                    // Name matches so show everything under it
                    if (n.isFilterInherited) n.ApplyFilter(string.Empty);
                    visible.Add(n);
                }
                else if (n.Type == TreeType.Folder && n.IsChildrenLoaded)
                {
                    if (n.IsFiltered && !n.isFilterInherited)
                    {
                        // Folder has its own filter - keep it, showing the folder if any of the children it shows match
                        if (!n.Nodes.Cast<SQLTreeItem>().Any(c => c.Text.Contains(filter, StringComparison.CurrentCultureIgnoreCase))) continue;
                    }
                    else
                    {
                        n.isFilterInherited = true;
                        if (!n.ApplyFilter(filter)) continue;
                    }
                    visible.Add(n);
                    expand.Add(n);
                }
            }
            Nodes.Clear();
            Nodes.AddRange(visible.ToArray());
            expand.ForEach(n => n.Expand());
            if (!IsFiltered)
            {
                unfilteredNodes.Clear();
                isFilterInherited = false;
            }
            SetIcon();
            return visible.Count > 0;
        }

        private bool IsThisInstance(int InstanceID)
        {
            return IsInstanceOrAzureDB && this.InstanceID == InstanceID;
        }

        private bool IsThisInstance(string Instance)
        {
            return IsInstanceOrAzureDB && instanceName == Instance;
        }

        /// <summary>
        /// Find instance in the tree by ID
        /// </summary>
        public SQLTreeItem FindInstance(int _instanceID)
        {
            var n = this;
            while (n.IsChildOfInstanceOrAzureDB) // If we are inside an instance node, navigate up until we get the instance ID.
            {
                n = n.SQLTreeItemParent;
            }
            if ((new[] { TreeType.DBAChecks, TreeType.HADR, TreeType.Configuration }).Contains(n.Type)) // Navigate up a level for these types
            {
                n = n.SQLTreeItemParent;
            }
            if (n.IsThisInstance(_instanceID)) // Check if we have the instance
            {
                return n;
            }
            // Look down the tree to find the instance
            return FindChildInstance(_instanceID, n);
        }

        /// <summary>
        /// Find instance in the tree by name
        /// </summary>
        public SQLTreeItem FindInstance(string instance)
        {
            var n = this;
            while (n.IsChildOfInstanceOrAzureInstance) // If we are inside an instance node, navigate up until we get the instance ID.
            {
                n = n.SQLTreeItemParent;
            }
            if ((new[] { TreeType.DBAChecks, TreeType.HADR, TreeType.Configuration }).Contains(n.Type)) // Navigate up a level for these types
            {
                n = n.SQLTreeItemParent;
            }
            if (n.IsThisInstance(instance)) // Check if we have the instance
            {
                return n;
            }
            // Look down the tree to find the instance
            return FindChildInstance(instance, n);
        }

        /// <summary>
        /// Look down the tree to find instance in the tree by ID
        /// </summary>
        private static SQLTreeItem FindChildInstance(int instanceID, SQLTreeItem node)
        {
            foreach (SQLTreeItem child in node.Nodes)
            {
                if (child.IsInstanceOrAzureDB && child.InstanceID == instanceID)
                {
                    return child;
                }
                if (child.Type is TreeType.InstanceFolder or TreeType.AzureInstance)
                {
                    var find = FindChildInstance(instanceID, child);
                    if (find != null)
                    {
                        return find;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Look down the tree to find instance in the tree by name
        /// </summary>
        private static SQLTreeItem FindChildInstance(string instance, SQLTreeItem node)
        {
            if (node.IsInstanceOrAzureInstance && node.InstanceName == instance)
            {
                return node;
            }
            foreach (SQLTreeItem child in node.Nodes)
            {
                if (child.IsInstanceOrAzureInstance && child.InstanceName == instance)
                {
                    return child;
                }
                if (child.Type is TreeType.InstanceFolder or TreeType.AzureInstance)
                {
                    var find = FindChildInstance(instance, child);
                    if (find != null)
                    {
                        return find;
                    }
                }
            }
            return null;
        }

        public SQLTreeItem FindChildOfType(TreeType type)
        {
            return Nodes.Cast<SQLTreeItem>().FirstOrDefault(n => n.Type == type);
        }

        public void AddCommunityTools()
        {
            if (!Context.CanMessage) return;
            if (!DBADashUser.CommunityScripts) return;
            var communityTools = new SQLTreeItem("Community Tools", SQLTreeItem.TreeType.CommunityToolsFolder);
            var agent = Context.CollectAgent;

            var toolsList = DatabaseID > 0
                ? CommunityTools.CommunityTools.DatabaseLevelCommunityTools
                : CommunityTools.CommunityTools.CommunityToolsList;

            foreach (var n in toolsList.OrderBy(tool => tool.ReportName).Select(tool => new SQLTreeItem(tool.ProcedureName, SQLTreeItem.TreeType.CommunityTool)
            {
                Report = tool
            }))
            {
                if (agent.IsAllowAllScripts || agent.AllowedScripts.Contains(n.Report.ProcedureName))
                {
                    communityTools.Nodes.Add(n);
                }
            }
            if (communityTools.Nodes.Count > 0)
                Nodes.Add(communityTools);
        }

        public void AddCustomToolsFolder()
        {
            if (!Context.CanMessage) return;
            if (!DBADashUser.IsInRole("CustomTools") && !DBADashUser.IsAdmin) return;
            var customTools = new SQLTreeItem("Custom Tools", TreeType.CustomToolsFolder);
            customTools.AddDummyNode();
            Nodes.Add(customTools);
        }

        public async Task AddCustomToolsAsync()
        {
            Nodes.Clear();
            var tools = await CommonData.GetCustomToolsAsync(Context.InstanceID);
            if (tools == null) return;
            foreach (var tool in tools)
            {
                if (!tool.IsDatabaseLevel && DatabaseID > 0 && Context.AzureInstanceIDs.Count == 0) continue;
                if (!DBADashUser.IsInRole(tool.ReportVisibilityRole) && !DBADashUser.IsAdmin) continue;
                var n = new SQLTreeItem(tool.ReportName, TreeType.CustomTool) { Report = tool };
                Nodes.Add(n);
            }
        }
    }
}