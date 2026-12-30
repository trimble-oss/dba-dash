using DBADashGUI.CustomReports;
using Microsoft.Data.SqlClient;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Linq;
using System.Windows.Forms;
using static DBADashGUI.DBADashStatus;

namespace DBADashGUI.CollectionDates
{
    /// <summary>
    /// The DBA Dash ErrorLog - errors logged by the service while collecting and importing (dbo.CollectionErrorLog).
    /// Opens on counts by instance (or by source for one instance), with the context split into what kind of error it is
    /// (error, warning, retry) and where it happened (collect, WMI, import, other) - see dbo.CollectionErrorClassify.
    /// Clicking an instance, source or count narrows the report in place, and Back goes up again.  What to do about the
    /// errors, where there's something to suggest, is a card at the top.
    /// </summary>
    internal class ErrorLogView : CustomReportView
    {
        private readonly ToolStripButton tsAckErrors = new("Acknowledge Errors")
        {
            Alignment = ToolStripItemAlignment.Right,
            Visible = false,
            ToolTipText = "Clear the errors logged so far from the summary page - for instances on a service version that doesn't report collection runs.  Collection Health is the summary's status otherwise."
        };

        public ErrorLogView()
        {
            Report = ReportInstance;
            PreventReportOverwrite = true;
            tsAckErrors.Click += (_, _) => AcknowledgeErrors();
            ToolStrip.Items.Add(tsAckErrors);
        }

        /// <summary>Acknowledge Errors - offered at the root, with no tag filter, as before</summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool AckErrors
        {
            get => tsAckErrors.Visible;
            set => tsAckErrors.Visible = value;
        }

        private static void AcknowledgeErrors()
        {
            using var cn = new SqlConnection(Common.ConnectionString);
            using var cmd = new SqlCommand("dbo.AcknowledgeErrors", cn) { CommandType = CommandType.StoredProcedure };
            cn.Open();
            cmd.ExecuteNonQuery();
            MessageBox.Show("Errors up to current date acknowledged and cleared from summary page.", "Errors acknowledged", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>
        /// From the tree, a row per instance - or per source where one instance is selected, as a row per instance would be
        /// a single row.  A drill-down sets its own.
        /// </summary>
        protected override void OnContextChanged(bool isDrillDown)
        {
            if (isDrillDown || context == null) return;
            var singleInstance = context.InstanceID > 0 || context.InstanceIDs.Count == 1;
            Report.Pickers.First(p => p.ParameterName == ErrorLogReport.GroupByParameter).DefaultValue = singleInstance ? "Source" : "Instance";
        }

        public static SystemReport ReportInstance => ErrorLogReport.ReportInstance;
    }
}
