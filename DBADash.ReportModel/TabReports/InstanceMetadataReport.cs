using DBADashGUI.SchemaCompare;
using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    public static class InstanceMetadataReport
    {
        /// <summary>The instances' metadata now</summary>
        public static SystemReport Instance
        {
            get
            {
                var report = HistoryInstance;
                report.ProcedureName = "InstanceMetadata_Get";
                report.QualifiedProcedureName = "dbo.InstanceMetadata_Get";
                report.Params = new Params { ParamList = new List<Param> { new() { ParamName = "@InstanceIDs", ParamType = "IDS" } } };
                report.Pickers = new List<Picker>();
                return report;
            }
        }

        /// <summary>One instance: each version of its metadata</summary>
        public static SystemReport HistoryInstance => new()
        {
            ReportName = "Cloud Provider Metadata",
            SchemaName = "dbo",
            ProcedureName = "InstanceMetadataHistory_Get",
            QualifiedProcedureName = "dbo.InstanceMetadataHistory_Get",
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new()
                    {
                        ParamName = "@InstanceID",
                        ParamType = "INT"
                    },
                    new()
                    {
                        ParamName = "@Top",
                        ParamType = "INT"
                    },
                }
            },
            Pickers = new List<Picker>
            {
                new()
                {
                    ParameterName = "@Top",
                    Name = "Top",
                    DefaultValue = 100,
                    PickerItems = new()
                    {
                        { 100, "100" },
                        { 200, "200" },
                        { 500, "500" },
                        { 1000, "1000" },
                        { 5000, "5000" },
                        { 10000, "10000" }
                    }
                },
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        ResultName = "History",
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "InstanceID", new ColumnMetadata { Alias = "InstanceID", Visible = false } },
                            { "InstanceDisplayName", new ColumnMetadata { Alias = "Instance", Visible = false } },
                            { "Provider", new ColumnMetadata { Alias = "Provider" } },
                            { "Metadata", new ColumnMetadata {
                                Alias = "Metadata",
                                Link = new TextLinkColumnInfo
                                {
                                    TargetColumn = "Metadata",
                                    TextHandling = CodeEditorModes.Json
                                }
                            } },
                            { "Name", new ColumnMetadata { Alias = "Name" } },
                            { "VMSize", new ColumnMetadata { Alias = "VM Size" } },
                            { "SKU", new ColumnMetadata { Alias = "SKU" } },
                            { "ResourceGroup", new ColumnMetadata { Alias = "Resource Group" } },
                            { "PrivateIPs", new ColumnMetadata { Alias = "Private IPs" } },
                            { "PublicIPs", new ColumnMetadata { Alias = "Public IPs" } },
                            { "IPAddresses", new ColumnMetadata { Alias = "IPs" } },
                            { "Location", new ColumnMetadata { Alias = "Location" } },
                            { "AvailabilityZone", new ColumnMetadata { Alias = "Availability Zone" } },
                            { "SubscriptionID", new ColumnMetadata { Alias = "Subscription ID" } },
                            { "Tags", new ColumnMetadata { Alias = "Tags" } },
                            { "AccountID", new ColumnMetadata { Alias = "Account Id" } },
                            { "ImageId", new ColumnMetadata { Alias = "Image Id" } },
                            { "InstanceId", new ColumnMetadata { Alias = "InstanceId" } },
                            { "VMHostName", new ColumnMetadata { Alias = "VM Host Name" } },
                            { "IAMRole", new ColumnMetadata { Alias = "IAM Role" } },
                            { "SecurityGroups", new ColumnMetadata { Alias = "Security Groups" } },
                            { "LocalHostname", new ColumnMetadata { Alias = "Local Hostname" } },
                            { "BillingProducts", new ColumnMetadata { Alias = "Billing Products" } },
                            { "ClusterIP", new ColumnMetadata { Alias = "Cluster IP" } },
                            { "ClusterName", new ColumnMetadata { Alias = "Cluster Name" } },
                            { "SnapshotDate", new ColumnMetadata { Alias = "First Snapshot Date" } },
                            { "LastSnapshotDate", new ColumnMetadata { Alias = "Last Snapshot Date" } },
                            { "ValidFrom", new ColumnMetadata { Alias = "Valid From" } },
                            { "ValidTo", new ColumnMetadata { Alias = "Valid To" } }
                        }
                    }
                }
            }
        };

    }
}
