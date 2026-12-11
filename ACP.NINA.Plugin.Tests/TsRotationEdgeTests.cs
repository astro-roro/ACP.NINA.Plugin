using ACP.NINA.Plugin.Models;
using ACP.NINA.Plugin.Services;
using ACP.NINA.Plugin.Services.TargetScheduler;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace ACP.NINA.Plugin.Tests {

    /// The rotation edge margin keeps the angle written to Target Scheduler
    /// away from 0 and 180 degrees, for a rotator limited to a half turn. Only
    /// the written value moves; the plan's own angle is never changed.
    public class TsRotationEdgeTests {

        [Theory]
        [InlineData(0, 5)]
        [InlineData(2, 5)]
        [InlineData(358, 355)]
        [InlineData(180, 185)]
        [InlineData(179, 175)]
        [InlineData(182, 185)]
        [InlineData(90, 90)]
        [InlineData(47, 47)]
        [InlineData(5, 5)]       // exactly on the margin is already clear
        [InlineData(175, 175)]
        [InlineData(360, 5)]     // 360 normalises to 0
        [InlineData(-3, 355)]    // -3 normalises to 357, past 175 of its half
        [InlineData(359.9, 355)]
        public void MarginOfFiveMovesEdgeAnglesAndLeavesTheRest(double plan, double written) {
            Assert.Equal(written, TsConvert.AdjustRotation(plan, 5.0), 9);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(179)]
        [InlineData(180)]
        [InlineData(358)]
        [InlineData(90)]
        public void MarginOfZeroLeavesEveryAngleAlone(double plan) {
            Assert.Equal(plan, TsConvert.AdjustRotation(plan, 0.0));
        }

        [Fact]
        public void ResultsStayInZeroToThreeSixty() {
            for (var a = -720.0; a <= 720.0; a += 0.5) {
                var r = TsConvert.AdjustRotation(a, 5.0);
                Assert.InRange(r, 0.0, 359.999999);
                var d = r % 180.0;
                Assert.True(d >= 5.0 - 1e-9 && d <= 175.0 + 1e-9, $"{a} -> {r}");
            }
        }

        [Fact]
        public void ABadMarginIsTreatedAsOff() {
            Assert.Equal(0.0, TsConvert.AdjustRotation(0.0, -5.0));
            Assert.Equal(0.0, TsConvert.AdjustRotation(0.0, 20.5));
            Assert.Equal(20.0, TsConvert.AdjustRotation(0.0, 20.0));
            Assert.Equal(0.0, TsConvert.AdjustRotation(0.0, 90.0));
            Assert.Equal(0.0, TsConvert.AdjustRotation(0.0, double.NaN));
        }

        private static Dictionary<string, double> Rotations(TargetSchedulerDb db) {
            var all = new Dictionary<string, double>();
            using (var cmd = db.Connection.CreateCommand()) {
                cmd.CommandText = "SELECT name, rotation FROM target";
                using (var r = cmd.ExecuteReader()) {
                    while (r.Read()) all[r.GetString(0)] = r.GetDouble(1);
                }
            }
            return all;
        }

        private static void Push(TargetSchedulerDb db, double margin, params Plan[] plans) {
            TsUpsert.Apply(db, TsConvert.BuildPayload(
                new List<Plan>(plans), TsTestPlans.Gear(), TsTestPlans.ProfileId, TsTestPlans.FrozenNow,
                null, null, null, margin));
        }

        [Fact]
        public void TheTargetRowGetsTheAdjustedAngleAndThePlanKeepsItsOwn() {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                var plan = TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0);
                var edge = TsTestPlans.Plan("b", targetName: "SNR-B", rot: 179.0);
                var middle = TsTestPlans.Plan("c", targetName: "SNR-C", rot: 47.0);
                Push(db, 5.0, plan, edge, middle);
                var rot = Rotations(db);
                Assert.Equal(5.0, rot["SNR-A"]);
                Assert.Equal(175.0, rot["SNR-B"]);
                Assert.Equal(47.0, rot["SNR-C"]);
                Assert.Equal(0.0, plan.Target.RotationDeg);
                Assert.Equal(179.0, edge.Target.RotationDeg);
            }
        }

        [Fact]
        public void MarginOffWritesThePlanAngleAsItAlwaysDid() {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                Push(db, 0.0, TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0));
                Assert.Equal(0.0, Rotations(db)["SNR-A"]);
            }
        }

        [Fact]
        public void EveryMosaicPanelGetsTheSameAdjustedAngle() {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                Push(db, 5.0, TsTestPlans.Plan("m", targetName: "SNR-A", rot: 180.0, rows: 2, cols: 2));
                var rot = Rotations(db);
                Assert.Equal(4, rot.Count);
                Assert.All(rot.Values, v => Assert.Equal(185.0, v));
            }
        }

        private static Dictionary<string, (double ra, double dec)> Centres(TargetSchedulerDb db) {
            var all = new Dictionary<string, (double, double)>();
            using (var cmd = db.Connection.CreateCommand()) {
                cmd.CommandText = "SELECT name, ra, dec FROM target";
                using (var r = cmd.ExecuteReader()) {
                    while (r.Read()) all[r.GetString(0)] = (r.GetDouble(1), r.GetDouble(2));
                }
            }
            return all;
        }

        [Fact]
        public void MosaicPanelsAreLaidOutAtTheAdjustedAngle() {
            // Plan at 0 with margin 5 must give the same panel centres as a
            // plan at 5 with the margin off (the frames are shot at 5), and
            // not the centres of a grid at 0.
            Dictionary<string, (double ra, double dec)> adjusted, shotAtFive, atZero;
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("a.sqlite")))) {
                Push(db, 5.0, TsTestPlans.Plan("m", targetName: "SNR-A", rot: 0.0, rows: 2, cols: 2));
                adjusted = Centres(db);
            }
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("b.sqlite")))) {
                Push(db, 0.0, TsTestPlans.Plan("m", targetName: "SNR-A", rot: 5.0, rows: 2, cols: 2));
                shotAtFive = Centres(db);
            }
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("c.sqlite")))) {
                Push(db, 0.0, TsTestPlans.Plan("m", targetName: "SNR-A", rot: 0.0, rows: 2, cols: 2));
                atZero = Centres(db);
            }
            Assert.Equal(4, adjusted.Count);
            foreach (var kv in adjusted) {
                Assert.Equal(shotAtFive[kv.Key].ra, kv.Value.ra, 9);
                Assert.Equal(shotAtFive[kv.Key].dec, kv.Value.dec, 9);
            }
            Assert.Contains(adjusted, kv =>
                System.Math.Abs(kv.Value.ra - atZero[kv.Key].ra) > 1e-9
                || System.Math.Abs(kv.Value.dec - atZero[kv.Key].dec) > 1e-9);
        }

        [Fact]
        public void AResyncOfATargetStoredAtZeroUpdatesItToTheAdjustedAngle() {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                var plan = TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0);
                Push(db, 0.0, plan);
                Assert.Equal(0.0, Rotations(db)["SNR-A"]);

                Push(db, 5.0, plan);
                var rot = Rotations(db);
                Assert.Single(rot);               // updated in place, no second row
                Assert.Equal(5.0, rot["SNR-A"]);

                Push(db, 0.0, plan);              // switching it off again restores the plan angle
                Assert.Equal(0.0, Rotations(db)["SNR-A"]);
            }
        }

        [Fact]
        public async Task ThePushServiceCarriesTheMarginToTheDatabase() {
            using (var tmp = new TempDir()) {
                var path = TsFixtures.MakeDb(28, tmp.File("schedulerdb.sqlite"));
                var service = new TsPushService(
                    new FakeContainerWatch(),
                    p => TargetSchedulerDb.Open(path),
                    () => TsTestPlans.FrozenNow
                ) { DbPathOverride = path, MakeBackup = false };
                var plan = TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0);

                var first = await service.PushAsync(
                    new List<Plan> { plan }, TsTestPlans.Gear(), TsTestPlans.ProfileId);
                Assert.True(first.Success, first.Failure);
                using (var db = TargetSchedulerDb.Open(path)) Assert.Equal(0.0, Rotations(db)["SNR-A"]);

                var second = await service.PushAsync(
                    new List<Plan> { plan }, TsTestPlans.Gear(), TsTestPlans.ProfileId,
                    rotationEdgeMarginDeg: 5.0);
                Assert.True(second.Success, second.Failure);
                using (var db = TargetSchedulerDb.Open(path)) Assert.Equal(5.0, Rotations(db)["SNR-A"]);
            }
        }

        [Theory]
        [InlineData(5.0, 0.0, 5.0, 0.0)]      // the adjusted value reads back as the plan's own 0
        [InlineData(175.0, 179.0, 5.0, 179.0)]
        [InlineData(185.0, 180.0, 5.0, 180.0)]
        [InlineData(10.0, 0.0, 5.0, 10.0)]    // an edit made in TS is reported as it is
        [InlineData(0.0, 0.0, 5.0, 0.0)]      // TS still at the old unadjusted value: no match, reported as is
        [InlineData(5.0, 0.0, 0.0, 5.0)]      // margin off: nothing is translated
        [InlineData(47.0, 47.0, 5.0, 47.0)]
        public void ARotationReadBackFromTsIsMappedToThePlanAngle(double ts, double plan, double margin, double expected) {
            Assert.Equal(expected, TsConvert.PlanRotationFor(ts, plan, margin), 9);
        }

        [Fact]
        public async Task TheSnapshotSentToAcpCarriesThePlanAngleNotTheAdjustedOne() {
            using (var tmp = new TempDir()) {
                var path = TsFixtures.MakeDb(28, tmp.File("schedulerdb.sqlite"));
                var service = new TsPushService(
                    new FakeContainerWatch(),
                    p => TargetSchedulerDb.Open(path),
                    () => TsTestPlans.FrozenNow
                ) { DbPathOverride = path, MakeBackup = false };
                var plan = TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0, rows: 2, cols: 1);

                var result = await service.PushAsync(
                    new List<Plan> { plan }, TsTestPlans.Gear(), TsTestPlans.ProfileId,
                    rotationEdgeMarginDeg: 5.0);
                Assert.True(result.Success, result.Failure);

                // Target Scheduler holds 5, ACP is told 0, on every panel.
                using (var db = TargetSchedulerDb.Open(path)) {
                    Assert.All(Rotations(db).Values, v => Assert.Equal(5.0, v));
                }
                var panels = (Newtonsoft.Json.Linq.JObject)result.PlanStates[0].BaseSnapshot["targets_by_panel"];
                Assert.Equal(2, panels.Count);
                foreach (var p in panels.Properties()) {
                    Assert.Equal(0.0, (double)p.Value["rotation"]);
                }
                Assert.Equal(0.0, plan.Target.RotationDeg);
            }
        }

        [Fact]
        public void ARotationEditedInTsAfterTheSyncIsStillReportedToAcp() {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                var plan = TsTestPlans.Plan("a", targetName: "SNR-A", rot: 0.0);
                Push(db, 5.0, plan);
                using (var cmd = db.Connection.CreateCommand()) {
                    cmd.CommandText = "UPDATE target SET rotation = 10 WHERE name = 'SNR-A'";
                    cmd.ExecuteNonQuery();
                }
                var snap = TsState.BuildBaseSnapshot(
                    db.ReadAll(TsTestPlans.ProfileId), plan, TsTestPlans.ProfileId,
                    rotationEdgeMarginDeg: 5.0);
                Assert.Equal(10.0, (double)snap["targets_by_panel"]["1,1"]["rotation"]);
            }
        }

        [Fact]
        public void TheSettingIsOffByDefaultAndClamped() {
            Assert.Equal(0.0, new AcpSettings().RotationEdgeMarginDeg);
            Assert.Equal(0.0, AcpSettings.ClampRotationEdgeMargin(-4));
            Assert.Equal(5.0, AcpSettings.ClampRotationEdgeMargin(5));
            Assert.Equal(20.0, AcpSettings.ClampRotationEdgeMargin(400));
        }
    }
}
