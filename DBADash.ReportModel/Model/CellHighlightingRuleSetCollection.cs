using System.Collections.Generic;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// A dictionary of CellHighlightingRuleSets.  Each rule set contains the rules for a single column.  This class has the rules for all columns in the report.  The key value is the name of the column to apply formatting to.
    /// </summary>
    public class CellHighlightingRuleSetCollection : Dictionary<string, CellHighlightingRuleSet>
    {
        public CellHighlightingRuleSetCollection() : base()
        {
        }

        public CellHighlightingRuleSetCollection(IDictionary<string, CellHighlightingRuleSet> dictionary)
            : base(dictionary)
        {
        }
    }
}