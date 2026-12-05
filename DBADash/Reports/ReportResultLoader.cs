using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Linq;

namespace DBADash.Reports
{
    /// <summary>
    /// Reads a report's result sets as SqlDataAdapter.Fill does, but no more than a number of rows of each.  A report can return far more rows than an
    /// email or workbook takes, and the service shouldn't hold them all.  A result set with more is marked <see cref="ReportResult.TruncatedProperty"/>.
    /// </summary>
    public static class ReportResultLoader
    {
        public static DataSet Load(IDataReader reader, int maxRows)
        {
            var ds = new DataSet();
            var limited = new LimitedReader(reader, maxRows);
            new Adapter().Fill(ds, limited);
            // The tables are added in the order of the results that have columns, as the truncated ones were noted
            var tables = ds.Tables.Cast<DataTable>().ToList();
            foreach (var index in limited.Truncated.Where(i => i < tables.Count))
            {
                tables[index].ExtendedProperties[ReportResult.TruncatedProperty] = true;
            }
            return ds;
        }

        /// <summary>Fill from a reader, which DataAdapter only offers to a subclass</summary>
        private class Adapter : DataAdapter
        {
            public void Fill(DataSet ds, IDataReader reader) => Fill(ds, "Table", reader, 0, 0);
        }

        /// <summary>Ends each result set after the number of rows, and moves on to the next one</summary>
        private sealed class LimitedReader : DbDataReader
        {
            private readonly IDataReader reader;
            private readonly int maxRows;
            private int rows;
            /// <summary>The result sets with columns read so far, which become the data set's tables</summary>
            private int resultIndex;

            public System.Collections.Generic.List<int> Truncated { get; } = new();

            public LimitedReader(IDataReader reader, int maxRows)
            {
                this.reader = reader;
                this.maxRows = maxRows;
            }

            public override bool Read()
            {
                if (rows >= maxRows)
                {
                    // Only marked when there's another row
                    if (rows == maxRows && reader.Read())
                    {
                        Truncated.Add(resultIndex);
                        rows++;
                    }
                    return false;
                }
                if (!reader.Read()) return false;
                rows++;
                return true;
            }

            public override bool NextResult()
            {
                if (reader.FieldCount > 0) resultIndex++;
                rows = 0;
                return reader.NextResult();
            }

            public override void Close() => reader.Close();
            public override DataTable GetSchemaTable() => reader.GetSchemaTable();
            public override int Depth => reader.Depth;
            public override int FieldCount => reader.FieldCount;
            public override bool HasRows => reader is DbDataReader r ? r.HasRows : throw new NotSupportedException();
            public override bool IsClosed => reader.IsClosed;
            public override int RecordsAffected => reader.RecordsAffected;
            public override object this[int ordinal] => reader[ordinal];
            public override object this[string name] => reader[name];
            public override bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);
            public override byte GetByte(int ordinal) => reader.GetByte(ordinal);
            public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length) => reader.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
            public override char GetChar(int ordinal) => reader.GetChar(ordinal);
            public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length) => reader.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
            public override string GetDataTypeName(int ordinal) => reader.GetDataTypeName(ordinal);
            public override DateTime GetDateTime(int ordinal) => reader.GetDateTime(ordinal);
            public override decimal GetDecimal(int ordinal) => reader.GetDecimal(ordinal);
            public override double GetDouble(int ordinal) => reader.GetDouble(ordinal);
            public override IEnumerator GetEnumerator() => new DbEnumerator(this);
            public override Type GetFieldType(int ordinal) => reader.GetFieldType(ordinal);
            public override float GetFloat(int ordinal) => reader.GetFloat(ordinal);
            public override Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);
            public override short GetInt16(int ordinal) => reader.GetInt16(ordinal);
            public override int GetInt32(int ordinal) => reader.GetInt32(ordinal);
            public override long GetInt64(int ordinal) => reader.GetInt64(ordinal);
            public override string GetName(int ordinal) => reader.GetName(ordinal);
            public override int GetOrdinal(string name) => reader.GetOrdinal(name);
            public override string GetString(int ordinal) => reader.GetString(ordinal);
            public override object GetValue(int ordinal) => reader.GetValue(ordinal);
            public override int GetValues(object[] values) => reader.GetValues(values);
            public override bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);
        }
    }
}
