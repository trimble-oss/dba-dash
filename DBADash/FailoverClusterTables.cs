namespace DBADash
{
    /// <summary>
    /// DataSet table names for the FailoverCluster collection, in the order SQLFailoverCluster.sql returns them.
    /// DBImporter keys off these, so they are also the wire contract.
    ///
    /// <para>The tables are sent to dbo.FailoverCluster_Upd together as table-valued parameters, which bind by
    /// ordinal rather than by name - a column added to the collection query must be added in the same position
    /// in the matching CREATE TYPE.</para>
    /// </summary>
    public static class FailoverClusterTables
    {
        /// <summary>One row: the node the instance is running on, when it started and its cluster properties.</summary>
        public const string ClusterTableName = "FailoverCluster";

        public const string NodesTableName = "FailoverClusterNodes";

        public const string DisksTableName = "FailoverClusterDisks";

        /// <summary>Result sets of SQLFailoverCluster.sql, in order.</summary>
        public static readonly string[] TableNames = [ClusterTableName, NodesTableName, DisksTableName];
    }
}
