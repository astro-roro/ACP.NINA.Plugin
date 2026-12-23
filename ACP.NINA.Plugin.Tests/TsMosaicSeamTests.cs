using ACP.NINA.Plugin.Models;
using ACP.NINA.Plugin.Services.TargetScheduler;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace ACP.NINA.Plugin.Tests {

    /// Mosaic panels reach Target Scheduler as real sky positions: RA from 0
    /// up to but never 24 h, Dec within 90 degrees. ACP's own sync has the same
    /// geometry, and its tests/ts_sync/test_mosaic_wrap.py covers the same cases.
    public class TsMosaicSeamTests {

        private static List<TsTarget> PushTwice(double ra, double dec, int rows, int cols) {
            using (var tmp = new TempDir())
            using (var db = TargetSchedulerDb.Open(TsFixtures.MakeDb(28, tmp.File("s.sqlite")))) {
                for (var i = 0; i < 2; i++) {
                    TsUpsert.Apply(db, TsConvert.BuildPayload(
                        new List<Plan> { TsTestPlans.Plan("m", ra: ra, dec: dec, rows: rows, cols: cols) },
                        TsTestPlans.Gear(), TsTestPlans.ProfileId, TsTestPlans.FrozenNow));
                }
                return db.ReadAll(TsTestPlans.ProfileId).TargetsById
                    .OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
            }
        }

        /// Rejects the plain centre plus offset, which wrote -0.05 h or 24.05 h.
        [Theory]
        [InlineData(0.05)]
        [InlineData(359.95)]
        public void AMosaicAcrossRaZeroIsWrittenInsideTheDay(double ra) {
            var targets = PushTwice(ra, 0.0, rows: 1, cols: 2);

            Assert.Equal(2, targets.Count);
            Assert.All(targets, t => Assert.True(t.Ra >= 0.0 && t.Ra < 24.0, $"RA {t.Ra}"));
            Assert.True(targets[0].Ra > 23.0, $"west panel at {targets[0].Ra}");
            Assert.True(targets[1].Ra < 1.0, $"east panel at {targets[1].Ra}");
        }

        /// Rejects a Dec past 90, a clamp to 90, and an RA left unturned.
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public void APanelPastAPoleComesDownTheFarSide(int pole) {
            var targets = PushTwice(40.0, pole * 89.8, rows: 2, cols: 1);
            var over = targets[pole > 0 ? 0 : 1];
            var near = targets[pole > 0 ? 1 : 0];
            Assert.Equal(220.0 / 15.0, over.Ra, 9);
            Assert.Equal(40.0 / 15.0, near.Ra, 9);

            // The two are the same distance either side of the centre, which
            // is 0.2 degrees short of the pole.
            var half = pole * 89.8 - near.Dec;
            Assert.Equal(pole * 180.0 - (pole * 89.8 + half), over.Dec, 9);
            Assert.InRange(Math.Abs(over.Dec), 0.0, 90.0);
        }

        /// Rejects a wrap that only adds 360: a hair below 0 rounds up to 360
        /// itself, which is 24.0 h.
        [Theory]
        [InlineData(-1e-17)]
        [InlineData(360.0)]
        public void RaIsNeverExactlyTwentyFourHours(double ra) {
            var panel = Assert.Single(TsConvert.MosaicPanelCentres(ra, 0.0, 60.0, 60.0, 0.0, 1, 1, 0.0));
            Assert.Equal(0.0, panel.RaDeg);
        }

        /// Rejects any change, even in the last digit, to a panel already on
        /// the sky: that would rewrite rows in Target Scheduler. The expected
        /// values are the plain centre plus offset the plugin always used.
        [Theory]
        [InlineData(10.68, 41.27, 0.0)]
        [InlineData(100.0, -30.0, 25.0)]
        [InlineData(314.7, 44.5, 180.0)]
        [InlineData(180.0, 80.0, 333.3)]
        public void AnOrdinaryMosaicIsExactlyAsBefore(double ra, double dec, double rot) {
            const int rows = 2, cols = 3;
            const double fovW = 134.57, fovH = 89.95, overlap = 15.0;
            var panels = TsConvert.MosaicPanelCentres(ra, dec, fovW, fovH, rot, rows, cols, overlap);

            Assert.Equal(rows * cols, panels.Count);
            var strideW = (fovW / 60.0) * (1.0 - overlap / 100.0);
            var strideH = (fovH / 60.0) * (1.0 - overlap / 100.0);
            var r = rot * Math.PI / 180.0;
            foreach (var p in panels) {
                var cx = (p.Col - (cols - 1) / 2.0) * strideW;
                var cy = ((rows - 1) / 2.0 - p.Row) * strideH;
                var de = cx * Math.Cos(r) + cy * Math.Sin(r);
                var dn = -cx * Math.Sin(r) + cy * Math.Cos(r);
                Assert.Equal(ra + de / Math.Cos(dec * Math.PI / 180.0), p.RaDeg);
                Assert.Equal(dec + dn, p.DecDeg);
            }
        }

        [Fact]
        public void AnOrdinaryTargetIsWrittenAtItsOwnPosition() {
            var target = Assert.Single(PushTwice(100.0, -30.0, rows: 1, cols: 1));
            Assert.Equal(100.0 / 15.0, target.Ra);
            Assert.Equal(-30.0, target.Dec);
        }
    }
}
