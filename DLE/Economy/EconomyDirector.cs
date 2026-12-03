using DLE.Jobs;
using DV.ThingTypes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DLE.Economy
{
    /// <summary>
    /// Turns stock into hauls: finds a producer holding enough of an output cargo and a
    /// consumer that needs it, spawns a pre-loaded Direct Haul, and debits the producer.
    /// One haul per call (0.1 debug button; a tick can call it repeatedly later).
    /// Host or singleplayer only.
    /// </summary>
    public static class EconomyDirector
    {
        // Auto-generation sizing. Dispatcher-picked hauls (CreateSpecific) are bound only
        // by stock and track length, never by these.
        private const int MinAutoHaulCarloads = 3;
        private const int MaxAutoHaulCars = 6;

        /// <summary>
        /// Count open booklets once per sweep: total plus per-origin, one pass. Only
        /// not-yet-taken hauls count toward the generation caps, so a map full of crews
        /// running work keeps offering fresh paper; the caps limit un-taken paper only.
        /// </summary>
        private static int CountOpenBooklets(Dictionary<string, int> perOrigin)
        {
            int total = 0;
            foreach (var kv in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
            {
                var state = kv.Value.LiveJob?.State;
                if (state != null && state != JobState.Available) continue;
                if (kv.Value.unpaidMove) continue; // dispatch work, not public paper
                total++;
                var origin = kv.Value.chainData?.chainOriginYardId;
                if (origin == null) continue;
                perOrigin.TryGetValue(origin, out var n);
                perOrigin[origin] = n + 1;
            }
            return total;
        }

        public static bool GenerateOne()
        {
            if (!Main.IsHostOrSingleplayer())
            {
                Main.Log("[Director] host or singleplayer only.");
                return false;
            }

            // While the assignment lock holds, operations are dispatch-run: the lock-on
            // purge cleared the public board and no fresh public paper appears until the
            // lock lifts. Dispatcher-created hauls (CreateSpecific) are unaffected.
            if (Dispatch.AssignmentStore.Instance.LockEnabled)
            {
                Main.Log("[Director] assignment lock is on; no public hauls generated.");
                return false;
            }

            var econ = EconomyState.Instance;
            const int min = MinAutoHaulCarloads;
            const int max = MaxAutoHaulCars;
            // Per-station is the only cap (#217): the old map-wide total of 60 filled up
            // at singleplayer pace and stalled every station at once, silently.
            int perStation = Math.Max(1, Main.Settings?.MaxOpenBookletsPerStation ?? 10);

            var perOrigin = new Dictionary<string, int>(StringComparer.Ordinal);
            CountOpenBooklets(perOrigin);

            // Producers that had stock and a consumer but no cars: the raw material of
            // the return-run pass below. Recorded during the sweep, serviced only when
            // the whole sweep posts nothing, so cargo work always outranks car shuffling.
            var starved = new List<(FacilityDef producer, CargoType cargo, List<TrainCarType_v2> loadable, int deficit)>();

            foreach (var producer in econ.Facilities.Values)
            {
                if (!producer.CanLoad) continue; // unload-only station is never an origin
                if (perOrigin.TryGetValue(producer.YardId, out var active) && active >= perStation) continue;
                // One entry per FAMILY: stock and holds are family-wide, so iterating five
                // tool brands would offer five hauls against the same pile.
                foreach (var listed in producer.Outputs.GroupBy(CargoCategories.DisplayName).Select(g => g.First()))
                {
                    float stock = econ.GetDirectorAvailable(producer.YardId, listed);
                    // Every skip below names itself (verbose): a cargo with stock and no
                    // job was pure guesswork to diagnose before (#128). Zero-stock outputs
                    // stay silent; the board already shows an empty pile.
                    if (stock < min)
                    {
                        if (stock >= 1f)
                            Main.Log($"[Director] skip {producer.YardId} {listed}: {stock:0.#} in stock, auto hauls start at {min}.");
                        continue;
                    }

                    // Outputs name the family; ship the brand actually on the shelf, so a
                    // booklet never promises a brand this station does not hold.
                    var cargo = econ.BiggestBrandInStock(producer.YardId, listed);

                    var consumer = FindConsumer(econ, cargo, producer);
                    if (consumer == null)
                    {
                        Main.Log($"[Director] skip {producer.YardId} {cargo}: no eligible consumer (route table, storage room, or no machine that handles it).");
                        continue;
                    }

                    // Size to what the destination can actually accept, not just to stock:
                    // oversizing meant the delivery gate destroyed the excess unpaid on a
                    // haul the director itself ordered.
                    double room = econ.GetRoom(consumer.YardId, cargo) + 0.001;
                    int carCount = (int)Math.Min(max, Math.Min(Math.Floor(stock), Math.Floor(room)));
                    if (carCount < min)
                    {
                        Main.Log($"[Director] skip {producer.YardId} {cargo}: {consumer.YardId} only has room for {Math.Floor(room):0}, auto hauls start at {min}.");
                        continue;
                    }

                    var producerSc = StationController.GetStationByYardID(producer.YardId);
                    var consumerSc = StationController.GetStationByYardID(consumer.YardId);
                    if (producerSc == null || consumerSc == null) continue;

                    // The 0.8 shape: director hauls spawn vanilla-like, cars picked from
                    // the standing pool and loaded at creation. Dormant cuts count as
                    // standing stock (the job is the claim, #146), so short yards wake
                    // what they stored before giving up. The finite world still rules:
                    // no cars standing means no paper, and that is the gameplay.
                    if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                        !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var loadable))
                    {
                        Main.Log($"[Director] skip {producer.YardId} {cargo}: no loadable car type.");
                        continue;
                    }
                    var standing = Data.DleCarPool.CollectIdleEmpties(producerSc, loadable, int.MaxValue);
                    // Dormancy records store the livery's asset NAME (the codebase's
                    // comparison convention), never its id.
                    var liveryNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var t in loadable)
                        if (t.liveries != null)
                            foreach (var l in t.liveries) liveryNames.Add(l.name);
                    if (standing.Count < carCount && WakeCooldownOver(producer.YardId, listed))
                    {
                        // The cooldown stamps on ATTEMPT, not success: a yard whose
                        // stored cuts wake but still cannot make a minimum haul (tracks
                        // too fragmented) must not respawn and re-store the same cut on
                        // every tick, announcing a spawn to every client each time.
                        _wakeTried[producer.YardId + "|" + listed] = UnityEngine.Time.realtimeSinceStartup;
                        if (Data.CarDormancy.WakeSuitableAt(producer.YardId, liveryNames, carCount - standing.Count) > 0)
                            standing = Data.DleCarPool.CollectIdleEmpties(producerSc, loadable, int.MaxValue);
                    }
                    // One cut, one track (the booklet's pickup line must be the whole
                    // truth, the same rule logistics runs follow): the fullest suitable
                    // track wins, and the haul shrinks to what that track holds.
                    var best = standing
                        .Where(tc => tc.logicCar?.CurrentTrack != null)
                        .GroupBy(tc => tc.logicCar.CurrentTrack)
                        .OrderByDescending(g => g.Count())
                        .FirstOrDefault();
                    var cut = best == null ? new List<TrainCar>() : best.Take(carCount).ToList();
                    if (cut.Count < min)
                    {
                        Main.Log($"[Director] skip {producer.YardId} {cargo}: best track holds {cut.Count} of {standing.Count} idle suitable car(s) (auto hauls start at {min}).");
                        // Starved means the YARD is short, not one track: a yard with
                        // plenty of cars spread thin needs shunting, which is crew work,
                        // not an import that drains a genuine donor. Stored cars count
                        // too: a far yard whose fleet is merely asleep wakes its own,
                        // and importing would pull cars away from where players work.
                        int stored = Data.CarDormancy.DormantSuitableAt(producer.YardId, liveryNames);
                        if (standing.Count + stored < min)
                            starved.Add((producer, cargo, loadable, carCount - standing.Count - stored));
                        continue;
                    }

                    if (DirectHaulGenerator.TryCreatePreloaded(producerSc, consumerSc, cargo, cut) == null)
                    {
                        Main.Log($"[Director] skip {producer.YardId} {cargo}: job creation refused (the generator logged why).");
                        continue;
                    }
                    Main.Log($"[Director] haul {producer.YardId}->{consumer.YardId}: {cut.Count} {cargo}, " +
                             "loaded and waiting; couple up and go.");
                    return true;
                }
            }

            // No cargo haul fits anywhere, but the starved list says why: the cars are
            // in the wrong yards. One return run per tick, the vanilla way: an empty
            // haul booklet from the yard richest in suitable idle cars to the neediest
            // producer. Zero-pay like every logistics run (and like where the 0.8 money
            // rules are heading); the crew incentive is that it unblocks the paid work.
            if (starved.Count > 0 && TryCreateReturnRun(starved)) return true;

            Main.Log("[Director] nothing to haul (no producer with enough stock plus a consumer).");
            return false;
        }

        // One return-run attempt per starved yard per window, success or not: a refused
        // create every tick is log spam and a full-map donor scan. The window only
        // paces ATTEMPTS; an open run to the yard is what blocks a second one.
        private static readonly Dictionary<string, float> _logiTried =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private const float LogiCooldownSeconds = 900f;

        /// <summary>Both cooldown ledgers are wall-clock state about ONE world: a
        /// reload or a different save must start clean, or a stamp from a world that
        /// no longer exists suppresses the new world's first wake or return run.</summary>
        internal static void ResetWorldState()
        {
            _wakeTried.Clear();
            _logiTried.Clear();
        }

        /// <summary>A zero-pay empty haul: what every DLE logistics run and return run
        /// is. Vanilla's own empty hauls pay, so the wage tells them apart.</summary>
        internal static bool IsZeroPayRun(DV.Logic.Job.Job job) =>
            job != null && job.jobType == JobType.EmptyHaul && job.GetBasePaymentForTheJob() <= 0.01f;

        /// <summary>Is a zero-pay run already bound for this yard, open or underway?
        /// Its cars are on the job (so they count nowhere as idle) and the yard stays
        /// starved until they arrive, which is exactly when a clock alone would post a
        /// duplicate, and a relaunch empties the clock entirely.</summary>
        private static bool RunAlreadyBoundFor(string yardId)
        {
            if (StationController.allStations == null) return false;
            foreach (var sc in StationController.allStations)
            {
                var st = sc?.logicStation;
                if (st == null) continue;
                foreach (var list in new[] { st.availableJobs, st.takenJobs })
                {
                    if (list == null) continue;
                    foreach (var job in list)
                    {
                        if (!IsZeroPayRun(job)) continue;
                        if (job.State != JobState.Available && job.State != JobState.InProgress) continue;
                        if (string.Equals(job.chainData?.chainDestinationYardId, yardId, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool TryCreateReturnRun(
            List<(FacilityDef producer, CargoType cargo, List<TrainCarType_v2> loadable, int deficit)> starved)
        {
            // A yard on the starved list never donates, whatever cargo put it there:
            // shipping a short yard's cars to another short yard just swaps the famine.
            var starvedYards = new HashSet<string>(starved.Select(n => n.producer.YardId), StringComparer.Ordinal);
            foreach (var need in starved.OrderByDescending(n => n.deficit))
            {
                if (_logiTried.TryGetValue(need.producer.YardId, out var at)
                    && UnityEngine.Time.realtimeSinceStartup - at < LogiCooldownSeconds) continue;
                var destSc = StationController.GetStationByYardID(need.producer.YardId);
                if (destSc == null) continue;
                if (RunAlreadyBoundFor(need.producer.YardId)) continue; // help is on its way
                // The attempt is now spent, found or not: a map-short steady state must
                // not rescan every yard's every track on every tick forever.
                _logiTried[need.producer.YardId] = UnityEngine.Time.realtimeSinceStartup;

                // The donor: whichever OTHER non-starved yard has the deepest pile of
                // suitable idle cars ON ONE TRACK, because the generator binds a single
                // track's cut and a yard-wide count would qualify donors whose best cut
                // is one lonely car. CollectIdleEmpties already refuses reserved and
                // crewed cars, so a donor's count is honestly spare.
                StationController donor = null;
                int donorCount = 0;
                foreach (var f in EconomyState.Instance.Facilities.Values)
                {
                    if (f.YardId == need.producer.YardId) continue;
                    if (starvedYards.Contains(f.YardId)) continue;
                    var sc = StationController.GetStationByYardID(f.YardId);
                    if (sc == null) continue;
                    var idle = Data.DleCarPool.CollectIdleEmpties(sc, need.loadable, int.MaxValue);
                    if (idle.Count < MinAutoHaulCarloads) continue; // not a surplus, leave it be
                    int bestTrack = idle
                        .Where(tc => tc.logicCar?.CurrentTrack != null)
                        .GroupBy(tc => tc.logicCar.CurrentTrack)
                        .Select(g => g.Count())
                        .DefaultIfEmpty(0)
                        .Max();
                    if (bestTrack < MinAutoHaulCarloads) continue;
                    if (bestTrack > donorCount) { donorCount = bestTrack; donor = sc; }
                }
                if (donor == null) continue; // the whole map is short; nothing to shuffle

                int wanted = Math.Min(MaxAutoHaulCars, Math.Max(need.deficit, MinAutoHaulCarloads));
                wanted = Math.Min(wanted, donorCount);
                var id = DirectHaulGenerator.TryCreateLogiRun(donor, destSc, need.cargo, wanted,
                    out var reason, out var bound, MinAutoHaulCarloads);
                if (id == null)
                {
                    Main.Log($"[Director] return run to {need.producer.YardId} refused: {reason}");
                    continue;
                }
                Main.LogAlways($"[Director] return run {id}: {bound} empt{(bound == 1 ? "y" : "ies")} " +
                               $"{donor.stationInfo.YardID} -> {need.producer.YardId} for {need.cargo}.");
                return true;
            }
            return false;
        }

        /// <summary>
        /// Everything a dispatcher could order right now: per producer output with stock,
        /// every consumer that could take it. Read-only; the API serves this.
        /// </summary>
        public static List<HaulOption> GetOptions()
        {
            var econ = EconomyState.Instance;
            var options = new List<HaulOption>();
            foreach (var producer in econ.Facilities.Values)
            {
                if (!producer.CanLoad) continue;
                foreach (var listed in producer.Outputs.GroupBy(CargoCategories.DisplayName).Select(g => g.First()))
                {
                    // Same family-to-brand resolution the auto director uses, so a
                    // dispatcher-picked haul ships what is really standing there.
                    var cargo = econ.BiggestBrandInStock(producer.YardId, listed);
                    // Paid options draw produced stock; a pile that is all imported still
                    // offers an unpaid relocation so the form never hides movable goods.
                    float paidStock = econ.GetAvailable(producer.YardId, cargo);
                    float unpaidStock = econ.GetUnpaidAvailable(producer.YardId, cargo);
                    bool unpaidOnly = paidStock < 1f;
                    float stock = unpaidOnly ? unpaidStock : paidStock;
                    if (stock < 1f) continue;
                    // The vanilla route table is the authority on WHERE this origin's
                    // cargo may go; accept-list inference is only the fallback for
                    // cargo the table does not cover.
                    var routes = producer.DestinationsFor(cargo);
                    var consumers = econ.Facilities.Values
                        .Where(f => f.YardId != producer.YardId && f.CanUnload
                                    && (routes != null ? routes.Contains(f.YardId) : f.Consumes(cargo))
                                    && econ.GetRoom(f.YardId, cargo) >= 1f)
                        .Select(f => f.YardId)
                        .ToList();
                    if (consumers.Count == 0) continue;
                    options.Add(new HaulOption
                    {
                        Origin = producer.YardId,
                        Cargo = cargo,
                        Stock = stock,
                        Consumers = consumers,
                        UnpaidOnly = unpaidOnly,
                    });
                }
            }
            return options;
        }

        public class HaulOption
        {
            public string Origin;
            public CargoType Cargo;
            public float Stock;
            public List<string> Consumers;
            public bool UnpaidOnly;
        }

        /// <summary>
        /// Dispatcher-picked haul. Non-finite mode spawns a pre-loaded consist and debits
        /// stock now; finite mode creates a carless job (players bring empties; stock is
        /// debited when the cars attach at the warehouse). Returns the job id or null.
        /// </summary>
        public static string CreateSpecific(string originYard, string destYard, CargoType cargo, int carCount,
            List<string> reservedCarIds, out string reason, out bool unpaidMove)
        {
            reason = null;
            unpaidMove = false;
            if (!Main.IsHostOrSingleplayer()) { reason = "host or singleplayer only"; return null; }
            if (string.Equals(originYard, destYard, StringComparison.OrdinalIgnoreCase))
            {
                // A same-yard haul loads and unloads in place: zero work that would flip
                // produced stock to imported and pay for nothing.
                reason = "origin and destination are the same yard";
                return null;
            }

            var econ = EconomyState.Instance;

            // The dispatcher is bound by the map too: vanilla's route table says where
            // each origin's cargo may go, and a haul to anywhere else would end at a
            // station that has no business receiving it.
            if (econ.Facilities.TryGetValue(originYard, out var originFacility) &&
                !originFacility.CanSend(cargo, destYard))
            {
                var allowed = originFacility.DestinationsFor(cargo);
                reason = $"{cargo} from {originYard} goes to {(allowed != null && allowed.Count > 0 ? string.Join(", ", allowed.OrderBy(y => y)) : "nowhere on the route table")}, not {destYard}";
                Main.Log($"[Director] {reason}");
                return null;
            }

            // Paid when produced stock covers it; otherwise fall back to an unpaid move
            // of imported goods (relocation is legitimate work, it just cannot pay twice).
            float paidStock = econ.GetAvailable(originYard, cargo);
            if (paidStock < carCount)
            {
                float total = econ.GetUnpaidAvailable(originYard, cargo);
                if (total < carCount)
                {
                    float reserved = econ.GetReserved(originYard, cargo);
                    reason = $"{originYard} has {paidStock:0.#} produced and {total:0.#} total {cargo} unpromised" +
                        (reserved >= 1f ? $" ({reserved:0.#} committed to taken hauls)" : "") +
                        $"; cannot ship {carCount}";
                    Main.Log($"[Director] {reason}");
                    return null;
                }
                unpaidMove = true;
            }

            var producerSc = StationController.GetStationByYardID(originYard);
            var consumerSc = StationController.GetStationByYardID(destYard);
            if (producerSc == null || consumerSc == null)
            {
                reason = $"unknown yard ({originYard} or {destYard})";
                Main.Log($"[Director] {reason}");
                return null;
            }

            // Name the blocking end when a warehouse cannot handle the cargo, instead of
            // a generic failure after the fact. Empties are exempt: no machine lists
            // them anywhere and staff servicing loads them directly (#128), which is
            // exactly why both ends must HAVE staff for them.
            var cargoList = new List<CargoType> { cargo };
            if (CargoCategories.IsEmptyContainer(cargo))
            {
                if (econ.Facilities.TryGetValue(originYard, out var originFac) && !originFac.RemoteLoad)
                {
                    reason = $"{originYard} has no loading staff, and {cargo} loads by staff only";
                    Main.Log($"[Director] {reason}");
                    return null;
                }
                if (econ.Facilities.TryGetValue(destYard, out var destFac) && !destFac.RemoteUnload)
                {
                    reason = $"{destYard} has no unloading staff, and {cargo} unloads by staff only";
                    Main.Log($"[Director] {reason}");
                    return null;
                }
            }
            else
            {
                if ((producerSc.logicStation?.yard?.GetWarehouseMachinesThatSupportCargoTypes(cargoList)?.Count ?? 0) == 0)
                {
                    reason = $"{originYard} has no warehouse that handles {cargo}";
                    Main.Log($"[Director] {reason}");
                    return null;
                }
                if ((consumerSc.logicStation?.yard?.GetWarehouseMachinesThatSupportCargoTypes(cargoList)?.Count ?? 0) == 0)
                {
                    reason = $"{destYard} has no warehouse that handles {cargo}";
                    Main.Log($"[Director] {reason}");
                    return null;
                }
            }

            // Every haul is carless; dispatch can reserve specific cars for it (API).
            var jobId = DirectHaulGenerator.TryCreateCarless(producerSc, consumerSc, cargo, carCount, reservedCarIds, unpaidMove);
            if (jobId == null) reason = "job creation failed; see game log";
            return jobId;
        }

        /// <summary>
        /// Mixed cargo haul (#118): validate every line the way CreateSpecific validates
        /// its one cargo (routing, stock, car eligibility), then hand the generator a
        /// clean manifest. Any bad line refuses the WHOLE job with its reason: a booklet
        /// must never go out promising a line the yard cannot deliver.
        /// </summary>
        public static string CreateMixed(string originYard, string destYard,
            List<KeyValuePair<CargoType, List<string>>> requestLines, out string reason)
        {
            reason = null;
            if (!Main.IsHostOrSingleplayer()) { reason = "host or singleplayer only"; return null; }
            if (string.Equals(originYard, destYard, StringComparison.OrdinalIgnoreCase))
            { reason = "origin and destination are the same yard"; return null; }

            var producerSc = StationController.GetStationByYardID(originYard);
            var consumerSc = StationController.GetStationByYardID(destYard);
            if (producerSc == null || consumerSc == null)
            { reason = $"unknown yard ({originYard} or {destYard})"; return null; }

            var econ = EconomyState.Instance;
            econ.Facilities.TryGetValue(originYard, out var originFacility);

            // Two lines naming the same cargo are one line; the same car twice is a
            // malformed consist whichever lines it came from.
            var merged = new Dictionary<CargoType, List<string>>();
            var seenCars = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rl in requestLines ?? new List<KeyValuePair<CargoType, List<string>>>())
            {
                if (!merged.TryGetValue(rl.Key, out var ids)) merged[rl.Key] = ids = new List<string>();
                foreach (var id in rl.Value ?? new List<string>())
                {
                    if (!seenCars.Add(id)) { reason = $"{id} appears twice in the manifest"; return null; }
                    ids.Add(id);
                }
            }
            if (merged.Count == 0 || seenCars.Count == 0) { reason = "no cars in the manifest"; return null; }

            var reservedElsewhere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var other in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
                if (other.Value?.reservedCarIds != null)
                    foreach (var rid in other.Value.reservedCarIds)
                        reservedElsewhere.Add(rid);

            var byId = new Dictionary<string, TrainCar>(StringComparer.Ordinal);
            foreach (var pair in TrainCarRegistry.Instance.logicCarToTrainCar)
                if (pair.Key?.ID != null) byId[pair.Key.ID] = pair.Value;

            // A dormant car picked into a booklet wakes on assignment (#146): the
            // booklet is the claim, and cars on jobs never sleep. Wake the cuts the
            // manifest touches, then re-read the registry so validation sees them live.
            bool woke = false;
            foreach (var id in seenCars)
                if (!byId.ContainsKey(id) && Data.CarDormancy.WakeCutContaining(id)) woke = true;
            if (woke)
            {
                byId.Clear();
                foreach (var pair in TrainCarRegistry.Instance.logicCarToTrainCar)
                    if (pair.Key?.ID != null) byId[pair.Key.ID] = pair.Value;
            }

            var jobsManager = DV.Utils.SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance;
            var originTracks = Dispatch.DispatchServicing.StationTracks(producerSc, null);

            var lines = new List<Jobs.CargoLine>();
            var allCars = new List<TrainCar>();
            foreach (var kv in merged)
            {
                var cargo = kv.Key;
                var carIds = kv.Value;
                if (carIds.Count == 0) continue;

                // Rider line (#118 wave 3): CargoType.None marks cars that travel EMPTY
                // with the haul, repositioned unpaid. No routing, stock or car-type
                // rules apply; the cars just have to be genuinely free.
                bool rider = cargo == CargoType.None;
                bool unpaidLine = rider;
                List<DV.ThingTypes.TrainCarType_v2> loadable = null;
                if (!rider)
                {
                    if (originFacility != null && !originFacility.CanSend(cargo, destYard))
                    {
                        var allowed = originFacility.DestinationsFor(cargo);
                        reason = $"{cargo} from {originYard} goes to {(allowed != null && allowed.Count > 0 ? string.Join(", ", allowed.OrderBy(y => y)) : "nowhere on the route table")}, not {destYard}";
                        return null;
                    }

                    // Paid line when produced stock covers it; unpaid when only the total
                    // does (relocation); refused when neither does.
                    if (econ.GetAvailable(originYard, cargo) < carIds.Count)
                    {
                        if (econ.GetUnpaidAvailable(originYard, cargo) < carIds.Count)
                        {
                            reason = $"{originYard} cannot cover {carIds.Count} {cargo} (produced and imported both short)";
                            return null;
                        }
                        unpaidLine = true;
                    }

                    if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                        !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out loadable))
                    { reason = $"no car type carries {cargo}"; return null; }
                }

                foreach (var id in carIds)
                {
                    if (!byId.TryGetValue(id, out var tc) || tc.logicCar == null)
                    {
                        reason = Data.DleCarPool.Instance.TryGetDormantByPlate(id, out _)
                            ? $"{id} is dormant and could not wake (its parking spot is blocked); clear the track or use the yard Wake"
                            : $"{id} not found in the world";
                        return null;
                    }
                    var car = tc.logicCar;
                    if (tc.IsLoco || (tc.carLivery != null && DV.ThingTypes.CarTypes.IsAnyLocoSlugTender(tc.carLivery)))
                    { reason = $"{id} is a locomotive or tender"; return null; }
                    if (car.LoadedCargoAmount > 0f) { reason = $"{id} is already loaded"; return null; }
                    if (jobsManager != null && jobsManager.GetJobOfCar(car) != null)
                    { reason = $"{id} is already on a job"; return null; }
                    if (car.playerSpawnedCar) { reason = $"{id} is a player-spawned car"; return null; }
                    if (reservedElsewhere.Contains(id)) { reason = $"{id} is reserved for another haul"; return null; }
                    if (car.CurrentTrack == null || !originTracks.Contains(car.CurrentTrack))
                    { reason = $"{id} is not standing in {originYard}"; return null; }
                    if (loadable != null && !loadable.Contains(car.carType.parentType))
                    { reason = $"{id} cannot carry {cargo}"; return null; }
                    allCars.Add(tc);
                }
                lines.Add(new Jobs.CargoLine { Cargo = cargo, CarIds = new List<string>(carIds), Unpaid = unpaidLine });
            }
            if (lines.Count > 0 && lines.All(l => l.Cargo == CargoType.None))
            { reason = "every line is empty riders; make it a Logistics move instead"; return null; }
            if (lines.Count == 0) { reason = "no valid cargo lines"; return null; }

            return DirectHaulGenerator.TryCreateMixed(producerSc, consumerSc, lines, allCars, out reason);
        }

        // One dormant-wake attempt per yard+cargo-family per cooldown window, success
        // or not: waking is a world mutation with an MP broadcast, not a free probe.
        private static readonly Dictionary<string, float> _wakeTried =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private const float WakeCooldownSeconds = 600f;

        private static bool WakeCooldownOver(string yardId, CargoType family)
        {
            return !_wakeTried.TryGetValue(yardId + "|" + family, out var at)
                || UnityEngine.Time.realtimeSinceStartup - at >= WakeCooldownSeconds;
        }

        private static readonly Random _rng = new Random();

        private static FacilityDef FindConsumer(EconomyState econ, CargoType cargo, FacilityDef producer)
        {
            // The auto-director is only a baseline: it picks randomly among eligible
            // consumers. Deliberate routing belongs to the dispatcher (POST /api/v1/hauls),
            // and later to contracts. Eligibility follows the vanilla route table.
            var routes = producer.DestinationsFor(cargo);
            var eligible = new List<FacilityDef>();
            foreach (var f in econ.Facilities.Values)
            {
                if (f.YardId == producer.YardId) continue;
                if (!f.CanUnload) continue; // load-only station is never a destination
                if (routes != null ? !routes.Contains(f.YardId) : !f.Consumes(cargo)) continue;
                if (econ.GetRoom(f.YardId, cargo) < 1f) continue; // consumer storage is full
                // Empties unload by staff only (#128): a staff-less destination could
                // never complete the paper, so it is not a destination.
                if (CargoCategories.IsEmptyContainer(cargo) && !f.RemoteUnload) continue;

                var sc = StationController.GetStationByYardID(f.YardId);
                if (sc?.logicStation?.yard == null) continue;
                // Empties load and unload by staff, never by machine (#128), so the
                // machine filter only applies to real cargo.
                if (!CargoCategories.IsEmptyContainer(cargo) &&
                    sc.logicStation.yard
                        .GetWarehouseMachinesThatSupportCargoTypes(new List<CargoType> { cargo }).Count == 0)
                    continue;

                eligible.Add(f);
            }
            return eligible.Count > 0 ? eligible[_rng.Next(eligible.Count)] : null;
        }
    }
}
