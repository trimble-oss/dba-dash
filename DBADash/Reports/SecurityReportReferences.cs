using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>
    /// Users' references for the security checks (SecurityCheck.Refs) as people read them - in number order (<see cref="NaturalStringComparer"/>:
    /// 1.2 before 1.10, AC-2 before AC-10) and grouped by framework.  The procedures return the references as rows (CheckID, Framework, Reference)
    /// and this builds the text, so the order is the same everywhere.  The security report shows a column per framework, headed with its name
    /// (<see cref="SplitByFramework"/>) - in the app and in scheduled reports, which both call this.
    /// </summary>
    public static class SecurityReportReferences
    {
        public const string Procedure = "dbo.SecurityCheckReport_Get";

        /// <summary>The checks and results - the result sets with a ReferenceList column</summary>
        private static readonly int[] TablesWithReferences = { 1, 2 };

        /// <summary>The report's result set of the references, one row each</summary>
        public const int ReferencesTableIndex = 4;

        public const string ReferenceListColumn = "ReferenceList";

        /// <summary>A framework's column is named with this and the framework, so it can't clash with the report's own columns.  Its header is the framework.</summary>
        public const string FrameworkColumnPrefix = "Framework: ";

        public static bool AppliesTo(string schemaName, string procedureName) =>
            string.Equals($"{schemaName}.{procedureName}", Procedure, StringComparison.OrdinalIgnoreCase);

        /// <summary>References in number order, separated by commas - '1.2, 1.10'.  Null where there are none.</summary>
        public static string Join(IEnumerable<string> references)
        {
            var list = references.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(r => r, NaturalStringComparer.Instance).ToList();
            return list.Count == 0 ? null : string.Join(", ", list);
        }

        /// <summary>
        /// A check's references as one string, grouped by framework - 'Local-7; CIS: 3.6, 3.7; Policy: SEC-12'.  References without a framework come
        /// first, then the frameworks in order.  Null where there are none.
        /// </summary>
        public static string Combine(IEnumerable<(string Framework, string Reference)> references)
        {
            var groups = references.GroupBy(r => r.Framework ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key == string.Empty ? 0 : 1)
                .ThenBy(g => g.Key, NaturalStringComparer.Instance)
                .Select(g => (g.Key, List: Join(g.Select(r => r.Reference))))
                .Where(g => g.List != null)
                .Select(g => g.Key == string.Empty ? g.List : $"{g.Key}: {g.List}")
                .ToList();
            return groups.Count == 0 ? null : string.Join("; ", groups);
        }

        /// <summary>Each check's references - <see cref="Combine"/> - from a result set of CheckID, Framework and Reference</summary>
        public static Dictionary<int, string> CombineByCheck(DataTable references) =>
            Rows(references).GroupBy(r => r.CheckID).ToDictionary(g => g.Key, g => Combine(g.Select(r => (r.Framework, r.Reference))));

        /// <summary>Sets the ReferenceList column (added if it's not there) to each check's references - <see cref="Combine"/></summary>
        public static void SetReferenceList(DataTable checks, DataTable references)
        {
            var byCheck = CombineByCheck(references);
            var column = checks.Columns[ReferenceListColumn] ?? checks.Columns.Add(ReferenceListColumn, typeof(string));
            column.ReadOnly = false;
            foreach (DataRow row in checks.Rows)
            {
                row[column] = row["CheckID"] is int checkID && byCheck.TryGetValue(checkID, out var list) && list != null ? list : DBNull.Value;
            }
            checks.AcceptChanges();
        }

        /// <summary>
        /// Fills ReferenceList in the checks and results from the references result set, which is then removed.  Where references are in frameworks,
        /// each framework has a column of its own in place of ReferenceList, in the frameworks' order, headed with the framework's name.  ReferenceList is
        /// kept for the references without a framework - or for all of them when none are in a framework, so the column is always there.  Nothing
        /// changes where there's no references result set.
        /// </summary>
        public static void SplitByFramework(DataSet ds)
        {
            if (ds.Tables.Count <= ReferencesTableIndex) return;
            var references = ds.Tables[ReferencesTableIndex];
            if (!references.Columns.Contains("CheckID") || !references.Columns.Contains("Framework") || !references.Columns.Contains("Reference")) return;
            var rows = Rows(references).ToList();
            ds.Tables.RemoveAt(ReferencesTableIndex);

            var frameworks = rows.Select(r => r.Framework).Where(f => f != string.Empty).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, NaturalStringComparer.Instance).ToList();
            // Framework (blank for none) => check => references
            var lists = rows.GroupBy(r => r.Framework, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.GroupBy(r => r.CheckID).ToDictionary(c => c.Key, c => Join(c.Select(r => r.Reference))), StringComparer.OrdinalIgnoreCase);
            lists.TryGetValue(string.Empty, out var unframed);

            foreach (var table in TablesWithReferences.Where(i => i < ds.Tables.Count).Select(i => ds.Tables[i]))
            {
                if (!table.Columns.Contains(ReferenceListColumn) || !table.Columns.Contains("CheckID")) continue;
                var referenceList = table.Columns[ReferenceListColumn];
                referenceList.ReadOnly = false;
                var ordinal = referenceList.Ordinal;
                foreach (var framework in frameworks)
                {
                    var column = table.Columns.Add(FrameworkColumnPrefix + framework, typeof(string));
                    column.Caption = framework;
                    column.SetOrdinal(++ordinal);
                }

                foreach (DataRow row in table.Rows)
                {
                    if (row["CheckID"] is not int checkID) continue;
                    foreach (var framework in frameworks)
                    {
                        row[FrameworkColumnPrefix + framework] = lists[framework].GetValueOrDefault(checkID) ?? (object)DBNull.Value;
                    }
                    row[referenceList] = unframed?.GetValueOrDefault(checkID) ?? (object)DBNull.Value;
                }

                if (frameworks.Count > 0 && table.Rows.Cast<DataRow>().All(r => r.IsNull(referenceList)))
                {
                    table.Columns.Remove(referenceList);
                }
            }
            ds.AcceptChanges();
        }

        private static IEnumerable<(int CheckID, string Framework, string Reference)> Rows(DataTable references) =>
            references.Rows.Cast<DataRow>()
                .Where(r => r["CheckID"] is int && r["Reference"] is string)
                .Select(r => ((int)r["CheckID"], (r["Framework"] as string ?? string.Empty).Trim(), (string)r["Reference"]));
    }
}
