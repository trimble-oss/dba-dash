using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.DailyReport
{
    /// <summary>One of the Index Findings report's findings (dbo.IndexFindings_Get)</summary>
    public class DailyReportIndexFinding
    {
        public string Instance { get; init; }
        public string Database { get; init; }
        /// <summary>1 High, 2 Medium, 3 Low</summary>
        public int Priority { get; init; }
        public string PriorityName { get; init; }
        public string Finding { get; init; }
        public string TableName { get; init; }
        public string IndexName { get; init; }
        public string Detail { get; init; }
    }

    /// <summary>How many there are of one finding at one priority, on how many instances</summary>
    public class DailyReportIndexFindingCount
    {
        public int Priority { get; init; }
        public string PriorityName { get; init; }
        public string Finding { get; init; }
        public int Findings { get; init; }
        public int Instances { get; init; }
    }

    /// <summary>The top findings - most important first - and a count of each, for the instances in scope</summary>
    public class DailyReportIndexFindings
    {
        public List<DailyReportIndexFinding> Top { get; init; } = new();
        public List<DailyReportIndexFindingCount> Counts { get; init; } = new();

        public int CountOf(int priority) => Counts.Where(c => c.Priority == priority).Sum(c => c.Findings);
    }

    public static class DailyReportIndexFindingsRepository
    {
        public static DailyReportIndexFindings Get(string connectionString, IEnumerable<int> instanceIDs, int top)
        {
            var ids = new DataTable();
            ids.Columns.Add("ID", typeof(int));
            foreach (var id in instanceIDs) ids.Rows.Add(id);

            using var cn = new SqlConnection(connectionString);
            using var cmd = new SqlCommand("dbo.IndexFindings_Get", cn) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
            cmd.Parameters.Add(new SqlParameter("@InstanceIDs", SqlDbType.Structured) { TypeName = "dbo.IDs", Value = ids });
            cmd.Parameters.AddWithValue("@Top", top);
            cn.Open();
            using var r = cmd.ExecuteReader();
            var result = new DailyReportIndexFindings();
            // The summary first, then the findings
            while (r.Read())
            {
                result.Counts.Add(new DailyReportIndexFindingCount
                {
                    Priority = Convert.ToInt32(r["Priority"]),
                    PriorityName = r.GetString(r.GetOrdinal("PriorityName")),
                    Finding = r.GetString(r.GetOrdinal("Finding")),
                    Findings = Convert.ToInt32(r["Findings"]),
                    Instances = Convert.ToInt32(r["Instances"])
                });
            }
            r.NextResult();
            while (r.Read())
            {
                result.Top.Add(new DailyReportIndexFinding
                {
                    Instance = r.GetString(r.GetOrdinal("Instance")),
                    Database = r.GetString(r.GetOrdinal("Database")),
                    Priority = Convert.ToInt32(r["Priority"]),
                    PriorityName = r.GetString(r.GetOrdinal("PriorityName")),
                    Finding = r.GetString(r.GetOrdinal("Finding")),
                    TableName = r["TableName"] as string,
                    IndexName = r["IndexName"] as string,
                    Detail = r["Detail"] as string
                });
            }
            return result;
        }
    }
}
