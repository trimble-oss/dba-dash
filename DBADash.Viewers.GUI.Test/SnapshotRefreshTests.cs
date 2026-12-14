using DBADashGUI.Viewers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>When a schema snapshot is shown as it is, when it is warned about, and when the instance is asked instead.</summary>
    [TestClass]
    public class SnapshotRefreshTests
    {
        private static readonly ObjectScriptResult Current = new() { Origin = ObjectScriptOrigin.Instance, Ddl = "current", SourceDescription = "SQL01" };

        private static ObjectScriptResult Snapshot(TimeSpan age, string ddl = "snapshot") => new()
        {
            Origin = ObjectScriptOrigin.Snapshot,
            Ddl = ddl,
            TypeDescription = "Table",
            SnapshotValidated = new DateTime(2026, 12, 1, 6, 0, 0),
            SnapshotAge = age,
            DefinitionSince = new DateTime(2026, 1, 2, 3, 4, 0)
        };

        [TestMethod]
        [DataRow(5, false)]
        [DataRow(24, false)]
        [DataRow(25, true)]
        [DataRow(24 * 30, true)]
        public void OldSnapshot_IsWarnedAbout_AfterADay(int hours, bool warned)
        {
            var snapshot = Snapshot(TimeSpan.FromHours(hours));

            Assert.AreEqual(warned, snapshot.IsOldSnapshot);
            Assert.AreEqual(warned, snapshot.NeedsWarning);
            Assert.AreEqual(warned, snapshot.Describe().Contains("old - it can have changed since"), snapshot.Describe());
            // "Unchanged since" is only as good as the snapshot
            Assert.AreEqual(!warned, snapshot.Describe().Contains("unchanged since"), snapshot.Describe());
        }

        [TestMethod]
        public void InstanceScript_IsNeverOld_AndAMissingDefinitionIsWarnedAbout()
        {
            Assert.IsFalse(Current.IsOldSnapshot);
            Assert.IsFalse(Current.NeedsWarning);
            Assert.IsTrue(Snapshot(TimeSpan.Zero, ddl: null).NeedsWarning);
        }

        [TestMethod]
        [DataRow(1, false)]
        [DataRow(24 * 7, false)]
        [DataRow(24 * 7 + 1, true)]
        public async Task Instance_IsAsked_AfterAWeek(int hours, bool asked)
        {
            var calls = 0;
            var snapshot = Snapshot(TimeSpan.FromHours(hours));
            var result = await SnapshotRefresh.RefreshIfOldAsync(snapshot, _ =>
            {
                calls++;
                return Task.FromResult(Current);
            }, CancellationToken.None);

            Assert.AreEqual(asked ? 1 : 0, calls);
            Assert.AreEqual(asked ? "current" : "snapshot", result.Ddl);
            if (asked) StringAssert.Contains(result.Message, "7 days old");
            else Assert.AreSame(snapshot, result);
        }

        [TestMethod]
        public async Task WithoutMessaging_TheOldSnapshotIsShown()
        {
            var snapshot = Snapshot(TimeSpan.FromDays(30));
            Assert.AreSame(snapshot, await SnapshotRefresh.RefreshIfOldAsync(snapshot, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task InstanceThatFails_LeavesTheSnapshot_AndSaysWhy()
        {
            var result = await SnapshotRefresh.RefreshIfOldAsync(Snapshot(TimeSpan.FromDays(16)),
                _ => throw new InvalidOperationException("Login failed."), CancellationToken.None);

            Assert.AreEqual("snapshot", result.Ddl);
            Assert.IsTrue(result.NeedsWarning);
            StringAssert.Contains(result.Describe(), "Login failed.");
            StringAssert.Contains(result.Describe(), "16 days old");
        }

        [TestMethod]
        public async Task InstanceWithoutTheTable_LeavesTheSnapshot_AndSaysSo()
        {
            var result = await SnapshotRefresh.RefreshIfOldAsync(Snapshot(TimeSpan.FromDays(16)),
                _ => Task.FromResult(new ObjectScriptResult { Origin = ObjectScriptOrigin.Instance, Message = "There is no table." }), CancellationToken.None);

            Assert.AreEqual("snapshot", result.Ddl);
            StringAssert.Contains(result.Message, "There is no table.");
        }

        [TestMethod]
        [DataRow(false, DisplayName = "Cancels")]
        [DataRow(true, DisplayName = "Fails once it is cancelled, as SqlClient can")]
        public async Task InstanceThatDoesNotAnswer_LeavesTheSnapshot(bool failsWhenCancelled)
        {
            var result = await SnapshotRefresh.RefreshIfOldAsync(Snapshot(TimeSpan.FromDays(16)), async token =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (failsWhenCancelled)
                {
                    throw new InvalidOperationException("Operation cancelled by user.");
                }

                return Current;
            }, CancellationToken.None, TimeSpan.FromMilliseconds(50));

            Assert.AreEqual("snapshot", result.Ddl);
            StringAssert.Contains(result.Message, "no answer in time");
        }

        [TestMethod]
        public async Task ReaderMovingOn_CancelsRatherThanSettlingForTheSnapshot()
        {
            using var movedOn = new CancellationTokenSource();
            var refresh = SnapshotRefresh.RefreshIfOldAsync(Snapshot(TimeSpan.FromDays(16)), async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Current;
            }, movedOn.Token);
            await movedOn.CancelAsync();

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => refresh);
        }

        [TestMethod]
        [DataRow(16 * 24 * 60, "16 days")]
        [DataRow(47 * 60, "1 day")]
        [DataRow(90, "1 hour")]
        [DataRow(2, "2 minutes")]
        [DataRow(-5, "0 minutes", DisplayName = "The repository's clock ahead of this one")]
        public void Age_IsRoundedDown(int minutes, string expected) =>
            Assert.AreEqual(expected, SnapshotRefresh.Age(TimeSpan.FromMinutes(minutes)));
    }
}
