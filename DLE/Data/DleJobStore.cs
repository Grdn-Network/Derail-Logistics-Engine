using DLE.Jobs;
using DV.ThingTypes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DLE.Data
{
    /// <summary>
    /// DLE owns persistence for its Direct Haul jobs (they are filtered out of the vanilla
    /// job save, which cannot reload a ComplexTransport chain). On save, every live job is
    /// snapshotted; on world load the cars are found again by GUID (cars and their cargo
    /// persist through the vanilla save) and the same job is rebuilt with the same ID.
    /// A job that was taken is re-taken after the rebuild (#94): restoring it as open
    /// paper made a crew's loaded haul indistinguishable from un-taken booklets, and the
    /// lock-on purge legally expired it. Host or singleplayer only.
    /// </summary>
    public static class DleJobStore
    {
        private const string SaveKey = "DLE_Jobs_v1";
        private const int SchemaVersion = 1;

        // Jobs settled during the current restore, so a job is never settled twice (a
        // settle that throws part way is not retried by the restore's catch).
        private static readonly HashSet<string> _settledThisRestore = new HashSet<string>(StringComparer.Ordinal);

        [Serializable]
        public class JobSnapshot
        {
            public string JobId;
            public string OriginYardId;
            public string DestYardId;
            public string Cargo;
            public List<string> CarGuids;
            public float Wage;
            public float BonusTime;
            public string SpawnTrackDisplay;
            public bool IncludeLoadTask;
            public int PlannedCars;
            public int LoadedCarloads;
            public bool UnpaidMove;
            // Additive since 0.43.000: absent in older saves, defaulting to false, which
            // restores the job as open paper exactly like those saves expect.
            public bool WasTaken;
            // Additive since 0.6.1: mixed cargo manifest (#118). Null on single-cargo
            // jobs and in older saves, which restore exactly as before.
            public List<LineSnapshot> Lines;
            // Additive since 0.8: the dispatcher's free-text note (#225). Null before.
            public string Note;
            // Additive since 0.8 desk wave: signature state + desk sticky (#225).
            // Absent in older saves, restoring as null = pre-desk paper (reads signed).
            public string SignState;
            public string SignedBy;
            public string SignReason;
            public string DeskLabel;
        }

        [Serializable]
        public class LineSnapshot
        {
            public string Cargo;
            public List<string> CarGuids;
            public float Pay;
            public bool Unpaid;
            public int Loaded;
        }

        [Serializable]
        private class SaveData
        {
            public int SchemaVersion;
            public List<JobSnapshot> Jobs;
        }

        public static void SaveTo(SaveGameData data)
        {
            var snapshots = new List<JobSnapshot>();
            foreach (var kv in StaticDirectHaulJobDefinition.jobDefinitions)
            {
                var def = kv.Value;
                if (def == null || def.carsToTransport == null) continue;
                // Completed jobs unregister via OnDestroy; anything still registered is live.
                snapshots.Add(new JobSnapshot
                {
                    JobId = kv.Key,
                    OriginYardId = def.chainData?.chainOriginYardId,
                    DestYardId = def.chainData?.chainDestinationYardId,
                    Cargo = def.transportedCargo.ToString(),
                    CarGuids = def.carsToTransport.Select(c => c.carGuid).ToList(),
                    Wage = def.deliveryPayment,
                    BonusTime = def.timeLimitForJob,
                    SpawnTrackDisplay = def.spawnTrackDisplay,
                    IncludeLoadTask = def.includeLoadTask,
                    PlannedCars = def.plannedCarCount,
                    LoadedCarloads = def.loadedCarloads,
                    UnpaidMove = def.unpaidMove,
                    WasTaken = def.LiveJob?.State == JobState.InProgress,
                    Lines = SnapshotLines(def),
                    Note = def.dispatcherNote,
                    SignState = def.signState,
                    SignedBy = def.signedBy,
                    SignReason = def.signReason,
                    DeskLabel = def.deskLabel,
                });
            }
            data.SetObject(SaveKey, new SaveData { SchemaVersion = SchemaVersion, Jobs = snapshots });
            Main.Log($"[JobStore] saved {snapshots.Count} Direct Haul job(s).");
        }

        /// <summary>Manifest lines by car GUID (the stable key across saves; plate IDs
        /// are rebuilt from the live cars on restore). Null for single-cargo jobs.</summary>
        private static List<LineSnapshot> SnapshotLines(StaticDirectHaulJobDefinition def)
        {
            if (def.manifest == null || def.manifest.Count == 0) return null;
            var guidById = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var c in def.carsToTransport)
                if (c?.ID != null && c.carGuid != null) guidById[c.ID] = c.carGuid;
            var lines = new List<LineSnapshot>();
            foreach (var line in def.manifest)
            {
                var guids = new List<string>();
                foreach (var id in line.CarIds ?? new List<string>())
                    if (guidById.TryGetValue(id, out var g)) guids.Add(g);
                lines.Add(new LineSnapshot
                {
                    Cargo = line.Cargo.ToString(),
                    CarGuids = guids,
                    Pay = line.Pay,
                    Unpaid = line.Unpaid,
                    Loaded = line.Loaded,
                });
            }
            return lines;
        }

        public static void RestoreFrom(SaveGameData data)
        {
            _settledThisRestore.Clear();
            SaveData payload = null;
            try { payload = data.GetObject<SaveData>(SaveKey); }
            catch (Exception ex) { Main.LogAlways($"[JobStore] job save unreadable, skipping: {ex.Message}"); }
            if (payload?.Jobs == null || payload.Jobs.Count == 0) { ReconcileReservations(); return; }
            if (payload.SchemaVersion != SchemaVersion)
            {
                Main.LogAlways($"[JobStore] job schema {payload.SchemaVersion} != {SchemaVersion}; dropping every saved Direct Haul job. Taken hauls will be gone after this load.");
                ReconcileReservations();
                return;
            }

            // carGuid -> TrainCar for every car the vanilla save brought back.
            var byGuid = new Dictionary<string, TrainCar>(StringComparer.Ordinal);
            foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
                if (kv.Key?.carGuid != null)
                    byGuid[kv.Key.carGuid] = kv.Value;

            int restored = 0, retaken = 0;
            foreach (var snap in payload.Jobs)
            {
                try
                {
                    if (RestoreOne(snap, byGuid, ref retaken)) restored++;
                }
                catch (Exception ex)
                {
                    Main.LogAlways($"[JobStore] {snap.JobId}: restore failed ({ex.GetType().Name}: {ex.Message}); skipped.");
                    // The haul is gone either way: settle it so its cars come free and its
                    // charged supply returns. Not when the rebuild already registered the
                    // job (the throw came after it), since that job is live.
                    if (snap?.JobId != null && !StaticDirectHaulJobDefinition.jobDefinitions.ContainsKey(snap.JobId))
                    {
                        try { SettleDropped(snap, byGuid, "the restore threw"); }
                        catch (Exception settleEx)
                        {
                            Main.LogAlways($"[JobStore] {snap.JobId}: settling the dropped haul failed too ({settleEx.GetType().Name}: {settleEx.Message}).");
                        }
                    }
                }
            }
            ReconcileReservations();

            // Always logged: this one line was the forensic key to #94 (it proved every
            // job had been demoted to Available before the purge ran).
            Main.LogAlways($"[JobStore] restored {restored}/{payload.Jobs.Count} Direct Haul job(s); " +
                     $"{retaken} re-taken (in progress at save), the rest are open at their origin offices.");
        }

        /// <summary>
        /// After any restore outcome (including none): supply promised to jobs that did
        /// not survive returns. Surviving OPEN paper drops its hold to soft (taking it
        /// re-hardens through the normal accept gate); re-taken jobs keep hard holds.
        /// </summary>
        private static void ReconcileReservations()
        {
            Economy.EconomyState.Instance.ReleaseOrphanedReservations(
                id => StaticDirectHaulJobDefinition.jobDefinitions.ContainsKey(id));
            Economy.EconomyState.Instance.SyncReservationTiers(id =>
                StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(id, out var d) &&
                (d.LiveJob == null || d.LiveJob.State == DV.ThingTypes.JobState.Available));
        }

        /// <summary>
        /// A saved haul that can't come back settles its ledger as it dies, whatever the
        /// reason. Surviving cars unload in place and their carloads go back to the origin
        /// pile as the cargo actually aboard, paid or imported as the haul was, and their
        /// plates clear. Carloads on cars that didn't survive the load are lost with them,
        /// and the log says so. Carloads that never loaded go back too: the attach (or a
        /// mixed haul's creation) charged the origin for every car, so those were only a
        /// debit on paper. Without this a dropped haul stood loaded, jobless and
        /// unusable forever while the origin pile stayed short.
        /// </summary>
        private static void SettleDropped(JobSnapshot snap, Dictionary<string, TrainCar> byGuid, string why)
        {
            if (snap?.JobId == null || !_settledThisRestore.Add(snap.JobId)) return;
            JobUtils.EnsureCounterPast(snap.JobId);
            var econ = Economy.EconomyState.Instance;
            bool originKnown = snap.OriginYardId != null && econ.Facilities.ContainsKey(snap.OriginYardId);
            var back = new Dictionary<(CargoType cargo, bool paid), int>();
            int survivors = 0, missing = 0, neverLoaded = 0, neverLost = 0;
            void Add(CargoType cargo, bool paid, int n)
            {
                back.TryGetValue((cargo, paid), out var have);
                back[(cargo, paid)] = have + n;
            }
            // Unloads one set's surviving cars in place; returns how many carried cargo.
            int Settle(IEnumerable<string> guids, bool paid)
            {
                int aboardHere = 0;
                if (guids == null) return 0;
                foreach (var guid in guids)
                {
                    if (guid == null || !byGuid.TryGetValue(guid, out var tc) || tc == null) { missing++; continue; }
                    survivors++;
                    var c = tc.logicCar;
                    if (c != null && c.LoadedCargoAmount > 0f)
                    {
                        var aboard = c.CurrentCargoTypeInCar;
                        c.UnloadCargo(c.LoadedCargoAmount, aboard);
                        Add(aboard, paid, 1);
                        aboardHere++;
                    }
                    tc.UpdateJobIdOnCarPlates(string.Empty);
                }
                return aboardHere;
            }
            // Never loaded = attached minus loaded. The saved tallies only count up (a
            // load adds one; unloading at the destination never lowers them), so carloads
            // already unloaded there are not in this count. It comes from the saved
            // numbers, not the surviving cars: a missing car that never loaded still owes
            // its debit back. The higher of the tally and the cargo found aboard is used,
            // so cargo returned by Settle is never counted again.
            void ReturnNeverLoaded(string cargoName, bool paid, int attached, int loaded, int aboardHere)
            {
                int n = Math.Max(0, attached - Math.Max(loaded, aboardHere));
                if (n == 0) return;
                if (!Enum.TryParse<CargoType>(cargoName, out var cargo)) { neverLost += n; return; }
                if (cargo == CargoType.None) return; // rider line: never charged
                Add(cargo, paid, n);
                neverLoaded += n;
            }
            if (snap.Lines != null && snap.Lines.Count > 0)
            {
                foreach (var ls in snap.Lines)
                {
                    int aboardHere = Settle(ls.CarGuids, !ls.Unpaid);
                    ReturnNeverLoaded(ls.Cargo, !ls.Unpaid, ls.CarGuids?.Count ?? 0, ls.Loaded, aboardHere);
                }
            }
            else
            {
                int aboardHere = Settle(snap.CarGuids, !snap.UnpaidMove);
                ReturnNeverLoaded(snap.Cargo, !snap.UnpaidMove, snap.CarGuids?.Count ?? 0, snap.LoadedCarloads, aboardHere);
            }

            float returned = 0f;
            int lostAboard = 0;
            foreach (var kv in back)
            {
                if (originKnown) returned += econ.ReturnSupply(snap.OriginYardId, kv.Key.cargo, kv.Value, kv.Key.paid);
                else lostAboard += kv.Value;
            }
            Main.LogAlways($"[JobStore] {snap.JobId}: {why}; job dropped." +
                (survivors > 0 ? $" {survivors} car(s) freed" : "") +
                (returned > 0f ? $", {returned:0} carload(s) back at {snap.OriginYardId}" +
                    (neverLoaded > 0 ? $" ({neverLoaded} never loaded)" : "") : "") +
                (missing > 0 ? $"; {missing} car(s) missing with any cargo aboard" : "") +
                (lostAboard > 0 ? $"; {lostAboard} carload(s) lost, {snap.OriginYardId} is no longer a station" : "") +
                (neverLost > 0 ? $"; {neverLost} never-loaded carload(s) lost, their cargo no longer exists" : "") +
                ". The crew's booklet is gone.");
        }

        private static bool RestoreOne(JobSnapshot snap, Dictionary<string, TrainCar> byGuid, ref int retaken)
        {
            if (string.IsNullOrEmpty(snap.JobId) || snap.CarGuids == null) return false;
            if (StaticDirectHaulJobDefinition.jobDefinitions.ContainsKey(snap.JobId)) return false;

            var origin = StationController.GetStationByYardID(snap.OriginYardId);
            var dest = StationController.GetStationByYardID(snap.DestYardId);
            if (origin == null || dest == null || !Enum.TryParse<CargoType>(snap.Cargo, out var cargo))
            {
                SettleDropped(snap, byGuid, "station or cargo no longer resolves");
                return false;
            }

            // Mixed manifest (#118): every line's cars must resolve or the job drops; a
            // mixed booklet over half its consist would misload and miscredit.
            if (snap.Lines != null && snap.Lines.Count > 0)
            {
                var lines = new List<Jobs.CargoLine>();
                var mixedCars = new List<TrainCar>();
                foreach (var ls in snap.Lines)
                {
                    if (!Enum.TryParse<CargoType>(ls.Cargo, out var lineCargo))
                    { SettleDropped(snap, byGuid, $"line cargo {ls.Cargo} no longer resolves"); return false; }
                    var line = new Jobs.CargoLine { Cargo = lineCargo, Pay = ls.Pay, Unpaid = ls.Unpaid, Loaded = ls.Loaded };
                    foreach (var guid in ls.CarGuids ?? new List<string>())
                    {
                        if (!byGuid.TryGetValue(guid, out var tc) || tc.logicCar == null)
                        { SettleDropped(snap, byGuid, "a manifest car is missing after load"); return false; }
                        line.CarIds.Add(tc.logicCar.ID);
                        mixedCars.Add(tc);
                    }
                    lines.Add(line);
                }
                bool mixedOk = DirectHaulGenerator.TryRebuildMixed(origin, dest, lines, mixedCars,
                    snap.JobId, snap.Wage, snap.BonusTime, snap.SpawnTrackDisplay);
                if (!mixedOk) SettleDropped(snap, byGuid, "the mixed haul could not be rebuilt");
                if (mixedOk)
                {
                    JobUtils.EnsureCounterPast(snap.JobId);
                    if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(snap.JobId, out var mixedDef))
                    {
                        if (snap.LoadedCarloads > 0 && mixedDef.loadedCarloads < snap.LoadedCarloads)
                            mixedDef.loadedCarloads = snap.LoadedCarloads;
                        mixedDef.unpaidMove = snap.UnpaidMove;
                        if (snap.WasTaken && mixedDef.LiveJob != null &&
                            mixedDef.LiveJob.State == JobState.Available)
                        {
                            DV.Utils.SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance
                                .TakeJob(mixedDef.LiveJob, true);
                            retaken++;
                        }
                    }
                }
                return mixedOk;
            }

            var cars = new List<TrainCar>();
            foreach (var guid in snap.CarGuids)
                if (byGuid.TryGetValue(guid, out var tc)) cars.Add(tc);
            if (cars.Count != snap.CarGuids.Count)
            {
                // A carless (finite mode) job legitimately has zero cars until players
                // bring empties; anything else with missing cars is unrecoverable.
                if (!(snap.IncludeLoadTask && snap.CarGuids.Count == 0))
                {
                    // The settle also advances the route counter past this dropped ID,
                    // so a future job can't be minted with the same ID and inherit this
                    // one's still-persisted crew assignment.
                    SettleDropped(snap, byGuid, $"only {cars.Count}/{snap.CarGuids.Count} cars found after load");
                    return false;
                }
            }

            bool ok = DirectHaulGenerator.TryRebuild(origin, dest, cars, cargo,
                snap.JobId, snap.Wage, snap.BonusTime, snap.SpawnTrackDisplay,
                snap.IncludeLoadTask, snap.PlannedCars);
            if (!ok) SettleDropped(snap, byGuid, "the haul could not be rebuilt");
            if (ok)
            {
                JobUtils.EnsureCounterPast(snap.JobId);
                if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(snap.JobId, out var rebuilt))
                {
                    // The saved tally outranks the rebuild's inference (cars may have been
                    // unloaded at the destination before the save, leaving them empty but
                    // legitimately delivered-in-progress).
                    if (snap.LoadedCarloads > 0 && rebuilt.loadedCarloads < snap.LoadedCarloads)
                        rebuilt.loadedCarloads = snap.LoadedCarloads;
                    rebuilt.unpaidMove = snap.UnpaidMove;
                    rebuilt.dispatcherNote = snap.Note;
                    // A reply that never printed is lost in the mail: pending reverts
                    // to unsigned so the dispatcher can simply fax again.
                    rebuilt.signState = snap.SignState == "pending" ? "unsigned" : snap.SignState;
                    rebuilt.signedBy = snap.SignedBy;
                    rebuilt.signReason = snap.SignReason;
                    rebuilt.deskLabel = snap.DeskLabel;

                    // #94: a haul that was in progress at save comes back in progress, the
                    // same way the vanilla save restores taken jobs. The rebuild leaves it
                    // Available, so a crew's running (even loaded) haul looked exactly like
                    // un-taken paper and the lock-on purge expired it among the open booklets.
                    if (snap.WasTaken && rebuilt.LiveJob != null &&
                        rebuilt.LiveJob.State == JobState.Available)
                    {
                        DV.Utils.SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance
                            .TakeJob(rebuilt.LiveJob, true);
                        retaken++;
                        Main.LogAlways($"[JobStore] {snap.JobId} restored as TAKEN; the crew's haul survives the restart.");
                    }
                }
            }
            return ok;
        }
    }
}
