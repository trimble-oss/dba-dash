using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    [TestClass]
    public class IndexUsageTablesTests
    {
        private static readonly DateTime Collected = new(2026, 11, 2, 10, 0, 0);

        private static (DataTable Collection, DataTable Databases, DataTable Usage) Tables()
        {
            var collection = new DataTable(IndexUsageTables.CollectionTableName);
            collection.Columns.Add("collected_local", typeof(DateTime));
            collection.Columns.Add("utc_offset", typeof(int));
            collection.Columns.Add("sqlserver_start_time", typeof(DateTime));
            collection.Columns.Add("since_local", typeof(DateTime));
            collection.Rows.Add(Collected, 0, Collected.AddDays(-10), DBNull.Value);

            var databases = new DataTable(IndexUsageTables.DatabasesTableName);
            databases.Columns.Add("database_name", typeof(string));
            databases.Columns.Add("create_date", typeof(DateTime));
            databases.Columns.Add("all_rows", typeof(bool));
            foreach (var db in new[] { "A", "B", "Excluded" })
            {
                databases.Rows.Add(db, Collected.AddYears(-1), true);
            }

            var usage = new DataTable(IndexUsageTables.UsageTableName);
            usage.Columns.Add("database_name", typeof(string));
            usage.Columns.Add("object_id", typeof(int));
            usage.Columns.Add("index_id", typeof(int));
            foreach (var c in new[] { "user_seeks", "user_scans", "user_lookups", "user_updates" }) usage.Columns.Add(c, typeof(long));
            foreach (var c in new[] { "last_user_seek", "last_user_scan", "last_user_lookup", "last_user_update" }) usage.Columns.Add(c, typeof(DateTime));
            // A: read recently, read long ago, written recently.  B (new to the previous collection): used long ago.
            usage.Rows.Add("A", 1, 1, 5L, 0L, 0L, 0L, Collected.AddMinutes(-10), DBNull.Value, DBNull.Value, DBNull.Value);
            usage.Rows.Add("A", 1, 2, 5L, 0L, 0L, 0L, Collected.AddDays(-2), DBNull.Value, DBNull.Value, DBNull.Value);
            usage.Rows.Add("A", 1, 3, 0L, 0L, 0L, 9L, DBNull.Value, DBNull.Value, DBNull.Value, Collected.AddMinutes(-5));
            usage.Rows.Add("B", 1, 1, 5L, 0L, 0L, 0L, Collected.AddDays(-2), DBNull.Value, DBNull.Value, DBNull.Value);
            usage.Rows.Add("Excluded", 1, 1, 5L, 0L, 0L, 0L, Collected.AddMinutes(-1), DBNull.Value, DBNull.Value, DBNull.Value);
            return (collection, databases, usage);
        }

        private static List<string> Rows(DataTable usage) =>
            usage.Rows.Cast<DataRow>().Select(r => $"{r["database_name"]}.{r["index_id"]}").ToList();

        [TestMethod]
        public void Apply_WithNoPrevious_SendsEveryRowOfTheDatabasesIncluded()
        {
            var (collection, databases, usage) = Tables();
            var sent = IndexUsageTables.Apply(collection, databases, usage, DatabaseNameFilter.Parse("*,-Excluded"), null);

            CollectionAssert.AreEquivalent(new[] { "A.1", "A.2", "A.3", "B.1" }, Rows(usage));
            Assert.IsTrue(databases.Rows.Cast<DataRow>().All(r => (bool)r["all_rows"]));
            Assert.AreEqual(DBNull.Value, collection.Rows[0]["since_local"]);
            CollectionAssert.AreEquivalent(new[] { "A", "B" }, sent.Databases.ToList());
            Assert.AreEqual(Collected - IndexUsageTables.ChangedSinceMargin, sent.SinceLocal);
            Assert.AreEqual(Collected, sent.FullSentLocal, "A full send");
        }

        [TestMethod]
        public void Apply_SendsOnlyRowsUsedSinceThePrevious_ButAllOfANewDatabase()
        {
            var (collection, databases, usage) = Tables();
            var fullSent = Collected.AddHours(-5);
            var previous = new IndexUsageSent(Collected.AddHours(-1), new HashSet<string> { "A" }, fullSent);
            var sent = IndexUsageTables.Apply(collection, databases, usage, DatabaseNameFilter.Parse("*,-Excluded"), previous);

            CollectionAssert.AreEquivalent(new[] { "A.1", "A.3", "B.1" }, Rows(usage), "A.2 wasn't used since; B wasn't sent before");
            Assert.IsFalse((bool)databases.Rows.Cast<DataRow>().Single(r => (string)r["database_name"] == "A")["all_rows"]);
            Assert.IsTrue((bool)databases.Rows.Cast<DataRow>().Single(r => (string)r["database_name"] == "B")["all_rows"]);
            Assert.AreEqual(previous.SinceLocal, collection.Rows[0]["since_local"]);
            Assert.AreEqual(fullSent, sent.FullSentLocal, "Not a full send: the last one is carried on");
        }

        [TestMethod]
        public void Apply_SendsEveryRowOnceADay()
        {
            var (collection, databases, usage) = Tables();
            var previous = new IndexUsageSent(Collected.AddHours(-1), new HashSet<string> { "A", "B" }, Collected - IndexUsageTables.FullSendInterval);
            var sent = IndexUsageTables.Apply(collection, databases, usage, DatabaseNameFilter.Parse("*,-Excluded"), previous);

            CollectionAssert.AreEquivalent(new[] { "A.1", "A.2", "A.3", "B.1" }, Rows(usage), "A.2 too, though not used since - its use in a collection that was lost is caught up");
            Assert.IsTrue(databases.Rows.Cast<DataRow>().All(r => (bool)r["all_rows"]));
            Assert.AreEqual(DBNull.Value, collection.Rows[0]["since_local"]);
            Assert.AreEqual(Collected, sent.FullSentLocal);
            Assert.AreEqual(Collected - IndexUsageTables.ChangedSinceMargin, sent.SinceLocal);
        }

        [TestMethod]
        public void Apply_OnADailySchedule_SendsEveryRowEachTime_EvenARunThatComesEarly()
        {
            var (collection, databases, usage) = Tables();
            var previousRun = Collected.AddDays(-1).AddMinutes(2);
            var previous = new IndexUsageSent(previousRun - IndexUsageTables.ChangedSinceMargin, new HashSet<string> { "A", "B" }, previousRun);
            var sent = IndexUsageTables.Apply(collection, databases, usage, DatabaseNameFilter.Parse("*,-Excluded"), previous);

            CollectionAssert.AreEquivalent(new[] { "A.1", "A.2", "A.3", "B.1" }, Rows(usage));
            Assert.AreEqual(Collected, sent.FullSentLocal);
        }

        [TestMethod]
        public void Apply_SendsEveryRowWhenTheInstanceClockIsWellBeforeTheLastFullSend()
        {
            var (collection, databases, usage) = Tables();
            var previous = new IndexUsageSent(Collected.AddHours(5), new HashSet<string> { "A", "B" }, Collected.AddHours(5));
            IndexUsageTables.Apply(collection, databases, usage, DatabaseNameFilter.Parse("*,-Excluded"), previous);

            CollectionAssert.AreEquivalent(new[] { "A.1", "A.2", "A.3", "B.1" }, Rows(usage));
        }
    }
}
