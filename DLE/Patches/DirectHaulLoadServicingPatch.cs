using DLE.Economy;
using DLE.Jobs;
using DV.Logic.Job;
using DV.ServicePenalty;
using DV.ThingTypes;
using DV.ThingTypes.TransitionHelpers;
using DV.Utils;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;

namespace DLE.Patches
{
    /// <summary>
    /// Finite/persistence mode: warehouse servicing for carless Direct Hauls, adapted from
    /// Chump_the_Lump's SelfShunter (used with permission) but SCOPED to DLE jobs so vanilla
    /// warehouse behavior is untouched. When a player brings suitable empty cars to the
    /// producer warehouse and starts the load sequence, the cars are attached to the oldest
    /// waiting DLE job, debt is registered, plates update, and the producer stockpile is
    /// debited (stock leaves the ledger the moment it is committed to cars).
    /// </summary>
    [HarmonyPatch(typeof(WarehouseTask), nameof(WarehouseTask.UpdateTaskState))]
    public static class DleWarehouseTaskStatePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(WarehouseTask __instance, ref TaskState __result)
        {
            // Only DLE jobs; everything else keeps vanilla task logic.
            var jobId = __instance.Job?.ID;
            if (jobId == null || !JobUtils.ManagedJobIds.Contains(jobId)) return true;

            __instance.readyForMachine = true;

            var machineTasks = __instance.warehouseMachine?.currentTasks;
            SetState(__instance, machineTasks != null && machineTasks.Contains(__instance)
                ? TaskState.InProgress
                : TaskState.Done);

            __result = __instance.state;
            return false;
        }

        private static void SetState(WarehouseTask task, TaskState newState)
        {
            if (task.state == newState) return;
            task.taskFinishTime = newState == TaskState.Done
                ? SingletonBehaviour<JobsManager>.Instance.Time
                : 0f;
            task.state = newState;
        }
    }

    /// <summary>
    /// Tally cargo the warehouse machine actually loads into a Company Haul's cars.
    /// Turn-in pays against this tally: without it, an attached-but-never-loaded cut
    /// delivered empty was indistinguishable from a properly unloaded one and minted
    /// phantom stock and pay. Staff loads tally themselves; this covers the machine.
    /// </summary>
    [HarmonyPatch(typeof(WarehouseMachine), nameof(WarehouseMachine.LoadOneCarOfTask))]
    public static class DleLoadTallyPatch
    {
        [HarmonyPostfix]
        public static void Postfix(WarehouseTask task, Car __result)
        {
            if (__result == null) return;
            // Client-installed DLE: the tally feeds the host's payout math; a client's
            // local warehouse events must not touch it (jobDefinitions is host state).
            if (!Main.IsHostOrSingleplayer()) return;
            var jobId = task?.Job?.ID;
            if (jobId == null) return;
            // Guard the whole body: this postfix fires for EVERY warehouse load in the
            // game, so a vanilla (non-DLE) job leaves def null and the tally lines below
            // would throw an NRE out of the postfix and stall the load. Braces matter here.
            if (StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobId, out var def))
            {
                def.loadedCarloads = Math.Min(def.carsToTransport?.Count ?? int.MaxValue, def.loadedCarloads + 1);
                // Mixed haul: the task knows which line it is loading; that line's tally
                // is what turn-in pays and credits per cargo.
                if (def.manifest != null)
                {
                    var line = def.manifest.FirstOrDefault(l => l.Cargo == task.cargoType);
                    if (line != null) line.Loaded = Math.Min(line.CarIds?.Count ?? int.MaxValue, line.Loaded + 1);
                }
                // One event when the terminal finishes the last car; staff loads record
                // their own event in the servicing wrap-up.
                if (def.loadedCarloads == (def.carsToTransport?.Count ?? -1))
                    Economy.EconomyHistory.Record("loaded", def.chainData?.chainOriginYardId,
                        def.transportedCargo.ToString(), def.loadedCarloads, def.LiveJob?.ID);
            }
        }
    }

    [HarmonyPatch(typeof(JobDebtController), nameof(JobDebtController.RegisterGeneratedJob))]
    public static class DleDebtRegistrationGuardPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Job job, List<Car> cars)
        {
            // A carless DLE job has nothing to insure yet; debt registers at attach time.
            if (job?.ID != null && JobUtils.ManagedJobIds.Contains(job.ID))
                return cars != null && cars.Count > 0;
            return true;
        }
    }

    [HarmonyPatch(typeof(WarehouseMachineController), "StartLoadSequence")]
    public static class DleWarehouseLoadAttachPatch
    {
        [HarmonyPrefix]
        public static void Prefix(WarehouseMachineController __instance)
        {
            // Client-installed DLE (booklet rendering support): attaching cars, debiting
            // stock and registering debt are host-authoritative; a client pulling the
            // warehouse lever must go through the host's synced machinery, not run its own.
            if (!Main.IsHostOrSingleplayer()) return;
            try
            {
                AttachEmptiesToWaitingJobs(__instance);
            }
            catch (Exception ex)
            {
                Main.LogAlways($"[LoadServicing] attach failed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private static void AttachEmptiesToWaitingJobs(WarehouseMachineController controller)
        {
            var machine = controller.warehouseMachine;
            if (machine == null) return;

            foreach (var jobData in machine.GetCurrentLoadUnloadData(WarehouseTaskType.Loading))
            {
                if (jobData.tasksAvailableToProcess.Count == 0) continue;
                var task = jobData.tasksAvailableToProcess[0];
                if (task.cars.Count != 0) continue; // already has cars
                if (!StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(jobData.id, out var def)) continue;

                int wanted = def.plannedCarCount > 0 ? def.plannedCarCount : def.displayCars?.Count ?? 0;
                if (wanted <= 0) continue;

                if (!DV.Globals.G.Types.CargoType_to_v2.TryGetValue(task.cargoType, out var v2)) continue;
                if (!DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var loadable)) continue;

                // Suitable = on the warehouse track, right car family, jobless and empty.
                // Dispatcher-reserved cars are taken first, then anything else suitable.
                var jobsManager = SingletonBehaviour<JobsManager>.Instance;

                // Cars another live job has reserved are off-limits here, so this job never
                // grabs the cut a dispatcher set aside for a different haul.
                var reservedElsewhere = new HashSet<string>(StringComparer.Ordinal);
                foreach (var other in StaticDirectHaulJobDefinition.jobDefinitions)
                    if (other.Key != jobData.id && other.Value?.reservedCarIds != null)
                        foreach (var rid in other.Value.reservedCarIds)
                            reservedElsewhere.Add(rid);

                var candidates = new List<Car>();
                foreach (var car in machine.WarehouseTrack.GetCarsFullyOnTrack())
                {
                    if (!loadable.Contains(car.carType.parentType)) continue;
                    if (jobsManager.GetJobOfCar(car) != null) continue;
                    if (car.LoadedCargoAmount != 0) continue;
                    if (reservedElsewhere.Contains(car.ID)) continue; // reserved for another job
                    candidates.Add(car);
                }
                var reserved = def.reservedCarIds;
                if (reserved != null && reserved.Count > 0)
                    candidates.Sort((a, b) => reserved.Contains(b.ID).CompareTo(reserved.Contains(a.ID)));
                var valid = candidates.Count > wanted ? candidates.GetRange(0, wanted) : candidates;
                if (valid.Count != wanted) continue; // bring the full cut before it attaches

                CommitAttach(def, task.Job, valid);

                Main.Log($"[LoadServicing] {jobData.id}: attached {valid.Count} car(s), loading {task.cargoType}. " +
                         $"{def.chainData.chainOriginYardId} stock debited.");
            }
        }

        /// <summary>
        /// Attach a chosen set of cars to a Direct Haul: fill its warehouse tasks, debit
        /// the reserved supply THE MOMENT the cars commit (nothing may stand between the
        /// attach and the debit), wire the cleanup guards, then best-effort bookkeeping.
        /// Shared by the player-triggered warehouse attach and dispatch servicing.
        /// </summary>
        internal static void CommitAttach(StaticDirectHaulJobDefinition def, Job job, List<Car> valid)
        {
            // Backstop for takes that bypass the gated paths: a still-soft hold must
            // harden before cars commit, or the debit below could draw supply that was
            // already promised away and mint cargo out of thin air.
            if (!EconomyState.Instance.HardenReservation(job.ID))
            {
                Main.LogAlways($"[LoadServicing] {job.ID}: attach refused, supply is gone (stale paper); expiring the job.");
                try { job.ExpireJob(); } catch { }
                return;
            }

            var jobsManager = SingletonBehaviour<JobsManager>.Instance;
            foreach (var t in job.tasks)
            {
                if (!(t is WarehouseTask wt)) continue;
                wt.cars.Clear();
                float totalCapacity = 0f;
                foreach (var car in valid)
                {
                    MakeJobEligible(car);
                    wt.cars.Add(car);
                    totalCapacity += car.capacity;
                    car.TrainCar().UpdateJobIdOnCarPlates(wt.Job.ID);
                }
                // cargoAmount is public but readonly; set it the way SelfShunter does.
                Traverse.Create(wt).Field(nameof(WarehouseTask.cargoAmount)).SetValue(totalCapacity);
            }

            def.carsToTransport = new List<Car>(valid);
            def.cargoAmountPerCar = valid.Select(c => c.capacity).ToList();
            jobsManager.jobToJobCars[job] = new HashSet<Car>(valid);

            // The economics commit the moment the cars do: the promised supply leaves the
            // stockpile NOW: nothing below this line may abort the debit, or the machine
            // loads the cargo without ever charging the yard.
            EconomyState.Instance.ConsumeReservation(job.ID,
                def.chainData.chainOriginYardId, def.transportedCargo, valid.Count);

            // Cleanup guards: if the job is abandoned, never-loaded supply returns and
            // cargo aboard is dumped.
            job.JobAbandoned += SettleAbandoned;
            job.JobCompleted += DumpPlates;

            // DVMP never re-sends a job's cars after creation, so DLE clients learn the
            // attached consist (plates, booklet cars) through DLE's own channel.
            Dispatch.DleMpChannel.NotifyAttach(job.ID, valid.Select(c => c.ID),
                def.deliveryPayment, def.unpaidMove, def.transportedCargo.ToString(), def.plannedCarCount);

            // Insurance debt is bookkeeping, not economics: register it only if something
            // (job restore, a future game path) has not already, and never let it break
            // the attach.
            try
            {
                if (JobDebtController.Instance.GetExistingJobDebtForJob(job) == null)
                    JobDebtController.Instance.RegisterGeneratedJob(job, valid);
                JobDebtController.Instance.OnJobTaken(job, false);
            }
            catch (Exception ex)
            {
                Main.LogAlways($"[LoadServicing] {job.ID}: debt registration failed ({ex.GetType().Name}: {ex.Message}); attach continues.");
            }

            // Booklets already in someone's hand redraw with the real consist.
            RefreshInHandBooklets(job);
        }

        private static void MakeJobEligible(Car car)
        {
            if (!car.playerSpawnedCar) return;
            // Both flags are readonly; set them the way SelfShunter does.
            Traverse.Create(car).Field(nameof(Car.playerSpawnedCar)).SetValue(false);
            var tc = car.TrainCar();
            if (tc != null)
            {
                Traverse.Create(tc).Field("playerSpawnedCar").SetValue(false);
                tc.GetComponent<CarDebtController>()?.SetDebtTracker(tc.CarDamage, tc.CargoDamage);
            }
        }

        /// <summary>
        /// Redraw any printed booklet for this job in place: render a fresh hidden booklet
        /// from the updated Job_data and swap its page textures and materials into the one
        /// the player holds (SelfShunter's technique, used with permission). Failure just
        /// leaves the old pages; a re-printed booklet is always correct anyway.
        /// </summary>
        private static void RefreshInHandBooklets(Job job)
        {
            try
            {
                foreach (var book in JobBooklet.allExistingJobBooklets.ToArray())
                {
                    if (book.job != job) continue;

                    var pb = book.GetComponent<PageBook>();
                    if (pb == null) continue;

                    var tempBook = DV.Booklets.BookletCreator_Job.Create(
                        new DV.Booklets.Job_data(job),
                        book.transform.position, book.transform.rotation).gameObject;
                    var tempPb = tempBook.GetComponent<PageBook>();
                    if (tempPb == null)
                    {
                        // No page book to swap from; drop the temp so it does not leak.
                        UnityEngine.Object.Destroy(tempBook);
                        continue;
                    }

                    tempPb.PageBookGenerated += () =>
                    {
                        try
                        {
                            pb.pageTextures = tempPb.pageTextures;
                            for (int i = 0; i < tempPb.pages.Count && i < pb.pages.Count; i++)
                            {
                                UnityEngine.Object.Destroy(pb.pages[i].renderer.material);
                                UnityEngine.Object.Destroy(pb.pages[i].pageMaterial);
                                pb.pages[i].renderer.material = tempPb.pages[i].renderer.material;
                                pb.pages[i].pageMaterial = tempPb.pages[i].pageMaterial;
                                tempPb.pages[i].renderer.material = null;
                                tempPb.pages[i].pageMaterial = null;
                            }

                            var texturesField = AccessTools.Field(
                                typeof(DV.Booklets.Rendered.RenderedTexturesBooklet), "textures");
                            var tempRendered = tempBook.GetComponent<DV.Booklets.Rendered.RenderedTexturesBooklet>();
                            var liveRendered = book.GetComponent<DV.Booklets.Rendered.RenderedTexturesBooklet>();
                            if (texturesField != null && tempRendered != null && liveRendered != null)
                            {
                                var fresh = texturesField.GetValue(tempRendered);
                                var stale = texturesField.GetValue(liveRendered);
                                texturesField.SetValue(liveRendered, fresh);
                                texturesField.SetValue(tempRendered, stale);
                            }

                            UnityEngine.Object.Destroy(pb.coverMaterial);
                            pb.coverMaterial = tempPb.coverMaterial;
                            tempPb.coverMaterial = null;
                        }
                        catch (Exception ex)
                        {
                            Main.LogAlways($"[LoadServicing] booklet redraw swap failed: {ex.Message}");
                        }
                        UnityEngine.Object.Destroy(tempBook);
                    };
                    Main.Log($"[LoadServicing] {job.ID}: in-hand booklet redrawn.");
                }
            }
            catch (Exception ex)
            {
                Main.LogAlways($"[LoadServicing] booklet redraw failed: {ex.Message}");
            }
        }

        // Internal (not private): mixed hauls attach at creation and wire these same
        // guards from the generator. The definition's car list is the authority when it
        // exists (rider lines carry cars that appear in NO task); the task walk is the
        // fallback for a job whose definition already unregistered.
        private static IEnumerable<Car> AllJobCars(Job job)
        {
            if (job?.ID != null &&
                StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var def) &&
                def.carsToTransport != null && def.carsToTransport.Count > 0)
                return def.carsToTransport;
            var seen = new HashSet<Car>();
            foreach (var wt in job.tasks.OfType<WarehouseTask>())
                foreach (var c in wt.cars)
                    seen.Add(c);
            return seen;
        }

        /// <summary>
        /// Abandon guard for a haul with cars attached. The attach (or a mixed haul's
        /// creation) charged the origin for every car up front, so carloads that never
        /// loaded were only a debit on paper: they return to the origin pile, the rule
        /// any cancel before loading follows. Cargo that did load is dumped and lost, as
        /// before. The count runs before the dump empties the cars.
        /// </summary>
        internal static void SettleAbandoned(Job job)
        {
            try
            {
                if (job?.ID != null && Main.IsHostOrSingleplayer() &&
                    StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var def) &&
                    !def.supplySettled)
                {
                    def.supplySettled = true;
                    ReturnNeverLoaded(def, job.ID);
                }
            }
            catch (Exception ex)
            {
                Main.LogAlways($"[LoadServicing] {job?.ID}: returning never-loaded supply failed ({ex.GetType().Name}: {ex.Message}); the cargo dump continues.");
            }
            DumpJobCargo(job);
        }

        /// <summary>
        /// Attached carloads that never loaded go back to the origin. The loaded tallies
        /// only count up (each load adds one; unloading at the destination never lowers
        /// them), so attached minus loaded is what never left the pile. The higher of
        /// the tally and the cars loaded right now is used, so cargo aboard is never
        /// counted as never loaded. Rider lines were never charged and return nothing.
        /// </summary>
        private static void ReturnNeverLoaded(StaticDirectHaulJobDefinition def, string jobId)
        {
            var origin = def.chainData?.chainOriginYardId;
            var cars = def.carsToTransport;
            if (string.IsNullOrEmpty(origin) || cars == null || cars.Count == 0) return;
            var econ = EconomyState.Instance;
            int never = 0;
            if (def.manifest != null && def.manifest.Count > 0)
            {
                foreach (var line in def.manifest)
                {
                    if (line.Cargo == CargoType.None || line.CarIds == null) continue;
                    int aboard = cars.Count(c => c != null && line.CarIds.Contains(c.ID) && c.LoadedCargoAmount > 0f);
                    int n = Math.Max(0, line.CarIds.Count - Math.Max(line.Loaded, aboard));
                    if (n == 0) continue;
                    econ.ReturnSupply(origin, line.Cargo, n, paid: !line.Unpaid);
                    never += n;
                }
            }
            else
            {
                int aboard = cars.Count(c => c != null && c.LoadedCargoAmount > 0f);
                int n = Math.Max(0, cars.Count - Math.Max(def.loadedCarloads, aboard));
                if (n > 0)
                {
                    econ.ReturnSupply(origin, def.transportedCargo, n, paid: !def.unpaidMove);
                    never = n;
                }
            }
            if (never > 0)
                Main.LogAlways($"[LoadServicing] {jobId} abandoned: {never} never-loaded carload(s) go back to {origin}.");
        }

        internal static void DumpJobCargo(Job job)
        {
            foreach (var c in AllJobCars(job))
            {
                if (c.LoadedCargoAmount > 0f) c.UnloadCargo(c.LoadedCargoAmount, c.CurrentCargoTypeInCar);
                c.TrainCar()?.UpdateJobIdOnCarPlates(string.Empty);
            }
        }

        internal static void DumpPlates(Job job)
        {
            foreach (var c in AllJobCars(job))
                c.TrainCar()?.UpdateJobIdOnCarPlates(string.Empty);
        }
    }
}
