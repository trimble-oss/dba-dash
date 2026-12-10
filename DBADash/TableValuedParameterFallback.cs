using Microsoft.Data.SqlClient;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;

namespace DBADash
{
    /// <summary>
    /// Lets a table-valued parameter that is missing columns its table type has gained still be imported - the type's extra columns sent
    /// as NULL.  A table type binds by column position, so a table with fewer columns than the type is refused outright (error 500).  That
    /// happens whenever the repository is newer than the service importing into it: a local service that hasn't been upgraded yet, after
    /// another service upgraded the repository.  The import would otherwise fail on every run until the service is upgraded.
    ///
    /// <para>Only tried once the import has been refused, so an import whose tables fit costs nothing extra.  Then the procedure's table
    /// types are read from the repository, and every table that is short of its type is sent again as a copy with the missing columns
    /// added - the table itself isn't changed, as one DataSet is imported into each destination in parallel and they can be on different
    /// versions.</para>
    ///
    /// <para>Columns are matched by name, so a column added anywhere in the type is filled in, not only one added at the end.  A table is
    /// left as it is, and the import fails as before, if any of its columns isn't in the type (the names don't line up, so the type's
    /// columns can't be placed), or if a column it is missing doesn't allow NULL or has a type that can't be sent as NULL here.  A table
    /// with more columns than its type (a repository older than the service) isn't handled either: dropping columns would lose data.</para>
    ///
    /// <para>So that this keeps working, a column added to a table type that the importer sends must allow NULL, and the procedure must
    /// treat NULL as "not collected" (an older service didn't collect it).  UpgradeDS is still needed where an older service's table needs
    /// more than NULLs to fit: a column renamed or retyped, or a value that should be filled in.</para>
    /// </summary>
    public static class TableValuedParameterFallback
    {
        /// <summary>Trying to pass a table-valued parameter with %d column(s) where the corresponding user-defined table type requires %d column(s).</summary>
        public const int ColumnCountMismatchError = 500;

        /// <summary>The parameters a warning has been logged for, so a service that's behind the repository warns once rather than every import.</summary>
        private static readonly ConcurrentDictionary<string, byte> Warned = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// <see cref="SqlCommand.ExecuteNonQueryAsync()"/>, sending again with the missing columns added if a table-valued parameter is refused
        /// for having fewer columns than its type.  The command's connection must be open.
        /// </summary>
        public static async Task<int> ExecuteNonQueryWithTvpFallbackAsync(this SqlCommand cmd)
        {
            try
            {
                return await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (ex.Number == ColumnCountMismatchError)
            {
                if (!await TryAddMissingColumnsAsync(cmd))
                {
                    throw;
                }
            }
            return await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>A column of a table type, as read from the repository.</summary>
        internal sealed record TypeColumn(string Name, string SystemTypeName, bool IsNullable);

        /// <summary>
        /// Replaces the value of each table-valued parameter that is short of its type's columns with a copy that has them.  False if none
        /// could be, so the original error stands.
        /// </summary>
        private static async Task<bool> TryAddMissingColumnsAsync(SqlCommand cmd)
        {
            var tableParams = cmd.Parameters.Cast<SqlParameter>().Where(p => p.Value is DataTable).ToList();
            if (tableParams.Count == 0 || cmd.CommandType != CommandType.StoredProcedure) return false;

            var types = await GetParameterTypesAsync(cmd);
            var replaced = false;
            foreach (var p in tableParams)
            {
                if (!types.TryGetValue(NormalizeParameterName(p.ParameterName), out var typeColumns)) continue;
                var dt = (DataTable)p.Value;
                if (dt.Columns.Count >= typeColumns.Count) continue;
                var fitted = AddMissingColumns(dt, typeColumns, out var added);
                var firstTime = Warned.TryAdd($"{cmd.Connection.DataSource}|{cmd.Connection.Database}|{cmd.CommandText}|{p.ParameterName}", 0);
                if (fitted == null)
                {
                    if (firstTime)
                    {
                        Log.Warning("{Procedure} parameter {Parameter} has {Count} columns but its table type has {TypeCount}, and the missing columns can't be sent as NULL.  Upgrade this service to match the repository.",
                            cmd.CommandText, p.ParameterName, dt.Columns.Count, typeColumns.Count);
                    }
                    continue;
                }
                p.Value = fitted;
                replaced = true;
                if (firstTime)
                {
                    Log.Warning("The repository is newer than this service: {Procedure} parameter {Parameter} is sent with {Columns} as NULL.  Upgrade this service to collect them.",
                        cmd.CommandText, p.ParameterName, string.Join(", ", added));
                }
            }
            return replaced;
        }

        private static string NormalizeParameterName(string name) => name.StartsWith('@') ? name : "@" + name;

        /// <summary>The columns of the table type of each table-valued parameter of the command's procedure, by parameter name (with the @).</summary>
        private static async Task<Dictionary<string, List<TypeColumn>>> GetParameterTypesAsync(SqlCommand cmd)
        {
            const string sql = """
                               SELECT P.name AS ParameterName,
                                      C.name AS ColumnName,
                                      TYPE_NAME(C.system_type_id) AS SystemTypeName,
                                      C.is_nullable
                               FROM sys.parameters P
                               JOIN sys.table_types TT ON TT.user_type_id = P.user_type_id
                               JOIN sys.columns C ON C.object_id = TT.type_table_object_id
                               WHERE P.object_id = OBJECT_ID(@Procedure)
                               ORDER BY P.parameter_id, C.column_id
                               """;
            var result = new Dictionary<string, List<TypeColumn>>(StringComparer.OrdinalIgnoreCase);
            await using var metaCmd = new SqlCommand(sql, cmd.Connection, cmd.Transaction) { CommandTimeout = cmd.CommandTimeout };
            metaCmd.Parameters.AddWithValue("Procedure", cmd.CommandText);
            await using var rdr = await metaCmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                var paramName = rdr.GetString(0);
                if (!result.TryGetValue(paramName, out var columns))
                {
                    columns = new List<TypeColumn>();
                    result.Add(paramName, columns);
                }
                columns.Add(new TypeColumn(rdr.GetString(1), rdr.IsDBNull(2) ? null : rdr.GetString(2), rdr.GetBoolean(3)));
            }
            return result;
        }

        /// <summary>
        /// A copy of the table with the type's columns, in the type's order: its own columns matched by name, the others added empty.  Null if
        /// a column of the table isn't in the type, or a missing one can't be sent as NULL.
        /// </summary>
        internal static DataTable AddMissingColumns(DataTable dt, IReadOnlyList<TypeColumn> typeColumns, out List<string> added)
        {
            added = new List<string>();
            var typeNames = new HashSet<string>(typeColumns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            if (dt.Columns.Cast<DataColumn>().Any(c => !typeNames.Contains(c.ColumnName))) return null;

            var missing = typeColumns.Where(c => !dt.Columns.Contains(c.Name)).ToList();
            var newColumns = new List<(string Name, Type ClrType)>();
            foreach (var column in missing)
            {
                var clrType = GetClrType(column.SystemTypeName);
                if (!column.IsNullable || clrType == null) return null;
                newColumns.Add((column.Name, clrType));
            }

            var copy = dt.Copy();
            foreach (var (name, clrType) in newColumns)
            {
                copy.Columns.Add(name, clrType);
                added.Add(name);
            }
            for (var i = 0; i < typeColumns.Count; i++)
            {
                copy.Columns[typeColumns[i].Name]!.SetOrdinal(i);
            }
            return copy;
        }

        /// <summary>
        /// The .NET type to send a NULL column of the given system type as.  It decides the type the parameter is sent with, which the server
        /// has to be able to convert implicitly, so string isn't good enough for everything (there's no implicit conversion to varbinary).
        /// Null for a type that isn't sent here.
        /// </summary>
        internal static Type GetClrType(string systemTypeName) => systemTypeName?.ToLowerInvariant() switch
        {
            "bit" => typeof(bool),
            "tinyint" => typeof(byte),
            "smallint" => typeof(short),
            "int" => typeof(int),
            "bigint" => typeof(long),
            "decimal" or "numeric" or "money" or "smallmoney" => typeof(decimal),
            "float" => typeof(double),
            "real" => typeof(float),
            "date" or "datetime" or "datetime2" or "smalldatetime" => typeof(DateTime),
            "datetimeoffset" => typeof(DateTimeOffset),
            "time" => typeof(TimeSpan),
            "uniqueidentifier" => typeof(Guid),
            "binary" or "varbinary" or "image" => typeof(byte[]),
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "xml" or "sysname" => typeof(string),
            _ => null
        };
    }
}
