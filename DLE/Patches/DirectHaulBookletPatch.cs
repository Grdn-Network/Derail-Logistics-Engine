using DLE.Jobs;
using DV.Booklets;
using DV.Localization;
using DV.RenderTextureSystem.BookletRender;
using DV.ThingTypes;
using DV.ThingTypes.TransitionHelpers;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace DLE.Patches
{
    /// <summary>
    /// Vanilla booklet creators switch on JobType and know nothing about
    /// ComplexTransport: they log "Unsupported format of job" and return null, which
    /// then NREs in BookletCreator every frame. These prefixes render Direct Haul jobs
    /// instead: overview front page, full booklet (cover, front, load task, unload
    /// task, validate), expired report and missing-license report.
    /// Booklet layout adapted from Chump_the_Lump's SelfShunter, used with permission.
    /// </summary>
    internal static class DirectHaulBooklet
    {
        // Player-facing job name (booklets, overview). Internal identifiers keep the
        // Direct Haul working name.
        public const string DIRECT_HAUL_NAME = "Company Haul";

        // Distinct from the vanilla job colors (haul orange, shunting yellow/green);
        // a muted violet marks Direct Haul paperwork.
        public static readonly Color DIRECT_HAUL_COLOR = new Color(0.557f, 0.369f, 0.635f, 1f);

        /// <summary>
        /// Collect the cars and cargo to draw. Prefers the live task data on the job;
        /// falls back to the snapshot the generator stored on the definition (task data
        /// can be empty before the load task runs).
        /// </summary>
        public static void GetDisplayData(Job_data job, out List<Car_data> cars,
            out List<CargoType> cargoTypePerCar, out string cargoName)
        {
            StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var def);

            // Aggregate across ALL warehouse tasks, not just the first: a mixed haul
            // carries one task pair per cargo line, each holding only its own cars, and
            // this walk works identically on a DVMP client (task data is synced state).
            AggregateWarehouseTasks(job, out var taskCars, out var taskCargoAgg);
            cars = taskCars.Count > 0
                ? taskCars
                : (def?.displayCars ?? new List<Car_data>());

            // No definition (a DVMP client: the def is host state) and no attached cars:
            // rebuild the display from DLE's own channel meta first (authoritative: the
            // host sends cargo and planned count in the job sync packet), then from the
            // dv-mp task data as a backup. Same livery pick as the host's display cars.
            if (def == null && cars.Count == 0 && job.tasksData != null)
            {
                var syncedCargo = CargoType.None;
                int plannedFromSync = 0;
                if (Dispatch.DleMpChannel.ClientJobCargo.TryGetValue(job.ID, out var chanCargo))
                    Enum.TryParse(chanCargo, out syncedCargo);
                Dispatch.DleMpChannel.ClientJobCars.TryGetValue(job.ID, out plannedFromSync);
                foreach (var task in job.tasksData)
                {
                    if (syncedCargo == CargoType.None && task.cargoTypePerCar != null)
                        foreach (var c in task.cargoTypePerCar)
                            if (c != CargoType.None) { syncedCargo = c; break; }
                    int hint = (int)task.totalCargoAmount;
                    if (plannedFromSync <= 0 && hint > 0 && hint <= 99) plannedFromSync = hint;
                }
                if (syncedCargo != CargoType.None && plannedFromSync > 0 &&
                    DV.Globals.G.Types.CargoType_to_v2.TryGetValue(syncedCargo, out var v2) &&
                    DV.Globals.G.Types.CargoToLoadableCarTypes.TryGetValue(v2, out var carTypes))
                {
                    var usable = carTypes.Where(t => t.liveries != null && t.liveries.Count > 0).ToList();
                    if (usable.Count > 0)
                    {
                        var rebuilt = new List<Car_data>();
                        for (int i = 0; i < plannedFromSync; i++)
                        {
                            var shownType = usable[i % usable.Count];
                            var livery = shownType.liveries[i % shownType.liveries.Count];
                            var (length, tare, capacity) = DLE.Jobs.DirectHaulGenerator.LiveryDisplayData(livery);
                            rebuilt.Add(new Car_data("?", livery, false, false, length, tare, capacity));
                        }
                        cars = rebuilt;
                    }
                }
                if (syncedCargo != CargoType.None && cars.Count > 0)
                {
                    cargoTypePerCar = cars.Select(_ => syncedCargo).ToList();
                    cargoName = CargoDisplayName(syncedCargo);
                    return;
                }
            }

            if (taskCargoAgg.Count == cars.Count && taskCargoAgg.Count > 0)
            {
                cargoTypePerCar = taskCargoAgg;
            }
            else if (def != null)
            {
                cargoTypePerCar = cars.Select(_ => def.transportedCargo).ToList();
            }
            else
            {
                cargoTypePerCar = new List<CargoType>();
            }

            var distinct = cargoTypePerCar.Where(c => c != CargoType.None).Distinct().ToList();
            cargoName = distinct.Count > 1 ? "Mixed freight"
                : distinct.Count == 1 ? CargoDisplayName(distinct[0])
                : string.Empty;
        }

        /// <summary>Union of the job's warehouse tasks: Loading tasks first (they name
        /// what each car WILL carry), else Unloading tasks; cars keep task order.</summary>
        private static void AggregateWarehouseTasks(Job_data job,
            out List<Car_data> cars, out List<CargoType> cargoPerCar)
        {
            cars = new List<Car_data>();
            cargoPerCar = new List<CargoType>();
            if (job.tasksData == null || job.tasksData.Length == 0) return;
            var pick = job.tasksData.Where(t =>
                t.warehouseTaskType == DV.Logic.Job.WarehouseTaskType.Loading).ToList();
            if (pick.Count == 0 || pick.All(t => t.cars == null || t.cars.Count == 0))
                pick = job.tasksData.Where(t =>
                    t.warehouseTaskType == DV.Logic.Job.WarehouseTaskType.Unloading).ToList();
            if (pick.Count == 0) pick = job.tasksData.ToList();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in pick)
            {
                if (t.cars == null) continue;
                for (int i = 0; i < t.cars.Count; i++)
                {
                    var car = t.cars[i];
                    if (car == null) continue;
                    // The same physical car can appear in several synced task entries on
                    // a DVMP client; counting it once per entry inflated the drawn
                    // consist (a 9-car haul aggregating as 27) and overflowed the task
                    // paper's fixed car slots (#209). First sighting wins, and it keeps
                    // that sighting's cargo.
                    if (!string.IsNullOrEmpty(car.ID) && car.ID != "?" && !seenIds.Add(car.ID)) continue;
                    cars.Add(car);
                    cargoPerCar.Add(t.cargoTypePerCar != null && i < t.cargoTypePerCar.Count
                        ? t.cargoTypePerCar[i] : CargoType.None);
                }
            }
        }

        private static string CargoDisplayName(CargoType cargo)
        {
            try { return LocalizationAPI.L(cargo.ToV2().localizationKeyFull); }
            catch (Exception) { return cargo.ToString(); }
        }

        /// <summary>Track label for the first task of the given warehouse type, e.g.
        /// "B3L". Type-based, never index-based: a mixed haul has several tasks per
        /// step and the load block's length varies with the manifest.</summary>
        public static string GetTrackDisplayByType(Job_data job, DV.Logic.Job.WarehouseTaskType type)
        {
            if (job.tasksData == null) return string.Empty;
            foreach (var t in job.tasksData)
                if (t.warehouseTaskType == type && t.destinationTrackID != null)
                    return t.destinationTrackID.TrackPartOnly;
            return string.Empty;
        }

        /// <summary>Display track of the first booklet car that is a real car standing
        /// in this world ("?" placeholders and cars not found are skipped); empty when
        /// none is. One registry pass per render, which happens only on print.</summary>
        private static string TrackOfFirstRealCar(List<Car_data> cars)
        {
            if (cars == null || cars.Count == 0) return string.Empty;
            var want = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cd in cars)
                if (!string.IsNullOrEmpty(cd?.ID) && cd.ID != "?") want.Add(cd.ID);
            if (want.Count == 0) return string.Empty;
            try
            {
                foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
                {
                    var c = kv.Key;
                    if (c?.ID == null || !want.Contains(c.ID)) continue;
                    var tid = c.CurrentTrack?.ID?.FullDisplayID;
                    if (!string.IsNullOrEmpty(tid)) return tid;
                }
            }
            catch { }
            return string.Empty;
        }

        /// <summary>
        /// Format the stat strings the same way the vanilla transport booklet does,
        /// using DV's own helpers in DV.Booklets.C.
        /// </summary>
        public static void GetStats(Job_data job, List<Car_data> cars, List<CargoType> cargoTypePerCar,
            out string timeLimit, out string value, out string mass, out string length)
        {
            timeLimit = job.timeLimit > 0f
                ? Mathf.FloorToInt(job.timeLimit / 60f) + " min"
                : C.NO_BONUS_TIME_LIMIT_STR;

            try
            {
                length = C.GetCarsTotalLength(cars).ToString("N2", LocalizationAPI.CC) + " m";
                mass = (C.GetCarsTotalMass(cars, cargoTypePerCar) / 1000f)
                    .ToString("N2", LocalizationAPI.CC) + " t";
                value = "$" + (C.GetTrainValue(cars, cargoTypePerCar) / 1000000f)
                    .ToString("N2", LocalizationAPI.CC) + "m";
            }
            catch (Exception ex)
            {
                // Never let a stats miscount kill the whole booklet.
                Main.Log($"[DirectHaul] Booklet stats fallback: {ex.Message}");
                length = cars.Count + " cars";
                mass = string.Empty;
                value = string.Empty;
            }
        }

        public static FrontPageTemplatePaperData BuildFrontPage(Job_data job,
            string pageNumber, string totalPages)
        {
            GetDisplayData(job, out var cars, out var cargoTypePerCar, out var cargoName);
            GetStats(job, cars, cargoTypePerCar,
                out var timeLimit, out var value, out var mass, out var length);

            // Tell the player where the loaded consist is sitting. Falls back silently when
            // the definition is not registered (e.g. on a DVMP client).
            StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var defForTrack);

            // A carless job can reach the booklet before chainOriginStationInfo/Destination
            // are populated, and rendering with them null NREs the whole booklet. Fall back
            // to resolving the station info from the definition's yard ids.
            var origin = job.chainOriginStationInfo
                ?? StationController.GetStationByYardID(defForTrack?.chainData?.chainOriginYardId)?.stationInfo;
            var destination = job.chainDestinationStationInfo
                ?? StationController.GetStationByYardID(defForTrack?.chainData?.chainDestinationYardId)?.stationInfo;
            if (origin == null || destination == null)
            {
                // Rendering on would NRE below (the exact crash this fallback exists to
                // prevent); the caller degrades to a page without the front sheet.
                Main.LogAlways($"[DirectHaul] {job.ID}: booklet station info unresolved " +
                               $"(origin null={origin == null}, dest null={destination == null}); front page skipped.");
                return null;
            }

            // A carless job waiting for its empties has no cars sitting anywhere; a
            // "Cars on track ..." line would point crews at a consist that does not exist.
            string pickup;
            bool awaitingEmpties = defForTrack != null && defForTrack.includeLoadTask &&
                                   (defForTrack.carsToTransport?.Count ?? 0) == 0;
            if (awaitingEmpties)
            {
                var loadTrack = GetTrackDisplayByType(job, DV.Logic.Job.WarehouseTaskType.Loading);
                pickup = string.IsNullOrEmpty(loadTrack)
                    ? " Bring empty cars to the loading track."
                    : $" Bring empty cars to loading track {loadTrack}.";
            }
            else
            {
                // The definition is host state, so a DVMP client (most crews, now that
                // every player runs DLE) has no spawn track to print. The cars are real
                // on every machine, though, and a director haul is one cut on one
                // track: read the track off the first real car.
                var track = defForTrack?.spawnTrackDisplay;
                if (string.IsNullOrEmpty(track)) track = TrackOfFirstRealCar(cars);
                pickup = string.IsNullOrEmpty(track) ? string.Empty : $" Cars on track {track}.";
            }

            return new FrontPageTemplatePaperData(
                DIRECT_HAUL_NAME, string.Empty, job.ID, DIRECT_HAUL_COLOR,
                $"Transport {cars.Count} loads of {cargoName}.{pickup}",
                job.requiredLicenses,
                cargoTypePerCar.Distinct().ToList(), cargoTypePerCar,
                string.Empty, string.Empty, TemplatePaperData.NOT_USED_COLOR,
                LocalizationAPI.L(origin.LocalizationKey), origin.Type, origin.StationColor,
                LocalizationAPI.L(destination.LocalizationKey), destination.Type, destination.StationColor,
                cars, length, mass, value, timeLimit,
                // The vanilla payment is zeroed (booklets are faux); the paper shows the
                // real on-delivery pay so crews can see what a haul is worth. On a DVMP
                // client the definition is host state, so the pay comes from DLE's own
                // packet channel instead.
                (defForTrack != null && defForTrack.deliveryPayment > 0f
                    ? defForTrack.deliveryPayment
                    : Dispatch.DleMpChannel.ClientJobPay.TryGetValue(job.ID, out var syncedPay) && syncedPay > 0f
                        ? syncedPay
                        : job.basePayment).ToString("N0", LocalizationAPI.CC),
                pageNumber, totalPages);
        }

        /// <summary>Localize with a fallback so a missing key cannot blank a booklet.</summary>
        public static string SafeL(string key, string fallback)
        {
            try
            {
                var s = LocalizationAPI.L(key);
                return string.IsNullOrEmpty(s) || s == key ? fallback : s;
            }
            catch { return fallback; }
        }
    }

    [HarmonyPatch(typeof(BookletCreator_JobOverview), nameof(BookletCreator_JobOverview.GetJobOverviewTemplateData))]
    internal static class DirectHaulJobOverviewPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Job_data job, ref List<TemplatePaperData> __result)
        {
            if (job == null || job.type != JobType.ComplexTransport)
                return true;

            var front = DirectHaulBooklet.BuildFrontPage(job, string.Empty, string.Empty);
            __result = new List<TemplatePaperData>
            {
                // Unresolvable station info degrades to a titled placeholder instead of
                // an NRE that kills the render.
                front ?? (TemplatePaperData)new JobExpiredTemplatePaperData(
                    DirectHaulBooklet.DIRECT_HAUL_NAME, string.Empty, job.ID,
                    DirectHaulBooklet.DIRECT_HAUL_COLOR)
            };
            return false;
        }
    }

    [HarmonyPatch(typeof(BookletCreator_Job), "GetBookletTemplateData")]
    internal static class DirectHaulJobBookletPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Job_data job, ref List<TemplatePaperData> __result)
        {
            if (job == null || job.type != JobType.ComplexTransport)
                return true;

            DirectHaulBooklet.GetDisplayData(job, out var cars, out var cargoPerCar, out _);

            StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var def);
            var origin = job.chainOriginStationInfo
                ?? StationController.GetStationByYardID(def?.chainData?.chainOriginYardId)?.stationInfo;
            var destination = job.chainDestinationStationInfo
                ?? StationController.GetStationByYardID(def?.chainData?.chainDestinationYardId)?.stationInfo;

            // A carless Company Haul carries a leading load task; the booklet mirrors it.
            // Jobs whose cars ship pre-loaded keep the shorter layout. Detection is by
            // task TYPE: a mixed haul has several tasks per step, so length says nothing.
            bool hasLoadStep = def?.includeLoadTask
                ?? (job.tasksData != null && job.tasksData.Any(t =>
                    t.warehouseTaskType == DV.Logic.Job.WarehouseTaskType.Loading));

            // The task paper prints cars 6 per track onto a fixed 3-track prefab and
            // indexes that array unguarded, so a page can hold at most 18 cars; car 19
            // threw IndexOutOfRange and poisoned the whole render queue (#209). Long
            // consists paginate, exactly like vanilla's own creators do.
            const int carsPerPage = 18;
            bool cargoMatches = cargoPerCar != null && cargoPerCar.Count == cars.Count;
            var carPages = new List<List<Car_data>>();
            var cargoPages = new List<List<CargoType>>();
            if (cars.Count == 0)
            {
                carPages.Add(cars);
                cargoPages.Add(null);
            }
            for (int s = 0; s < cars.Count; s += carsPerPage)
            {
                int n = Math.Min(carsPerPage, cars.Count - s);
                carPages.Add(cars.GetRange(s, n));
                cargoPages.Add(cargoMatches ? cargoPerCar.GetRange(s, n) : null);
            }

            bool haveFront = origin != null && destination != null;
            // The dispatcher's note (#225) rides as its own DISPATCH page right behind
            // the front sheet: free text typed on the Desk, in the crew's hands.
            string note = def?.dispatcherNote;
            if (string.IsNullOrEmpty(note)) note = null;
            int totalPages = 1 + (haveFront ? 1 : 0) + (note != null ? 1 : 0)
                + (hasLoadStep ? carPages.Count : 0) + carPages.Count + 1;
            string total = totalPages.ToString();
            int pageNo = 1;

            var pages = new List<TemplatePaperData>
            {
                new CoverPageTemplatePaperData(job.ID, DirectHaulBooklet.DIRECT_HAUL_NAME,
                    pageNo++.ToString(), total),
            };
            if (haveFront)
            {
                var frontPage = DirectHaulBooklet.BuildFrontPage(job, pageNo.ToString(), total);
                if (frontPage != null) { pages.Add(frontPage); pageNo++; }
            }
            if (note != null)
            {
                pages.Add(new TaskTemplatePaperData(
                    "!",
                    "DISPATCH",
                    note,
                    origin?.YardID ?? string.Empty,
                    origin?.StationColor ?? DirectHaulBooklet.DIRECT_HAUL_COLOR,
                    string.Empty, C.TRACK_COLOR,
                    string.Empty, string.Empty, TemplatePaperData.NOT_USED_COLOR,
                    new List<Car_data>(), null, pageNo++.ToString(), total));
            }

            // Booklet text rework (#87): each step teaches the DLE mechanic it uses,
            // because the booklet is the whole contract between dispatch and crew.
            if (hasLoadStep)
            {
                for (int p = 0; p < carPages.Count; p++)
                {
                    pages.Add(new TaskTemplatePaperData(
                        "1",
                        DirectHaulBooklet.SafeL("job/task_type_load", "LOAD"),
                        "Bring the empty cars to the loading track, or ask dispatch to load them remotely wherever they stand.",
                        origin?.YardID ?? string.Empty,
                        origin?.StationColor ?? DirectHaulBooklet.DIRECT_HAUL_COLOR,
                        DirectHaulBooklet.GetTrackDisplayByType(job, DV.Logic.Job.WarehouseTaskType.Loading), C.TRACK_COLOR,
                        string.Empty, string.Empty, TemplatePaperData.NOT_USED_COLOR,
                        carPages[p], cargoPages[p], pageNo++.ToString(), total));
                }
            }

            for (int p = 0; p < carPages.Count; p++)
            {
                pages.Add(new TaskTemplatePaperData(
                    hasLoadStep ? "2" : "1",
                    DirectHaulBooklet.SafeL("job/task_type_unload", "UNLOAD"),
                    "Take the cars to the unloading track, or ask dispatch to unload them remotely wherever they stand.",
                    destination?.YardID ?? string.Empty,
                    destination?.StationColor ?? DirectHaulBooklet.DIRECT_HAUL_COLOR,
                    DirectHaulBooklet.GetTrackDisplayByType(job, DV.Logic.Job.WarehouseTaskType.Unloading), C.TRACK_COLOR,
                    string.Empty, string.Empty, TemplatePaperData.NOT_USED_COLOR,
                    carPages[p], cargoPages[p], pageNo++.ToString(), total));
            }

            // The vanilla validator page told crews to find a validator that this job
            // never needs; a TURN IN step states what actually happens instead.
            pages.Add(new TaskTemplatePaperData(
                hasLoadStep ? "3" : "2",
                "TURN IN",
                "The order closes and pays out on its own once the cargo is unloaded. No validator, no handbrake ritual. Dispatch can cancel an open order from the board.",
                destination?.YardID ?? string.Empty,
                destination?.StationColor ?? DirectHaulBooklet.DIRECT_HAUL_COLOR,
                string.Empty, C.TRACK_COLOR,
                string.Empty, string.Empty, TemplatePaperData.NOT_USED_COLOR,
                new List<Car_data>(), null, pageNo++.ToString(), total));

            __result = pages;
            return false;
        }
    }

    [HarmonyPatch(typeof(BookletCreator_JobExpiredReport), "GetJobExpiredTemplateData")]
    internal static class DirectHaulJobExpiredPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Job_data job, ref List<TemplatePaperData> __result)
        {
            if (job == null || job.type != JobType.ComplexTransport)
                return true;

            __result = new List<TemplatePaperData>
            {
                new JobExpiredTemplatePaperData(
                    DirectHaulBooklet.DIRECT_HAUL_NAME, string.Empty, job.ID,
                    DirectHaulBooklet.DIRECT_HAUL_COLOR)
            };
            return false;
        }
    }

    [HarmonyPatch(typeof(BookletCreator_JobMissingLicense), "GetMissingLicenseTemplateData")]
    internal static class DirectHaulJobMissingLicensePatch
    {
        [HarmonyPrefix]
        public static bool Prefix(Job_data job, bool isJobLicenseMissing,
            ref List<TemplatePaperData> __result)
        {
            if (job == null || job.type != JobType.ComplexTransport)
                return true;

            var licensesData = new List<MissingLicensesPageTemplatePaperData.LicensePrintData>();
            try
            {
                if (isJobLicenseMissing)
                {
                    // Same walk as vanilla: every non-basic job license that is either
                    // required-and-missing or already acquired for this job.
                    var required = JobLicenseType_v2.ToV2List(job.requiredLicenses);
                    var missing = LicenseManager.Instance.GetMissingLicensesForJob(required);
                    var acquired = LicenseManager.Instance.GetAcquiredLicensesForJob(required);
                    foreach (var license in DV.Globals.G.Types.jobLicenses)
                    {
                        if (license.v1 == JobLicenses.Basic)
                            continue;
                        bool isAcquired = acquired.Contains(license);
                        if (!isAcquired && !missing.Contains(license))
                            continue;
                        licensesData.Add(new MissingLicensesPageTemplatePaperData.LicensePrintData(
                            LocalizationAPI.L(license.localizationKey), license.icon, isAcquired));
                    }
                }
                else
                {
                    var license = LicenseManager.Instance.GetMissingConcurrentJobsLicense();
                    if (license != null)
                    {
                        licensesData.Add(new MissingLicensesPageTemplatePaperData.LicensePrintData(
                            LocalizationAPI.L(license.localizationKey), license.icon, false));
                    }
                }
            }
            catch (Exception ex)
            {
                // A minimal page without license rows still beats the vanilla NRE.
                Main.Log($"[DirectHaul] Missing-license page fallback: {ex.Message}");
            }

            __result = new List<TemplatePaperData>
            {
                new MissingLicensesPageTemplatePaperData(
                    DirectHaulBooklet.DIRECT_HAUL_NAME, string.Empty, job.ID,
                    DirectHaulBooklet.DIRECT_HAUL_COLOR, licensesData)
            };
            return false;
        }
    }
}
