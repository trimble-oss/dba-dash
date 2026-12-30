using System;
using System.Collections.Generic;
using System.Data;

namespace DBADash.Reports
{
    /// <summary>How a cell is shown where it depends on its row</summary>
    /// <param name="Status">The status colour (the GUI's DBADashStatusEnum), or null to leave it as it is</param>
    /// <param name="Format">The number format, or null for the column's</param>
    public record SystemReportCell(int? Status, string Format = null);

    /// <summary>
    /// Colours and formats of system reports that depend on more than one column, or on settings, so don't fit the highlighting rules in a
    /// report's definition.  Shared by the app's grids and the emailed reports.  Each returns the cells by column name.
    /// </summary>
    public static class SystemReportCells
    {
        private const int Critical = 1;
        private const int Warning = 2;
        private const int NA = ReportStatusColors.NotApplicable;
        private const int OK = 4;

        /// <summary>The threshold is of free space or of the percentage free, and only the one it's for has the status</summary>
        public static Dictionary<string, SystemReportCell> GetDrive(DataRow row)
        {
            var status = Convert.ToInt32(row["Status"]);
            var isGB = row["DriveCheckType"] as string == "G";
            var thresholdFormat = isGB ? "0.0 GB" : "P2";
            return new Dictionary<string, SystemReportCell>
            {
                ["FreeGB"] = new(isGB ? status : NA),
                ["PctFreeSpace"] = new(isGB ? NA : status),
                ["DriveWarningThreshold"] = new(null, thresholdFormat),
                ["DriveCriticalThreshold"] = new(null, thresholdFormat)
            };
        }

        public static Dictionary<string, SystemReportCell> GetDBFile(DataRow row)
        {
            var status = Convert.ToInt32(row["FreeSpaceStatus"]);
            var checkType = row["FreeSpaceCheckType"] as string;
            return new Dictionary<string, SystemReportCell>
            {
                ["FilegroupPctFree"] = new(checkType == "%" ? status : NA),
                ["FilegroupFreeMB"] = new(checkType == "M" ? status : NA)
            };
        }

        public static Dictionary<string, SystemReportCell> GetDBOption(DataRow row)
        {
            const int msdb = 4;
            var columns = row.Table.Columns;
            var cells = new Dictionary<string, SystemReportCell>();
            // The history result has neither
            if (columns.Contains("compatibility_level") && columns.Contains("MaxSupportedCompatibilityLevel"))
            {
                var maxCompatibilityLevel = row["MaxSupportedCompatibilityLevel"] is DBNull ? 0 : Convert.ToInt32(row["MaxSupportedCompatibilityLevel"]);
                cells["compatibility_level"] = new(row["compatibility_level"] is not DBNull && Convert.ToInt32(row["compatibility_level"]) < maxCompatibilityLevel ? Warning : OK);
            }
            if (columns.Contains("is_trustworthy_on") && columns.Contains("database_id"))
            {
                cells["is_trustworthy_on"] = new(row["database_id"] is not DBNull && Convert.ToInt32(row["database_id"]) == msdb ? NA : row["is_trustworthy_on"] is false ? OK : Critical);
            }
            return cells;
        }

        public static Dictionary<string, SystemReportCell> GetPatching(DataRow row, PatchingThresholds thresholds)
        {
            static int Below(object value, int critical, int warning) => value is not int days ? NA : days < critical ? Critical : days <= warning ? Warning : OK;
            static int Behind(object value, int critical, int warning) => value is not int count ? NA : count >= critical ? Critical : count >= warning ? Warning : NA;

            var support = new SystemReportCell(Below(row["DaysUntilSupportExpires"], thresholds.SupportEndsCritical, thresholds.SupportEndsWarning));
            var mainstream = new SystemReportCell(Below(row["DaysUntilMainstreamSupportExpires"], thresholds.MainstreamSupportEndsCritical, thresholds.MainstreamSupportEndsWarning));
            return new Dictionary<string, SystemReportCell>
            {
                ["DaysUntilSupportExpires"] = support,
                ["SupportedUntil"] = support,
                ["DaysUntilMainstreamSupportExpires"] = mainstream,
                ["MainstreamEndDate"] = mainstream,
                ["SPBehind"] = new(Behind(row["SPBehind"], thresholds.SPBehindCritical, thresholds.SPBehindWarning)),
                ["CUBehind"] = new(Behind(row["CUBehind"], thresholds.CUBehindCritical, thresholds.CUBehindWarning)),
                ["IsWindowsUpdate"] = new(row["IsWindowsUpdate"] is DBNull ? NA : null)
            };
        }

        /// <param name="now">The time now, in the time zone of the dates in the report</param>
        public static Dictionary<string, SystemReportCell> GetRunningJob(DataRow row, DateTime now) =>
            row[EstimatedCompletion] is DateTime completion
                ? new Dictionary<string, SystemReportCell> { [EstimatedCompletion] = new(completion > now ? OK : Warning) }
                : new Dictionary<string, SystemReportCell>();

        public const string EstimatedCompletion = "EstimatedCompletionTime";

        /// <summary>The cells of a result set of an emailed report, or null where the report has none of these</summary>
        public static Func<DataRow, Dictionary<string, SystemReportCell>> Find(string procedureName, DataTable table, string connectionString, DateTime now) =>
            Find(procedureName, table, () => PatchingThresholds.Load(connectionString), now);

        public static Func<DataRow, Dictionary<string, SystemReportCell>> Find(string procedureName, DataTable table, Func<PatchingThresholds> getPatchingThresholds, DateTime now)
        {
            Func<DataRow, Dictionary<string, SystemReportCell>> Get(string column, Func<DataRow, Dictionary<string, SystemReportCell>> cells) =>
                table.Columns.Contains(column) ? cells : null; // Not for the report's other results

            switch (procedureName)
            {
                case "DrivesReport_Get":
                    return Get("DriveCheckType", GetDrive);

                case "DBFilesReport_Get":
                    return Get("FreeSpaceCheckType", GetDBFile);

                case "DBOptionsDetail_Get":
                    return Get("MaxSupportedCompatibilityLevel", GetDBOption);

                case "RunningJobsReport_Get":
                    return Get(EstimatedCompletion, row => GetRunningJob(row, now));

                case "SQLPatchingReport_Get" when table.Columns.Contains("DaysUntilSupportExpires"):
                    var thresholds = getPatchingThresholds();
                    return row => GetPatching(row, thresholds);

                default:
                    return null;
            }
        }
    }

    /// <summary>When SQL Patching shows a warning or critical status - the GUI's settings in the repository</summary>
    public record PatchingThresholds
    {
        public int SPBehindWarning { get; init; } = 1;
        public int SPBehindCritical { get; init; } = 2;
        public int CUBehindWarning { get; init; } = 1;
        public int CUBehindCritical { get; init; } = 3;
        public int SupportEndsWarning { get; init; } = 365;
        public int SupportEndsCritical { get; init; }
        public int MainstreamSupportEndsWarning { get; init; } = 365;
        public int MainstreamSupportEndsCritical { get; init; }

        public static PatchingThresholds Load(string connectionString) => From(name => RepositorySettings.GetSetting(name, connectionString));

        /// <param name="getSetting">A repository setting's value, or null if it isn't set</param>
        public static PatchingThresholds From(Func<string, object> getSetting)
        {
            int Get(string name, int defaultValue) => Convert.ToInt32(getSetting("GUI" + name + "Threshold") ?? defaultValue);
            var defaults = new PatchingThresholds();
            return new PatchingThresholds
            {
                SPBehindWarning = Get("SPBehindWarning", defaults.SPBehindWarning),
                SPBehindCritical = Get("SPBehindCritical", defaults.SPBehindCritical),
                CUBehindWarning = Get("CUBehindWarning", defaults.CUBehindWarning),
                CUBehindCritical = Get("CUBehindCritical", defaults.CUBehindCritical),
                SupportEndsWarning = Get("DaysUntilSupportEndsWarning", defaults.SupportEndsWarning),
                SupportEndsCritical = Get("DaysUntilSupportEndsCritical", defaults.SupportEndsCritical),
                MainstreamSupportEndsWarning = Get("DaysUntilMainstreamSupportEndsWarning", defaults.MainstreamSupportEndsWarning),
                MainstreamSupportEndsCritical = Get("DaysUntilMainstreamSupportEndsCritical", defaults.MainstreamSupportEndsCritical)
            };
        }
    }
}
