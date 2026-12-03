using DV.Booklets;
using DV.Logic.Job;
using DV.ThingTypes;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DLE.Jobs
{
    /// <summary>
    /// Builds Company Hauls. Every haul is carless: it carries a load task and synthetic
    /// booklet cars; crews bring cars to the producer's loading track, the servicing patch
    /// attaches them (booklets printed after that show the real cars), and the producer's
    /// stock debits at that moment. Host or singleplayer only; the EconomyDirector gates
    /// creation on real stock. TryRebuild restores saved jobs, attached cars included.
    /// </summary>
    public static class DirectHaulGenerator
    {
        /// <summary>
        /// Length, tare and cargo capacity for a livery, read from its prefab's TrainCar
        /// exactly the way InitializeNewLogicCar builds real logic cars (length is the
        /// inter-coupler distance, tare is the parent type's mass). Cached per livery;
        /// falls back to the spawner's length math and capacity 1 if the prefab read
        /// fails, so the booklet degrades to approximate stats instead of dying.
        /// </summary>
        private static readonly Dictionary<TrainCarLivery, (float length, float tare, float capacity)>
            _liveryDisplayData = new Dictionary<TrainCarLivery, (float, float, float)>();

        internal static (float length, float tare, float capacity) LiveryDisplayData(TrainCarLivery livery)
        {
            if (_liveryDisplayData.TryGetValue(livery, out var cached)) return cached;
            float length = 0f, tare = 0f, capacity = 0f;
            // A LIVE car of this livery is the runtime truth: the exact numbers vanilla
            // gave its logic car. The prefab reads returned zeros in the field (#219,
            // booklets printing 0.00 t and 0.00 m): InterCouplerDistance and capacity
            // are runtime-initialised, so the asset can read as 0 before anything of
            // the type has spawned.
            try
            {
                foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
                {
                    if (kv.Key == null || kv.Value == null || kv.Value.carLivery != livery) continue;
                    length = kv.Key.length;
                    capacity = kv.Key.capacity;
                    break;
                }
            }
            catch { }
            if (length <= 0f)
            {
                try
                {
                    var proto = livery.prefab != null ? livery.prefab.GetComponent<TrainCar>() : null;
                    if (proto != null)
                    {
                        length = proto.InterCouplerDistance;
                        capacity = proto.cargoCapacity;
                    }
                }
                catch { }
            }
            if (length <= 0f)
            {
                try
                {
                    length = CarSpawner.Instance.GetTotalCarLiveriesLength(
                        new List<TrainCarLivery> { livery }, false);
                }
                catch { }
            }
            try { tare = livery.parentType?.mass ?? 0f; } catch { }
            if (capacity <= 0f) capacity = 1f;
            var data = (length, tare, capacity);
            // A zero is a degraded read, not a fact about the car, and the old code
            // cached it for the session: one bad early read printed 0.00 t booklets
            // forever. Cache only complete answers; a degraded one is retried on the
            // next use, when the world is further along or a live sample exists.
            if (length > 0f && tare > 0f) _liveryDisplayData[livery] = data;
            else if (_degradedLogged.Add(livery.id))
                Main.LogAlways($"[DirectHaul] booklet stats degraded for {livery.id}: " +
                    $"length {length:0.#}, tare {tare:0}, capacity {capacity:0.#} (#219); retried on next use.");
            return data;
        }
        private static readonly HashSet<string> _degradedLogged = new HashSet<string>();

        /// <summary>Synthetic display cars for a carless haul: what the booklet shows the
        /// crew to bring, with real length, tare and capacity so the stats read true.</summary>
        internal static List<Car_data> SyntheticDisplayCars(CargoType cargo, int carCount)
        {
            var outp = new List<Car_data>();
            if (carCount <= 0 ||
                !DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes))
                return outp;
            var usable = carTypes.Where(t => t.liveries != null && t.liveries.Count > 0).ToList();
            if (usable.Count == 0) return outp;
            for (int i = 0; i < carCount; i++)
            {
                var shownType = usable[i % usable.Count];
                var livery = shownType.liveries[i % shownType.liveries.Count];
                var (length, tare, capacity) = LiveryDisplayData(livery);
                outp.Add(new Car_data("?", livery, false, false, length, tare, capacity));
            }
            return outp;
        }

        /// <summary>
        /// Board estimates (#100): what a haul of this shape would weigh, measure and
        /// pay, using the same livery data and payment call the real generator uses.
        /// Returns false when the cargo has no loadable car type.
        /// </summary>
        public static bool EstimateHaul(
            StationController producer,
            StationController consumer,
            CargoType cargo,
            int carCount,
            out float tonnes,
            out float lengthMeters,
            out float pay)
        {
            tonnes = 0f; lengthMeters = 0f; pay = 0f;
            if (producer == null || consumer == null || carCount <= 0) return false;
            if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes) ||
                carTypes.Count == 0)
                return false;
            var usableTypes = carTypes.Where(t => t.liveries != null && t.liveries.Count > 0).ToList();
            if (usableTypes.Count == 0) return false;

            var liveryCounts = new Dictionary<TrainCarLivery, int>();
            float massKg = 0f;
            for (int i = 0; i < carCount; i++)
            {
                var shownType = usableTypes[i % usableTypes.Count];
                var livery = shownType.liveries[i % shownType.liveries.Count];
                var (length, tare, capacity) = LiveryDisplayData(livery);
                lengthMeters += length;
                massKg += tare + capacity * v2.massPerUnit;
                liveryCounts.TryGetValue(livery, out var n);
                liveryCounts[livery] = n + 1;
            }
            tonnes = massKg / 1000f;

            float distance = JobPaymentCalculator.GetDistanceBetweenStations(producer, consumer);
            pay = JobPaymentCalculator.CalculateJobPayment(
                JobType.Transport, distance,
                new PaymentCalculationData(liveryCounts, new Dictionary<CargoType, int> { { cargo, carCount } }));
            return true;
        }

        public static string TryCreateCarless(
            StationController producer,
            StationController consumer,
            CargoType cargo,
            int carCount,
            List<string> reservedCarIds = null,
            bool unpaidMove = false)
        {
            if (producer == null || consumer == null || carCount <= 0) return null;

            var cargoList = new List<CargoType> { cargo };
            var loadMachine = producer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(cargoList).FirstOrDefault();
            var unloadMachine = consumer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(cargoList).FirstOrDefault();
            // Empty containers are paper cargo no vanilla machine lists (#128): staff
            // servicing sets the cargo on the cars directly, so any machine at the yard
            // serves as the task anchor and the terminal path simply never engages.
            if (Economy.CargoCategories.IsEmptyContainer(cargo))
            {
                // Staff are the ONLY hands that can load or unload empties, so both
                // ends must have them; otherwise the booklet could never complete.
                var econEmpties = Economy.EconomyState.Instance;
                bool staffed =
                    econEmpties.Facilities.TryGetValue(producer.stationInfo.YardID, out var originFac) && originFac.RemoteLoad &&
                    econEmpties.Facilities.TryGetValue(consumer.stationInfo.YardID, out var destFac) && destFac.RemoteUnload;
                if (!staffed)
                {
                    Main.Log($"[DirectHaul] carless: {cargo} loads by staff only and an end has none ({producer.stationInfo.YardID}->{consumer.stationInfo.YardID}).");
                    return null;
                }
                if (loadMachine == null)
                    loadMachine = producer.logicStation.yard.WarehouseMachines.FirstOrDefault();
                if (unloadMachine == null)
                    unloadMachine = consumer.logicStation.yard.WarehouseMachines.FirstOrDefault();
            }
            if (loadMachine == null || unloadMachine == null)
            {
                Main.Log($"[DirectHaul] carless: missing warehouse machine for {cargo}.");
                return null;
            }
            if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) ||
                !DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes) ||
                carTypes.Count == 0)
            {
                Main.Log($"[DirectHaul] carless: no loadable car type for {cargo}.");
                return null;
            }
            var usableTypes = carTypes.Where(t => t.liveries != null && t.liveries.Count > 0).ToList();
            if (usableTypes.Count == 0)
            {
                Main.Log($"[DirectHaul] carless: no car type with a livery for {cargo}.");
                return null;
            }

            // Synthetic display cars: the booklet shows what to bring before cars attach.
            // Real length, tare and capacity make the booklet's length/mass/value stats
            // and the board's tonnage read true instead of zero.
            var displayCars = SyntheticDisplayCars(cargo, carCount);
            var liveryCounts = new Dictionary<TrainCarLivery, int>();
            foreach (var cd in displayCars)
            {
                liveryCounts.TryGetValue(cd.type, out var n);
                liveryCounts[cd.type] = n + 1;
            }

            float distance = JobPaymentCalculator.GetDistanceBetweenStations(producer, consumer);
            float bonusTime = JobPaymentCalculator.CalculateHaulBonusTimeLimit(distance);
            // An unpaid move relocates imported goods: real work, no wage, per the
            // pay-once rule (goods pay when produced stock is delivered, never per bounce).
            float wage = unpaidMove ? 0f : JobPaymentCalculator.CalculateJobPayment(
                JobType.Transport, distance,
                new PaymentCalculationData(liveryCounts, new Dictionary<CargoType, int> { { cargo, carCount } }));

            var jobId = JobUtils.NextId(producer.stationInfo.YardID, consumer.stationInfo.YardID);
            bool ok = BuildChain(producer, consumer, new List<TrainCar>(), cargo,
                loadMachine, unloadMachine, jobId, wage, bonusTime,
                spawnTrackDisplay: $"warehouse {loadMachine.WarehouseTrack?.ID?.FullDisplayID ?? producer.stationInfo.YardID}",
                includeLoadTask: true, displayCarsOverride: displayCars, plannedCarCount: carCount);
            if (!ok) return null;

            if (reservedCarIds != null && reservedCarIds.Count > 0 &&
                StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var createdDef))
            {
                createdDef.reservedCarIds = new List<string>(reservedCarIds);
                Main.Log($"[DirectHaul] {jobId}: dispatcher reserved cars {string.Join(", ", reservedCarIds)}.");
            }

            // The job pre-allocates its supply; it comes back only if the booklet dies
            // before cars attach.
            Economy.EconomyState.Instance.Reserve(jobId, producer.stationInfo.YardID, cargo, carCount,
                paid: !unpaidMove);
            if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var newDef))
                newDef.unpaidMove = unpaidMove;

            Economy.EconomyHistory.Record("haul_created", producer.stationInfo.YardID, cargo.ToString(), carCount, jobId);
            // DLE clients get the cargo, count and pay their booklets cannot read from
            // the host-only definition.
            Dispatch.DleMpChannel.NotifyJobCreated(jobId, wage, unpaidMove, cargo.ToString(), carCount);
            Main.Log($"[DirectHaul] carless {jobId}: bring {carCount} empt{(carCount == 1 ? "y" : "ies")} " +
                     $"for {cargo} to {producer.stationInfo.YardID}.");
            return jobId;
        }

        /// <summary>
        /// Pre-loaded haul (the 0.8 shape): the caller picked standing pool cars, the
        /// cargo goes ON them here, and the booklet is born vanilla-shaped: cars
        /// attached, load step already done, stock debited now. Crews couple up and
        /// haul; delivery pays as ever. Empty containers become first-class paper at
        /// last (#128): their "load" is this direct set, so the vanilla lever's
        /// blindness to them stops mattering; the destination still needs staff to
        /// unload them.
        /// </summary>
        public static string TryCreatePreloaded(
            StationController producer,
            StationController consumer,
            CargoType cargo,
            List<TrainCar> cut,
            bool unpaidMove = false)
        {
            if (producer == null || consumer == null || cut == null || cut.Count == 0) return null;

            var cargoList = new List<CargoType> { cargo };
            var unloadMachine = consumer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(cargoList).FirstOrDefault();
            if (Economy.CargoCategories.IsEmptyContainer(cargo))
            {
                // No machine anywhere lists empties; staff unload them, so the
                // destination must have staff, and any machine anchors the task.
                var econ = Economy.EconomyState.Instance;
                if (!(econ.Facilities.TryGetValue(consumer.stationInfo.YardID, out var destFac) && destFac.RemoteUnload))
                {
                    Main.Log($"[DirectHaul] preloaded: {cargo} unloads by staff only and {consumer.stationInfo.YardID} has none.");
                    return null;
                }
                if (unloadMachine == null)
                    unloadMachine = consumer.logicStation.yard.WarehouseMachines.FirstOrDefault();
            }
            if (unloadMachine == null)
            {
                Main.Log($"[DirectHaul] preloaded: no warehouse at {consumer.stationInfo.YardID} handles {cargo}.");
                return null;
            }

            // Pay from the REAL consist, exactly like a dispatcher's mixed haul.
            float distance = JobPaymentCalculator.GetDistanceBetweenStations(producer, consumer);
            float bonusTime = JobPaymentCalculator.CalculateHaulBonusTimeLimit(distance);
            var liveryCounts = new Dictionary<TrainCarLivery, int>();
            foreach (var tc in cut)
                if (tc.carLivery != null)
                {
                    liveryCounts.TryGetValue(tc.carLivery, out var n);
                    liveryCounts[tc.carLivery] = n + 1;
                }
            float wage = unpaidMove ? 0f : JobPaymentCalculator.CalculateJobPayment(
                JobType.Transport, distance,
                new PaymentCalculationData(liveryCounts, new Dictionary<CargoType, int> { { cargo, cut.Count } }));

            // Cargo ON the cars first, chain second: that is the exact shape a restored
            // loaded consist takes through BuildChain, the proven path. Any failure
            // from here unloads exactly what was loaded, so nothing is conjured or lost.
            var loadedCars = new List<Car>();
            foreach (var tc in cut)
            {
                var c = tc.logicCar;
                if (c == null || c.LoadedCargoAmount > 0f) continue;
                c.LoadCargo(c.capacity, cargo);
                loadedCars.Add(c);
            }
            if (loadedCars.Count < cut.Count)
            {
                foreach (var c in loadedCars) c.UnloadCargo(c.LoadedCargoAmount, c.CurrentCargoTypeInCar);
                Main.LogAlways($"[DirectHaul] preloaded: only {loadedCars.Count}/{cut.Count} cars would take {cargo}; refused and unloaded.");
                return null;
            }

            var jobId = JobUtils.NextId(producer.stationInfo.YardID, consumer.stationInfo.YardID);
            var firstTrack = cut[0].logicCar?.CurrentTrack?.ID?.FullDisplayID;
            bool ok = BuildChain(producer, consumer, cut, cargo, null, unloadMachine, jobId, wage, bonusTime,
                spawnTrackDisplay: firstTrack ?? producer.stationInfo.YardID,
                includeLoadTask: false, displayCarsOverride: null, plannedCarCount: cut.Count);
            if (!ok)
            {
                foreach (var c in loadedCars) c.UnloadCargo(c.LoadedCargoAmount, c.CurrentCargoTypeInCar);
                return null;
            }

            if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var def))
            {
                def.loadedCarloads = cut.Count;
                def.unpaidMove = unpaidMove;
                // The stock leaves the piles NOW: the cars are committed and carrying.
                Economy.EconomyState.Instance.ConsumeForHaul(
                    producer.stationInfo.YardID, cargo, cut.Count, paid: !unpaidMove);
                var job = def.LiveJob;
                if (job != null)
                {
                    // Same guards as mixed creation: a dying job dumps cargo and clears
                    // plates, and ownership registers so pool recovery never reads the
                    // consist as jobless strays.
                    job.JobAbandoned += Patches.DleWarehouseLoadAttachPatch.DumpJobCargo;
                    job.JobCompleted += Patches.DleWarehouseLoadAttachPatch.DumpPlates;
                    var jm = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
                    if (jm != null) jm.jobToJobCars[job] = new HashSet<Car>(def.carsToTransport);
                    foreach (var tc in cut) tc.UpdateJobIdOnCarPlates(jobId);
                }
                Economy.EconomyHistory.Record("haul_created", producer.stationInfo.YardID, cargo.ToString(), cut.Count, jobId);
                Dispatch.DleMpChannel.NotifyAttach(jobId,
                    def.carsToTransport.Select(c => c.ID), wage, unpaidMove, cargo.ToString(), cut.Count);
            }
            Main.Log($"[DirectHaul] preloaded {jobId}: {cut.Count} {cargo} loaded and waiting at " +
                     $"{producer.stationInfo.YardID} for {consumer.stationInfo.YardID}.");
            return jobId;
        }

        /// <summary>
        /// Mixed cargo haul (#118): several cargos, one origin, one destination, ONE
        /// booklet. The dispatcher picked exact standing cars per line, so the cars
        /// attach at creation (the pick IS the commitment) and the stock debits now:
        /// no reservation lifecycle, no carless phase. Tasks are one vanilla
        /// WarehouseTask pair per line, so the terminal lever and DVMP both treat the
        /// job as ordinary warehouse work.
        /// </summary>
        public static string TryCreateMixed(
            StationController producer,
            StationController consumer,
            List<CargoLine> lines,
            List<TrainCar> allCars,
            out string reason)
        {
            reason = null;
            if (producer == null || consumer == null || lines == null || lines.Count == 0 ||
                allCars == null || allCars.Count == 0)
            { reason = "bad mixed haul request"; return null; }

            // Rider lines (CargoType.None) carry nothing: no warehouse, no pay, no debit.
            var allCargos = lines.Where(l => l.Cargo != CargoType.None)
                .Select(l => l.Cargo).Distinct().ToList();
            if (allCargos.Count == 0) { reason = "every line is empty riders; make it a Logistics move"; return null; }
            var loadMachine = producer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(allCargos).FirstOrDefault();
            var unloadMachine = consumer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(allCargos).FirstOrDefault();
            if (loadMachine == null || unloadMachine == null)
            {
                reason = $"no single warehouse at {(loadMachine == null ? producer : consumer).stationInfo.YardID} " +
                         $"handles {string.Join(" + ", allCargos)}; split the haul";
                return null;
            }

            // Per-line pay from the line's REAL cars; the job pays the sum of its paid
            // lines. An unpaid line (relocating imported goods) contributes work, not wage.
            float distance = JobPaymentCalculator.GetDistanceBetweenStations(producer, consumer);
            float bonusTime = JobPaymentCalculator.CalculateHaulBonusTimeLimit(distance);
            var byId = allCars.Where(tc => tc.logicCar != null).ToDictionary(tc => tc.logicCar.ID, tc => tc);
            float wage = 0f;
            foreach (var line in lines)
            {
                if (line.Unpaid || line.Cargo == CargoType.None) { line.Pay = 0f; continue; }
                var liveryCounts = new Dictionary<TrainCarLivery, int>();
                foreach (var id in line.CarIds)
                    if (byId.TryGetValue(id, out var tc) && tc.carLivery != null)
                    {
                        liveryCounts.TryGetValue(tc.carLivery, out var n);
                        liveryCounts[tc.carLivery] = n + 1;
                    }
                line.Pay = JobPaymentCalculator.CalculateJobPayment(
                    JobType.Transport, distance,
                    new PaymentCalculationData(liveryCounts,
                        new Dictionary<CargoType, int> { { line.Cargo, line.CarIds.Count } }));
                wage += line.Pay;
            }

            var jobId = JobUtils.NextId(producer.stationInfo.YardID, consumer.stationInfo.YardID);
            var firstTrack = allCars[0].logicCar?.CurrentTrack?.ID?.FullDisplayID;
            bool ok = BuildChain(producer, consumer, allCars, lines[0].Cargo,
                loadMachine, unloadMachine, jobId, wage, bonusTime,
                spawnTrackDisplay: firstTrack ?? producer.stationInfo.YardID,
                includeLoadTask: true, displayCarsOverride: null,
                plannedCarCount: allCars.Count, manifest: lines);
            if (!ok) { reason = "job creation failed; see game log"; return null; }

            // The stock leaves the piles NOW, per line: the cars are committed. Cleanup
            // guards mirror CommitAttach so a dying job dumps cargo and clears plates.
            if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var def))
            {
                foreach (var line in lines)
                    if (line.Cargo != CargoType.None)
                        Economy.EconomyState.Instance.ConsumeForHaul(
                            producer.stationInfo.YardID, line.Cargo, line.CarIds.Count, paid: !line.Unpaid);
                def.unpaidMove = lines.All(l => l.Unpaid);
                var job = def.LiveJob;
                if (job != null)
                {
                    job.JobAbandoned += Patches.DleWarehouseLoadAttachPatch.DumpJobCargo;
                    job.JobCompleted += Patches.DleWarehouseLoadAttachPatch.DumpPlates;
                    // The cars are on the job from birth: register the ownership the same
                    // way CommitAttach does, or the pool recovery reads them as jobless
                    // strays and conscripts a live consist.
                    var jm = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
                    if (jm != null) jm.jobToJobCars[job] = new HashSet<Car>(def.carsToTransport);
                    foreach (var tc in allCars) tc.UpdateJobIdOnCarPlates(jobId);
                }
                foreach (var line in lines)
                    if (line.Cargo != CargoType.None)
                        Economy.EconomyHistory.Record("haul_created", producer.stationInfo.YardID,
                            line.Cargo.ToString(), line.CarIds.Count, jobId);
                Dispatch.DleMpChannel.NotifyAttach(jobId,
                    def.carsToTransport.Select(c => c.ID), wage, def.unpaidMove,
                    lines.Count > 1 ? "Mixed freight" : lines[0].Cargo.ToString(), allCars.Count);
            }
            Main.LogAlways($"[DirectHaul] mixed {jobId}: {string.Join(" + ", lines.Select(l => $"{l.CarIds.Count} {l.Cargo}{(l.Unpaid ? " (unpaid)" : "")}"))} " +
                           $"{producer.stationInfo.YardID} -> {consumer.stationInfo.YardID}, ${wage:0}.");
            return jobId;
        }

        /// <summary>
        /// Logistics run booklet: a real zero-pay vanilla EmptyHaul job over idle pool
        /// empties at the origin, so the run is paperwork a crew can hold and validate.
        /// Vanilla type on purpose: the game's own booklet code renders it (host AND
        /// modless DVMP clients), the vanilla save persists it, and DVMP syncs it natively.
        /// Basic license (coordination work, not licensed haulage), wage 0 by definition.
        /// Cars come from ONE track (the one holding the most suitable idle empties) so
        /// the booklet points at a real cut. Returns the job id, or null with a reason.
        /// </summary>
        public static string TryCreateLogiRun(
            StationController from,
            StationController to,
            CargoType? forCargo,
            int wanted,
            out string reason,
            out int boundCars,
            int minCars = 1)
        {
            reason = null;
            boundCars = 0;
            if (from == null || to == null || wanted <= 0) { reason = "bad request"; return null; }

            List<DV.ThingTypes.TrainCarType_v2> loadableTypes = null;
            if (forCargo.HasValue &&
                DV.Globals.G.Types.CargoType_to_v2.TryGetValue(forCargo.Value, out var v2) &&
                DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var lt))
                loadableTypes = lt.ToList();

            var idle = Data.DleCarPool.CollectIdleEmpties(from, loadableTypes, int.MaxValue);
            if (idle.Count == 0)
            {
                reason = $"no idle suitable empties at {from.stationInfo.YardID}; posted as a coordination note only";
                return null;
            }

            // One cut, one track: the track holding the most suitable empties.
            var cut = idle
                .Where(tc => tc.logicCar?.CurrentTrack != null)
                .GroupBy(tc => tc.logicCar.CurrentTrack)
                .OrderByDescending(g => g.Count())
                .First()
                .Take(wanted)
                .ToList();
            // A caller with a floor (the director's return runs) must not burn its
            // attempt on a sub-minimum cut; a yard-wide count can hide one-car tracks.
            if (cut.Count < minCars)
            {
                reason = $"best cut at {from.stationInfo.YardID} is {cut.Count} car(s), below the minimum {minCars}";
                return null;
            }
            var startTrack = cut[0].logicCar.CurrentTrack;

            var destTrack = BestBerth(to, cut, out reason);
            if (destTrack == null) return null;

            var logicCars = TrainCar.ExtractLogicCars(cut);
            if (logicCars == null || logicCars.Count == 0) { reason = "car extraction failed"; return null; }

            EmptyHaulJobProceduralGenerator.CalculateBonusTimeLimitAndWage(
                from, to, cut.Select(tc => tc.carLivery).ToList(), out var bonusTime, out _);

            var jcc = EmptyHaulJobProceduralGenerator.GenerateEmptyHaulChainController(
                from, to, startTrack, logicCars, destTrack, bonusTime,
                0f, JobLicenses.Basic);
            if (jcc == null) { reason = "the game refused to build the empty haul"; return null; }
            try
            {
                jcc.FinalizeSetupAndGenerateFirstJob(false);
            }
            catch (System.Exception ex)
            {
                Main.LogAlways($"[Logistics] booklet build failed ({ex.GetType().Name}): {ex.Message}");
                try { jcc.DestroyChain(); } catch { }
                reason = "booklet build failed; see game log";
                return null;
            }
            // No AddJobChainController here: FinalizeSetupAndGenerateFirstJob fires
            // OnJobGenerated, which registers the chain with the station derived from the
            // job definition. Registering again would put the same chain in the station
            // list twice, and this chain serialises normally, so the save would carry two
            // copies and reload would rebuild two chains over the same cars.

            boundCars = cut.Count;
            var jobId = jcc.currentJobInChain?.ID;
            Main.LogAlways($"[Logistics] {jobId}: zero-pay run, {cut.Count} car(s) " +
                           $"{from.stationInfo.YardID} -> {to.stationInfo.YardID}" +
                           (forCargo.HasValue ? $" for {forCargo}" : "") + ".");
            return jobId;
        }

        /// <summary>
        /// Logi move from the Job maker (#118): the dispatcher picked EXACT cars, so no
        /// idle-empties search; a zero-pay vanilla EmptyHaul is built over that cut to
        /// any station. Auto-taken by the caller; the director's logistics sweep closes
        /// it when the transport task completes at the destination track.
        /// </summary>
        public static string TryCreateLogiMove(
            StationController from,
            StationController to,
            List<TrainCar> cut,
            out string reason)
        {
            reason = null;
            if (from == null || to == null || cut == null || cut.Count == 0)
            { reason = "bad logi request"; return null; }

            var startTrack = cut[0].logicCar?.CurrentTrack;
            if (startTrack == null) { reason = $"{cut[0].ID} is not standing on a track"; return null; }

            var destTrack = BestBerth(to, cut, out reason);
            if (destTrack == null) return null;

            var logicCars = TrainCar.ExtractLogicCars(cut);
            if (logicCars == null || logicCars.Count == 0) { reason = "car extraction failed"; return null; }

            EmptyHaulJobProceduralGenerator.CalculateBonusTimeLimitAndWage(
                from, to, cut.Select(tc => tc.carLivery).ToList(), out var bonusTime, out _);

            var jcc = EmptyHaulJobProceduralGenerator.GenerateEmptyHaulChainController(
                from, to, startTrack, logicCars, destTrack, bonusTime,
                0f, JobLicenses.Basic);
            if (jcc == null) { reason = "the game refused to build the empty haul"; return null; }
            try
            {
                jcc.FinalizeSetupAndGenerateFirstJob(false);
            }
            catch (System.Exception ex)
            {
                Main.LogAlways($"[Logistics] move build failed ({ex.GetType().Name}): {ex.Message}");
                try { jcc.DestroyChain(); } catch { }
                reason = "move build failed; see game log";
                return null;
            }

            var jobId = jcc.currentJobInChain?.ID;
            Main.LogAlways($"[Logistics] {jobId}: dispatcher move, {cut.Count} car(s) " +
                           $"{from.stationInfo.YardID} -> {to.stationInfo.YardID} " +
                           $"(closes on arrival at {destTrack.ID?.FullDisplayID}).");
            return jobId;
        }

        /// <summary>
        /// Where a run's cars stand at the destination: the storage track with the most
        /// free length that fits the whole cut. "Longest track" used to win blind, and
        /// solid-block packing fills producers' longest tracks first, so a run could be
        /// sent onto a track already holding a full block, where its transport task can
        /// never complete and the cars stay bound. Tracks holding stored (dormant) cuts
        /// are never a berth: parking on them blocks those cuts from ever waking.
        /// Null with a reason when nothing fits; refusing beats unfinishable paper.
        /// </summary>
        private static DV.Logic.Job.Track BestBerth(StationController to, List<TrainCar> cut, out string reason)
        {
            reason = null;
            var tracks = to.logicStation?.yard?.StorageTracks;
            if (tracks == null || tracks.Count == 0)
            {
                reason = $"{to.stationInfo.YardID} has no storage track";
                return null;
            }
            float need = CarSpawner.Instance.GetTotalCarLiveriesLength(
                cut.Select(tc => tc.carLivery).ToList(), true);
            DV.Logic.Job.Track best = null;
            double bestFree = 0;
            foreach (var t in tracks)
            {
                if (t == null || Data.DleCarPool.Instance.DormantOnTrack(t)) continue;
                double free = t.length - t.OccupiedLength;
                if (free < need + 10.0) continue;
                if (best == null || free > bestFree) { best = t; bestFree = free; }
            }
            if (best == null)
                reason = $"no storage track at {to.stationInfo.YardID} has room for {cut.Count} car(s) ({need:0} m)";
            return best;
        }

        /// <summary>
        /// Restore a saved MIXED haul over its surviving cars. Mirrors TryRebuild's
        /// rules: the load step returns only when nothing was loaded yet, and the job
        /// re-registers car ownership the way creation did.
        /// </summary>
        public static bool TryRebuildMixed(
            StationController producer,
            StationController consumer,
            List<CargoLine> lines,
            List<TrainCar> cars,
            string jobId,
            float wage,
            float bonusTime,
            string spawnTrackDisplay)
        {
            var allCargos = lines.Select(l => l.Cargo).Distinct().ToList();
            var loadMachine = producer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(allCargos).FirstOrDefault();
            var unloadMachine = consumer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(allCargos).FirstOrDefault();
            // Parity with TryRebuild's empties fallback (#128): only when EVERY line is
            // an empty container; a lookup miss on real cargo still means the recipe or
            // overlay changed and the drop below is the correct answer.
            if (allCargos.Count > 0 && allCargos.All(Economy.CargoCategories.IsEmptyContainer))
            {
                if (loadMachine == null)
                    loadMachine = producer.logicStation.yard.WarehouseMachines.FirstOrDefault();
                if (unloadMachine == null)
                    unloadMachine = consumer.logicStation.yard.WarehouseMachines.FirstOrDefault();
            }
            if (unloadMachine == null)
            {
                Main.LogAlways($"[DirectHaul] rebuild {jobId}: {consumer?.stationInfo?.YardID} no longer unloads the manifest; the saved haul is dropped.");
                return false;
            }

            int loadedCars = cars.Count(c => c.logicCar != null && c.logicCar.LoadedCargoAmount > 0f);
            bool stillNeedsLoad = loadedCars == 0;

            bool ok = BuildChain(producer, consumer, cars, lines[0].Cargo, loadMachine, unloadMachine,
                jobId, wage, bonusTime, spawnTrackDisplay, stillNeedsLoad, null, cars.Count, lines);
            if (ok && StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var rebuilt))
            {
                rebuilt.loadedCarloads = loadedCars;
                var job = rebuilt.LiveJob;
                if (job != null)
                {
                    job.JobAbandoned += Patches.DleWarehouseLoadAttachPatch.DumpJobCargo;
                    job.JobCompleted += Patches.DleWarehouseLoadAttachPatch.DumpPlates;
                    var jm = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
                    if (jm != null) jm.jobToJobCars[job] = new HashSet<Car>(rebuilt.carsToTransport);
                }
                Main.Log($"[DirectHaul] rebuilt mixed {jobId} over {cars.Count} car(s), {lines.Count} cargo line(s).");
            }
            return ok;
        }

        /// <summary>
        /// Rebuild a saved job over cars that already exist in the world (save restore).
        /// The cars keep whatever cargo the vanilla save gave them.
        /// </summary>
        public static bool TryRebuild(
            StationController producer,
            StationController consumer,
            List<TrainCar> cars,
            CargoType cargo,
            string jobId,
            float wage,
            float bonusTime,
            string spawnTrackDisplay,
            bool includeLoadTask = false,
            int plannedCars = 0)
        {
            var cargoList = new List<CargoType> { cargo };
            var loadMachine = producer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(cargoList).FirstOrDefault();
            var unloadMachine = consumer.logicStation.yard
                .GetWarehouseMachinesThatSupportCargoTypes(cargoList).FirstOrDefault();
            // Same empties fallback as creation (#128): no machine ever lists Empty*
            // cargo, so without this every saved empties haul died on reload with a
            // misleading "no longer unloads" line.
            if (Economy.CargoCategories.IsEmptyContainer(cargo))
            {
                if (loadMachine == null)
                    loadMachine = producer.logicStation.yard.WarehouseMachines.FirstOrDefault();
                if (unloadMachine == null)
                    unloadMachine = consumer.logicStation.yard.WarehouseMachines.FirstOrDefault();
            }
            if (unloadMachine == null)
            {
                Main.LogAlways($"[DirectHaul] rebuild {jobId}: {consumer?.stationInfo?.YardID} no longer unloads {cargo} (recipe/overlay change?); the saved haul is dropped.");
                return false;
            }

            List<Car_data> displayOverride = null;
            if (includeLoadTask && cars.Count == 0 && plannedCars > 0 &&
                DV.Globals.G.Types.CargoType_to_v2.TryGetValue(cargo, out var v2) &&
                DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes) &&
                carTypes.Count > 0)
            {
                var usableTypes = carTypes.Where(t => t.liveries != null && t.liveries.Count > 0).ToList();
                displayOverride = new List<Car_data>();
                for (int i = 0; usableTypes.Count > 0 && i < plannedCars; i++)
                {
                    var shownType = usableTypes[i % usableTypes.Count];
                    displayOverride.Add(new Car_data("?",
                        shownType.liveries[i % shownType.liveries.Count], false, false, 0f, 0f, 0f));
                }
            }

            // A restored consist that already carries cargo has finished its load step:
            // rebuilding it WITH a load task re-checked that task into the origin machine
            // on re-take, where nothing could ever complete or remove it, so the job was
            // permanently un-turn-in-able.
            int loadedCars = cars.Count(c => c.logicCar != null && c.logicCar.LoadedCargoAmount > 0f);
            bool stillNeedsLoad = includeLoadTask && loadedCars == 0;

            bool ok = BuildChain(producer, consumer, cars, cargo, loadMachine, unloadMachine,
                jobId, wage, bonusTime, spawnTrackDisplay, stillNeedsLoad, displayOverride, plannedCars);
            if (ok)
            {
                if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var rebuilt))
                {
                    rebuilt.loadedCarloads = loadedCars;
                    // An attached consist re-registers its guards and ownership on the
                    // NEW job instance (the mixed restore always did; single-cargo lost
                    // them on reload): a dying job must dump cargo and clear plates, and
                    // pool recovery must never read a job's cars as jobless strays.
                    if (cars.Count > 0 && rebuilt.LiveJob != null)
                    {
                        rebuilt.LiveJob.JobAbandoned += Patches.DleWarehouseLoadAttachPatch.DumpJobCargo;
                        rebuilt.LiveJob.JobCompleted += Patches.DleWarehouseLoadAttachPatch.DumpPlates;
                        var jm = DV.Utils.SingletonBehaviour<JobsManager>.Instance;
                        if (jm != null) jm.jobToJobCars[rebuilt.LiveJob] = new HashSet<Car>(rebuilt.carsToTransport);
                        // Plates too: DLE jobs are filtered out of the vanilla save, so
                        // nothing else re-stamps them, and a consist with blank plates
                        // is unfindable in a full yard.
                        foreach (var tc in cars) tc.UpdateJobIdOnCarPlates(jobId);
                    }
                }
                Main.Log($"[DirectHaul] rebuilt {jobId} over {cars.Count} existing car(s)" +
                         (stillNeedsLoad && cars.Count == 0 ? " (carless, awaiting empties)" : "") +
                         (loadedCars > 0 ? $" ({loadedCars} loaded; load step done)" : "") + ".");
            }
            return ok;
        }

        private static bool BuildChain(
            StationController producer,
            StationController consumer,
            List<TrainCar> cars,
            CargoType cargo,
            WarehouseMachine loadMachine,
            WarehouseMachine unloadMachine,
            string jobId,
            float wage,
            float bonusTime,
            string spawnTrackDisplay,
            bool includeLoadTask = false,
            List<Car_data> displayCarsOverride = null,
            int plannedCarCount = 0,
            List<CargoLine> manifest = null)
        {
            // ExtractLogicCars returns NULL for an empty list (and warns "Passed null or
            // empty list of trainCars"), so a carless job must not go through it: the NRE
            // here killed every Company Haul at birth, which is why no carless booklet or
            // warehouse attach was ever seen live.
            var logicCars = cars != null && cars.Count > 0
                ? TrainCar.ExtractLogicCars(cars)
                : new List<Car>();
            if (logicCars == null)
            {
                Main.LogAlways($"[DirectHaul] {jobId}: could not extract logic cars; job not created.");
                return false;
            }
            int licenseCarCount = logicCars.Count > 0 ? logicCars.Count : plannedCarCount;
            var chainData = new StationsChainData(
                producer.stationInfo.YardID, consumer.stationInfo.YardID);
            // Rider lines carry CargoType.None, which the license manager cannot look
            // up (it NRE'd the whole create): licenses come from the REAL cargos only.
            var licenseCargos = manifest != null && manifest.Count > 0
                ? manifest.Select(l => l.Cargo).Where(c => c != CargoType.None).Distinct().ToList()
                : new List<CargoType> { cargo };
            if (licenseCargos.Count == 0) licenseCargos.Add(cargo);
            var requiredLicenses =
                JobLicenseType_v2.ListToFlags(LicenseManager.Instance.GetRequiredLicensesForCargoTypes(licenseCargos))
                | (LicenseManager.Instance.GetRequiredLicenseForNumberOfTransportedCars(licenseCarCount)?.v1 ?? JobLicenses.Basic);

            var go = new GameObject(
                $"ChainJob[Company Haul]: {chainData.chainOriginYardId} - {chainData.chainDestinationYardId}");
            go.transform.SetParent(producer.transform);

            var def = go.AddComponent<StaticDirectHaulJobDefinition>();
            def.carsToTransport   = logicCars;
            def.cargoAmountPerCar = logicCars.Select(c => c.capacity).ToList();
            def.loadMachine       = loadMachine;
            def.unloadMachine     = unloadMachine;
            def.transportedCargo  = cargo;
            def.includeLoadTask   = includeLoadTask;
            def.plannedCarCount   = plannedCarCount > 0 ? plannedCarCount : logicCars.Count;
            // A carless job with no override used to get an EMPTY display list here
            // (the dispatcher-created carless path), so its booklet showed nothing to
            // bring and zero stats (#219): synthesize the planned consist instead.
            def.displayCars       = displayCarsOverride
                ?? (logicCars.Count > 0
                    ? logicCars.Select(c => new Car_data(c, false)).ToList()
                    : SyntheticDisplayCars(cargo, plannedCarCount));
            def.spawnTrackDisplay = spawnTrackDisplay;
            def.deliveryPayment   = wage;
            def.manifest          = manifest;
            def.ForceJobId(jobId);
            // The booklet is faux: the vanilla job pays 0, and deliveryPayment is awarded on
            // the delivery unload instead (gated, so load and storage-unload never pay).
            def.PopulateBaseJobDefinition(producer.logicStation, bonusTime, 0f, chainData, requiredLicenses);

            var jcc = new JobChainController(go);
            jcc.carsForJobChain = logicCars;
            jcc.AddJobDefinitionToChain(def);
            try
            {
                jcc.FinalizeSetupAndGenerateFirstJob(false);
            }
            catch (System.Exception ex)
            {
                Main.LogAlways($"[DirectHaul] generation failed: {ex.GetType().Name}: {ex.Message}");
                try { jcc.DestroyChain(); } catch { }
                Object.Destroy(go);
                return false;
            }

            // No AddJobChainController here: OnJobGenerated already registered this chain
            // during FinalizeSetupAndGenerateFirstJob. A second registration doubled every
            // DLE chain in the station list, which is what made the save scrubber report
            // twice the live haul count.
            return true;
        }
    }
}
