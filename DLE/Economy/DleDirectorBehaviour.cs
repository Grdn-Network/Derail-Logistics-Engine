using DLE.Dispatch;
using System.Collections;
using UnityEngine;

namespace DLE.Economy
{
    /// <summary>
    /// The job generator machine: on the host, tick the economy and keep the map stocked
    /// with hauls up to the configured caps. One haul per tick spreads the spawn cost; an
    /// initial burst shortly after world load fills the board for the session.
    /// </summary>
    public class DleDirectorBehaviour : MonoBehaviour
    {
        private static GameObject _host;

        // The save this director was born into. If SaveGameManager swaps to a different
        // save (the player loaded another world in the same session), this director is
        // stale: its loops belong to the old world's economy and must stop before they
        // generate jobs or tick production into the newly loading world. StartOnHost only
        // destroys it at the NEW world's LoadingFinished, which is after streaming begins.
        private object _bornData;

        private bool IsStale() =>
            !ReferenceEquals(_bornData, SaveGameManager.Instance?.data);

        // The lag meter samples every frame; pure math, no allocations, no host check
        // (the local frame time is worth measuring wherever this component lives).
        private void Update() => Data.PerfMeter.Sample(Time.unscaledDeltaTime);

        public static void StartOnHost()
        {
            // A fresh world load gets a fresh director: the old TickLoop belongs to the
            // previous save (its one-time seeding and initial fill already ran) and dies
            // with its host object. Without this, the second save loaded in one session
            // never seeded and never got an initial fill.
            if (_host != null) Destroy(_host);
            _host = new GameObject("DLE_Director");
            DontDestroyOnLoad(_host);
            _host.AddComponent<DleDirectorBehaviour>();
        }

        /// <summary>Run a coroutine on the host director (used by console commands).</summary>
        public static bool TryRun(IEnumerator routine)
        {
            if (_host == null || routine == null) return false;
            var beh = _host.GetComponent<DleDirectorBehaviour>();
            if (beh == null) return false;
            beh.StartCoroutine(routine);
            return true;
        }

        private void Start()
        {
            _bornData = SaveGameManager.Instance?.data;
            // Fresh world, fresh sweep state: a coroutine that died mid-sweep in the old
            // world must not wedge the single-flight guard forever. The economy clock
            // also re-primes so the previous world's time never bleeds in.
            Data.DleCarPool.SweepInFlight = false;
            GameClock.Reset();
            Data.CarDormancy.Reset();
            EconomyDirector.ResetWorldState();
            StartCoroutine(TickLoop());
            StartCoroutine(OverviewSweepLoop());
            StartCoroutine(Data.CarDormancy.SweepLoop(() => IsStale()));
        }

        /// <summary>
        /// While the assignment lock is ON, Company Haul paperwork stops existing at
        /// station offices: crews take and turn in from the board instead. The game keeps
        /// respawning overviews for available jobs, so this sweeps them every few seconds
        /// rather than patching the spawner.
        /// </summary>
        // Lock state as of the previous sweep, so the OFF transition can give the office
        // paper back (#121). Starts true so a world that loads with the lock already off
        // does one restoring pass, which costs nothing when there is nothing to restore.
        private bool _lockLastSweep = true;

        private IEnumerator OverviewSweepLoop()
        {
            // Offset from the 5s dormancy sweep: the 3s and 5s loops used to align
            // every 15s and stack their whole cost on one frame (#211).
            yield return new WaitForSeconds(1.3f);
            var wait = new WaitForSeconds(3f);
            while (true)
            {
                yield return wait;
                if (IsStale()) yield break; // a different world loaded; this director is done
                if (!Main.IsHostOrSingleplayer()) continue;

                // Turning the lock off has to undo itself. Vanilla only spawns office
                // paper for a job it has not already processed, and our sweep destroyed
                // the paper without touching that set, so every haul swept under the lock
                // stayed paperless forever afterwards (#121).
                bool lockNow = Dispatch.AssignmentStore.Instance.LockEnabled;
                if (_lockLastSweep && !lockNow)
                {
                    try { AllowManagedOverviewsAgain(); }
                    catch (System.Exception ex) { Main.LogAlways($"[Director] paper restore failed: {ex.GetType().Name}: {ex.Message}"); }
                }
                _lockLastSweep = lockNow;

                // Paper is just paperwork: a haul whose cargo stands unloaded at the
                // destination closes itself, pays, and frees the consumer to consume.
                // Covers staff, terminal and hand unloading alike; the board's Turn in
                // button stays as a manual fallback.
                try { AutoCloseDelivered(); }
                catch (System.Exception ex) { Main.LogAlways($"[Director] auto-close sweep failed: {ex.GetType().Name}: {ex.Message}"); }

                try { DespawnManagedOverviews(Dispatch.AssignmentStore.Instance.LockEnabled); }
                catch (System.Exception ex) { Main.LogAlways($"[Director] overview sweep failed: {ex.GetType().Name}: {ex.Message}"); }

                try { AutoCloseLogiRuns(); }
                catch (System.Exception ex) { Main.LogAlways($"[Director] logistics sweep failed: {ex.GetType().Name}: {ex.Message}"); }

                try { AutoCloseReturnRuns(); }
                catch (System.Exception ex) { Main.LogAlways($"[Director] return-run sweep failed: {ex.GetType().Name}: {ex.Message}"); }
                // (The interlocking auto-release tick lived here until the Clearance
                // strip, #224; roads return RD-style in 0.9.)
            }
        }

        private static void AutoCloseDelivered()
        {
            var ids = new System.Collections.Generic.List<string>();
            foreach (var kv in Jobs.StaticDirectHaulJobDefinition.jobDefinitions)
            {
                var def = kv.Value;
                var job = def?.LiveJob;
                if (job == null || job.State != DV.ThingTypes.JobState.InProgress) continue;
                if (def.carsToTransport == null || def.carsToTransport.Count == 0) continue;
                if (def.loadedCarloads <= 0) continue;
                bool anyLoaded = false;
                foreach (var car in def.carsToTransport)
                    if (car != null && car.LoadedCargoAmount > 0f) { anyLoaded = true; break; }
                if (anyLoaded) continue;
                ids.Add(kv.Key);
            }
            foreach (var id in ids)
            {
                // CompleteJob re-validates position (all cars in the destination yard)
                // and refuses anything not truly delivered; a refusal here just means
                // the cut has not arrived yet.
                var r = Dispatch.DispatchLifecycle.CompleteJob(id);
                if (r.Ok) Main.LogAlways($"[Dispatch] {id} closed automatically: cargo delivered.");
            }
        }

        /// <summary>
        /// A logistics run's zero-pay EmptyHaul closes itself on arrival: when its
        /// transport task reads Done, the sweep completes the job and marks the order
        /// Done, so the run needs no turn-in trip (paper is paperwork here too).
        /// </summary>
        private static void AutoCloseLogiRuns()
        {
            var jobsManager = DV.Utils.SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance;
            if (jobsManager == null) return;
            // One pass over the jobs table instead of a linear scan per order (#211).
            // Built lazily: most sweeps have no open order to look up.
            System.Collections.Generic.Dictionary<string, DV.Logic.Job.Job> byId = null;
            foreach (var order in Dispatch.LogisticsBoard.Instance.All)
            {
                if (string.IsNullOrEmpty(order.JobId) || order.Status == "Done") continue;
                if (byId == null)
                {
                    byId = new System.Collections.Generic.Dictionary<string, DV.Logic.Job.Job>(System.StringComparer.Ordinal);
                    foreach (var j in jobsManager.jobToJobCars.Keys)
                        if (j?.ID != null && !byId.ContainsKey(j.ID)) byId[j.ID] = j;
                }
                if (!byId.TryGetValue(order.JobId, out var job))
                    continue; // expired or already cleaned up; the order stays a note
                if (job.State == DV.ThingTypes.JobState.Completed)
                {
                    Dispatch.LogisticsBoard.Instance.SetStatus(order.Id, "Done");
                    continue;
                }
                if (job.State != DV.ThingTypes.JobState.InProgress) continue;
                bool allDone = true;
                foreach (var t in job.tasks)
                    if (t.state != DV.Logic.Job.TaskState.Done) { allDone = false; break; }
                if (!allDone) continue;
                var state = jobsManager.TryToCompleteAJob(job);
                if (state == DV.ThingTypes.JobState.Completed)
                {
                    Dispatch.LogisticsBoard.Instance.SetStatus(order.Id, "Done");
                    Main.LogAlways($"[Logistics] {order.Id} ({order.JobId}) arrived; run closed automatically.");
                }
            }
        }

        /// <summary>
        /// The director's return runs close themselves on arrival exactly like board
        /// runs do, but they are not board orders, so the sweep above never sees them.
        /// A zero-pay booklet gives a crew no reason to walk to a validator, and an
        /// undriven turn-in kept the delivered empties bound to the job: the yard they
        /// were sent to save stayed starved with its rescue standing in it. Taken runs
        /// whose tasks all read Done (vanilla's own tick updates them) complete here.
        /// Board orders are left to the sweep above, which also marks the order Done.
        /// </summary>
        private static void AutoCloseReturnRuns()
        {
            var jobsManager = DV.Utils.SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance;
            if (jobsManager == null || jobsManager.currentJobs == null || jobsManager.currentJobs.Count == 0) return;
            System.Collections.Generic.HashSet<string> boardRuns = null;
            // A copy: completing a job removes it from currentJobs mid-walk.
            foreach (var job in new System.Collections.Generic.List<DV.Logic.Job.Job>(jobsManager.currentJobs))
            {
                if (!EconomyDirector.IsZeroPayRun(job) || job.State != DV.ThingTypes.JobState.InProgress) continue;
                if (boardRuns == null)
                {
                    boardRuns = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
                    foreach (var order in Dispatch.LogisticsBoard.Instance.All)
                        if (!string.IsNullOrEmpty(order.JobId)) boardRuns.Add(order.JobId);
                }
                if (boardRuns.Contains(job.ID)) continue;
                bool allDone = true;
                foreach (var t in job.tasks)
                    if (t.state != DV.Logic.Job.TaskState.Done) { allDone = false; break; }
                if (!allDone) continue;
                if (jobsManager.TryToCompleteAJob(job) == DV.ThingTypes.JobState.Completed)
                    Main.LogAlways($"[Director] return run {job.ID} arrived at {job.chainData?.chainDestinationYardId}; closed automatically, cars free.");
            }
        }

        /// <summary>
        /// Make managed hauls eligible for office paper again after the lock lifts.
        ///
        /// StationController.Update only creates an overview for a job it has not already
        /// put in processedNewJobs, and vanilla clears that set in one place only: when
        /// the station is vacated. Our sweep destroys the paper but leaves the entry, so
        /// without this a haul swept under the lock never sees paper again, even with the
        /// lock off, until every player leaves and returns (#121). Dropping just the
        /// managed entries lets vanilla reprint ours and leaves its own bookkeeping alone.
        /// </summary>
        private static void AllowManagedOverviewsAgain()
        {
            if (StationController.allStations == null) return;
            int freed = 0;
            foreach (var sc in StationController.allStations)
            {
                var processed = sc?.processedNewJobs;
                if (processed == null || processed.Count == 0) continue;
                var managed = new System.Collections.Generic.List<DV.Logic.Job.Job>();
                foreach (var job in processed)
                    if (job?.ID != null && Jobs.JobUtils.ManagedJobIds.Contains(job.ID))
                        managed.Add(job);
                foreach (var job in managed)
                    if (processed.Remove(job)) freed++;
            }
            if (freed > 0)
                Main.LogAlways($"[Director] assignment lock lifted; {freed} Company Haul(s) may print office paper again.");
        }

        private static void DespawnManagedOverviews(bool lockOn)
        {
            if (StationController.allStations == null) return;
            int removed = 0;
            foreach (var sc in StationController.allStations)
            {
                var overviews = sc?.spawnedJobOverviews;
                if (overviews == null) continue;
                for (int i = overviews.Count - 1; i >= 0; i--)
                {
                    var ov = overviews[i];
                    // Unity's overloaded == catches destroyed components; `ov?.` would not,
                    // and DestroyJobOverview does NOT remove itself from this list (vanilla
                    // callers remove first), so prune AND remove here, or the next pass throws
                    // MissingReferenceException and aborts the sweep.
                    if (ov == null)
                    {
                        overviews.RemoveAt(i);
                        continue;
                    }
                    var id = ov.job?.ID;
                    if (id == null || !Jobs.JobUtils.ManagedJobIds.Contains(id)) continue;
                    // Lock ON sweeps every Company Haul paper. Unpaid moves are dispatch
                    // work regardless of the lock: their paper never sits in an office;
                    // dispatch assigns and faxes them instead.
                    bool unpaid = Jobs.StaticDirectHaulJobDefinition.jobDefinitions.TryGetValue(id, out var d) && d.unpaidMove;
                    if (!lockOn && !unpaid) continue;
                    overviews.RemoveAt(i);
                    ov.DestroyJobOverview();
                    removed++;
                }
            }
            if (removed > 0)
                Main.Log($"[Director] assignment lock: removed {removed} Company Haul office paper(s).");
        }

        private IEnumerator TickLoop()
        {
            // Let world streaming settle before the initial fill: a slow load can otherwise
            // skip the fill entirely, so wait for the stations (up to a minute).
            yield return new WaitForSeconds(15f);
            for (int i = 0; i < 45 && !WorldReady(); i++)
                yield return new WaitForSeconds(1f);
            if (!WorldReady())
            {
                Main.LogAlways("[Director] world never became ready; no seeding or generation this session.");
                yield break;
            }

            // One-time starter pools happen here, not at LoadingFinished: car spawning
            // needs the world fully live (the same reason this loop waits). Runs as a
            // nested coroutine so the fill spreads across frames.
            yield return Data.DleCarPool.Instance.SeedOnceIfNeededRoutine();

            yield return FillRoutine("initial");

            Main.Log("[Director] initial fill done; ticking.");
            while (true)
            {
                float tick = Mathf.Max(15, RecipeProvider.Tuning.directorTickSeconds);
                yield return new WaitForSeconds(tick);
                if (IsStale()) yield break; // a different world loaded; do not tick into it
                if (!Main.IsHostOrSingleplayer() || !WorldReady()) continue;

                // ONE clock (#100): the whole economy advances by the in-game time that
                // actually passed, so every rate scales with the day-length setting and
                // sleeping moves the world forward like it should.
                try { EconomyState.Instance.TickGameTime(GameClock.Sample()); }
                catch (System.Exception ex)
                {
                    Main.LogAlways($"[Director] economy tick failed: {ex.GetType().Name}: {ex.Message}");
                }

                SafeTick();
            }
        }

        // A tick that throws must not kill the generation loop for the session
        // (an unhandled NRE in job creation would end all generation silently).
        private static bool SafeTick()
        {
            try { return DispatcherBrain.Current.TickOnce(); }
            catch (System.Exception ex)
            {
                Main.LogAlways($"[Director] tick failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private static bool _fillRunning;

        /// <summary>A burst fill: up to 40 hauls, one per 1.5s slice. Shared by the
        /// world-load initial fill and the unlock kick; the guard keeps bursts from
        /// stacking when both fire close together.</summary>
        internal static IEnumerator FillRoutine(string label)
        {
            if (_fillRunning) yield break;
            _fillRunning = true;
            try
            {
                Main.LogAlways($"[Director] {label} fill starting.");
                int created = 0;
                while (Main.IsHostOrSingleplayer() && WorldReady() &&
                       SafeTick() && created++ < 40)
                    yield return new WaitForSeconds(1.5f); // one spawn per frame-slice, no hitching
                Main.LogAlways($"[Director] {label} fill done: {created} haul(s) created." +
                    (created == 0 ? " Nothing shippable: check available supply at /api/v1/options (stock may be drained or fully reserved)." : ""));
            }
            finally { _fillRunning = false; }
        }

        /// <summary>The unlock kick: turning the director back on refills the board
        /// NOW instead of waiting out directorTickSeconds (which left the valley
        /// silent for up to two minutes and made it look broken).</summary>
        public static void KickFill(string why)
        {
            if (!Main.IsHostOrSingleplayer()) return;
            if (!TryRun(FillRoutine(why)))
                Main.LogAlways($"[Director] {why} fill could not start: world not ready.");
        }

        private static bool WorldReady() =>
            StationController.allStations != null && StationController.allStations.Count > 0;
    }
}
