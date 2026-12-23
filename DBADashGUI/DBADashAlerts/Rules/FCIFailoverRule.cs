using System.ComponentModel;

namespace DBADashGUI.DBADashAlerts.Rules
{
    /// <summary>A failover cluster instance moved to a different node - see Alert.FCIFailoverAlert_Upd</summary>
    internal class FCIFailoverRule : AlertRuleBase
    {
        public override string AlertKey => RuleTypes.FCIFailover.ToString();

        public override RuleTypes RuleType => RuleTypes.FCIFailover;

        [Browsable(false)]
        public override decimal? Threshold => null;

        [Newtonsoft.Json.JsonIgnore]
        [Description("How long to show the alert for after a failover cluster instance (FCI) fails over.  Enter days / hours / minutes.")]
        public override int? EvaluationPeriodMins { get; set; } = 60;

        [Description("How long to hold the alert while the cause of the failover is still being collected, so that the notification says why.  The previous node's event logs are read a couple of minutes after SQL Server starts, or once the node is back up.  After this, the alert is raised with the reason known so far.  0 to alert straight away.")]
        [DisplayName("Wait For Cause (mins)")]
        public int WaitForCauseMins { get; set; } = 10;

        public override (bool isValid, string message) Validate()
        {
            if (EvaluationPeriodMins is not (null or > 0)) return (false, "Evaluation period must be greater than 0");
            if (WaitForCauseMins < 0) return (false, "Wait for cause can't be less than 0");
            if (WaitForCauseMins >= (EvaluationPeriodMins ?? 60)) return (false, "Wait for cause must be less than the evaluation period, or the alert would have passed");
            return (true, string.Empty);
        }
    }
}
