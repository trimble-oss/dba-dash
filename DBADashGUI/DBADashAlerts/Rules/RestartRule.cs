using Newtonsoft.Json;
using System.ComponentModel;

namespace DBADashGUI.DBADashAlerts.Rules
{
    internal class RestartRule : AlertRuleBase
    {
        public override string AlertKey => "RESTART";

        public override RuleTypes RuleType => RuleTypes.Restart;

        [JsonIgnore]
        [Browsable(false)]
        public override decimal? Threshold => null;

        [JsonIgnore]
        [Description("How long to show the alert for after SQL Server starts.  Enter days / hours / minutes.")]
        public override int? EvaluationPeriodMins { get; set; } = DefaultEvaluationPeriodMins;

        private const int DefaultEvaluationPeriodMins = 10;

        [Description("How long after SQL Server starts to hold the alert, while the cause of the restart is still being collected, so that the notification says why.  The server's event logs are read a couple of minutes after SQL Server starts.  After this, the alert is raised without the cause.  0 to alert straight away.")]
        [DisplayName("Wait For Cause (mins)")]
        public int WaitForCauseMins { get; set; } = 5;

        public override (bool isValid, string message) Validate()
        {
            if (EvaluationPeriodMins is not (null or > 0)) return (false, "Evaluation period must be greater than 0");
            if (WaitForCauseMins < 0) return (false, "Wait for cause can't be less than 0");
            // An existing rule could have a short evaluation period.  Alert.RestartAlert_Upd waits for half of it if the wait is longer.
            return (true, string.Empty);
        }
    }
}