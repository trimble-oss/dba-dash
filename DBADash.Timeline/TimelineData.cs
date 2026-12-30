using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBADash.Timeline
{
    /// <summary>
    /// How much detail to fetch for the time in view, and putting together what was fetched at different levels of it.  Runs too close
    /// together to tell apart are merged by the procedures (dbo.JobTimeline_Get and dbo.JobTimelineSummary_Get).
    /// </summary>
    public static class TimelineData
    {
        /// <summary>More bars than this and the fetch is repeated with a wider merge gap: see <see cref="WiderGap"/></summary>
        public const int MaxBars = 50_000;

        private const int MinBarPixels = 3;

        /// <summary>
        /// How close runs can be and still be merged, in seconds: the time covered by the narrowest bar the chart draws (3 pixels), so
        /// runs are only merged where their bars would have run into each other anyway.  Less than a second means nothing
        /// is merged.
        /// </summary>
        public static int GapFor(TimeSpan span, float axisWidth) => (int)(span.TotalSeconds * MinBarPixels / Math.Max(200, axisWidth));

        /// <summary>The gap to fetch again with, wide enough for no more than <see cref="MaxBars"/>, or null if there were no more than that</summary>
        public static int? WiderGap(int bars, int gap) =>
            bars <= MaxBars ? null : (int)Math.Max(Math.Max(gap, 1) * 2L, Math.Ceiling(Math.Max(gap, 1) * (double)bars / MaxBars * 1.5));

        /// <summary>Slices of about a pixel for how many jobs were running at once, in seconds</summary>
        public static int SliceFor(TimeSpan span, float axisWidth) => Math.Max(1, (int)(span.TotalSeconds / Math.Max(200, axisWidth)));

        /// <summary>
        /// The most jobs running at once in each slice of the period, from dbo.JobTimelineConcurrency_Get, which only returns slices
        /// where a job starts or finishes
        /// </summary>
        public static int[] Peaks(DataTable dt, DateTime from, DateTime to, int sliceSec)
        {
            var peaks = new int[(int)Math.Ceiling((to - from).TotalSeconds / sliceSec)];
            var rows = dt.AsEnumerable().ToDictionary(r => (int)r["Bucket"], r => ((int)r["PeakRunning"], (int)r["EndRunning"]));
            var running = 0; // carried through slices where nothing starts or finishes
            for (var i = 0; i < peaks.Length; i++)
            {
                if (rows.TryGetValue(i, out var slice))
                {
                    peaks[i] = slice.Item1; // the proc counts those running as the slice began only if they were still running in it
                    running = slice.Item2;
                }
                else
                {
                    peaks[i] = running;
                }
            }
            return peaks;
        }

        /// <summary>The slices' boundaries.  Each is converted on its own, so the band stays level with the job bars across a change of the clocks.</summary>
        public static DateTime[] SliceEdges(DateTime fromUtc, DateTime toUtc, int sliceSec, int slices, Func<DateTime, DateTime> toLocal)
        {
            var edges = new DateTime[slices + 1];
            for (var i = 0; i < edges.Length; i++)
            {
                var edge = fromUtc.AddSeconds((double)i * sliceSec);
                edges[i] = toLocal(edge > toUtc ? toUtc : edge);
            }
            return edges;
        }

        /// <summary>Groupings to fetch CPU at, in minutes.  Collected a minute at a time; an hour or more comes from the hourly table.</summary>
        private static readonly int[] CpuGroupings = { 1, 2, 5, 10, 15, 30, 60, 120, 240, 360, 720, 1440 };

        /// <summary>About this many pixels a column</summary>
        private const int CpuPixelsPerGroup = 3;

        public static int CpuGroupMinutes(TimeSpan span, float axisWidth)
        {
            var target = span.TotalMinutes / Math.Max(1, axisWidth / CpuPixelsPerGroup);
            return CpuGroupings.FirstOrDefault(g => g >= target, CpuGroupings[^1]);
        }

        /// <summary>The samples from dbo.CPU_Get</summary>
        public static List<TimelineView.CpuSample> Cpu(DataTable dt, int groupMins, Func<DateTime, DateTime> toLocal) =>
            dt.Rows.Cast<DataRow>()
                .Select(r =>
                {
                    var startUtc = (DateTime)r["EventTime"];
                    return new TimelineView.CpuSample(toLocal(startUtc), toLocal(startUtc.AddMinutes(groupMins)),
                        Convert.ToSingle(r["SQLProcessCPU"]), Convert.ToSingle(r["OtherCPU"]), Convert.ToSingle(r["MaxCPU"]));
                })
                .ToList();

        public delegate bool TryToUtc(DateTime local, out DateTime utc);

        /// <summary>
        /// The time in view in UTC.  Zooming or panning across the clocks going forward can leave an edge in the time that doesn't
        /// exist.  An edge there is taken as the moment the clocks change: the first time after the gap.  (Moving it a whole hour on
        /// could take it past the other edge.)
        /// </summary>
        public static bool TryViewToUtc(DateTime viewFrom, DateTime viewTo, TryToUtc tryToUtc, out DateTime fromUtc, out DateTime toUtc)
        {
            toUtc = default;
            return EdgeToUtc(viewFrom, out fromUtc) && EdgeToUtc(viewTo, out toUtc) && toUtc > fromUtc;

            bool EdgeToUtc(DateTime t, out DateTime utc)
            {
                // A gap is an hour, or a couple at most - look a minute at a time for the end of it
                var edge = new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute);
                for (var i = 0; i <= 180; i++, edge = edge.AddMinutes(1))
                {
                    if (tryToUtc(i == 0 ? t : edge, out utc)) return true;
                }
                utc = default;
                return false;
            }
        }

        /// <summary>
        /// The full period rows outside the detail window, and the detail rows.  Inside the window the detail has the runs
        /// themselves.  A merged full period row that reaches into the window is trimmed back to the window's edges, so a
        /// job merged into one long bar still shows either side of it.  A single run reaching in is left to the detail,
        /// which has it whole - unless it doesn't: the procs only look back a day before the window for runs that have
        /// finished, so a run that started longer ago than that is kept from the full period load.
        /// </summary>
        public static DataTable Combine(DataTable full, DataTable detail, DateTime windowFrom, DateTime windowTo)
        {
            // The wider schema: a fetch with nothing to merge has no runs-by-status columns
            var combined = full.Columns.Count >= detail.Columns.Count ? full.Clone() : detail.Clone();
            var detailBars = detail.AsEnumerable()
                .GroupBy(BarGroup)
                .ToDictionary(g => g.Key, g => g.Select(d => (Start: (DateTime)d["RunDateTime"], Finish: (DateTime)d["FinishDateTime"])).ToList());
            foreach (DataRow r in full.Rows)
            {
                var start = (DateTime)r["RunDateTime"];
                var finish = (DateTime)r["FinishDateTime"];
                if (finish < windowFrom || start > windowTo)
                {
                    combined.ImportRow(r);
                    continue;
                }
                if (!r.Table.Columns.Contains("Executions") || (int)r["Executions"] <= 1)
                {
                    if (!Covered(r, start, finish)) combined.ImportRow(r);
                    continue;
                }
                // Nor is a piece needed where a bar of the detail reaches past the window as far - a job still running, say,
                // which would be drawn on a second line
                if (start < windowFrom && !Covered(r, start, windowFrom)) AddTrimmed(combined, r, start, windowFrom);
                if (finish > windowTo && !Covered(r, windowTo, finish)) AddTrimmed(combined, r, windowTo, finish);
            }
            foreach (DataRow r in detail.Rows) combined.ImportRow(r);
            return combined;

            bool Covered(DataRow r, DateTime start, DateTime finish) => detailBars.TryGetValue(BarGroup(r), out var bars) && bars.Any(b => b.Start <= start && b.Finish >= finish);
        }

        /// <summary>The row a bar is drawn on: a job (and step) on the job timeline, an instance for the summary spans.</summary>
        private static string BarGroup(DataRow r) => r.Table.Columns.Contains("name")
            ? $"{r["name"]}|{r["step_id"]}"
            : Convert.ToString(r["InstanceID"]);

        private static void AddTrimmed(DataTable table, DataRow source, DateTime start, DateTime finish)
        {
            table.ImportRow(source);
            var row = table.Rows[^1];
            // The piece's share of the runs, by time - which runs fell where isn't known
            var whole = ((DateTime)source["FinishDateTime"] - (DateTime)source["RunDateTime"]).TotalSeconds;
            var share = whole <= 0 ? 1 : (finish - start).TotalSeconds / whole;
            var executions = 0;
            foreach (var (_, column) in JobTimelineModel.StatusRunColumns)
            {
                if (!table.Columns.Contains(column) || row[column] == DBNull.Value) continue;
                var runs = (int)Math.Round(Convert.ToInt32(row[column]) * share);
                row[column] = runs;
                executions += runs;
            }
            row["Executions"] = Math.Max(1, executions > 0 ? executions : (int)Math.Round((int)source["Executions"] * share));
            row["RunDateTime"] = start;
            row["FinishDateTime"] = finish;
            // A merged job bar's duration is the average of its runs, which trimming doesn't change - only an instance span's
            // is its length
            if (!table.Columns.Contains("step_id")) row["RunDurationSec"] = (int)Math.Max(1, (finish - start).TotalSeconds);
            if (table.Columns.Contains("instance_id")) row["instance_id"] = DBNull.Value;
        }

        /// <summary>Says when runs are being merged, so a merged bar isn't mistaken for one long run.  Null when they aren't.</summary>
        /// <param name="capped">They were merged more than the zoom needs, as there are too many</param>
        /// <param name="merged">Some of those shown are merged</param>
        public static string MergedText(int gap, bool capped, bool merged)
        {
            var within = TimelineView.FormatDuration(TimeSpan.FromSeconds(gap));
            if (capped) return $"Too many runs to show individually - runs within {within} of each other are combined.  Zoom in or filter for detail.";
            return merged ? $"Runs within {within} of each other are combined at this zoom.  Zoom in to see each run." : null;
        }
    }
}
