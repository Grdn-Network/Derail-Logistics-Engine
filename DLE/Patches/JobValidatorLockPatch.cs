using DLE.Dispatch;
using DLE.Jobs;
using HarmonyLib;

namespace DLE.Patches
{
    /// <summary>
    /// Dispatch lock (hybrid enforcement, minimal 0.1 form): when the dispatcher enables
    /// the lock, a DLE job with NO assignment cannot be accepted at the validator. Honor
    /// system otherwise. Runs on the host, and client acceptance round-trips through the
    /// host's validator under DVMP, so this covers clients too. Full per-player identity
    /// matching (only the assignee may accept) is tracked in issue #11.
    /// </summary>
    [HarmonyPatch(typeof(JobValidator), "ProcessJobOverview")]
    public static class JobValidatorLockPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(JobValidator __instance, JobOverview jobOverview, out string __state)
        {
            __state = null;
            var job = jobOverview?.job;
            if (job == null) return true;
            // Client-installed DLE (booklet rendering support): lock and reservation state
            // live on the host, and DVMP round-trips client validation through the host's
            // validator anyway; the client-side prefix must stay out of the way.
            if (!Main.IsHostOrSingleplayer()) return true;
            if (!JobUtils.ManagedJobIds.Contains(job.ID)) return true;

            // Rejection checks come BEFORE hardening. Hardening the hold and THEN refusing
            // the take (unpaid, or locked-unassigned) left a permanent hard hold on a job
            // that stayed Available, shrinking the pile for every other booklet until the
            // next world load and falsely expiring their paper as stale.

            // Refusals log unconditionally: DVMP never tells the client WHY a take did
            // nothing (its validate-response send is commented out in dv-mp), so the
            // host log is the only forensic record of a swallowed take.

            // Unpaid moves are dispatch-run whatever the lock says: no assignment, no take.
            bool unpaidMove = Jobs.StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(job.ID, out var mdef) && mdef.unpaidMove;
            if (unpaidMove && AssignmentStore.Instance.Get(job.ID) == null)
            {
                Main.LogAlways($"[Dispatch] {job.ID} take refused at validator: unpaid moves are assigned by dispatch first.");
                return false;
            }

            if (AssignmentStore.Instance.LockEnabled && AssignmentStore.Instance.Get(job.ID) == null)
            {
                Main.LogAlways($"[Dispatch] {job.ID} take refused at validator: lock is on and the job is unassigned.");
                return false; // swallow; the overview stays printed, nothing happens
            }

            // Accept-time supply check (#67): paper whose supply went to other hauls since
            // printing is stale; it expires in the crew's hand instead of taking. Done last,
            // so a hold only hardens when the take will actually proceed.
            if (job.State == DV.ThingTypes.JobState.Available &&
                !Economy.EconomyState.Instance.HardenReservation(job.ID))
            {
                Main.LogAlways($"[Dispatch] {job.ID} rejected at validator: stale paper, supply is gone; expiring it.");
                try { job.ExpireJob(); }
                catch (System.Exception ex) { Main.LogAlways($"[Dispatch] {job.ID} stale-paper expire threw: {ex.GetType().Name}: {ex.Message}"); }
                return false;
            }

            // One line per allowed take: rare, and the only host-side record tying a
            // validator take to a moment in time when an MP session goes sideways.
            if (job.State == DV.ThingTypes.JobState.Available)
            {
                Main.LogAlways($"[Dispatch] {job.ID} take allowed at validator.");
                __state = job.ID;
            }
            return true;
        }

        /// <summary>
        /// Jobs auto-assign (0.8 ruling): a crew that takes a booklet at the station is
        /// recorded as its assignee, the way a board take or a fax always was. Vanilla
        /// takes synchronously inside this method (StationController.TakeJobFromStation),
        /// so InProgress here means the take really happened; refusals (license, debt,
        /// printer cooldown) never name anyone. A dispatcher's assignment always stands.
        /// The crew is whoever stands nearest the machine: DVMP never says who sent a
        /// client's take. Two players effectively at the machine together cannot be
        /// told apart, and a wrong name is worse than none once wages follow the
        /// assignment, so that case stays unassigned and logs both names for the
        /// dispatcher. Singleplayer has nobody to name and skips this.
        /// </summary>
        [HarmonyPostfix]
        public static void Postfix(JobValidator __instance, string __state)
        {
            if (__state == null) return;
            try
            {
                if (!StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(__state, out var def)) return;
                if (def.LiveJob == null || def.LiveJob.State != DV.ThingTypes.JobState.InProgress) return;
                if (AssignmentStore.Instance.Get(__state) != null) return;
                if (!Main.IsMultiplayerSession()) return; // singleplayer, DVMP's local server included
                var taker = DispatchFax.NearestPlayerName(__instance.transform.position, 10f,
                    out var runnerUp, out var margin);
                if (taker == null)
                {
                    Main.LogAlways($"[Dispatch] {__state} taken at the {def.chainData?.chainOriginYardId} validator with no player within 10 m of it; left unassigned.");
                    return;
                }
                if (runnerUp != null && margin < 1.5f)
                {
                    Main.LogAlways($"[Dispatch] {__state} taken at the validator with {taker} and {runnerUp} both at the machine; left unassigned rather than guess.");
                    return;
                }
                AssignmentStore.Instance.Assign(__state, taker, "validator-take");
            }
            catch (System.Exception ex)
            {
                Main.LogAlways($"[Dispatch] {__state} auto-assign at validator failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
