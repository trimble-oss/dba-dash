using DBADash.Deadlock;
using DBADash.Deadlock.Layout;
using DBADash.QueryPlan;
using DBADash.QueryPlan.Layout;
using DBADash.QueryPlan.Model;
using DBADashWeb.Components;
using DBADashWeb.Reports;
using DBADashWeb.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Data;
using System.Text;
using System.Xml.Linq;

namespace DBADashWeb.Test;

/// <summary>The plan and deadlock viewers, without a page</summary>
[TestClass]
public class ViewerTests
{
    private static PlanView OpenPlan(string name) => new(PlanParser.Parse(PlanData.Plan(name)).PrimaryStatement!);

    private static DeadlockView OpenDeadlock(string name, DeadlockLayoutStyle style = DeadlockLayoutStyle.Ring) => new(DeadlockParser.Parse(PlanData.Graph(name))[0], style);

    /// <summary>Every place on a graph, near enough</summary>
    private static IEnumerable<(double X, double Y)> Places(GraphImage image)
    {
        for (double y = 5; y < image.Height; y += 10)
        {
            for (double x = 5; x < image.Width; x += 10) yield return (x, y);
        }
    }

    private static (double X, double Y) Find(PlanView view, int nodeID)
    {
        var at = view.Select(nodeID)!;
        view.Move("Escape");
        return (at[0], at[1]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Drawings_AreSvgWithTextAndIcons(bool dark)
    {
        using var plan = OpenPlan("AccessHashJoin");
        using var deadlock = OpenDeadlock("SharedLockDeadlock");
        foreach (var image in new[] { plan.Draw(dark), deadlock.Draw(dark) })
        {
            var svg = XDocument.Parse(Encoding.UTF8.GetString(image.Svg)).Root!;
            Assert.AreEqual("svg", svg.Name.LocalName);
            Assert.AreEqual(image.Width.ToString(System.Globalization.CultureInfo.InvariantCulture), svg.Attribute("width")!.Value);
            Assert.IsTrue(svg.Descendants().Any(e => e.Name.LocalName == "text"));
            Assert.IsTrue(svg.Descendants().Count(e => e.Name.LocalName == "path") > 5);
            Assert.IsFalse(svg.Descendants().Any(e => e.Name.LocalName is "script" or "foreignObject" or "a"));
        }
    }

    [TestMethod]
    public void Plan_HasATipAndIsSelectedWhereTheOperatorIsDrawn()
    {
        using var view = OpenPlan("AccessHashJoin");
        var image = view.Draw(false);
        foreach (var op in view.Statement.Operators)
        {
            var (x, y) = Find(view, op.NodeId);
            Assert.IsTrue(x > 0 && x < image.Width && y > 0 && y < image.Height, op.DisplayName);
            var tip = view.Tip(x, y)!;
            StringAssert.Contains(tip.Title, op.DisplayName);
            Assert.IsTrue(tip.Rows.Count > 0);
            Assert.IsTrue(tip.Bounds![0] <= x && tip.Bounds[2] >= x && tip.Bounds[1] <= y && tip.Bounds[3] >= y);
            view.Click(x, y);
            Assert.AreSame(op, view.Selected);
            Assert.IsTrue(view.Properties().Count > 0);
            Assert.IsNotNull(view.Description);
        }
        Assert.IsNull(view.Tip(-50, -50));
        view.Click(-50, -50);
        Assert.IsNull(view.Selected);
        Assert.IsTrue(view.Properties().Count > 0, "The statement's");
    }

    [TestMethod]
    public void Plan_IsNotDrawnWithWhatIsPointedAt()
    {
        using var view = OpenPlan("AccessHashJoin");
        // Each drawing has its own names for what it refers to
        string Drawing() => System.Text.RegularExpressions.Regex.Replace(Encoding.UTF8.GetString(view.Draw(false).Svg), "(?<=id=\"|#)[A-Za-z]+_[0-9a-f]+", string.Empty);
        var before = Drawing();
        var (x, y) = Find(view, view.Statement.Operators.First().NodeId);
        Assert.IsNotNull(view.Tip(x, y));
        Assert.AreEqual(before, Drawing());
        view.Click(x, y);
        Assert.AreNotEqual(before, Drawing(), "The selection is drawn");
    }

    [TestMethod]
    public void Plan_InputsCanBeHidden()
    {
        using var view = OpenPlan("AccessHashJoin");
        var image = view.Draw(false);
        foreach (var (x, y) in Places(image))
        {
            view.Click(x, y);
            if (view.HasCollapsed) break;
        }
        Assert.IsTrue(view.HasCollapsed);
        var hidden = view.Draw(false);
        Assert.IsTrue(hidden.Width < image.Width || hidden.Height < image.Height || hidden.Svg.Length < image.Svg.Length);
        view.ExpandAll();
        Assert.IsFalse(view.HasCollapsed);
        Assert.AreEqual(image.Width, view.Draw(false).Width);
    }

    [TestMethod]
    public void Plan_WidthAndSpacingLayItOutAgainAndKeepTheSelection()
    {
        using var view = OpenPlan("AccessHashJoin");
        var widths = new List<double>();
        view.Select(view.Statement.Operators.Last().NodeId);
        var selected = view.Selected;
        foreach (var width in PlanLayoutChoices.OperatorWidths)
        {
            var at = view.Arrange(width.Width, PlanColumnSpacing.Normal)!;
            widths.Add(view.Draw(false).Width);
            Assert.AreSame(selected, view.Selected);
            StringAssert.Contains(view.Tip(at[0], at[1])!.Title, selected!.DisplayName);
        }
        Assert.IsTrue(widths[0] < widths[3] && widths[3] < widths[5], string.Join(", ", widths));

        view.Arrange(PlanNodeWidth.Normal, PlanColumnSpacing.Widest);
        Assert.IsTrue(view.Draw(false).Width > widths[3]);
        using var opened = new PlanView(view.Statement, PlanNodeWidth.Normal, PlanColumnSpacing.Widest);
        Assert.AreEqual(view.Draw(false).Width, opened.Draw(false).Width);
    }

    [TestMethod]
    public void Plan_FindGoesFromOneToTheNext()
    {
        using var view = OpenPlan("AccessHashJoin");
        var name = view.Statement.Operators.First(o => o.PrimaryObject != null).PrimaryObject!.Table!;
        Assert.IsNotNull(view.Find(name));
        Assert.IsTrue(view.Matches >= 1);
        Assert.AreEqual(1, view.Match);
        Assert.IsNotNull(view.NextMatch());
        Assert.IsNull(view.Find("nothing has this name"));
        Assert.AreEqual(0, view.Matches);
    }

    [TestMethod]
    public void Plan_ListsHaveWhatIsInThePlan()
    {
        using var view = OpenPlan("AccessHashJoin");
        CollectionAssert.IsSubsetOf(new[] { PlanView.OperatorsTab, PlanView.TablesTab }, view.Lists.Select(l => l.Name).ToList());
        Assert.AreEqual(view.Statement.Operators.Count(), view.Lists.First(l => l.Name == PlanView.OperatorsTab).Grid.Rows.Count);
        foreach (var list in view.Lists)
        {
            var shown = list.Grid.Result.Columns.Select(c => c.Column.ColumnName).ToList();
            CollectionAssert.IsSubsetOf(list.Grid.Links.Keys.ToList(), shown, list.Name);
            CollectionAssert.DoesNotContain(shown, PlanView.IndexColumn);
            foreach (var row in list.Grid.Rows)
            {
                foreach (var column in list.Grid.Result.Columns) _ = column.GetText(row);
            }
        }
    }

    [TestMethod]
    public void Plan_TablesCanHaveTheirDefinitions()
    {
        using var plain = OpenPlan("AccessHashJoin");
        using var view = new PlanView(plain.Statement, withDefinitions: true);
        static RunResult Tables(PlanView v) => v.Lists.First(l => l.Name == PlanView.TablesTab).Grid;
        Assert.IsFalse(Tables(plain).Links.ContainsKey(PlanView.DefinitionColumn));
        Assert.IsTrue(Tables(view).Links.ContainsKey(PlanView.DefinitionColumn));
        Assert.IsTrue(Tables(view).Rows.All(r => (string)r["Table"] == PlanTables.In(view.Statement)[(int)r[PlanView.IndexColumn]].SchemaQualifiedName));
    }

    /// <summary>All of the plans that the parser is tested with can be shown</summary>
    [TestMethod]
    public void Plans_CanAllBeShown()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Plans")))
        {
            var plan = PlanParser.Parse(File.ReadAllText(file));
            _ = CellColors.In([PlanView.StatementGrid(PlanStatementSummary.For(plan))]);
            foreach (var statement in plan.Statements)
            {
                using var view = new PlanView(statement);
                foreach (var metric in view.Metrics)
                {
                    view.Metric = metric;
                    XDocument.Parse(Encoding.UTF8.GetString(view.Draw(true).Svg));
                }
                _ = (view.Properties(), view.Findings, CellColors.In(view.Lists.Select(l => l.Grid)));
            }
        }
    }

    [TestMethod]
    public void Deadlocks_CanAllBeShown()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Graphs")))
        {
            foreach (var graph in DeadlockParser.Parse(File.ReadAllText(file)))
            {
                foreach (var style in Enum.GetValues<DeadlockLayoutStyle>())
                {
                    using var view = new DeadlockView(graph, style);
                    XDocument.Parse(Encoding.UTF8.GetString(view.Draw(true).Svg));
                    foreach (var process in graph.Processes)
                    {
                        view.Select(process);
                        Assert.IsTrue(view.Properties().Count > 0, Path.GetFileName(file));
                    }
                }
            }
        }
    }

    [TestMethod]
    public void Deadlock_SelectsAndDescribesWhereItIsDrawn()
    {
        using var view = OpenDeadlock("SharedLockDeadlock");
        var image = view.Draw(false);
        var process = view.Graph.Processes[0];
        var at = view.Select(process)!;
        Assert.AreSame(process, view.SelectedProcess);
        view.ClearSelection();
        Assert.AreEqual(0, view.Properties().Count);
        Assert.IsNotNull(view.Tip(at[0], at[1]));

        var statements = Places(image).Select(p => view.Click(p.X, p.Y)).OfType<string>().Distinct().ToList();
        CollectionAssert.AreEquivalent(view.Graph.Processes.Select(p => p.PrimaryStatement).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList(), statements, "Clicking a statement opens it");
        var resource = view.Graph.Resources[0];
        view.Select(resource);
        Assert.AreSame(resource, view.SelectedResource);
        Assert.AreEqual("Resource", view.Properties()[0].Name);
    }

    /// <summary>The most operators inside one another that the parser accepts can be laid out and drawn.  Running out of stack would end the web app.</summary>
    [TestMethod]
    public void DeepestPlan_CanBeShown()
    {
        var operators = string.Concat(Enumerable.Range(0, PlanParser.MaxDepth).Select(i => $"<RelOp NodeId=\"{i}\" PhysicalOp=\"Top\" LogicalOp=\"Top\" EstimateRows=\"1\"><OutputList/><Top>"))
            + string.Concat(Enumerable.Repeat("</Top></RelOp>", PlanParser.MaxDepth));
        var xml = $"<ShowPlanXML><Statements><StmtSimple StatementText=\"SELECT 1\"><QueryPlan>{operators}</QueryPlan></StmtSimple></Statements></ShowPlanXML>";
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var view = new PlanView(PlanParser.Parse(xml).PrimaryStatement!);
                view.Arrange(PlanNodeWidth.Normal, PlanColumnSpacing.Widest);
                view.Draw(false);
                var at = view.Select(PlanParser.MaxDepth / 2)!;
                view.Tip(at[0], at[1]);
                view.Properties();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }, 768 * 1024); // Half of what the app's threads have
        thread.Start();
        thread.Join();
        Assert.IsNull(error, error?.ToString());
    }

    [TestMethod]
    public void WaitHelp_IsOnlyForNames()
    {
        Assert.AreEqual("https://www.sqlskills.com/help/waits/cxpacket/", PlanView.WaitHelp("CXPACKET"));
        Assert.IsNull(PlanView.WaitHelp("../x"));
        Assert.IsNull(PlanView.WaitHelp(null));
    }
}
