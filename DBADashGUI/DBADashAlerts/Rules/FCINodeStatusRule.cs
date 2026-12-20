using System.ComponentModel;

namespace DBADashGUI.DBADashAlerts.Rules
{
    /// <summary>
    /// A node of a failover cluster instance is down, paused or joining - see Alert.FCINodeStatusAlert_Upd.  The priority is one lower where
    /// there is still a node to fail over to.
    /// </summary>
    internal class FCINodeStatusRule : AlertRuleBase
    {
        public override string AlertKey => RuleTypes.FCINodeStatus.ToString();

        public override RuleTypes RuleType => RuleTypes.FCINodeStatus;

        [Browsable(false)]
        public override int? EvaluationPeriodMins => null;

        [Browsable(false)]
        public override decimal? Threshold => null;

        public override (bool isValid, string message) Validate() => (true, string.Empty);
    }
}
