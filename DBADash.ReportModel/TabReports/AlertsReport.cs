using DBADash;
using DBADash.Reports;
using DBADashGUI.Charts;
using DBADashGUI.SchemaCompare;
using LiveChartsCore.Measure;
using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using DBADashSharedGUI;
using static DBADashGUI.DBADashStatus;
using static DBADashGUI.CustomReports.CellHighlightingRule;

namespace DBADashGUI.CustomReports
{
    public static class AlertsReport
    {
        public static SystemReport NotificationLogReport => new()
        {
            ReportName = "Notification Log",
            SchemaName = "Alert",
            ProcedureName = "NotificationLog_Get",
            QualifiedProcedureName = "Alert.NotificationLog_Get",
            CanEditReport = false,
            Params = new Params()
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@AlertID", ParamType = "BIGINT" },
                    new() { ParamName = "@FailedOnly", ParamType = "BIT" }
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "NotificationDate", new ColumnMetadata { Alias = "Date/Time" } },
                            { "NotificationChannelType", new ColumnMetadata { Alias = "Channel Type" } },
                            { "ChannelName", new ColumnMetadata { Alias = "Channel Name" } },
                            { "Status", new ColumnMetadata {
                                Alias = "Status",
                                Highlighting = new CellHighlightingRuleSet("Status")
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.Equals,
                                            Value1 = "OK",
                                            Status = DBADashStatusEnum.OK
                                        },
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThanOrEqual,
                                            Value1 = "Error",
                                            Status = DBADashStatusEnum.Critical
                                        }
                                    }
                                }
                            } },
                            { "ErrorMessage", new ColumnMetadata { Alias = "Error Message" } },
                            { "NotificationMessage", new ColumnMetadata { Alias = "Notification Message" } }
                        }
                    }
                }
            }
        };

        public static SystemReport ActiveAlertsReport => new()
        {
            ReportName = "Active Alerts",
            SchemaName = "Alert",
            ProcedureName = "ActiveAlerts_Get",
            QualifiedProcedureName = "Alert.ActiveAlerts_Get",
            CanEditReport = false,
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "AlertID", new ColumnMetadata { Alias = "Alert ID", Visible = false } },
                            { "InstanceID", new ColumnMetadata { Alias = "Instance ID", Visible = false } },
                            { "InstanceDisplayName", new ColumnMetadata { Alias = "Instance", Link = new PlaceholderLinkInfo() } },
                            { "Priority", new ColumnMetadata { Alias = "Priority ID", Visible = false } },
                            { "PriorityDescription", new ColumnMetadata {
                                Alias = "Priority",
                                Highlighting = new CellHighlightingRuleSet("AlertStatus") { IsStatusColumn = true }
                            }},
                            { "AlertType", new ColumnMetadata { Alias = "Alert Type" } },
                            { "AlertKey", new ColumnMetadata { Alias = "Alert Key" } },
                            { "FirstMessage", new ColumnMetadata { Alias = "First Message" } },
                            { "LastMessage", new ColumnMetadata { Alias = "Last Message" } },
                            { "TriggerDate", new ColumnMetadata { Alias = "Trigger Date" } },
                            { "AlertDuration", new ColumnMetadata { Alias = "Alert Duration" } },
                            { "UpdatedDate", new ColumnMetadata { Alias = "Updated Date", Visible = false } },
                            { "TimeSinceLastUpdate", new ColumnMetadata { Alias = "Time since last update" } },
                            { "FirstNotification", new ColumnMetadata { Alias = "First Notification", Visible = false } },
                            { "LastNotification", new ColumnMetadata { Alias = "Last Notification", Visible = false } },
                            { "TimeSinceLastNotification", new ColumnMetadata { Alias = "Time since last notification" } },
                            { "UpdateCount", new ColumnMetadata { Alias = "Update Count" } },
                            { "ResolvedCount", new ColumnMetadata { Alias = "Resolved Count" } },
                            { "NotificationCount", new ColumnMetadata { Alias = "Notification Count", Link = new PlaceholderLinkInfo() } },
                            { "FailedNotificationCount", new ColumnMetadata {
                                Alias = "Failed Notification Count",
                                Link = new PlaceholderLinkInfo(),
                                Highlighting = new CellHighlightingRuleSet("FailedNotificationCount")
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.Equals,
                                            Value1 = 0.ToString(),
                                            Status = DBADashStatusEnum.OK
                                        },
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThanOrEqual,
                                            Value1 = 1.ToString(),
                                            Status = DBADashStatusEnum.Critical
                                        }
                                    }
                                }
                            } },
                            { "IsAcknowledged", new ColumnMetadata { Alias = "Acknowledged?" } },
                            { "IsResolved", new ColumnMetadata { Alias = "Resolved?" } },
                            { "ResolvedDate", new ColumnMetadata { Alias = "Resolved Date" } },
                            { "IsBlackout", new ColumnMetadata { Alias = "Is Blackout" } },
                            { "IsPending", new ColumnMetadata { Alias = "Pending?", Visible = false, Description = "Waiting for the issue to persist for the rule's Notify After delay before sending a notification" } },
                            { "IsResolving", new ColumnMetadata { Alias = "Resolving?", Visible = false, Description = "The issue has cleared. Waiting for the rule's Resolve After delay before resolving the alert" } },
                            { "ActiveSince", new ColumnMetadata { Alias = "Active Since", Visible = false, Description = "When the issue started. Unlike Trigger Date, this resets when a resolved alert is triggered again" } },
                            { "ResolvingSince", new ColumnMetadata { Alias = "Resolving Since", Visible = false, Description = "When the issue was first seen to have cleared" } },
                            { "Notes", new ColumnMetadata {
                                Alias = "Notes",
                                NullValue = "Add Notes...",
                                Link = FrontEnd.Link("EditNotesLinkColumnInfo")
                            } },
                            { "RuleNotes", new ColumnMetadata {
                                Alias = "Rule Notes",
                                Link = new TextLinkColumnInfo()
                                {
                                    TextHandling = CodeEditorModes.Markdown,
                                    TargetColumn = "RuleNotes"
                                }
                            } },
                            { "RuleID", new ColumnMetadata { Alias = "Rule#", Link = new PlaceholderLinkInfo() } },
                            { "DefaultSortOrder", new ColumnMetadata { Alias = "Default Sort Order", Visible = false } },
                            { "GroupID", new ColumnMetadata { Alias = "Group ID", Visible = false } },
                            { "GroupName", new ColumnMetadata { Alias = "Group", Visible = true, Description = "Notification channel group" } }
                        }
                    }
                }
            }
        };

        public static SystemReport ClosedAlertsReport => new()
        {
            ReportName = "Closed Alerts",
            SchemaName = "Alert",
            ProcedureName = "ClosedAlerts_Get",
            QualifiedProcedureName = "Alert.ClosedAlerts_Get",
            CanEditReport = false,
            Params = new Params
            {
                ParamList = new List<Param>
                {
                    new() { ParamName = "@InstanceIDs", ParamType = "IDS" },
                    new() { ParamName = "@InstanceID", ParamType = "INT" },
                    new() { ParamName = "@Top", ParamType = "INT" },
                }
            },
            CustomReportResults = new Dictionary<int, CustomReportResult>
            {
                {
                    0, new CustomReportResult
                    {
                        Columns = new Dictionary<string, ColumnMetadata>
                        {
                            { "AlertID", new ColumnMetadata { Alias = "Alert ID", Visible = false } },
                            { "InstanceID", new ColumnMetadata { Alias = "Instance ID", Visible = false } },
                            { "InstanceDisplayName", new ColumnMetadata { Alias = "Instance", Link = new PlaceholderLinkInfo() } },
                            { "Priority", new ColumnMetadata { Alias = "Priority ID", Visible = false } },
                            { "PriorityDescription", new ColumnMetadata { Alias = "Priority" } },
                            { "AlertType", new ColumnMetadata { Alias = "Alert Type" } },
                            { "AlertKey", new ColumnMetadata { Alias = "Alert Key" } },
                            { "FirstMessage", new ColumnMetadata { Alias = "First Message" } },
                            { "LastMessage", new ColumnMetadata { Alias = "Last Message" } },
                            { "TriggerDate", new ColumnMetadata { Alias = "Trigger Date" } },
                            { "AlertDuration", new ColumnMetadata { Alias = "Alert Duration" } },
                            { "UpdatedDate", new ColumnMetadata { Alias = "Updated Date", Visible = false } },
                            { "TimeSinceLastUpdate", new ColumnMetadata { Alias = "Time since last update" } },
                            { "FirstNotification", new ColumnMetadata { Alias = "First Notification", Visible = false } },
                            { "LastNotification", new ColumnMetadata { Alias = "Last Notification", Visible = false } },
                            { "TimeSinceLastNotification", new ColumnMetadata { Alias = "Time since last notification" } },
                            { "UpdateCount", new ColumnMetadata { Alias = "Update Count" } },
                            { "ResolvedCount", new ColumnMetadata { Alias = "Resolved Count" } },
                            { "NotificationCount", new ColumnMetadata { Alias = "Notification Count" } },
                            { "FailedNotificationCount", new ColumnMetadata {
                                Alias = "Failed Notification Count",
                                Highlighting = new CellHighlightingRuleSet("FailedNotificationCount")
                                {
                                    Rules = new List<CellHighlightingRule>
                                    {
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.Equals,
                                            Value1 = 0.ToString(),
                                            Status = DBADashStatusEnum.OK
                                        },
                                        new()
                                        {
                                            ConditionType = CellHighlightingRule.ConditionTypes.GreaterThanOrEqual,
                                            Value1 = 1.ToString(),
                                            Status = DBADashStatusEnum.Critical
                                        }
                                    }
                                }
                            } },
                            { "IsAcknowledged", new ColumnMetadata { Alias = "Acknowledged?" } },
                            { "IsResolved", new ColumnMetadata { Alias = "Resolved?" } },
                            { "ResolvedDate", new ColumnMetadata { Alias = "Resolved Date" } },
                            { "IsBlackout", new ColumnMetadata { Alias = "IsBlackout" } },
                            { "Notes", new ColumnMetadata {
                                Alias = "Notes",
                                NullValue = "Add Notes...",
                                Link = FrontEnd.Link("EditNotesLinkColumnInfo")
                            } },
                            { "RuleNotes", new ColumnMetadata {
                                Alias = "Rule Notes",
                                Link = new TextLinkColumnInfo()
                                {
                                    TextHandling = CodeEditorModes.Markdown,
                                    TargetColumn = "RuleNotes"
                                }
                            } },
                            { "RuleID", new ColumnMetadata { Alias = "Rule#" } },
                            { "GroupID", new ColumnMetadata { Alias = "Group ID", Visible = false } },
                            { "GroupName", new ColumnMetadata { Alias = "Group", Visible = true, Description = "Notification channel group" } }
                        }
                    }
                }
            }
        };
    }
}
