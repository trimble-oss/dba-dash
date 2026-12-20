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

        public override (bool isValid, string message) Validate() =>
            EvaluationPeriodMins is null or > 0 ? (true, string.Empty) : (false, "Evaluation period must be greater than 0");
    }
}
