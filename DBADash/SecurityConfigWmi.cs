using System;

namespace DBADash
{
    /// <summary>
    /// SQL Browser's start mode and the installed instance count for the security health check (checks 51 and 67), read from the registry over
    /// WMI (StdRegProv) where the SecurityConfig collection couldn't read them itself - xp_regread needs sysadmin.  The same keys as
    /// SQLSecurityConfig.sql, with the same meaning: a missing SQLBrowser key is SQL Browser not installed, and a missing Instance Names key
    /// has no instances.
    /// </summary>
    internal static class SecurityConfigWmi
    {
        public const string BrowserKey = @"SYSTEM\CurrentControlSet\Services\SQLBrowser";

        public const string BrowserStartValue = "Start";

        /// <summary>Database Engine and Analysis Services instances - named Analysis Services instances need SQL Browser too</summary>
        public static readonly string[] InstanceNamesKeys =
        [
            @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL",
            @"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\OLAP"
        ];

        /// <summary>StdRegProv's ReturnValue is a Win32 error code: 0 success, 2 the key or value isn't there</summary>
        private const uint Success = 0;

        private const uint NotFound = 2;

        private const uint AccessDenied = 5;

        /// <summary>
        /// SQL Browser's start mode (the service's Start value: 2 Automatic, 3 Manual, 4 Disabled) from StdRegProv GetDWORDValue, as
        /// SecurityCheck.InstanceConfig.BrowserStartType.  NULL where it isn't there - SQL Browser isn't installed.  Any other return code
        /// means it couldn't be read, which throws rather than look like it's not installed.
        /// </summary>
        public static int? BrowserStartType(uint returnValue, object value) => returnValue switch
        {
            Success when value is not null => Convert.ToInt32(value),
            Success or NotFound => null,
            _ => throw ReadFailed("GetDWORDValue", BrowserKey + @"\" + BrowserStartValue, returnValue)
        };

        /// <summary>
        /// The number of instances under an Instance Names key from StdRegProv EnumValues - one value for each.  0 where the key isn't there
        /// (Analysis Services or the Database Engine isn't installed).  Any other return code throws.
        /// </summary>
        public static int InstanceCount(uint returnValue, string[] names, string key) => returnValue switch
        {
            Success => names?.Length ?? 0,
            NotFound => 0,
            _ => throw ReadFailed("EnumValues", key, returnValue)
        };

        /// <summary>As SQLSecurityConfig.sql: NULL rather than 0 where there are no instances (LocalDB on its own)</summary>
        public static int? InstalledInstanceCount(int count) => count == 0 ? null : count;

        private static Exception ReadFailed(string method, string key, uint returnValue) =>
            new InvalidOperationException($"StdRegProv {method} HKEY_LOCAL_MACHINE\\{key} returned {returnValue}{(returnValue == AccessDenied ? " (access denied)" : "")}.");
    }
}
