using DBADashWeb.Tree;

namespace DBADashWeb.Reports;

/// <summary>
/// What was last chosen in the reports of a page, so that it is still chosen when someone comes back to a tab, or opens it for another instance.
/// It is for as long as the page is open.  What was shown at an earlier time is in the <see cref="PageHistory"/>.
/// </summary>
public sealed class ReportChoices
{
    private readonly Dictionary<string, Dictionary<string, object?>> everywhere = [];
    private readonly Dictionary<(string Report, string Node), Dictionary<string, object?>> nodes = [];

    /// <summary>Does the report have anything to remember?  Not if it is for something that was followed to get to it, rather than the tab's own</summary>
    public static bool IsFor(ReportRequest request) => request.Title == null && request.Report is WebReport { Behaviour: { } behaviour } && (behaviour.Remembered.Count > 0 || behaviour.RememberedForNode.Count > 0);

    /// <summary>Keeps what is chosen in a tab's report.  What isn't any more is forgotten</summary>
    public void Remember(TreeNode node, ReportRequest request)
    {
        if (!IsFor(request)) return;
        var behaviour = ((WebReport)request.Report).Behaviour!;
        Keep(everywhere, request.Report.ReportName, behaviour.Remembered);
        Keep(nodes, (request.Report.ReportName, node.Path), behaviour.RememberedForNode);

        void Keep<T>(Dictionary<T, Dictionary<string, object?>> kept, T key, IReadOnlySet<string> parameters) where T : notnull
        {
            var values = request.Values.Where(v => parameters.Contains(v.Key)).ToDictionary();
            if (values.Count > 0) kept[key] = values;
            else kept.Remove(key);
        }
    }

    /// <summary>A tab's report with what was last chosen in it</summary>
    public ReportRequest Apply(TreeNode node, ReportRequest request)
    {
        if (!IsFor(request)) return request;
        var name = request.Report.ReportName;
        return (everywhere.GetValueOrDefault(name) ?? []).Concat(nodes.GetValueOrDefault((name, node.Path)) ?? []).Aggregate(request, (r, v) => r.With(v.Key, v.Value));
    }
}
