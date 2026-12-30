using System;

namespace DBADashGUI
{
    /// <summary>The status of a check.  How one looks is up to each front end's theme.</summary>
    public class DBADashStatus
    {
        public enum DBADashStatusEnum
        {
            Critical = 1,
            Warning = 2,
            NA = 3,
            OK = 4,
            Acknowledged = 5,
            WarningLow = 6,
            Information = 7,
            Disabled = 8
        }

        public static DBADashStatusEnum? ConvertToDBADashStatusEnum(int value) => Enum.IsDefined(typeof(DBADashStatusEnum), value) ? (DBADashStatusEnum)value : null;
    }
}
