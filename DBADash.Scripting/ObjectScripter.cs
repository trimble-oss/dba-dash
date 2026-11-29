using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.Smo;
using System;
using System.Collections.Specialized;
using System.Text;

namespace DBADash.Scripting
{
    /// <summary>The definition of a table, view or function, as <see cref="ObjectScripter"/> scripted it.</summary>
    public sealed class ObjectScript
    {
        public required string Database { get; init; }

        public required string Schema { get; init; }

        public required string Name { get; init; }

        /// <summary>Table, View or Function.</summary>
        public required string TypeDescription { get; init; }

        public required string Ddl { get; init; }
    }

    /// <summary>
    /// Scripts the definition of one table - with its indexes, constraints, triggers and statistics - or a view or
    /// function, from a connection to the instance it is on.  For the plan viewer's Tables tab, which shows the
    /// definitions of the tables a plan reads: from the DBA Dash service (ObjectScriptMessage) or over the SSMS query
    /// window's own connection.
    ///
    /// Scripted with SMO and the options schema snapshots use by default (<see cref="DefaultOptions"/>), so a definition
    /// read live looks the same as one from a snapshot and the two can be compared.  Needs VIEW DEFINITION on the object.
    /// </summary>
    public static class ObjectScripter
    {
        /// <summary>
        /// The scripting options schema snapshots use when they're not configured otherwise - SchemaSnapshotDBOptions in
        /// DBADash, which can't be referenced from here.  Keep the two the same.
        /// </summary>
        public static ScriptingOptions DefaultOptions() => new()
        {
            DriAll = true,
            Triggers = true,
            FullTextIndexes = true,
            Indexes = true,
            XmlIndexes = true,
            ExtendedProperties = true,
            Statistics = true,
            DriIncludeSystemNames = false,
            Permissions = false
        };

        /// <summary>
        /// The object's definition, or null when there is no table, view or function of that name in the database.
        /// SMO is synchronous: call it off the UI thread.  Throws when the database doesn't exist or can't be read.
        /// </summary>
        /// <param name="connection">An open connection to the instance.  Left open.</param>
        public static ObjectScript? Script(SqlConnection connection, string database, string schema, string name, ScriptingOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (string.IsNullOrWhiteSpace(database)) throw new ArgumentException("No database was given.", nameof(database));
            if (string.IsNullOrWhiteSpace(schema)) throw new ArgumentException("No schema was given.", nameof(schema));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("No object name was given.", nameof(name));

            // The names as the database holds them: SMO finds an object whatever case it is asked for in (on a case
            // insensitive collation), but then scripts it with the name it was asked for.
            if (ResolveNames(connection, database, schema, name) is not { } resolved) return null;
            (schema, name) = resolved;

            options ??= DefaultOptions();
            var server = new Server(new ServerConnection(connection));
            var db = server.Databases[database] ?? throw new InvalidOperationException($"Database {database} was not found on {connection.DataSource}, or the login can't see it.");

            var table = db.Tables[name, schema];
            if (table != null) return Result(db, table.Schema, table.Name, "Table", ScriptTable(table, options));

            var view = db.Views[name, schema];
            if (view != null)
            {
                return Result(db, view.Schema, view.Name, "View",
                    view.IsEncrypted ? "/* Encrypted View */" : ToScript(view.Script(options)));
            }

            var function = db.UserDefinedFunctions[name, schema];
            if (function != null)
            {
                return Result(db, function.Schema, function.Name, "Function",
                    function.IsEncrypted ? "/* Encrypted Function */" : ToScript(function.Script(options)));
            }

            return null;
        }

        private const string ResolveNamesSql = """
            DECLARE @DatabaseID INT = DB_ID(@Database);
            IF @DatabaseID IS NULL
                THROW 50000, 'Database not found', 1;
            DECLARE @ObjectID INT = OBJECT_ID(QUOTENAME(@Database) + '.' + QUOTENAME(@Schema) + '.' + QUOTENAME(@Name));
            SELECT OBJECT_SCHEMA_NAME(@ObjectID, @DatabaseID), OBJECT_NAME(@ObjectID, @DatabaseID)
            WHERE @ObjectID IS NOT NULL;
            """;

        /// <summary>The object's schema and name as the database holds them, or null when there is no such object.</summary>
        private static (string Schema, string Name)? ResolveNames(SqlConnection connection, string database, string schema, string name)
        {
            using var cmd = new SqlCommand(ResolveNamesSql, connection) { CommandTimeout = 60 };
            cmd.Parameters.AddWithValue("@Database", database);
            cmd.Parameters.AddWithValue("@Schema", schema);
            cmd.Parameters.AddWithValue("@Name", name);
            try
            {
                using var reader = cmd.ExecuteReader();
                return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1) ? (reader.GetString(0), reader.GetString(1)) : null;
            }
            catch (SqlException ex) when (ex.Number == 50000)
            {
                throw new InvalidOperationException($"Database {database} was not found on {connection.DataSource}, or the login can't see it.", ex);
            }
        }

        /// <summary>
        /// A table, with its triggers unless one of them is encrypted - SMO can't script an encrypted trigger, and the
        /// table isn't left unscripted for the sake of one.  The same as schema snapshots do.
        /// </summary>
        private static string ScriptTable(Table table, ScriptingOptions options)
        {
            var includeTriggers = options.Triggers;
            var hasEncryptedTriggers = false;
            if (includeTriggers)
            {
                foreach (Trigger trigger in table.Triggers)
                {
                    if (!trigger.IsEncrypted) continue;
                    hasEncryptedTriggers = true;
                    break;
                }
            }

            try
            {
                if (hasEncryptedTriggers) options.Triggers = false;
                var ddl = ToScript(table.Script(options));
                return hasEncryptedTriggers ? ddl + Environment.NewLine + "/* Encrypted Triggers */" : ddl;
            }
            finally
            {
                options.Triggers = includeTriggers;
            }
        }

        private static ObjectScript Result(Database db, string schema, string name, string type, string ddl) => new()
        {
            Database = db.Name,
            Schema = schema,
            Name = name,
            TypeDescription = type,
            Ddl = ddl
        };

        /// <summary>Each batch followed by GO, as schema snapshots store them.</summary>
        public static string ToScript(StringCollection batches)
        {
            var text = new StringBuilder();
            foreach (var batch in batches)
            {
                text.AppendLine(batch);
                text.AppendLine("GO");
            }

            return text.ToString();
        }
    }
}
