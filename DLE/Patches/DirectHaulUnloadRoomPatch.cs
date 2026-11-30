using System.Collections.Generic;
using System.Linq;
using DLE.Economy;
using DLE.Jobs;
using DV.Logic.Job;
using HarmonyLib;

namespace DLE.Patches
{
    /// <summary>
    /// Shared room check for the two vanilla paths that finish a Company Haul without
    /// asking DLE: the terminal unload and the office turn-in (#239). Uses the same
    /// numbers as the auto-close gate: the whole load must fit, because the destination
    /// is credited all at once when the job completes.
    /// </summary>
    internal static class DeliveryRoom
    {
        public static bool Fits(StaticDirectHaulJobDefinition def, out string dest, out int room, out int deliverable)
        {
            dest = def.chainData?.chainDestinationYardId;
            deliverable = System.Math.Min(def.carsToTransport?.Count ?? 0, def.loadedCarloads);
            room = 0;
            if (string.IsNullOrEmpty(dest) || deliverable <= 0) return true;
            float free = EconomyState.Instance.GetRoom(dest, def.transportedCargo);
            room = (int)System.Math.Floor(free + 0.001f);
            return free + 0.001f >= deliverable;
        }
    }

    /// <summary>
    /// The terminal won't unload a Company Haul the destination can't store. The lever
    /// reads its work list from GetCurrentLoadUnloadData once per pull; a haul that
    /// doesn't fit is handed back as forbidden, which the terminal shows as an error for
    /// that job while the rest of the pull carries on. All or nothing: staff unloading is
    /// the way to unload part of a cut.
    /// </summary>
    [HarmonyPatch(typeof(WarehouseMachine), nameof(WarehouseMachine.GetCurrentLoadUnloadData))]
    public static class DirectHaulUnloadRoomPatch
    {
        [HarmonyPostfix]
        public static void Postfix(WarehouseTaskType taskType,
            List<WarehouseMachine.WarehouseLoadUnloadDataPerJob> __result)
        {
            if (taskType != WarehouseTaskType.Unloading || __result == null || __result.Count == 0) return;
            // Storage is host state; in multiplayer a client's lever pull runs on the host.
            if (!Main.IsHostOrSingleplayer()) return;

            for (int i = 0; i < __result.Count; i++)
            {
                var data = __result[i];
                if (data?.id == null || data.tasksAvailableToProcess == null) continue;
                if (data.state != WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.FullLoadUnloadPossible &&
                    data.state != WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.PartialLoadUnloadPossible)
                    continue;
                if (!StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(data.id, out var def)) continue;
                if (DeliveryRoom.Fits(def, out var dest, out var room, out var deliverable)) continue;

                __result[i] = new WarehouseMachine.WarehouseLoadUnloadDataPerJob(
                    data.id, data.tasksAvailableToProcess, data.specialDeliveryToProcess,
                    WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.SomeCarsPresentLoadUnloadForbiden);
                Main.LogAlways($"[Unload] {data.id}: {dest} has room for {room} of {deliverable} carload(s); " +
                               "the terminal won't unload until there's space. Cargo stays aboard.");
            }
        }
    }

    /// <summary>
    /// The office won't take a Company Haul turn-in the destination can't store. Cargo
    /// unloaded by the terminal isn't credited until the job completes, so two hauls that
    /// each fit on their own can both unload, and the second would overflow here. The
    /// printer gives its error sound and the job stays open until there's room; the
    /// auto-close sweep finishes it then.
    /// </summary>
    [HarmonyPatch(typeof(JobValidator), nameof(JobValidator.ValidateJob))]
    public static class DirectHaulTurnInRoomPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(JobValidator __instance, JobBooklet jobBooklet)
        {
            var job = jobBooklet?.job;
            if (job == null || job.State != DV.ThingTypes.JobState.InProgress) return true;
            // In multiplayer a client's turn-in is validated on the host.
            if (!Main.IsHostOrSingleplayer()) return true;
            if (!StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var def)) return true;
            // Cargo still aboard means vanilla refuses the turn-in on its own.
            if (def.carsToTransport == null || def.carsToTransport.Any(c => c.LoadedCargoAmount > 0f)) return true;
            if (DeliveryRoom.Fits(def, out var dest, out var room, out var deliverable)) return true;

            try { Traverse.Create(__instance).Field("bookletPrinter").Method("PlayErrorSound").GetValue(); }
            catch (System.Exception ex) { Main.Log($"[Unload] error sound failed: {ex.Message}"); }
            Main.LogAlways($"[Unload] {job.ID}: turn-in refused, {dest} has room for {room} of {deliverable} carload(s). " +
                           "The job stays open and closes once the station has space.");
            return false;
        }
    }
}
