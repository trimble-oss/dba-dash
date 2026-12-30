using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;

namespace DBADashGUI.CustomReports
{
    /// <summary>What the Windows app does with the shared report definitions: who can see one, saving one, and the view it opens in.</summary>
    public static class CustomReportExtensions
    {
        public static bool HasAccess(this CustomReport report) =>
            DBADashUser.Roles.Contains(report.ReportVisibilityRole) || DBADashUser.IsAdmin;

        /// <summary>True if the report applies to the specified instance based on <see cref="CustomReport.AppliesTo"/>, tags and included/excluded instances.</summary>
        public static bool AppliesToInstance(this CustomReport report, int instanceID)
        {
            if (!report.HasVisibilityRules) return true;
            return ReportVisibility.AppliesTo(report.AppliesTo, report.VisibleTags, report.IncludeConnectionIDs, report.ExcludeConnectionIDs,
                ReportInstanceInfo.GetEngineEdition(instanceID), ReportInstanceInfo.GetConnectionID(instanceID),
                () => ReportInstanceInfo.GetTags(instanceID));
        }

        /// <summary>The view the report opens in: its own <see cref="CustomReport.ViewType"/>, or the general one.</summary>
        public static Type GetViewType(this CustomReport report)
        {
            // Table Indexes is a shared definition, so it can't name this app's view of it
            var viewType = report.ViewType
                           ?? (report is SystemReport && report.ProcedureName == TableIndexesReport.ProcedureName ? typeof(TableIndexesView) : typeof(CustomReportView));
            if (!typeof(CustomReportView).IsAssignableFrom(viewType))
            {
                throw new ArgumentException($"ViewType must derive from {nameof(CustomReportView)}. Provided: {viewType.FullName}");
            }
            return viewType;
        }

        /// <summary>Save the folder for the report.  Null or empty moves the report to the top level of the Reports folder.</summary>
        public static void UpdateFolder(this CustomReport report, string folder)
        {
            folder = CustomReport.NormalizeFolder(folder);
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.CustomReportFolder_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("SchemaName", report.SchemaName);
            cmd.Parameters.AddWithValue("ProcedureName", report.ProcedureName);
            cmd.Parameters.AddWithValue("FolderPath", (object)CustomReport.FolderToSave(folder, report.DefaultFolder) ?? DBNull.Value);
            cn.Open();
            cmd.ExecuteNonQuery();
            report.Folder = folder;
        }

        /// <summary>
        /// Save customizations
        /// </summary>
        public static void Update(this CustomReport report)
        {
            // Remove any invalid chart entries (neither MetricType nor Config) before persisting
            report.RemoveInvalidCharts();

            var meta = report.Serialize();
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.CustomReport_Upd", cn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("ProcedureName", report.ProcedureName);
            cmd.Parameters.AddWithValue("SchemaName", report.SchemaName);
            cmd.Parameters.AddWithValue("MetaData", meta);
            cmd.Parameters.AddWithValue("Type", report.GetType().Name);
            cn.Open();
            cmd.ExecuteNonQuery();
            UpdateScheduledReports(report);
        }

        /// <summary>Scheduled emails of the report keep a copy of how it looks.  The report itself is saved, so it's not an error if they can't be updated</summary>
        private static void UpdateScheduledReports(CustomReport report)
        {
            if (!ScheduledReport.CanSchedule(report)) return;
            try
            {
                DBADash.DailyReport.DailyReportRepository.UpdateReportLayout(Common.ConnectionString, report.SchemaName, report.ProcedureName, ScheduledReport.GetLayout(report).ToJson());
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error updating the scheduled emails of {report.ReportName}: {ex}");
            }
        }

        /// <summary>The picker's list, reading it from the repository the first time for one that comes from a procedure.</summary>
        public static Dictionary<object, string> GetItems(this Picker picker) =>
            picker is DBPicker dbPicker ? dbPicker.Load(Common.ConnectionString) : picker.PickerItems;

        /// <summary>The image for a toolbar icon, or null for none.</summary>
        public static Image GetImage(this ReportIcon icon) => icon switch
        {
            ReportIcon.None => null,
            ReportIcon.Chart => Properties.Resources.StackedAreaChart,
            ReportIcon.Filter => Properties.Resources.Filter_16x,
            ReportIcon.List => Properties.Resources.List_NumberedHS,
            ReportIcon.Table => Properties.Resources.Table_16x,
            _ => throw new ArgumentOutOfRangeException(nameof(icon), icon, "No image for the icon")
        };
    }
}
