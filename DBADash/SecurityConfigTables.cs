namespace DBADash
{
    /// <summary>
    /// DataSet table names for the security configuration collection, in the order SQLSecurityConfig.sql returns them.
    /// DBImporter keys off these, so they are also the wire contract.
    ///
    /// <para>The tables are sent to SecurityCheck.SecurityConfig_Upd together as table-valued parameters, which bind by
    /// ordinal rather than by name - a column added to the collection query must be added in the same position
    /// in the matching CREATE TYPE.</para>
    /// </summary>
    public static class SecurityConfigTables
    {
        /// <summary>One row for the instance.  Sent for every collection that ran, so it's what the import keys off.</summary>
        public const string InstanceTableName = "SecurityInstanceConfig";

        public const string SQLLoginsTableName = "SecuritySQLLogins";

        public const string DatabaseObjectsTableName = "SecurityDatabaseObjects";

        public const string AuditsTableName = "SecurityAudits";

        public const string LinkedServerLoginsTableName = "SecurityLinkedServerLogins";

        public const string EndpointsTableName = "SecurityEndpoints";

        /// <summary>Result sets of SQLSecurityConfig.sql, in order.</summary>
        public static readonly string[] TableNames =
        [
            InstanceTableName, SQLLoginsTableName, DatabaseObjectsTableName, AuditsTableName, LinkedServerLoginsTableName, EndpointsTableName
        ];
    }
}
