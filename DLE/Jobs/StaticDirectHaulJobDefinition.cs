using DV.Booklets;
using DV.Logic.Job;
using DV.ThingTypes;
using System.Collections.Generic;
using System.Linq;

namespace DLE.Jobs
{
    /// <summary>
    /// A Direct Haul job. In 0.1 (non-finite mode) the cars spawn already loaded at the
    /// producer, so the job is a single unload at the destination warehouse (the haul is
    /// implicit: the player moves the loaded cars there). jobType is ComplexTransport, a
    /// value no vanilla definition claims, and the tasks are vanilla WarehouseTasks so the
    /// Multiplayer mod syncs the job to clients with no custom packets.
    ///
    /// Mode B (finite empty cars, player loads at the producer) will add a leading load
    /// task in 0.5; the booklet already renders whatever tasks are present.
    ///
    /// Direct Haul concept from Chump_the_Lump's SelfShunter, used with permission.
    /// </summary>
    /// <summary>
    /// One cargo of a mixed haul: which cargo, which cars carry it, what that line pays.
    /// A single-cargo job has no manifest (null) and keeps the original fields; a mixed
    /// job's transportedCargo is its first line, so legacy readers stay coherent.
    /// </summary>
    public class CargoLine
    {
        public CargoType Cargo;
        public List<string> CarIds = new List<string>();
        public float Pay;
        public bool Unpaid;
        /// <summary>Carloads of THIS line actually loaded (the per-line half of
        /// loadedCarloads; turn-in credits and pays each line against its own tally).</summary>
        public int Loaded;
    }

    public class StaticDirectHaulJobDefinition : StaticJobDefinition
    {
        public List<Car> carsToTransport;
        public WarehouseMachine loadMachine;   // used by Mode B (0.5); null in 0.1
        public WarehouseMachine unloadMachine;
        public CargoType transportedCargo;
        public List<float> cargoAmountPerCar;

        /// <summary>Mixed cargo manifest (#118): one line per cargo, all to one
        /// destination. Null on single-cargo jobs.</summary>
        public List<CargoLine> manifest;

        /// <summary>The manifest line whose CarIds contain this car, else null.</summary>
        public CargoLine LineOf(string carId)
        {
            if (manifest == null) return null;
            foreach (var line in manifest)
                if (line.CarIds != null && line.CarIds.Contains(carId)) return line;
            return null;
        }

        /// <summary>The cargo a specific car of this haul is meant to carry.</summary>
        public CargoType CargoFor(string carId) => LineOf(carId)?.Cargo ?? transportedCargo;

        /// <summary>Dispatcher-authored free text (#225): typed on the Desk, printed as
        /// a DISPATCH page in the booklet. Null or empty means no page.</summary>
        public string dispatcherNote;

        /// <summary>Desk signature state (#225, Desk v20): null means pre-desk or
        /// director/away paper and reads as signed everywhere; dispatcher-created jobs
        /// start "unsigned", go "pending" when faxed to the consignee, then "signed"
        /// or "refused" when the reply prints. Signed paper locks its terms: the note
        /// route refuses edits until an amend unsigns it.</summary>
        public string signState;        // null | unsigned | pending | signed | refused
        public string signedBy;
        public string signReason;

        /// <summary>Desk-only shorthand (the yellow sticky): shown on the board,
        /// never printed in any booklet.</summary>
        public string deskLabel;

        /// <summary>Whether to include a leading load task (finite/persistence mode).</summary>
        public bool includeLoadTask = false;

        /// <summary>How many cars this job wants (carless jobs have none attached yet).</summary>
        public int plannedCarCount;

        /// <summary>
        /// The real haul payment. Booklets are faux (the vanilla job pays 0), so this is
        /// paid into the wallet on the delivery unload instead, and only for the cargo the
        /// destination actually accepts (nothing when it is full).
        /// </summary>
        public float deliveryPayment;
        // Unpaid move: dispatch relocating imported goods; the booklet never pays.
        public bool unpaidMove;

        /// <summary>
        /// Carloads that were actually LOADED onto this job's cars (staff load, terminal
        /// load, or restored already-loaded). Turn-in pays against this, because empty
        /// cars at the destination cannot otherwise be told apart from a haul that was
        /// attached but never loaded: without it, delivering a never-loaded cut minted
        /// phantom stock and full pay.
        /// </summary>
        public int loadedCarloads;

        /// <summary>
        /// Set once a path has handed this haul's charged supply back to the origin (a
        /// board delete or return). Those paths abandon the job after returning the
        /// supply, so the abandon guard checks this and does not return the never-loaded
        /// carloads a second time. Not saved: a reload builds a fresh definition.
        /// </summary>
        public bool supplySettled;

        /// <summary>
        /// Car IDs the dispatcher reserved for this haul (plate IDs). Guidance for crews
        /// and preferred by the warehouse attach; not enforced.
        /// </summary>
        public List<string> reservedCarIds = new List<string>();

        /// <summary>Car snapshot for the booklet patches, built by the generator.</summary>
        public List<Car_data> displayCars;

        /// <summary>Where the consist was spawned (e.g. "SW-B3O"), shown on the booklet so
        /// the player knows where to pick the cars up.</summary>
        public string spawnTrackDisplay;

        /// <summary>Live definitions by job ID, so the booklet patches can find display data.</summary>
        public static readonly Dictionary<string, StaticDirectHaulJobDefinition> jobDefinitions =
            new Dictionary<string, StaticDirectHaulJobDefinition>();

        private string _registeredJobId;

        /// <summary>The generated Job (base field is protected; the HTTP API reads state).</summary>
        public Job LiveJob => job;

        protected override void GenerateJob(Station jobOriginStation, float timeLimit = 0f,
            float initialWage = 0f, string forcedJobId = null,
            JobLicenses requiredLicenses = JobLicenses.Basic)
        {
            if (!string.IsNullOrEmpty(forcedJobId))
            {
                jobDefinitions[forcedJobId] = this;
                _registeredJobId = forcedJobId;
            }

            // Cargo amount is UNITS, not car count: with cars attached (a restored job)
            // the machine moves capacity-sum units, the same figure CommitAttach writes.
            // A count here meant a restored consist "loaded" a few units into 45t cars.
            // Carless jobs put the PLANNED car count here: it is the only figure that
            // reaches DVMP clients (task cargoAmount syncs; the definition does not), so
            // their booklets can say "4 loads" instead of 0. CommitAttach rewrites it to
            // the real capacity sum the moment cars attach, so the machine still moves
            // capacity units, exactly as before.
            float cargoUnits = carsToTransport.Count > 0
                ? carsToTransport.Sum(c => c.capacity)
                : plannedCarCount;

            var tasks = new List<Task>();
            if (manifest != null && manifest.Count > 0)
            {
                // Mixed haul: one load+unload WarehouseTask PAIR per manifest line, each
                // over its own car subset with its own cargo. All loads first, then all
                // unloads, flat sequential, so the terminal lever works each line the way
                // vanilla works any warehouse task and DVMP syncs them natively. The
                // booklet finds tasks by warehouseTaskType, never by index.
                var byId = carsToTransport.ToDictionary(c => c.ID, c => c);
                var lineCars = new List<List<Car>>();
                foreach (var line in manifest)
                {
                    var cars = new List<Car>();
                    foreach (var id in line.CarIds)
                        if (byId.TryGetValue(id, out var car)) cars.Add(car);
                    lineCars.Add(cars);
                }
                // Rider lines (CargoType.None) get NO warehouse tasks: their cars travel
                // empty with the consist and only the booklet knows they belong.
                if (includeLoadTask)
                    for (int i = 0; i < manifest.Count; i++)
                        if (manifest[i].Cargo != CargoType.None)
                            tasks.Add(new WarehouseTask(lineCars[i], WarehouseTaskType.Loading,
                                loadMachine, manifest[i].Cargo,
                                lineCars[i].Count > 0 ? lineCars[i].Sum(c => c.capacity) : manifest[i].CarIds.Count));
                for (int i = 0; i < manifest.Count; i++)
                    if (manifest[i].Cargo != CargoType.None)
                        tasks.Add(new WarehouseTask(lineCars[i], WarehouseTaskType.Unloading,
                            unloadMachine, manifest[i].Cargo,
                            lineCars[i].Count > 0 ? lineCars[i].Sum(c => c.capacity) : manifest[i].CarIds.Count,
                            (long)timeLimit, true));
            }
            else
            {
                if (includeLoadTask)
                    tasks.Add(new WarehouseTask(carsToTransport, WarehouseTaskType.Loading,
                        loadMachine, transportedCargo, cargoUnits));

                tasks.Add(new WarehouseTask(carsToTransport, WarehouseTaskType.Unloading,
                    unloadMachine, transportedCargo, cargoUnits, (long)timeLimit, true));
            }

            job = new Job(tasks, JobType.ComplexTransport, timeLimit, initialWage,
                chainData, forcedJobId, requiredLicenses);

            jobOriginStation.AddJobToStation(job);
        }

        private void OnDestroy()
        {
            if (_registeredJobId != null &&
                jobDefinitions.TryGetValue(_registeredJobId, out var current) &&
                ReferenceEquals(current, this))
            {
                jobDefinitions.Remove(_registeredJobId);

                // Booklet died before any cars attached (expired, abandoned, deleted):
                // the pre-allocated supply returns. Attached jobs consumed it already.
                if (carsToTransport == null || carsToTransport.Count == 0)
                    Economy.EconomyState.Instance.ReleaseReservation(_registeredJobId);

                // The assignment dies with the job (#79). Only a board delete used to
                // clear one, so a job that ended any other way left its crew recorded
                // against an id that no longer exists: the store grew orphans for the
                // life of the save, and a reused or re-created id could read back an
                // assignment nobody made.
                Dispatch.AssignmentStore.Instance.Unassign(_registeredJobId);
            }
        }

        public override List<TrackReservation> GetRequiredTrackReservations() =>
            new List<TrackReservation>();

        // DLE keeps its chains out of the vanilla save (see DirectHaulSaveFilterPatch).
        public override JobDefinitionDataBase GetJobDefinitionSaveData() => null;
    }
}
