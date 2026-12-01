using DBADashGUI.QueryPlans;
using DBADashGUI.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>
    /// The plan the SSMS extension hands over with its query window's connection, for the Tables tab to script tables
    /// with.  Written here as VisualizerLauncher.OpenPlan(planXml, connection, title) writes it - the extension is net472
    /// and can't be referenced - so a change to either side's format fails here.  What the two request files share is
    /// covered by <see cref="LivePlanRequestFileTests"/>.
    /// </summary>
    [TestClass]
    public class PlanRequestFileTests
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest");
        private static readonly byte[] FileEntropy = Encoding.UTF8.GetBytes("DBADash.PlanRequest.File");

        private const string SqlLogin = "Data Source=sql01;Integrated Security=False;User ID=app;Encrypt=True";

        private const string Plan = """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564"><BatchSequence /></ShowPlanXML>""";

        private static string Compress(string text)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                gzip.Write(bytes, 0, bytes.Length);
            }

            return Convert.ToBase64String(buffer.ToArray());
        }

        private static string Write(string password = "s3cret!", string plan = Plan, int version = 1, byte[] fileEntropy = null,
            string connectionString = SqlLogin)
        {
            var root = new XElement("DBADashPlan",
                new XAttribute("Version", version),
                new XElement("ConnectionString", connectionString));
            if (password != null)
            {
                root.Add(new XElement("Password",
                    Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser))));
            }
            root.Add(new XElement("Title", "SQLQuery1.sql"));
            root.Add(new XElement("Plan", Compress(plan)));

            var path = Path.Combine(Path.GetTempPath(), "ssms_" + Path.GetFileNameWithoutExtension(Path.GetRandomFileName()) + PlanRequestFile.Extension);
            using var xml = new MemoryStream();
            new XDocument(root).Save(xml);
            File.WriteAllBytes(path, ProtectedData.Protect(xml.ToArray(), fileEntropy ?? FileEntropy, DataProtectionScope.CurrentUser));
            return path;
        }

        [TestMethod]
        public void ReadAndDelete_ReadsThePlanAndConnection()
        {
            var path = Write();

            var request = PlanRequestFile.ReadAndDelete(path);

            Assert.AreEqual(SqlLogin, request.ConnectionString);
            Assert.AreEqual("s3cret!", new NetworkCredential(string.Empty, request.Password).Password);
            Assert.AreEqual(Plan, request.PlanXml);
            Assert.AreEqual("SQLQuery1.sql", request.Title);
            Assert.IsFalse(File.Exists(path));
        }

        [TestMethod]
        public void ReadAndDelete_ALargePlan()
        {
            // Bigger than a live plan request may be - the plan is the bulk of this file.
            var plan = "<ShowPlanXML>" + new string('x', 5 * 1024 * 1024) + "</ShowPlanXML>";

            Assert.AreEqual(plan, PlanRequestFile.ReadAndDelete(Write(plan: plan, password: null)).PlanXml);
        }

        [TestMethod]
        public void ReadAndDelete_RefusesALivePlanRequestsProtection()
        {
            var path = Write(fileEntropy: Encoding.UTF8.GetBytes("DBADash.LivePlanRequest.File"));

            Assert.ThrowsExactly<InvalidDataException>(() => PlanRequestFile.ReadAndDelete(path));
            Assert.IsFalse(File.Exists(path));
        }

        [TestMethod]
        public void ReadAndDelete_RefusesAnotherVersion()
        {
            Assert.ThrowsExactly<InvalidDataException>(() => PlanRequestFile.ReadAndDelete(Write(version: 2)));
        }

        [TestMethod]
        public void ReadAndDelete_RefusesAnOldRequest()
        {
            var path = Write();
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

            Assert.ThrowsExactly<InvalidOperationException>(() => PlanRequestFile.ReadAndDelete(path));
            Assert.IsFalse(File.Exists(path));
        }

        [TestMethod]
        public void IsRequestFile_ByExtension_AndNotOfferedToOpen()
        {
            Assert.IsTrue(PlanRequestFile.IsRequestFile(@"C:\Temp\ssms_abc.dbadashplan"));
            Assert.IsFalse(PlanRequestFile.IsRequestFile(@"C:\Temp\ssms_abc.dbadashlive"));
            Assert.IsFalse(ViewerApp.CanOpen(@"C:\Temp\ssms_abc.dbadashplan"), "Not offered for drag and drop or the Open dialog.");
        }

        [TestMethod]
        public void ScriptSource_RefusesEntraAuthentication()
        {
            var request = PlanRequestFile.ReadAndDelete(Write(password: null,
                connectionString: "Data Source=sql01;Authentication=ActiveDirectoryInteractive;User ID=someone@example.com"));

            Assert.ThrowsExactly<InvalidOperationException>(() => DirectObjectScriptSource.From(request));
        }

        [TestMethod]
        public void ScriptSource_ForAWindowsLogin()
        {
            var source = DirectObjectScriptSource.From(PlanRequestFile.ReadAndDelete(Write(password: null,
                connectionString: "Data Source=sql01;Integrated Security=True")));

            Assert.AreEqual("sql01", source.Server);
            Assert.IsTrue(source.CanScriptFromInstance);
        }
    }

    [TestClass]
    public class TableScriptIndexTests
    {
        private const string Script = "CREATE TABLE [dbo].[Posts](\r\n" +
                                      "\t[Id] [int] NOT NULL,\r\n" +
                                      " CONSTRAINT [PK_Posts] PRIMARY KEY CLUSTERED \r\n" +
                                      "(\r\n\t[Id] ASC\r\n)) ON [PRIMARY]\r\nGO\r\n" +
                                      "CREATE NONCLUSTERED INDEX [IX_Posts_Owner] ON [dbo].[Posts]\r\n" +
                                      "(\r\n\t[OwnerUserId] ASC\r\n)\r\nGO\r\n" +
                                      "CREATE NONCLUSTERED INDEX [IX_Odd]]Name] ON [dbo].[Posts]([Score])\r\nGO\r\n";

        private static string Line(string index) =>
            TableScriptIndex.Find(Script, index) is { } found ? Script.Substring(found.Offset, found.Length) : null;

        [TestMethod]
        public void FindsTheLineNamingTheIndex()
        {
            Assert.AreEqual("CREATE NONCLUSTERED INDEX [IX_Posts_Owner] ON [dbo].[Posts]", Line("IX_Posts_Owner"));
            Assert.AreEqual("CREATE NONCLUSTERED INDEX [IX_Posts_Owner] ON [dbo].[Posts]", Line("ix_posts_owner"));
        }

        [TestMethod]
        public void FindsAPrimaryKeyInsideTheTable()
        {
            Assert.AreEqual(" CONSTRAINT [PK_Posts] PRIMARY KEY CLUSTERED ", Line("PK_Posts"));
        }

        [TestMethod]
        public void FindsANameWithABracket()
        {
            Assert.AreEqual("CREATE NONCLUSTERED INDEX [IX_Odd]]Name] ON [dbo].[Posts]([Score])", Line("IX_Odd]Name"));
        }

        [TestMethod]
        public void FindsAnIndexPastACommentMarkerInAString()
        {
            const string script = "CREATE TABLE [dbo].[Posts]([Tag] varchar(9) DEFAULT ('/*'), [Note] varchar(9) DEFAULT ('--'))\r\nGO\r\n" +
                                  "/* INDEX [IX_Old] */\r\n-- INDEX [IX_Older]\r\nCREATE INDEX [IX_Tag] ON [dbo].[Posts]([Tag])\r\n";
            Assert.IsNotNull(TableScriptIndex.Find(script, "IX_Tag"));
            Assert.IsNull(TableScriptIndex.Find(script, "IX_Old"), "in a comment");
            Assert.IsNull(TableScriptIndex.Find(script, "IX_Older"), "in a comment");
        }

        [TestMethod]
        public void NothingForAnIndexNotThere_OrAPrefixOfOne()
        {
            Assert.IsNull(Line("IX_Posts"));
            Assert.IsNull(Line("Posts"));
            Assert.IsNull(TableScriptIndex.Find(null, "IX"));
        }

        private static System.Collections.Generic.IReadOnlyList<DBADash.QueryPlan.Model.PlanMissingIndex> MissingIndexes() =>
            System.Linq.Enumerable.Single(DBADash.QueryPlan.Model.PlanTables.In(DBADash.QueryPlan.PlanParser.Parse("""
                <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.564" Build="16.0.4222.2">
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementId="1" StatementText="SELECT 1" StatementType="SELECT" StatementSubTreeCost="1">
                      <QueryPlan>
                        <MissingIndexes>
                          <MissingIndexGroup Impact="40.5"><MissingIndex Database="[SO]" Schema="[dbo]" Table="[Posts]">
                            <ColumnGroup Usage="EQUALITY"><Column Name="[OwnerUserId]" ColumnId="2" /></ColumnGroup>
                            <ColumnGroup Usage="INCLUDE"><Column Name="[Score]" ColumnId="3" /></ColumnGroup>
                          </MissingIndex></MissingIndexGroup>
                          <MissingIndexGroup Impact="90"><MissingIndex Database="[SO]" Schema="[dbo]" Table="[Posts]">
                            <ColumnGroup Usage="EQUALITY"><Column Name="[Score]" ColumnId="3" /></ColumnGroup>
                          </MissingIndex></MissingIndexGroup>
                        </MissingIndexes>
                        <RelOp NodeId="0" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="1" AvgRowSize="10" EstimatedTotalSubtreeCost="1">
                          <OutputList /><IndexScan><Object Database="[SO]" Schema="[dbo]" Table="[Posts]" Index="[PK_Posts]" /></IndexScan>
                        </RelOp>
                      </QueryPlan>
                    </StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """))).MissingIndexes;

        [TestMethod]
        public void MissingIndexes_AreAppendedCommentedOut_BestFirst()
        {
            var script = TableScriptIndex.AppendMissingIndexes(Script, MissingIndexes());

            StringAssert.StartsWith(script, Script.TrimEnd());
            var section = script[(TableScriptIndex.FindMissingIndexes(script)!.Value.Offset)..];
            StringAssert.StartsWith(section, TableScriptIndex.MissingIndexesHeading + "\r\n");

            // Notes, findings and statements all in block comments: nothing in the section runs, and nothing is a -- line.
            var code = System.Text.RegularExpressions.Regex.Replace(section, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.AreEqual(string.Empty, code.Trim(), "everything in the section is in a block comment");
            Assert.IsFalse(section.Contains("\r\n--"), "block comments rather than -- lines");

            var text = section.Replace("\r\n", "\n");
            var best = text.IndexOf("1. SO.dbo.Posts: estimated to reduce this statement's cost by 90%", StringComparison.Ordinal);
            var next = text.IndexOf("2. SO.dbo.Posts: estimated to reduce this statement's cost by 40.5%", StringComparison.Ordinal);
            Assert.IsTrue(best >= 0 && next > best, "best first");
            StringAssert.Contains(text, "/*\nUSE [SO];\nCREATE NONCLUSTERED INDEX [IX_Posts_OwnerUserId]\n    ON [dbo].[Posts] ([OwnerUserId])\n    INCLUDE ([Score])\n" +
                                        "    --WITH (DATA_COMPRESSION = ?) -- NONE, ROW or PAGE\n;\n*/");
        }

        [TestMethod]
        public void MissingIndexes_ShownWithoutADefinition_AndNothingAddedWithoutAny()
        {
            var script = TableScriptIndex.AppendMissingIndexes(null, MissingIndexes());
            Assert.AreEqual(0, TableScriptIndex.FindMissingIndexes(script)!.Value.Offset);

            Assert.AreEqual(Script, TableScriptIndex.AppendMissingIndexes(Script, []));
            Assert.IsNull(TableScriptIndex.FindMissingIndexes(Script));
        }

        [TestMethod]
        public void MissingIndexSection_DoesNotHideTheTablesOwnIndexes()
        {
            var script = TableScriptIndex.AppendMissingIndexes(Script, MissingIndexes());
            var found = TableScriptIndex.Find(script, "IX_Posts_OwnerUserId");
            Assert.IsNull(found, "a commented-out suggestion isn't an index the table has");
        }
    }
}
