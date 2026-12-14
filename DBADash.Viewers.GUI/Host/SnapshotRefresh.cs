using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace DBADashGUI.Viewers
{
    /// <summary>
    /// How old a schema snapshot can be before its definitions need a warning, and before the instance is asked instead.
    ///
    /// <para>The age is since the snapshot last ran and found the schema current, so an unchanged table's snapshot stays
    /// young: one that is old means snapshots have stopped running, not that nothing has changed.</para>
    /// </summary>
    public static class SnapshotRefresh
    {
        /// <summary>Older than this, the reader is warned: snapshots run daily by default, so one has been missed.</summary>
        public static readonly TimeSpan WarnAfter = TimeSpan.FromDays(1);

        /// <summary>Older than this, the instance is asked for the current definition where it can be.</summary>
        public static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(7);

        /// <summary>
        /// How long to wait for the instance before settling for the snapshot.  Much shorter than when the reader asks for
        /// the instance: they haven't, and snapshots often stop because the service has, which won't answer at all.
        /// </summary>
        public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The snapshot, or the instance's current definition when the snapshot is older than <see cref="RefreshAfter"/>.
        /// The snapshot is still the answer where the instance has none to give - it can't be asked, doesn't answer in time
        /// or fails - with a message saying so.
        /// </summary>
        /// <param name="snapshot">What the snapshots have for the object.</param>
        /// <param name="fromInstance">Asks the instance.  Null where it can't be, as messaging isn't enabled.</param>
        /// <param name="wait">How long to wait for it - <see cref="Wait"/> by default.</param>
        public static async Task<ObjectScriptResult> RefreshIfOldAsync(ObjectScriptResult snapshot,
            Func<CancellationToken, Task<ObjectScriptResult>> fromInstance, CancellationToken cancellationToken, TimeSpan? wait = null)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (snapshot.Ddl == null || fromInstance == null || !(snapshot.SnapshotAge > RefreshAfter)) return snapshot;

            string why;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(wait ?? Wait);
            try
            {
                var current = await fromInstance(limit.Token);
                if (current.Ddl != null)
                {
                    return current with { Message = $"The schema snapshot is {Age(snapshot.SnapshotAge.Value)} old, so the instance was asked instead." };
                }

                // Dropped, or the service can't see it: which isn't known, and the snapshot is worth more than nothing
                why = current.Message ?? "It has no definition for it.";
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception) when (limit.IsCancellationRequested)
            {
                why = "There was no answer in time.";
            }
            catch (Exception ex)
            {
                why = ex.Message;
            }

            return snapshot with { Message = "Unable to get the current definition from the instance: " + why };
        }

        /// <summary>"16 days", "1 day", "5 hours" - rounded down.</summary>
        public static string Age(TimeSpan age)
        {
            var (number, unit) = age.TotalDays >= 1 ? ((int)age.TotalDays, "day")
                : age.TotalHours >= 1 ? ((int)age.TotalHours, "hour")
                : (Math.Max(0, (int)age.TotalMinutes), "minute");
            return number.ToString("N0", CultureInfo.CurrentCulture) + " " + unit + (number == 1 ? string.Empty : "s");
        }
    }
}
