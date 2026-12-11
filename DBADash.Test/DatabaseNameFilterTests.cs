using DBADash;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;

namespace DBADash.Test
{
    [TestClass]
    public class DatabaseNameFilterTests
    {
        [TestMethod]
        [DataRow(null, "Sales", true)]
        [DataRow("", "Sales", true)]
        [DataRow("*", "Sales", true)]
        [DataRow("Sales", "Sales", true)]
        [DataRow("Sales", "sales", true)]
        [DataRow("Sales", "Sales2", false)]
        [DataRow("db1, db2", "db2", true)]
        [DataRow("db1, db2", "db3", false)]
        [DataRow("*,-db1", "db1", false)]
        [DataRow("*,-db1", "db2", true)]
        [DataRow("-db1", "db2", true)] // Only exclusions: everything else is included
        [DataRow("-db1", "db1", false)]
        [DataRow("Sales*", "SalesArchive", true)]
        [DataRow("Sales*", "OldSales", false)]
        [DataRow("*Sales*,-*Archive", "OldSalesArchive", false)]
        [DataRow("*Sales*,-*Archive", "OldSales", true)]
        [DataRow("*,-Archive_%", "Archive_2026", false)] // % is a wildcard too, as in the table size filter
        [DataRow("*,-Archive_%", "Archive", true)]
        [DataRow("Sales%", "SalesArchive", true)]
        [DataRow("db_1", "dbx1", false)] // _ is a character, not a LIKE wildcard
        [DataRow("db.1", "dbx1", false)] // Nor . a regex one
        [DataRow(" , - ", "db1", true)] // Blanks are ignored
        public void IsMatch(string? filter, string database, bool expected) =>
            Assert.AreEqual(expected, DatabaseNameFilter.Parse(filter).IsMatch(database));

        [TestMethod]
        [DataRow(null, true)]
        [DataRow("*", true)]
        [DataRow("db1,*", true)]
        [DataRow("%", true)]
        [DataRow("db1", false)]
        [DataRow("*,-db1", false)]
        public void IsAll(string? filter, bool expected) =>
            Assert.AreEqual(expected, DatabaseNameFilter.Parse(filter).IsAll);

        [TestMethod]
        public void ApplyFilter_RemovesSuggestionsAndTheirQueries()
        {
            var stats = new DataTable();
            stats.Columns.Add(MissingIndexTables.DatabaseNameColumn, typeof(string));
            stats.Columns.Add(MissingIndexTables.IndexHandleColumn, typeof(int));
            stats.Rows.Add("Keep", 1);
            stats.Rows.Add("Drop", 2);
            var queries = new DataTable();
            queries.Columns.Add(MissingIndexTables.IndexHandleColumn, typeof(int));
            queries.Rows.Add(1);
            queries.Rows.Add(2);
            queries.Rows.Add(2);

            MissingIndexTables.ApplyFilter(stats, queries, DatabaseNameFilter.Parse("*,-Drop"));

            Assert.AreEqual(1, stats.Rows.Count);
            Assert.AreEqual("Keep", stats.Rows[0][0]);
            Assert.AreEqual(1, queries.Rows.Count);
            Assert.AreEqual(1, queries.Rows[0][0]);
        }
    }
}
