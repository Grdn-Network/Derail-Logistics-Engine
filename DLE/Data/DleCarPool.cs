using DV.Logic.Job;
using DV.ThingTypes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using JobTrack = DV.Logic.Job.Track;

namespace DLE.Data
{
    /// <summary>
    /// Finite/persistence mode: the pool of empty cars DLE has spawned into the world.
    /// Pool cars are protected from the unused-car deleter so the fleet is stable; players
    /// (directed by dispatch) move them to producers to fill carless jobs. Persisted under
    /// DLE_CarPool_v1.
    /// </summary>
    public class DleCarPool
    {
        private const string SaveKey = "DLE_CarPool_v1";
        private const int SchemaVersion = 1;

        public static readonly DleCarPool Instance = new DleCarPool();
        private DleCarPool() { }

        private HashSet<string> _guids = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Whether this save has ever received its one-time starter pools. Old saves that
        /// predate the finite world load as false and seed exactly once, same as a new
        /// game; after that, car counts only change through play, company.respawn or the
        /// empties API. Never an automatic top-up.
        /// </summary>
        public bool PoolsSeeded { get; private set; }

        public bool Contains(string carGuid) => carGuid != null && _guids.Contains(carGuid);
        public int Count => _guids.Count;

        /// <summary>
        /// One-time starter seeding for a save that has never had it, spread across frames.
        /// Two guards keep it exactly once without ever leaving the world empty:
        /// - if a prior session already put a pool in the world (its cars persisted even if
        ///   the flag did not), adopt it and spawn nothing, so reloads never stack a second
        ///   pool (never an automatic top-up);
        /// - the seeded flag latches only after cars actually spawn, so an interrupted or
        ///   failed seed retries next load instead of locking the world empty forever.
        /// </summary>
        public IEnumerator SeedOnceIfNeededRoutine()
        {
            if (PoolsSeeded || !Main.IsHostOrSingleplayer()) yield break;

            bool adopted = false;
            try { adopted = TryAdoptExistingPool(); }
            catch (Exception ex)
            {
                // This runs as a child of the director's TickLoop; an escaping exception
                // would kill the whole loop for the session. Fail toward seeding.
                Main.LogAlways($"[CarPool] pool adoption check failed ({ex.GetType().Name}: {ex.Message}); seeding instead.");
            }
            if (adopted)
            {
                PoolsSeeded = true;
                yield break;
            }

            int spawned = 0;
            yield return RespawnStationPoolsRoutine(deleteFirst: false, n => spawned = n);
            if (spawned > 0)
            {
                PoolsSeeded = true;
                Main.LogAlways($"[CarPool] one-time starter pools seeded for this save ({spawned} car(s)).");
            }
            else
            {
                Main.LogAlways("[CarPool] seeding produced no cars; will retry next load.");
            }
        }

        /// <summary>
        /// A save whose cars persisted but whose DLE state did not still holds a fleet;
        /// adopt it instead of stacking a second pool on top. Adoption REGISTERS the cars
        /// in the pool: unregistered cars are unprotected from the unused-car deleter and
        /// invisible to the cap accounting. Only a
        /// clearly-seeded world (a full pool's worth of idle empties) is adopted; a handful
        /// of stray leftovers is not, and seeding proceeds.
        /// </summary>
        private bool TryAdoptExistingPool()
        {
            if (_guids.Count > 0) return true;
            var found = new List<TrainCar>();
            foreach (var facility in Economy.EconomyState.Instance.Facilities.Values)
            {
                var sc = StationController.GetStationByYardID(facility.YardId);
                if (sc == null) continue;
                found.AddRange(CollectIdleEmpties(sc, null, int.MaxValue));
            }
            // A single haul's worth of leftovers is not a pool: expired vanilla jobs leave
            // that much lying around. Require several hauls' worth before adopting.
            int threshold = 18; // three typical hauls' worth
            if (found.Count < threshold) return false;

            foreach (var tc in found)
                if (tc.logicCar?.carGuid != null)
                    _guids.Add(tc.logicCar.carGuid);
            Main.LogAlways($"[CarPool] adopted an existing pool of {found.Count} idle car(s); they are protected and counted, nothing spawned.");
            return true;
        }

        /// <summary>
        /// Spawn empty cars suited to a cargo on a free storage track at the station,
        /// varying the livery per car. Returns how many were spawned. Pass a per-sweep
        /// claimed-length ledger so repeated calls in one sweep spread across tracks:
        /// Track.OccupiedLength does not update within the frame, so without it consecutive
        /// spawns re-pick the same physically-free track and stack cars into a derail.
        /// </summary>
        public int SpawnEmpties(StationController station, CargoType cargo, int count,
            IDictionary<JobTrack, float> claimed = null, List<TrainCar> collector = null)
        {
            if (station == null || count <= 0) return 0;

            // Standalone empties request (not part of a sweep, which prunes for itself):
            // drop guids whose cars died since load first, so the cap is measured against
            // the live fleet, not phantoms left by radio-clears or MP despawns.
            if (collector == null) PruneDeadGuids();

            // Hard fleet cap: no code path (seeding, respawn, empties API) may push the
            // pool past it. An unbounded pool degrades physics, saves and MP sync; the cap
            // is the backstop if a bug ever compounds the fleet.
            int cap = Math.Max(0, Economy.RecipeProvider.Tuning.maxPoolCars);
            int room = cap - _guids.Count;
            if (room <= 0)
            {
                Main.LogAlways($"[CarPool] pool is at its cap ({cap}); refusing to spawn more. Raise MaxPoolCars in settings if this is intended.");
                return 0;
            }
            if (count > room)
            {
                Main.LogAlways($"[CarPool] trimming spawn from {count} to {room} car(s) to respect the {cap}-car pool cap.");
                count = room;
            }

            if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes) ||
                carTypes.Count == 0)
            {
                Main.LogAlways($"[CarPool] no car type carries {cargo}.");
                return 0;
            }

            // Vary the livery per car instead of a wall of identical wagons, and draw
            // across EVERY car type that can carry this cargo rather than only the first
            // one the game lists. Taking carTypes[0] made the alternatives unreachable.
            var liverySet = new List<TrainCarLivery>();
            foreach (var ct in carTypes)
                if (ct?.liveries != null) liverySet.AddRange(ct.liveries);
            if (liverySet.Count == 0)
            {
                Main.LogAlways($"[CarPool] {cargo} has car types but no liveries; nothing spawned.");
                return 0;
            }
            var liveries = Enumerable.Range(0, count)
                .Select(_ => liverySet[UnityEngine.Random.Range(0, liverySet.Count)])
                .ToList();

            float length = CarSpawner.Instance.GetTotalCarLiveriesLength(liveries, true);

            // One cut per EMPTY track. The physics overlap check (Strict) is blind at
            // stations whose cells are not streamed in, so the only streaming-proof
            // guarantee against stacking is the logic layer: a track with zero cars on it
            // and no claim from this sweep cannot hold anything to stack onto. Stations
            // with more outputs than free storage tracks shortfall and say so.
            System.Collections.Generic.List<Track> FittingTracks(float len) =>
                station.logicStation.yard.StorageTracks
                    .Where(t => (t.GetCarsFullyOnTrack()?.Count ?? 0) == 0)
                    .Where(t => !DormantOnTrack(t))
                    .Where(t => ClaimedOn(claimed, t) <= 0f)
                    .Where(t => t.length - 10.0 > len)
                    .ToList();

            var fitting = FittingTracks(length);


            // A station whose remaining empty tracks are all short loses the whole output
            // when the full cut cannot fit anywhere; half a cut on a short track beats
            // zero cars for that cargo.
            if (fitting.Count == 0 && count > 2)
            {
                int half = Math.Max(2, count / 2);
                var halfLiveries = liveries.Take(half).ToList();
                float halfLength = CarSpawner.Instance.GetTotalCarLiveriesLength(halfLiveries, true);
                var halfFitting = FittingTracks(halfLength);
                if (halfFitting.Count > 0)
                {
                    Main.Log($"[CarPool] {station.stationInfo.YardID}: no track fits {count} cars ({length:F0}m); spawning {half} instead.");
                    count = half;
                    liveries = halfLiveries;
                    length = halfLength;
                    fitting = halfFitting;
                }
            }

            if (fitting.Count == 0)
            {
                Main.LogAlways($"[CarPool] {station.stationInfo.YardID}: no empty storage track fits {count} empt{(count == 1 ? "y" : "ies")} ({length:F0}m); nothing spawned.");
                return 0;
            }
            var track = fitting
                .OrderByDescending(t => t.length)
                .First();

            var railTrack = RailTrackRegistry.LogicToRailTrack[track];

            // Spawn STRICT: it physically overlap-checks every car (IsBoxOverlapping) and
            // refuses with Blocked/CannotFitOnTrack instead of placing. The middle-based
            // spawn the pool used before centers every cut on the track midpoint with no
            // overlap check at all, which is what piled cuts on top of each other. A
            // Blocked anchor just means try the next spot along the track.
            var spawned = SpawnCutWithClearance(track, railTrack, liveries, length);
            if (spawned == null || spawned.Count == 0)
            {
                Main.LogAlways($"[CarPool] {station.stationInfo.YardID}: no clear spot for {count} car(s) on {track.ID?.FullDisplayID}; nothing spawned.");
                return 0;
            }

            foreach (var tc in spawned)
                if (tc.logicCar?.carGuid != null)
                    _guids.Add(tc.logicCar.carGuid);

            if (claimed != null)
                claimed[track] = ClaimedOn(claimed, track) + length;

            if (collector != null)
                collector.AddRange(spawned);
            else
                // One-off spawn (empties API): quarantine-check this cut on its own.
                Economy.DleDirectorBehaviour.TryRun(ValidateAndSleepRoutine(new List<TrainCar>(spawned), null));

            Main.Log($"[CarPool] spawned {spawned.Count} empty car(s) for {cargo} at " +
                     $"{station.stationInfo.YardID} track {track.ID?.FullDisplayID} (pool now {_guids.Count}).");
            return spawned.Count;
        }

        /// <summary>
        /// Bad-spawn quarantine plus instant sleep. A car that spawns derailed never
        /// becomes stationary, never sleeps, drags the framerate down and corrupts the
        /// save it is written into (corrupted consists hang save loading), so after physics settles the
        /// cut, anything derailed is deleted on the spot. Healthy cars are force-slept
        /// through the game's own optimizer API instead of waiting out its stationary
        /// timer; the TrainsOptimizer wakes them again when live traffic reaches them.
        /// </summary>
        private IEnumerator ValidateAndSleepRoutine(List<TrainCar> cars, Action<int> onDeleted)
        {
            yield return new WaitForSeconds(1f);

            var bad = new List<TrainCar>();
            int slept = 0;
            List<KeyValuePair<TrainCar, Vector3>> snapshot;
            try { snapshot = SnapshotAllCars(); }
            catch (Exception ex)
            {
                Main.LogAlways($"[CarPool] validation snapshot failed ({ex.Message}); sleeping cars unvalidated.");
                snapshot = new List<KeyValuePair<TrainCar, Vector3>>();
            }
            foreach (var tc in cars)
            {
                if (tc == null) continue;
                try
                {
                    // Wrecked (derailed or impossibly tilted) OR interpenetrating another
                    // car: sleeping it just plants a mine that detonates when it wakes.
                    if (IsWreck(tc) || OverlapsAnotherCar(tc, snapshot)) { bad.Add(tc); continue; }
                    // Hanging off the end of its track (#86). The spawner's own length
                    // maths lets a cut overhang often enough to be a standing complaint,
                    // so the logic layer gets the last word: a car the track does not
                    // count as fully on it is not a car we keep. Checking each car
                    // individually trims only the overhang instead of docking a car from
                    // each end of every cut.
                    if (HangsOffTrack(tc)) { bad.Add(tc); continue; }
                    tc.ForceSleep(true);
                    slept++;
                }
                catch (Exception ex)
                {
                    bad.Add(tc);
                    Main.LogAlways($"[CarPool] {tc.ID}: validation failed ({ex.GetType().Name}); quarantining it.");
                }
            }

            if (bad.Count > 0)
            {
                int gone = 0;
                var single = new List<TrainCar>(1);
                foreach (var tc in bad)
                {
                    try
                    {
                        if (tc.logicCar?.carGuid != null)
                            _guids.Remove(tc.logicCar.carGuid);
                        single.Clear();
                        single.Add(tc);
                        CarSpawner.Instance.DeleteTrainCars(single, true);
                        gone++;
                    }
                    catch (Exception ex)
                    {
                        Main.LogAlways($"[CarPool] could not delete quarantined {tc?.ID}: {ex.Message}");
                    }
                }
                Main.LogAlways($"[CarPool] quarantined {gone}/{bad.Count} car(s) that spawned derailed or overlapping; they are deleted, not saved.");
            }
            Main.LogAlways($"[CarPool] {slept} spawned car(s) put to sleep.");
            onDeleted?.Invoke(bad.Count);
        }

        private static float ClaimedOn(IDictionary<JobTrack, float> claimed, JobTrack t) =>
            (claimed != null && claimed.TryGetValue(t, out var v)) ? v : 0f;

        /// <summary>
        /// Idle empties standing anywhere in a station's yard that can carry the cargo:
        /// jobless, empty, not player-owned. Delivered cuts from earlier hauls are exactly
        /// this, so the economy naturally recycles them into the next outbound job.
        /// Pass null loadableTypes to match any freight car.
        /// </summary>
        public static List<TrainCar> CollectIdleEmpties(
            StationController station,
            List<TrainCarType_v2> loadableTypes,
            int wanted)
        {
            var result = new List<TrainCar>();
            var yard = station.logicStation?.yard;
            if (yard == null) return result;

            var jobsManager = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
            var tracks = new List<DV.Logic.Job.Track>();
            if (yard.TransferOutTracks != null) tracks.AddRange(yard.TransferOutTracks);
            if (yard.TransferInTracks != null) tracks.AddRange(yard.TransferInTracks);
            if (yard.StorageTracks != null) tracks.AddRange(yard.StorageTracks);

            // Cars a live haul reserved but has not attached: GetJobOfCar is null for
            // that whole trip, so the reservation ledger is the only mark on them.
            // Every claimant filters it (servicing, attach, recovery); idle means NOT
            // these.
            var reserved = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
                if (kv.Value?.LiveJob != null && kv.Value.reservedCarIds != null)
                    foreach (var rid in kv.Value.reservedCarIds)
                        reserved.Add(rid);

            foreach (var track in tracks)
            {
                var cars = track.GetCarsFullyOnTrack();
                if (cars == null) continue;
                foreach (var car in cars)
                {
                    if (result.Count >= wanted) return result;
                    if (car.playerSpawnedCar) continue;
                    if (car.LoadedCargoAmount > 0f) continue;
                    if (loadableTypes != null && !loadableTypes.Contains(car.carType.parentType)) continue;
                    if (jobsManager.GetJobOfCar(car) != null) continue;
                    if (reserved.Contains(car.ID)) continue;

                    var trainCar = car.TrainCar();
                    if (trainCar == null) continue;
                    // Coupled behind a locomotive means a crew is working this cut right
                    // now (empties on their way somewhere, say): never conscript it.
                    if (InPlayerConsist(trainCar)) continue;
                    result.Add(trainCar);
                }
            }
            return result;
        }

        /// <summary>
        /// A car that is physically wrong even though the derail flag never tripped:
        /// either the game says it derailed, or it is tilted harder than any DV track
        /// could tilt it (steepest grades are ~4 degrees; a jobless car pitched past 8 is
        /// resting ON something, the frozen ramp piles). Sleep freezes these mid-crash, so
        /// the flag alone misses them.
        /// </summary>
        private static bool IsWreck(TrainCar tc)
        {
            if (tc == null) return false;
            if (tc.derailed) return true;
            return Vector3.Angle(tc.transform.up, Vector3.up) > 8f;
        }

        /// <summary>
        /// True when a car is not fully on the track it stands on: it overhangs an end
        /// (#86). The logic layer is the authority here, not our own length arithmetic,
        /// which is what let the overhang through in the first place. A car with no
        /// current track at all has already left the rails and IsWreck catches it, so
        /// this stays quiet rather than double-flagging.
        /// </summary>
        private static bool HangsOffTrack(TrainCar tc)
        {
            var car = tc?.logicCar;
            var track = car?.CurrentTrack;
            if (car == null || track == null) return false;
            var onTrack = track.GetCarsFullyOnTrack();
            return onTrack != null && !onTrack.Contains(car);
        }

        /// <summary>
        /// True when a car is coupled into a consist that contains a locomotive: a crew is
        /// actively hauling it, so recovery must leave it alone even though no job is
        /// attached (carless hauls attach only on arrival at the producer).
        /// </summary>
        private static bool InPlayerConsist(TrainCar tc)
        {
            var set = tc?.trainset;
            if (set?.cars == null) return false;
            foreach (var c in set.cars)
                if (c != null && c.IsLoco) return true;
            return false;
        }

        /// <summary>
        /// Interpenetration distance: coupled cars on one track sit ~10m apart center to
        /// center and true stacked spawns sit near 0-2m, while parallel tracks (DoubleTrack
        /// lays them at 4.0-4.5m centers) put healthy cars abreast just past 3.5m. 5m used
        /// to false-positive on those neighbors and delete healthy stock.
        /// </summary>
        private const float OverlapDistance = 3.5f;
        private const float OverlapDistanceSq = OverlapDistance * OverlapDistance;

        /// <summary>
        /// Cars frozen inside each other are physics mines that fire apart on wake; sleep
        /// hides them from every derail flag, so overlap is detected geometrically against
        /// a position snapshot (one native transform fetch per car instead of per pair).
        /// </summary>
        private static List<KeyValuePair<TrainCar, Vector3>> SnapshotAllCars()
        {
            var list = new List<KeyValuePair<TrainCar, Vector3>>();
            foreach (var other in TrainCarRegistry.Instance.logicCarToTrainCar.Values)
                if (other != null)
                    list.Add(new KeyValuePair<TrainCar, Vector3>(other, other.transform.position));
            return list;
        }

        private static bool OverlapsAnotherCar(TrainCar tc, List<KeyValuePair<TrainCar, Vector3>> snapshot)
        {
            if (tc == null) return false;
            var pos = tc.transform.position;
            foreach (var kv in snapshot)
            {
                if (ReferenceEquals(kv.Key, tc)) continue;
                if ((kv.Value - pos).sqrMagnitude < OverlapDistanceSq)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Recovery bulldozer for company.respawn: idle empties in every economy yard,
        /// PLUS any derailed jobless empty non-player freight car anywhere in the world
        /// (wreckage flies off its track, so the yard sweep cannot see it), PLUS any pair
        /// of such cars interpenetrating anywhere (sleeping mines from the stacked-spawn
        /// era; they detonate on wake, so they go now instead). Deletion is one car at a
        /// time inside try/catch: a consist the game itself cannot split (the
        /// Trainset.Split ArgumentOutOfRangeException, which corrupts saves and would kill
        /// this whole routine mid-delete) costs that single car, and the
        /// recovery carries on.
        /// </summary>
        private void DeleteRecoverableCars()
        {
            var targets = new HashSet<TrainCar>();

            foreach (var facility in Economy.EconomyState.Instance.Facilities.Values)
            {
                var sc = StationController.GetStationByYardID(facility.YardId);
                if (sc == null) continue;
                foreach (var tc in CollectIdleEmpties(sc, null, int.MaxValue))
                    targets.Add(tc);
            }

            // Cars a live carless haul reserved but has not yet attached: they ride to the
            // producer before CommitAttach, so GetJobOfCar is null the whole trip. Deleting
            // them mid-run would annihilate the exact dispatched move this mod exists to
            // create.
            var reservedByLiveJobs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
                if (kv.Value?.LiveJob != null && kv.Value.reservedCarIds != null)
                    foreach (var rid in kv.Value.reservedCarIds)
                        reservedByLiveJobs.Add(rid);

            // Every jobless empty non-player freight car on the map, wherever it stands.
            var jobsManager = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
            var freeCars = new List<TrainCar>();
            foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
            {
                var car = kv.Key;
                var tc = kv.Value;
                if (car == null || tc == null) continue;
                if (tc.IsLoco || car.playerSpawnedCar) continue;
                if (car.LoadedCargoAmount > 0f) continue;
                if (jobsManager.GetJobOfCar(car) != null) continue;
                if (reservedByLiveJobs.Contains(car.ID)) continue;
                // Coupled into a consist that has a locomotive: a crew is hauling this cut
                // right now (empties on their way to a producer, say). Never delete it out
                // from under a moving train.
                if (InPlayerConsist(tc)) continue;
                freeCars.Add(tc);
                if (IsWreck(tc)) targets.Add(tc);

                // Pool-registered cars are DLE's own fleet: a jobless empty pool car is
                // recoverable wherever it stands, not only in a yard. Strays left outside
                // yards otherwise survive every respawn and eat the pool cap while the
                // repack shortfalls. Loaded cars and cars on jobs never reach this line.
                if (car.carGuid != null && _guids.Contains(car.carGuid)) targets.Add(tc);
            }

            // Mine sweep: interpenetrating pairs among the free cars. Positions are
            // snapshotted once (not re-fetched per pair), and the threshold sits below
            // parallel-track spacing (DoubleTrack lays neighbors at 4.0-4.5m centers) so
            // healthy cars standing abreast are never mistaken for a stack.
            int mines = 0;
            var positions = new Vector3[freeCars.Count];
            for (int i = 0; i < freeCars.Count; i++)
                positions[i] = freeCars[i].transform.position;
            for (int i = 0; i < freeCars.Count; i++)
                for (int j = i + 1; j < freeCars.Count; j++)
                {
                    if ((positions[i] - positions[j]).sqrMagnitude >= OverlapDistanceSq)
                        continue;
                    if (targets.Add(freeCars[i])) mines++;
                    if (targets.Add(freeCars[j])) mines++;
                }
            if (mines > 0)
                Main.LogAlways($"[CarPool] found {mines} overlapping car(s) waiting to detonate; deleting them.");

            int deleted = 0, stubborn = 0;
            var single = new List<TrainCar>(1);
            foreach (var tc in targets)
            {
                if (tc == null) continue;
                try
                {
                    var guid = tc.logicCar?.carGuid;
                    if (guid != null) _guids.Remove(guid);
                    single.Clear();
                    single.Add(tc);
                    CarSpawner.Instance.DeleteTrainCars(single, true);
                    deleted++;
                }
                catch (Exception ex)
                {
                    stubborn++;
                    Main.LogAlways($"[CarPool] could not delete {tc.ID}: {ex.GetType().Name}: {ex.Message}. Rerail or remove it by hand.");
                }
            }
            Main.LogAlways($"[CarPool] recovery cleared {deleted} car(s)" +
                (stubborn > 0 ? $"; {stubborn} refused to delete (broken consists, see log)." : "."));
        }

        /// <summary>
        /// Give every producer a working pool, spread one station per frame so a large fill
        /// neither hitches nor stacks. When deleteFirst is set, clears the idle jobless
        /// empties in each economy yard first (company.respawn recovery) and waits for the
        /// deletions to settle. A per-sweep claimed-length ledger keeps consecutive spawns
        /// off the same track. Company.respawn and new-game seeding both come through here.
        /// Host or singleplayer only.
        /// </summary>
        /// <summary>
        /// True while a pool sweep (seed or respawn) is running. Two interleaved sweeps
        /// each see the same tracks as free with separate ledgers and stack cuts, and the
        /// second sweep's bulldozer eats the first's unslept cars; single-flight only.
        /// Reset by the director on every world load so a dead coroutine cannot wedge it.
        /// </summary>
        internal static bool SweepInFlight;

        public IEnumerator RespawnStationPoolsRoutine(bool deleteFirst, Action<int> onDone = null)
        {
            if (!Main.IsHostOrSingleplayer()) { onDone?.Invoke(0); yield break; }
            if (SweepInFlight)
            {
                Main.LogAlways("[CarPool] a pool sweep is already running; ignoring this one.");
                onDone?.Invoke(0);
                yield break;
            }
            SweepInFlight = true;
            int totalSpawned = 0;
            var claimed = new Dictionary<JobTrack, float>();

            if (deleteFirst)
            {
                DeleteRecoverableCars();
                // Let the deletions settle so freed track length is visible before respawn.
                yield return new WaitForSeconds(0.5f);
            }

            // Respawn is the fleet reset, and stored cars are part of the fleet (owner
            // ruling): the dormant ledger wipes first, so the repack starts from a clean
            // slate and fills to the cap. Cars a booklet has reserved keep their records
            // (deleting them would break the haul); everything the sweep re-despawns
            // afterwards gets a fresh, clean capture, which also heals any legacy record.
            if (_dormant.Count > 0)
            {
                var keep = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    foreach (var kv in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
                        if (kv.Value?.reservedCarIds != null)
                            foreach (var rid in kv.Value.reservedCarIds) keep.Add(rid);
                }
                catch { }
                int wiped = 0, kept = 0;
                foreach (var r in _dormant.Values.ToList())
                {
                    if (r.Id != null && keep.Contains(r.Id)) { kept++; continue; }
                    try { DV.Utils.SingletonBehaviour<DV.Logic.Job.IdGenerator>.Instance.UnReserveCarId(r.Id); } catch { }
                    _dormant.Remove(r.Guid);
                    _guids.Remove(r.Guid);
                    wiped++;
                }
                if (wiped > 0)
                    Main.LogAlways($"[CarPool] respawn cleared {wiped} stored car(s) for a fresh fleet{(kept > 0 ? $"; {kept} kept (booked by hauls)" : "")}; far cars go back to sleep on the next sweeps.");
            }

            // Guids of cars that died since load (any cause) otherwise count against the
            // cap and shrink the repack by exactly that many phantom cars.
            PruneDeadGuids();

            // Floors first, while empty tracks are still plentiful: the block packing
            // below would otherwise consume the tracks a niche family needs.
            var spawnedCars = new List<TrainCar>();
            yield return SpawnFloorsRoutine(claimed, spawnedCars, n => totalSpawned += n);

            // Each producer offers its empty storage tracks, longest first; each track is
            // packed as a solid block of one cargo that producer ships, the cargos taking
            // turns by allocated track length. Consumers with no outputs offer nothing
            // and stay clear for deliveries.
            var blockMeters = new Dictionary<string, double>(StringComparer.Ordinal);
            var offers = new List<(StationController sc, Economy.FacilityDef facility, Queue<JobTrack> tracks)>();
            foreach (var facility in Economy.EconomyState.Instance.Facilities.Values)
            {
                // A station earns a pool by producing something real. Empty containers do
                // not count: they are a byproduct listed as an output purely so hauls can
                // take them away. Counting them turned every consumer into a spawn site,
                // which is why CP, a city that had never spawned a car, came back packed
                // with flatbeds.
                if (!facility.Outputs.Any(c => !Economy.CargoCategories.IsEmptyContainer(c) &&
                                               !facility.Inputs.Contains(c))) continue;
                var sc = StationController.GetStationByYardID(facility.YardId);
                if (sc == null) continue;
                var empties = sc.logicStation.yard.StorageTracks
                    .Where(t => (t.GetCarsFullyOnTrack()?.Count ?? 0) == 0)
                    .Where(t => !DormantOnTrack(t))
                    .OrderByDescending(t => t.length)
                    .ToList();
                if (empties.Count > 0)
                    offers.Add((sc, facility, new Queue<JobTrack>(empties)));
            }

            // One track per station per round, so the pool cap lands evenly across the
            // map instead of starving whichever stations iterate last.
            int cap = Math.Max(0, Economy.RecipeProvider.Tuning.maxPoolCars);
            bool capHit = false;
            for (bool any = offers.Count > 0; any && !capHit;)
            {
                any = false;
                foreach (var offer in offers)
                {
                    if (offer.tracks.Count == 0) continue;
                    any = true;
                    var track = offer.tracks.Dequeue();

                    // One failed station must not kill the whole map's respawn: a silent
                    // coroutine death here is exactly what left stacked cuts unvalidated.
                    try { totalSpawned += PackTrack(offer.sc, offer.facility, track, claimed, spawnedCars, blockMeters); }
                    catch (Exception ex)
                    {
                        Main.LogAlways($"[CarPool] {offer.facility.YardId}: packing {track.ID?.FullDisplayID} failed: {ex.GetType().Name}: {ex.Message}");
                    }

                    if (_guids.Count >= cap)
                    {
                        Main.LogAlways($"[CarPool] pool cap ({cap}) reached mid-respawn; remaining tracks stay empty.");
                        capHit = true;
                        break;
                    }

                    // One track per frame-slice: spread the cost, let physics settle.
                    yield return null;
                }
            }

            // Quarantine anything that spawned derailed and sleep the healthy cars.
            int deleted = 0;
            yield return ValidateAndSleepRoutine(spawnedCars, n => deleted = n);
            totalSpawned -= deleted;

            SweepInFlight = false;
            Main.LogAlways($"[CarPool] station pools respawned: {totalSpawned} car(s) total.");
            LogFleetMix();
            onDone?.Invoke(totalSpawned);
        }

        /// <summary>
        /// Report what the pool is actually made of, biggest type first.
        ///
        /// The 700-car pool that came back 500 flatcars was only noticed by eye, because
        /// nothing ever reported the mix. A lopsided fleet is a gameplay problem long
        /// before it is a crash, so the composition belongs in the log next to the total.
        /// </summary>
        private void LogFleetMix()
        {
            var registry = TrainCarRegistry.Instance;
            if (registry == null || _guids.Count == 0) return;
            var byType = new Dictionary<string, int>(StringComparer.Ordinal);
            int counted = 0;
            foreach (var kv in registry.logicCarToTrainCar)
            {
                var car = kv.Key;
                var tc = kv.Value;
                if (car?.carGuid == null || tc == null || !_guids.Contains(car.carGuid)) continue;
                var name = tc.carLivery?.parentType?.name ?? tc.carLivery?.name ?? "unknown";
                byType.TryGetValue(name, out var n);
                byType[name] = n + 1;
                counted++;
            }
            if (counted == 0) return;
            var mix = string.Join(", ", byType.OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key} {kv.Value} ({kv.Value * 100 / counted}%)"));
            Main.LogAlways($"[CarPool] fleet mix over {counted} pool car(s): {mix}");
        }

        /// <summary>
        /// Bring every cargo listed in settings.minCarsPerCargo up to its floor before the
        /// random packing runs. PackTrack draws uniformly among a producer's outputs, so a
        /// niche family at a station shipping several cargos can end up nearly absent: a
        /// live repack left about 6 vehicle carriers in the whole world (#63). Floors are
        /// claimed first, while empty tracks are still plentiful. Cargos sharing a car type
        /// share the count, since the count is recomputed per cargo from live cars.
        /// </summary>
        private IEnumerator SpawnFloorsRoutine(IDictionary<JobTrack, float> claimed,
            List<TrainCar> collector, Action<int> onDone)
        {
            int spawned = 0;
            var floors = Economy.RecipeProvider.Tuning.minCarsPerCargo;
            if (floors == null || floors.Count == 0) { onDone?.Invoke(0); yield break; }

            foreach (var entry in floors)
            {
                int floor = entry.Value;
                if (floor <= 0) continue;
                if (!Enum.TryParse<CargoType>(entry.Key, out var cargo))
                {
                    Main.LogAlways($"[CarPool] unknown cargo '{entry.Key}' in minCarsPerCargo; floor skipped.");
                    continue;
                }

                var liveries = LiveriesCarrying(cargo);
                if (liveries.Count == 0)
                {
                    Main.LogAlways($"[CarPool] no car type carries {cargo}; floor skipped.");
                    continue;
                }

                // Producers only: a floor exists so the cargo has a workable cut where it
                // is loaded, not so empties pile up at a consumer.
                var producers = Economy.EconomyState.Instance.Facilities.Values
                    .Where(f => f.Produces(cargo))
                    .Select(f => StationController.GetStationByYardID(f.YardId))
                    .Where(sc => sc != null)
                    .ToList();
                if (producers.Count == 0)
                {
                    Main.Log($"[CarPool] {cargo} has no producer; floor skipped.");
                    continue;
                }

                int have = CountPoolWithLivery(liveries);
                int remaining = floor - have;
                if (remaining <= 0) continue;

                // Round-robin the producers so a multi-source cargo gets cuts in more than
                // one yard; one cut per pass keeps each spawn to a single track.
                for (int i = 0; i < producers.Count && remaining > 0; i++)
                {
                    int want = Math.Min(remaining, Math.Max(2, floor / producers.Count));
                    int got = SpawnEmpties(producers[i], cargo, want, claimed, collector);
                    remaining -= got;
                    spawned += got;
                    yield return null;
                }

                if (remaining > 0)
                    Main.LogAlways($"[CarPool] {cargo}: floor of {floor} short by {remaining} " +
                                   "(no empty storage track fit the rest at its producers).");
            }

            if (spawned > 0)
                Main.LogAlways($"[CarPool] minimum-stock pass spawned {spawned} car(s).");
            onDone?.Invoke(spawned);
        }

        /// <summary>
        /// The liveries of EVERY car type that carries this cargo, matching the draw the
        /// packing and empties paths make (#127). Counting only carTypes[0] missed pool
        /// cars of the alternative types, so the floor pass read "short" against a cargo
        /// that was already covered and overspawned it on every respawn.
        /// </summary>
        private static HashSet<TrainCarLivery> LiveriesCarrying(CargoType cargo)
        {
            var set = new HashSet<TrainCarLivery>();
            if (DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) &&
                DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes))
                foreach (var ct in carTypes)
                    if (ct?.liveries != null)
                        foreach (var livery in ct.liveries)
                            set.Add(livery);
            return set;
        }

        /// <summary>
        /// How many live pool cars wear one of these liveries. Counted from the registry
        /// rather than tracked incrementally so cars lost to wrecks, radio-clears or MP
        /// despawns since the last sweep never inflate the number.
        /// </summary>
        private int CountPoolWithLivery(HashSet<TrainCarLivery> liveries)
        {
            var registry = TrainCarRegistry.Instance;
            if (registry == null) return 0;
            int n = 0;
            foreach (var kv in registry.logicCarToTrainCar)
            {
                var car = kv.Key;
                var tc = kv.Value;
                if (car?.carGuid == null || tc == null) continue;
                if (!_guids.Contains(car.carGuid)) continue;
                if (liveries.Contains(tc.carLivery)) n++;
            }
            // Dormant cars are still the fleet (#141): counting only live ones would
            // let the floor pass double-spawn a family whose cars are asleep as data.
            if (_dormant.Count > 0)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var l in liveries) if (l?.name != null) names.Add(l.name);
                foreach (var r in _dormant.Values)
                    if (r.Livery != null && names.Contains(r.Livery)) n++;
            }
            return n;
        }

        /// <summary>
        /// Strict-spawn a cut with the END CLEARANCE the vanilla spawner never enforces
        /// (#206): its fit check lets a cut end exactly at the last point of the rails
        /// (the end-distance parameter exists but defaults to zero and the public entry
        /// never sets it), and the logic track length our anchors measured against can
        /// disagree with the physical span on stub tracks. Anchors here measure against
        /// the shorter of the logic and physical lengths and keep a hard margin off both
        /// ends; then the RESULT is verified, because the placement math has lied before:
        /// any car whose body reaches within half a car of either physical rail end fails
        /// the whole cut, the cars are deleted, and the next anchor tries instead.
        /// </summary>
        private static List<TrainCar> SpawnCutWithClearance(
            JobTrack track, RailTrack railTrack, List<TrainCarLivery> liveries, float length)
        {
            const double StartMargin = 5.0, EndMargin = 8.0;
            double span = track.length;
            try
            {
                var curve = railTrack != null ? railTrack.curve : null;
                if (curve != null && curve.length > 1f) span = Math.Min(span, curve.length);
            }
            catch { }
            double maxStart = span - length - EndMargin;
            if (maxStart < StartMargin) return null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                double startSpan = StartMargin + (maxStart - StartMargin) * attempt / 4.0;
                List<TrainCar> spawned = null;
                try
                {
                    spawned = CarSpawner.Instance.SpawnCarTypesOnTrackStrict(
                        liveries, railTrack, true, true, startSpan, false, true, false);
                }
                catch { }
                if (spawned == null || spawned.Count == 0) continue;
                if (PlacementClearOfEnds(railTrack, spawned)) return spawned;
                Main.LogAlways($"[CarPool] a {spawned.Count}-car cut landed over a rail end on " +
                    $"{track.ID?.FullDisplayID}; deleted and re-anchored (#206).");
                foreach (var tc in spawned)
                    try { CarSpawner.Instance.DeleteCar(tc); } catch { }
            }
            return null;
        }

        /// <summary>Every spawned car's center must sit at least half its own length
        /// plus a buffer from BOTH physical rail ends. Mechanism-agnostic: whatever
        /// placement math slipped, an overhanging car cannot pass this.</summary>
        private static bool PlacementClearOfEnds(RailTrack railTrack, List<TrainCar> cars)
        {
            try
            {
                var curve = railTrack != null ? railTrack.curve : null;
                if (curve == null || curve.pointCount < 2) return true; // nothing to judge against
                var a = curve[0].position;
                var b = curve[curve.pointCount - 1].position;
                foreach (var tc in cars)
                {
                    if (tc == null) continue;
                    float half = (tc.logicCar != null ? tc.logicCar.length : 20f) / 2f + 1.5f;
                    var p = tc.transform.position;
                    if ((p - a).sqrMagnitude < half * half || (p - b).sqrMagnitude < half * half)
                        return false;
                }
            }
            catch { }
            return true;
        }

        /// <summary>
        /// Fill one empty storage track with a SOLID BLOCK of empty cars for one of the
        /// producer's outputs, up to the configured fill fraction of the track and the
        /// pool cap. The track was empty when collected and is re-checked here; the cut
        /// spawns Strict from the low anchor, trimming itself shorter if the spawner
        /// refuses, so a partially blocked track yields a shorter cut instead of nothing.
        /// </summary>
        private int PackTrack(StationController station, Economy.FacilityDef facility,
            JobTrack track, IDictionary<JobTrack, float> claimed, List<TrainCar> collector,
            IDictionary<string, double> blockMeters)
        {
            int cap = Math.Max(0, Economy.RecipeProvider.Tuning.maxPoolCars);
            int room = cap - _guids.Count;
            if (room < 2) return 0;
            if ((track.GetCarsFullyOnTrack()?.Count ?? 0) != 0 || ClaimedOn(claimed, track) > 0f
                || DormantOnTrack(track))
                return 0;

            // Livery pools per output cargo; outputs nothing can carry are skipped.
            var perCargo = new List<System.Collections.Generic.IList<TrainCarLivery>>();
            var perCargoKeys = new List<string>();
            foreach (var cargo in facility.Outputs)
            {
                // Empty containers must never drive spawning. They are listed as an output
                // so a haul can carry them back to the harbour, and the draw below is
                // UNIFORM over a station's outputs, so a mine that consumes tools gained
                // eight empty-container brands against its one ore cargo and spawned
                // flatbeds eight times out of nine. A 700-car pool came back 500 flatcars.
                // Cars for empties come from the general fleet like anything else.
                if (Economy.CargoCategories.IsEmptyContainer(cargo)) continue;
                // A cargo the station also ACCEPTS is passing through: vanilla lists
                // Fish as both input and output at City South, and packing reefer cars
                // for an output the economy never produces there is dead pool weight
                // (the reefers-at-CS cousin of the flatcar skew). Pass-through cargo
                // arrives in its own cars.
                if (facility.Inputs.Contains(cargo)) continue;
                if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2)) continue;
                if (!DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes)) continue;

                // EVERY car type that can carry this cargo, not just the first. Taking
                // carTypes[0] meant a cargo haulable by both a gondola and a hopper only
                // ever produced whichever sat at index 0, and the alternatives were dead.
                var forCargo = new List<TrainCarLivery>();
                foreach (var ct in carTypes)
                    if (ct?.liveries != null && ct.liveries.Count > 0) forCargo.AddRange(ct.liveries);
                if (forCargo.Count > 0)
                {
                    perCargo.Add(forCargo);
                    perCargoKeys.Add(station.stationInfo.YardID + "|" + cargo);
                }
            }
            if (perCargo.Count == 0) return 0;

            int fillPercent = Mathf.Clamp(Economy.RecipeProvider.Tuning.poolTrackFillPercent, 10, 100);
            double usable = track.length * fillPercent / 100.0 - 10.0;
            if (usable <= 0) return 0;

            // One output per track (0.8 ruling: no more random blocking). The mixed
            // jumble existed so yardmasters had sorting to do; with the director picking
            // cars itself, a packed track must be a block it can take whole. Liveries
            // still vary inside the block. The block goes to the output with the fewest
            // METERS allocated this sweep: an allocation ledger, never a count of cars
            // standing, because physical counts double-count car types two outputs
            // share and miss cars spawned a frame ago, and both starved outputs.
            int pick = PickBlock(station.stationInfo.YardID, perCargoKeys, blockMeters);
            var set = perCargo[pick];
            var liveries = new List<TrainCarLivery>();
            while (liveries.Count < room)
            {
                liveries.Add(set[UnityEngine.Random.Range(0, set.Count)]);
                if (CarSpawner.Instance.GetTotalCarLiveriesLength(liveries, true) > usable)
                {
                    liveries.RemoveAt(liveries.Count - 1);
                    break;
                }
            }

            // Spawn Strict, trimming the cut when the spawner refuses: a physically
            // blocked stretch costs cars, not the whole track.
            List<TrainCar> spawned = null;
            var railTrack = RailTrackRegistry.LogicToRailTrack[track];
            while (liveries.Count >= 2)
            {
                float length = CarSpawner.Instance.GetTotalCarLiveriesLength(liveries, true);
                spawned = SpawnCutWithClearance(track, railTrack, liveries, length);
                if (spawned != null && spawned.Count > 0) break;
                liveries.RemoveRange(liveries.Count - Math.Max(1, liveries.Count / 4), Math.Max(1, liveries.Count / 4));
            }
            if (spawned == null || spawned.Count == 0)
            {
                Main.Log($"[CarPool] {station.stationInfo.YardID}: no clear spot on {track.ID?.FullDisplayID}; track skipped.");
                return 0;
            }

            foreach (var tc in spawned)
                if (tc.logicCar?.carGuid != null)
                    _guids.Add(tc.logicCar.carGuid);
            float spawnedLength = CarSpawner.Instance.GetTotalCarLiveriesLength(
                spawned.Select(tc => tc.carLivery).ToList(), true);
            claimed[track] = ClaimedOn(claimed, track) + spawnedLength;
            blockMeters.TryGetValue(perCargoKeys[pick], out var had);
            blockMeters[perCargoKeys[pick]] = had + spawnedLength;
            collector?.AddRange(spawned);

            Main.Log($"[CarPool] packed {spawned.Count} empties at {station.stationInfo.YardID} " +
                     $"track {track.ID?.FullDisplayID} (pool now {_guids.Count}).");
            return spawned.Count;
        }

        /// <summary>Index of the output with the fewest meters allocated this sweep.
        /// Ties (a fresh yard) start from a position derived from the yard id, so the
        /// output listed first does not take every station's longest track.</summary>
        private static int PickBlock(string yardId, List<string> keys, IDictionary<string, double> blockMeters)
        {
            int start = 0;
            foreach (var ch in yardId ?? "") start += ch;
            int best = -1;
            double bestMeters = 0;
            for (int k = 0; k < keys.Count; k++)
            {
                int i = (start + k) % keys.Count;
                blockMeters.TryGetValue(keys[i], out var m);
                if (best < 0 || m < bestMeters) { best = i; bestMeters = m; }
            }
            return best;
        }

        [Serializable]
        private class SaveData
        {
            public int SchemaVersion;
            public bool PoolsSeeded;
            public List<string> Guids;
            // Additive since 0.6.8 (#141): dormant cars persist as data. Absent in
            // older saves and deserializes null, which restores exactly as before.
            public List<DormantRecord> Dormant;
            public string DormantTrackHash;
        }

        /// <summary>
        /// One dormant car (#141): the vanilla per-car save JObject as a string, plus
        /// the keys every other system needs while the car has no live object. A guid
        /// is live XOR dormant, never both; the record and _guids save in the same pass
        /// so they can never disagree.
        /// </summary>
        [Serializable]
        public class DormantRecord
        {
            public string Guid;
            public string Id;
            public string Livery;
            public string YardId;
            public int Cut;
            public string State;
            // Display track (#141 wave 3): dormant cars stay visible on the board. Set
            // at capture; older records backfill lazily from the stored vanilla state.
            public string Track;
        }

        /// <summary>Backfill display tracks for records captured before Track existed,
        /// by reading the bogie track index out of the stored vanilla record. One parse
        /// per record per session, only when the board actually asks.</summary>
        internal void EnsureDormantDisplay()
        {
            foreach (var r in _dormant.Values)
            {
                if (r.Track != null || r.State == null) continue;
                try
                {
                    var jo = Newtonsoft.Json.Linq.JObject.Parse(r.State);
                    int idx = jo.Value<int?>("bog1TrackChildInd") ?? -1;
                    var tracks = DV.Utils.SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks;
                    if (idx >= 0 && idx < tracks.Length)
                    {
                        var rail = tracks[idx];
                        foreach (var kv in RailTrackRegistry.LogicToRailTrack)
                            if (ReferenceEquals(kv.Value, rail)) { r.Track = kv.Key?.ID?.FullDisplayID; break; }
                    }
                }
                catch { }
                // No fallback value: a Track holding anything but a real track id used
                // to defeat every consumer that trusts it (the span guard read the spot
                // as free, the spawn passes packed the track). Null stays null; such a
                // record just does not render on a yard row until it resolves or wakes.
            }
        }

        /// <summary>
        /// True when any dormant record is stored on this track: its parking spots are
        /// spoken for, so spawner passes must not pack the track (a packed track blocks
        /// the cut's respawn forever, review finding on #141).
        /// </summary>
        internal bool DormantOnTrack(Track t)
        {
            var id = t?.ID?.FullDisplayID;
            if (id == null || _dormant.Count == 0) return false;
            foreach (var r in _dormant.Values)
                if (string.Equals(r.Track, id, StringComparison.Ordinal)) return true;
            return false;
        }

        private Dictionary<string, DormantRecord> _dormant =
            new Dictionary<string, DormantRecord>(StringComparer.Ordinal);

        public int DormantCount => _dormant.Count;
        public string DormantTrackHash { get; private set; }
        internal IEnumerable<DormantRecord> DormantRecords => _dormant.Values;
        internal bool IsDormant(string carGuid) => carGuid != null && _dormant.ContainsKey(carGuid);

        internal bool TryGetDormantByPlate(string plateId, out DormantRecord rec)
        {
            rec = null;
            if (plateId == null) return false;
            foreach (var r in _dormant.Values)
                if (string.Equals(r.Id, plateId, StringComparison.OrdinalIgnoreCase)) { rec = r; return true; }
            return false;
        }

        internal void MarkDormant(DormantRecord r)
        {
            if (r?.Guid == null) return;
            _dormant[r.Guid] = r;
            _guids.Add(r.Guid); // membership is the superset: live or dormant, still the fleet
            try { DormantTrackHash = DV.Utils.SingletonBehaviour<RailTrackRegistryBase>.Instance?.TracksHash; }
            catch { }
        }

        internal void WakeDormant(string carGuid)
        {
            if (carGuid != null) _dormant.Remove(carGuid);
        }

        /// <summary>Track layout changed: the records cannot be restored. The guids
        /// leave the fleet too, or the cap counts ghosts forever.</summary>
        internal void DropAllDormant()
        {
            foreach (var g in _dormant.Keys) _guids.Remove(g);
            _dormant.Clear();
        }

        public void SaveTo(SaveGameData data) =>
            data.SetObject(SaveKey, new SaveData
            {
                SchemaVersion = SchemaVersion,
                PoolsSeeded = PoolsSeeded,
                Guids = _guids.ToList(),
                Dormant = _dormant.Count > 0 ? _dormant.Values.ToList() : null,
                DormantTrackHash = DormantTrackHash,
            });

        /// <summary>
        /// Drop guids whose car no longer exists (deleted via comms radio, MP despawn,
        /// game cleanup): they are dead weight that only counts against MaxPoolCars, and
        /// left alone the counted fleet creeps to the cap while the real one shrinks.
        /// Runs at load, when the registry already holds every restored car.
        /// </summary>
        public void PruneDeadGuids()
        {
            if (_guids.Count == 0) return;
            var alive = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
                if (kv.Key?.carGuid != null)
                    alive.Add(kv.Key.carGuid);
            int before = _guids.Count;
            // A guid absent from the registry but present in the dormant ledger is a
            // HEALTHY car stored as data (#141), not a dead one.
            _guids.RemoveWhere(g => !alive.Contains(g) && !_dormant.ContainsKey(g));
            if (_guids.Count != before)
                Main.LogAlways($"[CarPool] pruned {before - _guids.Count} dead pool guid(s); pool now {_guids.Count}.");
        }

        public void LoadFrom(SaveGameData data)
        {
            _guids = new HashSet<string>(StringComparer.Ordinal);
            _dormant = new Dictionary<string, DormantRecord>(StringComparer.Ordinal);
            DormantTrackHash = null;
            PoolsSeeded = false;
            SaveData payload = null;
            try { payload = data.GetObject<SaveData>(SaveKey); }
            catch (Exception ex) { Main.LogAlways($"[CarPool] save unreadable, starting empty: {ex.Message}"); }
            if (payload?.Guids != null && payload.SchemaVersion == SchemaVersion)
            {
                _guids = new HashSet<string>(payload.Guids, StringComparer.Ordinal);
                // Older saves have no flag and deserialize as false: they seed once, by design.
                PoolsSeeded = payload.PoolsSeeded;
                if (payload.Dormant != null)
                {
                    // Heal collided cut ids from sessions when the mint counter restarted
                    // at 1: renumber every (cut, yard, track) group to a fresh unique id.
                    // Yard alone is not enough: several sessions' cuts at ONE yard shared
                    // an id and fused into a mega-cut (one blocked spot deferred them all,
                    // one wake spawned them all). Track splits those; a true cut that
                    // straddles two tracks splits too, which only costs the coupling
                    // between the halves, restored when both stand live.
                    // A Track holding the yard id is display fallback pollution from
                    // EnsureDormantDisplay, not a real track: clear it so the span guard
                    // and this grouping never trust it. Null-Track records group alone
                    // (couplings between them restore when both stand live anyway).
                    foreach (var r0 in payload.Dormant)
                        if (r0 != null && r0.Track != null
                            && (r0.Track == "?" || string.Equals(r0.Track, r0.YardId, StringComparison.OrdinalIgnoreCase)))
                            r0.Track = null;
                    int nextCut = 1;
                    foreach (var grp in payload.Dormant.Where(r => r?.Guid != null)
                        .GroupBy(r => r.Cut + "|" + r.YardId + "|" + (r.Track ?? "g:" + r.Guid)).ToList())
                    {
                        foreach (var r in grp) { r.Cut = nextCut; _dormant[r.Guid] = r; }
                        nextCut++;
                    }
                    DormantTrackHash = payload.DormantTrackHash;
                    if (_dormant.Count > 0)
                        Main.LogAlways($"[CarPool] {_dormant.Count} dormant car(s) loaded as data; they respawn when a player nears their yard.");
                }
            }
            else if (payload?.Guids != null)
            {
                // Schema mismatch (a mod downgrade against a newer save): the guid list is
                // dropped, so the restored fleet is unprotected from the deleter until
                // adoption re-registers the idle empties. Say so unconditionally.
                Main.LogAlways($"[CarPool] pool save schema {payload.SchemaVersion} != {SchemaVersion}; pool starts empty and re-adopts idle cars on seed. Run company.respawn if cars go missing.");
            }
            _loadedFrom = data;
        }

        private SaveGameData _loadedFrom;

        /// <summary>
        /// Arm the pool from the current save if it has not been read yet. The game
        /// decides which jobless cars to delete DURING world load, before OnWorldLoaded
        /// fires; a guard that waits for OnWorldLoaded is armed after the kill list is
        /// already made and the whole fleet is condemned on every load. Reference
        /// comparison keeps the fast path allocation-free; a new world means a new
        /// SaveGameData instance and triggers a fresh read.
        /// </summary>
        public void EnsureLoaded()
        {
            var data = SaveGameManager.Instance?.data;
            if (data == null || ReferenceEquals(_loadedFrom, data)) return;
            LoadFrom(data);
            Main.LogAlways($"[CarPool] pool armed early from save data: {_guids.Count} guid(s).");
        }
    }
}
