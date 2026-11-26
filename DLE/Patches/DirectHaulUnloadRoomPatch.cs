using System.Collections.Generic;
using DLE.Economy;
using DLE.Jobs;
using DV.Logic.Job;
using HarmonyLib;

namespace DLE.Patches
{
    /// <summary>
    /// The terminal won't unload a Company Haul the destination can't store (#239).
    ///
    /// Staff unloading and the auto-close both wait for room, but the terminal knew nothing
    /// about DLE storage: it emptied the cars at a full station, the office turn-in then
    /// completed the job, and DirectHaulCompletionPatch dropped whatever didn't fit.
    ///
    /// The lever reads its work list from GetCurrentLoadUnloadData once per pull. A haul
    /// whose destination has less room than its whole load is handed back as "forbidden",
    /// which the terminal already knows how to show (error screen for that job, the rest
    /// of the pull carries on). All or nothing on purpose: the auto-close needs room for
    /// the whole load anyway, and staff unloading is the way to unload part of a cut.
    /// With the cargo still aboard the job can't be turned in, so nothing is destroyed.
    /// </summary>
    [HarmonyPatch(typeof(WarehouseMachine), nameof(WarehouseMachine.GetCurrentLoadUnloadData))]
    public static class DirectHaulUnloadRoomPatch
    {
        [HarmonyPostfix]
        public static void Postfix(WarehouseTaskType taskType,
            List<WarehouseMachine.WarehouseLoadUnloadDataPerJob> __result)
        {
            if (taskType != WarehouseTaskType.Unloading || __result == null || __result.Count == 0) return;
            // Storage is host state; a client's local lever goes through the host anyway.
            if (!Main.IsHostOrSingleplayer()) return;

            for (int i = 0; i < __result.Count; i++)
            {
                var data = __result[i];
                if (data?.id == null || data.tasksAvailableToProcess == null) continue;
                if (data.state != WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.FullLoadUnloadPossible &&
                    data.state != WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.PartialLoadUnloadPossible)
                    continue;
                if (!StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(data.id, out var def)) continue;

                var dest = def.chainData?.chainDestinationYardId;
                if (string.IsNullOrEmpty(dest)) continue;

                // Same numbers the auto-close gate uses, so the terminal unloads exactly
                // when the job could then close.
                int deliverable = System.Math.Min(def.carsToTransport?.Count ?? 0, def.loadedCarloads);
                if (deliverable <= 0) continue;
                float room = EconomyState.Instance.GetRoom(dest, def.transportedCargo);
                if (room + 0.001f >= deliverable) continue;

                __result[i] = new WarehouseMachine.WarehouseLoadUnloadDataPerJob(
                    data.id, data.tasksAvailableToProcess, data.specialDeliveryToProcess,
                    WarehouseMachine.WarehouseLoadUnloadDataPerJob.State.SomeCarsPresentLoadUnloadForbiden);
                Main.LogAlways($"[Unload] {data.id}: {dest} has room for {(int)System.Math.Floor(room + 0.001f)} of " +
                               $"{deliverable} carload(s); the terminal won't unload until there's space. Cargo stays aboard.");
            }
        }
    }
}
