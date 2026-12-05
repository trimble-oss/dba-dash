using DBADash.Reports;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data;
using System.Linq;

namespace DBADash.Test
{
    /// <summary>
    /// Users' references for the security checks in number order (<see cref="NaturalStringComparer"/>), and split into a column per framework in
    /// the security report, as the app and scheduled reports show them (<see cref="SecurityReportReferences"/>).
    /// </summary>
    [TestClass]
    public class SecurityReportReferencesTests
    {
        #region Number order

        [TestMethod]
        public void NumbersInOrder()
        {
            string[] expected =
            [
                "1.2", "1.2 (Level 2)", "1.2.1", "1.9", "1.10", "2", "2.0.0.1", "10", "12345678901234567890.1",
                "A.5.2", "A.5.10", "a.5.11", "AC-2", "AC-6", "AC-6(1)", "AC-6(10)", "AC-10", "x.1"
            ];
            var shuffled = expected.OrderBy(r => r.GetHashCode() ^ 0x5bd1e995).ThenByDescending(r => r).ToArray();
            CollectionAssert.AreEqual(expected, shuffled.OrderBy(r => r, NaturalStringComparer.Instance).ToArray());
        }

        [TestMethod]
        public void LeadingZerosAndCase()
        {
            var comparer = NaturalStringComparer.Instance;
            Assert.IsTrue(comparer.Compare("1.02", "1.10") < 0, "02 is 2");
            Assert.IsTrue(comparer.Compare("1.2", "1.02") < 0, "Equal values - the one without the zero first");
            Assert.AreNotEqual(0, comparer.Compare("1.2", "1.02"), "Only equal when the same");
            Assert.IsTrue(comparer.Compare("ac-2", "AC-10") < 0, "Case doesn't change the order");
            Assert.AreEqual(0, comparer.Compare("AC-2", "AC-2"));
            Assert.IsTrue(comparer.Compare(null, "1") < 0);
            Assert.IsTrue(comparer.Compare("1", "") > 0);
        }

        [TestMethod]
        public void Combine()
        {
            Assert.AreEqual("Local-7; CIS v8: 2; CIS v10: 1.2, 1.10; Policy: SEC-12",
                SecurityReportReferences.Combine([("Policy", "SEC-12"), ("CIS v10", "1.10"), ("", "Local-7"), ("CIS v10", "1.2"), ("CIS v8", "2")]),
                "Without a framework first, then the frameworks - each in number order");
            Assert.IsNull(SecurityReportReferences.Combine([]));
            Assert.AreEqual("1.2, 1.10", SecurityReportReferences.Join(["1.10", "1.2", "1.2"]), "Once each");
        }

        [TestMethod]
        public void SetReferenceList()
        {
            var checks = Table("Checks", "CheckID", "CheckName");
            checks.Rows.Add(1, "One");
            checks.Rows.Add(2, "Two");
            var refs = References((1, "CIS", "1.10"), (1, "CIS", "1.2"));
            SecurityReportReferences.SetReferenceList(checks, refs);
            Assert.AreEqual("CIS: 1.2, 1.10", checks.Rows[0]["ReferenceList"]);
            Assert.AreEqual(DBNull.Value, checks.Rows[1]["ReferenceList"]);
        }

        #endregion Number order

        #region Report

        /// <summary>The report's result sets, with the columns that matter: instances, checks, results, findings and references (one row each)</summary>
        private static DataSet Report(params (int CheckID, string Framework, string Reference)[] references)
        {
            var ds = new DataSet();
            ds.Tables.Add(Table("Instances", "InstanceID"));
            var checks = Table("Checks", "CheckID", "CheckName", "ReferenceList", "Notes");
            var results = Table("Results", "InstanceID", "CheckID", "ReferenceList", "Notes");
            foreach (var checkID in new[] { 1, 2, 3 })
            {
                checks.Rows.Add(checkID, $"Check {checkID}", null, null);
                results.Rows.Add(10, checkID, null, null);
                results.Rows.Add(11, checkID, null, null);
            }
            ds.Tables.Add(checks);
            ds.Tables.Add(results);
            ds.Tables.Add(Table("Findings", "CheckID"));
            ds.Tables.Add(References(references));
            return ds;
        }

        private static DataTable References(params (int CheckID, string Framework, string Reference)[] references)
        {
            var refs = Table("References", "CheckID", "Framework", "Reference");
            foreach (var (checkID, framework, reference) in references)
            {
                refs.Rows.Add(checkID, framework, reference);
            }
            return refs;
        }

        private static DataTable Table(string name, params string[] columns)
        {
            var table = new DataTable(name);
            foreach (var column in columns)
            {
                table.Columns.Add(column, column.EndsWith("ID") ? typeof(int) : typeof(string));
            }
            return table;
        }

        private static string[] ColumnNames(DataTable table) => table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray();

        [TestMethod]
        public void ColumnPerFrameworkInPlaceOfReferences()
        {
            var ds = Report((1, "Policy", "SEC-12"), (1, "CIS", "3.7"), (3, "CIS", "1.1"), (1, "CIS", "3.6"));
            SecurityReportReferences.SplitByFramework(ds);

            Assert.AreEqual(4, ds.Tables.Count, "The references result set is removed");
            const string removed = "In place of ReferenceList, which is removed as no reference is without a framework";
            CollectionAssert.AreEqual(new[] { "CheckID", "CheckName", "Framework: CIS", "Framework: Policy", "Notes" }, ColumnNames(ds.Tables[1]), removed);
            CollectionAssert.AreEqual(new[] { "InstanceID", "CheckID", "Framework: CIS", "Framework: Policy", "Notes" }, ColumnNames(ds.Tables[2]), removed);
            foreach (var table in new[] { ds.Tables[1], ds.Tables[2] })
            {
                Assert.AreEqual("CIS", table.Columns["Framework: CIS"]!.Caption, "Headed with the framework");
                var check1 = table.Rows.Cast<DataRow>().First(r => (int)r["CheckID"] == 1);
                Assert.AreEqual("3.6, 3.7", check1["Framework: CIS"], "In number order");
                Assert.AreEqual("SEC-12", check1["Framework: Policy"]);
                var check2 = table.Rows.Cast<DataRow>().First(r => (int)r["CheckID"] == 2);
                Assert.AreEqual(DBNull.Value, check2["Framework: CIS"], "No references");
            }
            Assert.AreEqual("1.1", ds.Tables[2].Rows.Cast<DataRow>().Last(r => (int)r["CheckID"] == 3)["Framework: CIS"], "Every instance's row");
        }

        [TestMethod]
        public void FrameworksInNumberOrder()
        {
            var ds = Report((1, "CIS v10", "1"), (1, "CIS v8", "1"));
            SecurityReportReferences.SplitByFramework(ds);
            CollectionAssert.AreEqual(new[] { "CheckID", "CheckName", "Framework: CIS v8", "Framework: CIS v10", "Notes" }, ColumnNames(ds.Tables[1]));
        }

        [TestMethod]
        public void ReferencesWithoutAFrameworkKeepTheReferencesColumn()
        {
            var ds = Report((1, "", "Local-7"), (2, "CIS", "2.1"));
            SecurityReportReferences.SplitByFramework(ds);
            var checks = ds.Tables[1];
            CollectionAssert.AreEqual(new[] { "CheckID", "CheckName", "ReferenceList", "Framework: CIS", "Notes" }, ColumnNames(checks));
            Assert.AreEqual("Local-7", checks.Rows[0]["ReferenceList"], "Only those without a framework");
            Assert.AreEqual(DBNull.Value, checks.Rows[1]["ReferenceList"]);
            Assert.AreEqual("2.1", checks.Rows[1]["Framework: CIS"]);
        }

        [TestMethod]
        public void NoFrameworksKeepsTheReferencesColumn()
        {
            var ds = Report((1, "", "Local-10"), (1, "", "Local-9"));
            SecurityReportReferences.SplitByFramework(ds);
            Assert.AreEqual(4, ds.Tables.Count);
            CollectionAssert.AreEqual(new[] { "CheckID", "CheckName", "ReferenceList", "Notes" }, ColumnNames(ds.Tables[1]));
            Assert.AreEqual("Local-9, Local-10", ds.Tables[1].Rows[0]["ReferenceList"]);

            ds = Report();
            SecurityReportReferences.SplitByFramework(ds);
            CollectionAssert.Contains(ColumnNames(ds.Tables[1]), "ReferenceList", "Kept with no references, so it's clear where they'd go");
        }

        /// <summary>A report without the references result set - left as it is</summary>
        [TestMethod]
        public void NoReferencesResultSet()
        {
            var ds = Report();
            ds.Tables.RemoveAt(SecurityReportReferences.ReferencesTableIndex);
            SecurityReportReferences.SplitByFramework(ds);
            Assert.AreEqual(4, ds.Tables.Count);
            CollectionAssert.Contains(ColumnNames(ds.Tables[1]), "ReferenceList");
        }

        [TestMethod]
        public void AppliesToTheSecurityReportOnly()
        {
            Assert.IsTrue(SecurityReportReferences.AppliesTo("dbo", "SecurityCheckReport_Get"));
            Assert.IsTrue(SecurityReportReferences.AppliesTo("DBO", "securitycheckreport_get"));
            Assert.IsFalse(SecurityReportReferences.AppliesTo("dbo", "BackupReport_Get"));
        }

        #endregion Report
    }
}
