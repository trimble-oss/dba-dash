using DBADashAI.Models;

namespace DBADashAI.Services.Tools
{
    /// <summary>
    /// The Index Findings report - unused, duplicate and missing indexes, with what else is worth a look in the index
    /// definitions, most important first.  See dbo.IndexFindings_Get.
    /// </summary>
    public class IndexFindingsSummaryTool : IAiTool
    {
        private readonly SqlToolExecutor _sql;

        public IndexFindingsSummaryTool(SqlToolExecutor sql)
        {
            _sql = sql;
        }

        public const string ToolName = "index-findings-summary";

        public string Name => ToolName;

        public string Description => "List what is worth looking at in the indexes, most important first: unused, duplicate and missing indexes, disabled and hypothetical indexes, large heaps, heaps with a nonclustered primary key, tables with many indexes, wide clustered keys, wide indexes, non-unique clustered indexes and low fill factors - each with advice and a script to review.";

        public string InputHint => "Use for questions about index tuning, which indexes to add or drop, unused, duplicate or missing indexes, heaps, or what is wrong with the indexes.  Needs the IndexDefinitions, IndexUsage and MissingIndexes collections, which are disabled by default.";

        public string[] Keywords =>
        [
            "indexing", "index tuning", "index findings", "index problems", "index advice",
            "unused index", "duplicate index", "missing index", "redundant index", "overlapping index",
            "drop index", "create index", "add an index", "heap", "heaps",
            "disabled index", "hypothetical index", "fill factor", "too many indexes", "blitzindex",
            "clustered key", "uniquifier", "nonclustered primary key"
        ];

        public async Task<AiToolResult> RunAsync(AiAskRequest request, CancellationToken cancellationToken)
        {
            var results = await _sql.QueryMultiAsync("AI.IndexFindings_Get", request.MaxRows, request.InstanceFilter, request.HoursBack, cancellationToken);
            return new AiToolResult
            {
                RowCount = results.Sum(r => r.Count),
                Data = new
                {
                    generatedUtc = DateTime.UtcNow,
                    summary = results.ElementAtOrDefault(0) ?? [],
                    findings = results.ElementAtOrDefault(1) ?? []
                },
                Evidence =
                [
                    new AiEvidenceItem
                    {
                        Source = "dbo.IndexFindings_Get: dbo.IndexDefinitions + dbo.IndexUsageStats + dbo.MissingIndexStats",
                        Detail = "The latest index collections, not a time window: a count of each finding, then the findings most important first (priority 1 high to 3 low), the first maxRows of them.  Unused indexes need 7 days of usage tracking.  The scripts are for the user to review and run."
                    }
                ]
            };
        }
    }
}
