using System;
using System.Collections.Generic;
using System.Linq;

namespace DBADash
{
    /// <summary>
    /// Registry settings for the security health check, read over WMI (StdRegProv) where the SecurityConfig collection couldn't read them itself -
    /// xp_instance_regread and xp_regread need sysadmin.  The same keys as SQLSecurityConfig.sql, with the same meaning:
    /// <list type="bullet">
    /// <item>SQL Browser's start mode and the installed instance count (checks 51 and 67).  A missing SQLBrowser key is SQL Browser not installed,
    /// and a missing Instance Names key has no instances.</item>
    /// <item>The instance's own settings (error logs, login auditing, hide instance, encryption, protocols and TCP ports) from its key - the one
    /// xp_instance_regread maps SOFTWARE\Microsoft\MSSQLServer\MSSQLServer to.  A value that isn't there is its default.</item>
    /// </list>
    /// </summary>
    internal static class SecurityConfigWmi
    {
        public const string BrowserKey = @"SYSTEM\CurrentControlSet\Services\SQLBrowser";

        public const string BrowserStartValue = "Start";

        private const string SqlServerKey = @"SOFTWARE\Microsoft\Microsoft SQL Server";

        public const string InstanceNamesSqlKey = SqlServerKey + @"\Instance Names\SQL";

        /// <summary>Database Engine and Analysis Services instances - named Analysis Services instances need SQL Browser too</summary>
        public static readonly string[] InstanceNamesKeys =
        [
            InstanceNamesSqlKey,
            SqlServerKey + @"\Instance Names\OLAP"
        ];

        /// <summary>The TCP key's subkey for all IP addresses, used where ListenOnAllIPs is on (or not set)</summary>
        public const string IPAll = "IPAll";

        /// <summary>
        /// StdRegProv's ReturnValue is a Win32 error code: 0 success, 2 the key isn't there.  Reading a value that isn't there from a key that is
        /// returns 1 (ERROR_INVALID_FUNCTION) rather than 2 - NumErrorLogs, for one, is usually not set.
        /// </summary>
        private const uint Success = 0;

        private const uint ValueNotFound = 1;

        private const uint NotFound = 2;

        private const uint AccessDenied = 5;

        /// <summary>
        /// SQL Browser's start mode (the service's Start value: 2 Automatic, 3 Manual, 4 Disabled) from StdRegProv GetDWORDValue, as
        /// SecurityCheck.InstanceConfig.BrowserStartType.  NULL where it isn't there - SQL Browser isn't installed.  Any other return code
        /// means it couldn't be read, which throws rather than look like it's not installed.
        /// </summary>
        public static int? BrowserStartType(uint returnValue, object value) => DWordValue(returnValue, value, BrowserKey, BrowserStartValue);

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

        /// <summary>
        /// A DWORD value from StdRegProv GetDWORDValue.  NULL where the value or its key isn't there - its default.  Any other return code means it
        /// couldn't be read, which throws rather than look like the default.
        /// </summary>
        public static int? DWordValue(uint returnValue, object value, string key, string valueName) => returnValue switch
        {
            Success when value is not null => unchecked((int)Convert.ToUInt32(value)),
            Success or ValueNotFound or NotFound => null,
            _ => throw ReadFailed("GetDWORDValue", key + @"\" + valueName, returnValue)
        };

        /// <summary>A string value from StdRegProv GetStringValue, trimmed.  NULL where it isn't there or is blank.  Any other return code throws.</summary>
        public static string StringValue(uint returnValue, object value, string key, string valueName) => returnValue switch
        {
            Success => string.IsNullOrWhiteSpace(value as string) ? null : ((string)value).Trim(),
            ValueNotFound or NotFound => null,
            _ => throw ReadFailed("GetStringValue", key + @"\" + valueName, returnValue)
        };

        /// <summary>The subkeys of a key from StdRegProv EnumKey - none where the key isn't there.  Any other return code throws.</summary>
        public static string[] SubKeys(uint returnValue, string[] names, string key) => returnValue switch
        {
            Success => names ?? [],
            NotFound => [],
            _ => throw ReadFailed("EnumKey", key, returnValue)
        };

        /// <summary>The instance's value name under Instance Names\SQL: SERVERPROPERTY('InstanceName'), which is NULL for the default instance</summary>
        public static string RegistryInstanceName(string serverPropertyInstanceName) =>
            string.IsNullOrEmpty(serverPropertyInstanceName) ? "MSSQLSERVER" : serverPropertyInstanceName;

        /// <summary>LocalDB isn't under Instance Names and has no network configuration in the registry - nothing to read</summary>
        public static bool IsLocalDB(string registryInstanceName) => registryInstanceName.StartsWith("LOCALDB#", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The instance ID (e.g. MSSQL16.MSSQLSERVER) from the instance's value under Instance Names\SQL.  It has to be there to know which key is the
        /// instance's, so a missing one throws too.
        /// </summary>
        public static string InstanceId(uint returnValue, object value, string registryInstanceName) =>
            StringValue(returnValue, value, InstanceNamesSqlKey, registryInstanceName)
            ?? throw new InvalidOperationException($"Instance {registryInstanceName} isn't listed under HKEY_LOCAL_MACHINE\\{InstanceNamesSqlKey}.");

        /// <summary>The instance's MSSQLServer key - where xp_instance_regread reads SOFTWARE\Microsoft\MSSQLServer\MSSQLServer</summary>
        public static string MSSQLServerKey(string instanceId) => $@"{SqlServerKey}\{instanceId}\MSSQLServer";

        /// <summary>
        /// TCP ports from the TcpPort or TcpDynamicPorts values that are listened on, comma separated and without duplicates, as SQLSecurityConfig.sql
        /// has them from sys.dm_server_registry.  A value can itself be a comma separated list.  NULL where there are none.
        /// A list longer than the TcpPorts/TcpDynamicPorts columns (<see cref="MaxPortsLength"/>) throws: cut short, it could gain a port (14330 to
        /// 1433) or lose one, so check 49 would be wrong.
        /// </summary>
        public static string JoinPorts(IEnumerable<string> values, string valueName)
        {
            var ports = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct().ToList();
            var joined = ports.Count == 0 ? null : string.Join(",", ports);
            return joined?.Length > MaxPortsLength
                ? throw new InvalidOperationException($"The {valueName} values listened on are {joined.Length} characters - more than the {MaxPortsLength} that can be stored.")
                : joined;
        }

        /// <summary>The length of SecurityCheck.InstanceConfig's TcpPorts and TcpDynamicPorts columns</summary>
        public const int MaxPortsLength = 200;

        private static Exception ReadFailed(string method, string key, uint returnValue) =>
            new InvalidOperationException($"StdRegProv {method} HKEY_LOCAL_MACHINE\\{key} returned {returnValue}{(returnValue == AccessDenied ? " (access denied)" : "")}.");
    }
}
