using ACP.NINA.Plugin.Models;
using NINA.Core.Utility;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ACP.NINA.Plugin.Services.TargetScheduler {

    /// What one push did, in the shape both the sequencer log and the dock can
    /// render without recomputing anything.
    public class TsPushResult {

        public bool Success { get; set; }

        /// Set when the push did not run, in words the user can act on.
        public string Failure { get; set; }

        public string DbPath { get; set; }
        public string BackupPath { get; set; }
        public int UserVersion { get; set; }
        public TsSyncOutcome Outcome { get; set; }

        /// Plans that produced at least one exposure plan row.
        public List<string> Pushed { get; } = new List<string>();

        /// The ACP ids of the plans in Pushed. Only these get a link posted
        /// back to ACP: a plan left out has no rows on this rig, and a link
        /// would put it in this rig's scope for the next upload.
        public HashSet<string> PushedPlanIds { get; } = new HashSet<string>(StringComparer.Ordinal);

        /// Plans the push itself could not use, and why, keyed by plan name.
        public List<string> LeftOut { get; } = new List<string>();

        /// The ts_refs and ts_base_snapshot captured for each plan, ready to go
        /// back to ACP so a later sync can tell an ACP edit from a Target
        /// Scheduler one.
        public List<TsPlanState> PlanStates { get; } = new List<TsPlanState>();

        /// Every exposure template the profile holds after the push, read back
        /// with the snapshot. Sent to ACP so it has a template list when it
        /// cannot read this machine's database.
        public List<TsExposureTemplate> Templates { get; } = new List<TsExposureTemplate>();

        /// How many attempts it took, which is 1 unless the database was locked.
        public int Attempts { get; set; } = 1;

        /// Plan filter names written under the wheel's spelling, plan name to slot.
        public SortedDictionary<string, string> FilterRenames { get; } =
            new SortedDictionary<string, string>(StringComparer.Ordinal);

        /// Plan filter names the wheel has no slot for. Their rows are
        /// skipped, not pushed (docs/specs/gear-templates.md section 5).
        public List<string> FiltersNotOnWheel { get; } = new List<string>();

        /// What the gear template writer did with each gear template of the
        /// pushed plans' cameras. Empty against today's ACP.
        public List<TsTemplateResult> GearResults { get; } = new List<TsTemplateResult>();

        /// Lines worth reading after the sync: rows skipped for a filter not
        /// on the wheel, a template field held on a conflict, a rename that
        /// waits. Shown after Sync for tonight and Sync All to TS.
        public List<string> SyncNotes { get; } = new List<string>();

        /// True when the push moved the plans listed in some template's
        /// repoint_from, so ACP can clear the lists.
        public bool RepointDone { get; set; }

        /// The line the spec asks for: N plans synced, M left out and why.
        public string Summary() {
            if (!Success) return Failure ?? "The Target Scheduler sync did not run.";

            var line = $"{Pushed.Count} {(Pushed.Count == 1 ? "plan" : "plans")} loaded into " +
                       $"Target Scheduler: {Outcome.ToShortString()}.";
            if (LeftOut.Count > 0) {
                var named = string.Join(", ", LeftOut.Take(5));
                var more = LeftOut.Count > 5 ? $", and {LeftOut.Count - 5} more" : string.Empty;
                line += $" {LeftOut.Count} left out: {named}{more}.";
            }
            if (Attempts > 1) {
                line += $" The database was locked, so it took {Attempts} attempts.";
            }
            if (FilterRenames.Count > 0) {
                var pairs = string.Join(", ", FilterRenames.Select(kv => $"{kv.Key} as {kv.Value}"));
                line += $" Filters written under the wheel's names: {pairs}.";
            }
            foreach (var note in SyncNotes) {
                line += " " + (note.EndsWith(".", StringComparison.Ordinal) ? note : note + ".");
            }
            if (Outcome.ConflictLines.Count > 0) {
                line += " " + string.Join(" ", Outcome.ConflictLines.Select(l => l + "."));
            }
            // docs/specs/goal-panel-and-ts-order.md section 3.
            if (Outcome.DisabledPlans > 0) {
                line += $" {Outcome.DisabledPlans} exposure " +
                        $"{(Outcome.DisabledPlans == 1 ? "plan" : "plans")} of rows removed in ACP disabled, frames kept.";
            }
            if (Outcome.ExposureMismatches.Count > 0) {
                line += " " + string.Join(" ", Outcome.ExposureMismatches.Select(l => l + "."));
            }
            if (Outcome.StrayTemplates.Count > 0) {
                line += $" Templates whose filter is on no camera, to delete in Target Scheduler: " +
                        $"{string.Join(", ", Outcome.StrayTemplates)}.";
            }
            // docs/specs/goal-panel-and-ts-order.md section 6.
            if (Outcome.GraderWrittenProjects.Count > 0) {
                line += $" The external grader's accepted counts written, and the grader turned on, for: " +
                        $"{string.Join(", ", Outcome.GraderWrittenProjects)}.";
            }
            foreach (var note in Outcome.Notes.Where(n => n.Contains("grader figures not written") || n.Contains("grader counts not written"))) {
                line += " " + note;
            }
            return line;
        }
    }

    /// Loading ACP plans into Target Scheduler.
    public interface ITsPushService {

        /// Push `plans` into the Target Scheduler database for `profileId`.
        ///
        /// Never writes while a Target Scheduler container is running, takes a
        /// backup before the first write, and refuses a schema version outside
        /// the supported range before touching a row.
        ///
        /// `wheelFilters` are the profile's filter wheel slot names. When given,
        /// templates are written under those names; see TsConvert.BuildPayload.
        Task<TsPushResult> PushAsync(
            IReadOnlyList<Plan> plans,
            GearResponse gear,
            string profileId,
            CancellationToken token = default,
            IReadOnlyList<string> wheelFilters = null,
            string profileName = null,
            double rotationEdgeMarginDeg = 0.0
        );

        /// Every exposure template the profile holds now, read without
        /// writing, with each one's id, guid and plans. Null when the
        /// database cannot be read. Sent to ACP before a sync so its pull runs
        /// first (docs/specs/gear-templates.md section 9).
        Task<IReadOnlyList<TsExposureTemplate>> ReadTemplatesAsync(
            string profileId,
            CancellationToken token = default
        );

        /// Write the state column, and only that column, for every plan in
        /// `heldPlans` that already has a Target Scheduler row for `profileId`.
        /// No row is ever inserted here. See TsHeldStates and
        /// docs/specs/ts-project-settings.md section 6. Null on any failure
        /// that would also have failed a push (busy container, bad schema,
        /// locked database); the caller treats a null result as "nothing was
        /// held", not as an error worth its own failure message, because a
        /// held write is a courtesy on top of the real push.
        Task<TsHeldStates.Outcome> WriteHeldStatesAsync(
            IReadOnlyList<Plan> heldPlans,
            string profileId,
            CancellationToken token = default
        );
    }

    /// The push, wired together.
    ///
    /// This class is only the sequencing: refuse when Target Scheduler is busy,
    /// open, back up, convert, write with a retry, read back, stamp. The rules
    /// about what a row should contain all live in TsConvert and TsUpsert,
    /// where the Python extension's logic was ported to.
    [Export(typeof(ITsPushService))]
    public class TsPushService : ITsPushService {

        private readonly ITsContainerWatch containerWatch;
        private readonly Func<string, TargetSchedulerDb> openDb;
        private readonly Func<long> clock;

        [ImportingConstructor]
        public TsPushService(ITsContainerWatch containerWatch)
            : this(containerWatch, null, null) { }

        /// The database factory and the clock are seams for the tests, which
        /// need a fixture file rather than the machine's real install and a
        /// frozen createdate rather than the wall clock.
        public TsPushService(
            ITsContainerWatch containerWatch,
            Func<string, TargetSchedulerDb> openDb,
            Func<long> clock
        ) {
            this.containerWatch = containerWatch;
            this.openDb = openDb ?? (path => TargetSchedulerDb.Open(path));
            this.clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        /// The path to push to. Null means the conventional install location.
        public string DbPathOverride { get; set; }

        /// Whether to copy the database before writing. Only a test has any
        /// business turning this off.
        public bool MakeBackup { get; set; } = true;

        public async Task<TsPushResult> PushAsync(
            IReadOnlyList<Plan> plans,
            GearResponse gear,
            string profileId,
            CancellationToken token = default,
            IReadOnlyList<string> wheelFilters = null,
            string profileName = null,
            double rotationEdgeMarginDeg = 0.0
        ) {
            var result = new TsPushResult();
            plans = plans ?? new List<Plan>();

            if (string.IsNullOrWhiteSpace(profileId)) {
                result.Failure = "No NINA profile is active, so there is nothing to sync into.";
                return result;
            }

            // 1) Stay out of a running container's way. Target Scheduler reads
            // its database between scheduling decisions, so writing underneath
            // it means the night runs on a plan that no longer matches what is
            // on disk.
            if (containerWatch != null && containerWatch.IsRunning) {
                // One sentence: the reason, then the consequence. The
                // reason already says a container is running.
                result.Failure = containerWatch.Explain().TrimEnd('.') + ", so nothing was written.";
                return result;
            }

            if (plans.Count == 0) {
                result.Failure = "There were no plans to load, so Target Scheduler was left as it was.";
                return result;
            }

            // 2) Open, which is also where the schema version is checked. Both
            // of these failures are worth their own words: one is a missing
            // install, the other is a Target Scheduler this plugin does not
            // know how to write to yet.
            TargetSchedulerDb db;
            try {
                db = openDb(DbPathOverride);
            } catch (TsSchemaVersionException ex) {
                result.Failure = ex.Message;
                return result;
            } catch (FileNotFoundException ex) {
                result.Failure = ex.Message;
                return result;
            } catch (Exception ex) {
                result.Failure = $"The Target Scheduler database could not be opened: {ex.Message}";
                return result;
            }

            using (db) {
                result.DbPath = db.DbPath;
                result.UserVersion = db.UserVersion;

                TsSyncPayload payload;
                try {
                    payload = TsConvert.BuildPayload(plans, gear, profileId, clock(), wheelFilters, null, profileName,
                        rotationEdgeMarginDeg);
                    foreach (var kv in payload.FilterRenames) result.FilterRenames[kv.Key] = kv.Value;
                    result.FiltersNotOnWheel.AddRange(payload.FiltersNotOnWheel);
                } catch (TsPushValidationException ex) {
                    // A plan that cannot be identified. The message says what to
                    // rename, and nothing was written.
                    result.Failure = ex.Message;
                    return result;
                }
                RecordWhatWasUsable(plans, payload, result);

                if (result.Pushed.Count == 0) {
                    result.Failure =
                        "None of the plans had a filter goal with hours on it, so there was " +
                        "nothing to write.";
                    if (payload.SyncNotes.Count > 0) {
                        result.Failure = "None of the plans had a row to write. " +
                            string.Join(" ", payload.SyncNotes) + " Nothing was written.";
                    }
                    return result;
                }

                // 3) The write, retried on a locked database. The backup is
                // taken once the write lock is held and before the first write,
                // so it is exactly what the user had. A retry takes a new one,
                // because the lock was let go in between.
                var backingUp = false;
                try {
                    var attempts = 0;
                    result.Outcome = await db.RunWriteAsync(
                        conn => {
                            attempts++;
                            if (MakeBackup) {
                                backingUp = true;
                                result.BackupPath = TargetSchedulerDb.BackupTo(db.DbPath);
                                backingUp = false;
                            }
                            return TsUpsert.Apply(conn, db.UserVersion, db.ColumnsByTable, payload);
                        },
                        token
                    ).ConfigureAwait(false);
                    result.Attempts = attempts;
                    // Every note says why a row was not matched the way its plan
                    // expected (a link that no longer holds, a legacy rule name
                    // replaced). They used to go nowhere, which hid why the
                    // 2026-10-09 sync made duplicates.
                    foreach (var note in result.Outcome.Notes) {
                        Logger.Info($"ACP: sync note: {note}");
                    }
                    result.GearResults.AddRange(result.Outcome.GearResults);
                    result.RepointDone = result.Outcome.RepointDone == true;
                    foreach (var line in payload.SyncNotes.Concat(result.Outcome.SyncNotes)) {
                        if (!result.SyncNotes.Contains(line)) result.SyncNotes.Add(line);
                    }
                    if (result.Outcome.MigratedGuids > 0) {
                        Logger.Info(
                            $"ACP: migrated {result.Outcome.MigratedGuids} Target Scheduler " +
                            "row(s) onto the new ACP identity recipe.");
                    }
                } catch (TsPushValidationException ex) {
                    result.Failure = ex.Message;
                    return result;
                } catch (Microsoft.Data.Sqlite.SqliteException ex) when (TargetSchedulerDb.IsLocked(ex)) {
                    result.Failure =
                        "Target Scheduler's database stayed locked through three retries, so " +
                        "nothing was written. Close Target Scheduler's project view and try again.";
                    return result;
                } catch (Exception ex) when (backingUp) {
                    result.Failure =
                        $"The Target Scheduler database could not be backed up, so nothing " +
                        $"was written: {ex.Message}";
                    return result;
                } catch (Exception ex) {
                    result.Failure = $"The Target Scheduler write failed and was rolled back: {ex.Message}";
                    return result;
                }

                // 4) Read back what actually landed and stamp each plan, so the
                // next sync has a base to diff against.
                try {
                    var snapshot = db.ReadAll(profileId);
                    result.Templates.AddRange(snapshot.TemplatesById.Values);
                    var projectByGuid = payload.Projects.ToDictionary(p => p.Guid, p => p);
                    foreach (var plan in plans) {
                        TsProject pushedProject;
                        projectByGuid.TryGetValue(
                            TsGuid.Project(profileId, TsConvert.ProjectNameOf(plan)), out pushedProject);
                        // The camera names the templates of rows derived from
                        // an older ACP's filter_goals, as TsConvert named them.
                        var camera = gear?.Cameras?.FirstOrDefault(c => c?.Id != null && c.Id == plan.CameraId);
                        result.PlanStates.Add(new TsPlanState {
                            PlanId = plan.Id,
                            Refs = TsState.BuildRefs(
                                snapshot, plan, profileId, db.UserVersion, TsState.OperationPush,
                                camera: camera),
                            BaseSnapshot = TsState.BuildBaseSnapshot(
                                snapshot, plan, profileId, pushedProject, result.Outcome, camera,
                                rotationEdgeMarginDeg),
                        });
                    }
                } catch (Exception ex) {
                    // The rows are written and committed. Failing to describe
                    // them afterwards is worth a warning, not a failed sync.
                    Logger.Warning($"ACP: the Target Scheduler rows were written but could not be " +
                                   $"read back for the plan snapshot: {ex.Message}");
                }

                result.Success = true;
                return result;
            }
        }

        public Task<IReadOnlyList<TsExposureTemplate>> ReadTemplatesAsync(
            string profileId,
            CancellationToken token = default
        ) {
            if (string.IsNullOrWhiteSpace(profileId)) return Task.FromResult<IReadOnlyList<TsExposureTemplate>>(null);
            TargetSchedulerDb db;
            try {
                db = openDb(DbPathOverride);
            } catch (Exception) {
                return Task.FromResult<IReadOnlyList<TsExposureTemplate>>(null);
            }
            using (db) {
                try {
                    var snapshot = db.ReadAll(profileId);
                    IReadOnlyList<TsExposureTemplate> templates =
                        snapshot.TemplatesById.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
                    return Task.FromResult(templates);
                } catch (Exception ex) {
                    Logger.Warning($"ACP: could not read the template list: {ex.Message}");
                    return Task.FromResult<IReadOnlyList<TsExposureTemplate>>(null);
                }
            }
        }

        public async Task<TsHeldStates.Outcome> WriteHeldStatesAsync(
            IReadOnlyList<Plan> heldPlans,
            string profileId,
            CancellationToken token = default
        ) {
            heldPlans = heldPlans ?? new List<Plan>();
            if (heldPlans.Count == 0) return new TsHeldStates.Outcome();
            if (string.IsNullOrWhiteSpace(profileId)) return null;
            if (containerWatch != null && containerWatch.IsRunning) return null;

            TargetSchedulerDb db;
            try {
                db = openDb(DbPathOverride);
            } catch (Exception) {
                return null;
            }

            using (db) {
                try {
                    return await db.RunWriteAsync(
                        conn => TsHeldStates.Apply(
                            conn, db.UserVersion, db.ColumnsByTable, heldPlans, profileId, clock()),
                        token
                    ).ConfigureAwait(false);
                } catch (Microsoft.Data.Sqlite.SqliteException ex) when (TargetSchedulerDb.IsLocked(ex)) {
                    return null;
                } catch (Exception ex) {
                    Logger.Warning($"ACP: could not write held project states: {ex.Message}");
                    return null;
                }
            }
        }

        /// Work out which plans actually reached the database and which fell
        /// out on the way, so the log can say why rather than just how many.
        private static void RecordWhatWasUsable(
            IReadOnlyList<Plan> plans, TsSyncPayload payload, TsPushResult result
        ) {
            var targetsWithPlans = new HashSet<string>(
                payload.PlansByTargetGuid.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key));

            foreach (var plan in plans) {
                var name = PlanName(plan);
                var projectName = TsConvert.ProjectNameOf(plan);

                var rows = TsRows.RowsOf(plan, null);
                if (rows.Count == 0) {
                    result.LeftOut.Add($"{name} (no filter rows)");
                    continue;
                }
                if (rows.All(r => TsRows.Desired(r) <= 0)) {
                    result.LeftOut.Add($"{name} (no filter row has a goal)");
                    continue;
                }

                // The converter names its targets from the project and the
                // panel, so a plan reached the database if any of its target
                // guids picked up exposure plans.
                var reached = payload.TargetsByProjectGuid
                    .SelectMany(kv => kv.Value)
                    .Any(t => targetsWithPlans.Contains(t.Guid) && BelongsTo(t.Name, plan));

                if (reached) {
                    result.Pushed.Add(name);
                    if (!string.IsNullOrWhiteSpace(plan.Id)) result.PushedPlanIds.Add(plan.Id);
                } else result.LeftOut.Add($"{name} (nothing to write for it)");
            }
        }

        /// Whether a converted target row came from this plan. The converter
        /// names a single panel after the target and a mosaic panel after the
        /// target plus a suffix, so the base name is the link.
        private static bool BelongsTo(string targetName, Plan plan) {
            var baseName = !string.IsNullOrWhiteSpace(plan?.Target?.Name)
                ? plan.Target.Name
                : (!string.IsNullOrWhiteSpace(plan?.Id) ? plan.Id : "Untitled");
            return targetName == baseName ||
                   targetName.StartsWith(baseName + " Panel ", StringComparison.Ordinal);
        }

        private static string PlanName(Plan plan) {
            if (!string.IsNullOrWhiteSpace(plan?.Target?.Name)) return plan.Target.Name;
            if (!string.IsNullOrWhiteSpace(plan?.ProjectName)) return plan.ProjectName;
            return plan?.Id ?? "an unnamed plan";
        }
    }
}
