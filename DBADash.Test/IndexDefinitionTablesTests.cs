using DBADash;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;

namespace DBADash.Test
{
    [TestClass]
    public class IndexDefinitionTablesTests
    {
        private static DataTable Indexes(params (int ObjectID, int IndexID, string Name, long Rows)[] rows)
        {
            var dt = new DataTable(IndexDefinitionTables.IndexesTableName);
            dt.Columns.Add("object_id", typeof(int));
            dt.Columns.Add("index_id", typeof(int));
            dt.Columns.Add("index_name", typeof(string));
            dt.Columns.Add("filter_definition", typeof(string));
            dt.Columns.Add("row_count", typeof(long));
            dt.Columns.Add("used_pages", typeof(long));
            foreach (var (objectID, indexID, name, count) in rows) dt.Rows.Add(objectID, indexID, name, DBNull.Value, count, count / 10);
            return dt;
        }

        private static DataTable Columns(params (int ObjectID, int IndexID, int ColumnID, string Name)[] rows)
        {
            var dt = new DataTable(IndexDefinitionTables.ColumnsTableName);
            dt.Columns.Add("object_id", typeof(int));
            dt.Columns.Add("index_id", typeof(int));
            dt.Columns.Add("index_column_id", typeof(int));
            dt.Columns.Add("column_name", typeof(string));
            foreach (var (objectID, indexID, columnID, name) in rows) dt.Rows.Add(objectID, indexID, columnID, name);
            return dt;
        }

        private static byte[] Hash(DataTable indexes, DataTable columns) => IndexDefinitionTables.DefinitionHash(indexes, columns);

        [TestMethod]
        public void Hash_IgnoresSizesAndRowOrder()
        {
            var a = Hash(Indexes((1, 1, "PK", 100), (1, 2, "IX", 100)), Columns((1, 1, 1, "id"), (1, 2, 1, "a")));
            var b = Hash(Indexes((1, 2, "IX", 5000), (1, 1, "PK", 5000)), Columns((1, 2, 1, "a"), (1, 1, 1, "id")));
            CollectionAssert.AreEqual(a, b);
        }

        [TestMethod]
        public void Hash_ChangesWithTheDefinition()
        {
            var a = Hash(Indexes((1, 2, "IX", 100)), Columns((1, 2, 1, "a")));
            CollectionAssert.AreNotEqual(a, Hash(Indexes((1, 2, "IX2", 100)), Columns((1, 2, 1, "a"))), "Renamed");
            CollectionAssert.AreNotEqual(a, Hash(Indexes((1, 2, "IX", 100)), Columns((1, 2, 1, "b"))), "Another column");
            CollectionAssert.AreNotEqual(a, Hash(Indexes((1, 2, "IX", 100), (1, 3, "IX3", 1)), Columns((1, 2, 1, "a"))), "Another index");
            // A value moved from one column to the next isn't the same row
            CollectionAssert.AreNotEqual(Hash(Indexes((1, 2, "ab", 1)), Columns()), Hash(Indexes((12, 2, "b", 1)), Columns()));
        }

        [TestMethod]
        public void Sent_IsUnchanged_OnlyForTheSameHash_WithinTheRefresh()
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var hash = new byte[] { 1, 2, 3 };
            var sent = new IndexDefinitionsSent(hash, now.AddHours(-1), now.AddHours(-1));
            Assert.IsTrue(sent.IsUnchanged(new byte[] { 1, 2, 3 }, now));
            Assert.IsFalse(sent.IsUnchanged(new byte[] { 1, 2, 4 }, now));
            Assert.IsFalse((sent with { SentUtc = now.AddMinutes(-IndexDefinitionTables.RefreshMinutes - 1) }).IsUnchanged(hash, now), "Sent again after a day");
            Assert.IsFalse(new IndexDefinitionsSent(null, null, now).IsUnchanged(hash, now), "Never sent");
        }
    }
}
