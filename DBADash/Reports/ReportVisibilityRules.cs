using Microsoft.SqlServer.Management.Common;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>
    /// A tag name/value pair used in report visibility rules.  Stored by name rather than TagID so report metadata
    /// remains valid when scripted to another repository.
    /// </summary>
    public class ReportTag
    {
        public string TagName { get; set; }
        public string TagValue { get; set; }

        public override string ToString() => $"{TagName}: {TagValue}";
    }

    /// <summary>Which instances a report applies to - the same in the app's tree and in an emailed report</summary>
    public static class ReportVisibilityRules
    {
        /// <summary>The instance's type: a flag of the GUI's CustomReport.InstanceApplicability - 1 SQL Server, 2 Managed Instance, 4 Azure SQL DB</summary>
        public static int GetInstanceType(DatabaseEngineEdition edition) => edition switch
        {
            DatabaseEngineEdition.SqlDatabase => 4,
            DatabaseEngineEdition.SqlManagedInstance or DatabaseEngineEdition.SqlAzureArcManagedInstance => 2,
            _ => 1
        };

        /// <summary>
        /// Rules are applied in order:
        /// 1. The instance type must be one the report applies to.
        /// 2. An excluded instance never shows the report.
        /// 3. If tags or included instances are specified, the instance must be in the included list or match the tags.
        ///    All tag names must match, with any of the selected values for each name.  For Azure DB, tags inherited
        ///    from the logical server and the database's own tags are combined, as they are shown in the Tags tab.
        /// </summary>
        public static bool AppliesTo(int appliesTo, IReadOnlyCollection<ReportTag> visibleTags,
            IReadOnlyCollection<string> includeConnectionIDs, IReadOnlyCollection<string> excludeConnectionIDs,
            DatabaseEngineEdition edition, string connectionID, Func<IReadOnlyList<ReportTag>> getInstanceTags)
        {
            if ((appliesTo & GetInstanceType(edition)) == 0) return false;

            if (connectionID != null && excludeConnectionIDs?.Contains(connectionID, StringComparer.OrdinalIgnoreCase) == true) return false;

            var hasTags = visibleTags?.Count > 0;
            var hasIncludes = includeConnectionIDs?.Count > 0;
            if (!hasTags && !hasIncludes) return true;

            if (hasIncludes && connectionID != null && includeConnectionIDs.Contains(connectionID, StringComparer.OrdinalIgnoreCase)) return true;

            if (!hasTags) return false;

            var instanceTags = getInstanceTags();
            return visibleTags.GroupBy(t => t.TagName, StringComparer.OrdinalIgnoreCase)
                .All(g => g.Any(required => instanceTags.Any(t =>
                    string.Equals(t.TagName, required.TagName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(t.TagValue, required.TagValue, StringComparison.OrdinalIgnoreCase))));
        }
    }
}
