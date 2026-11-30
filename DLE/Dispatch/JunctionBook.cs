using DV.Utils;
using System;
using System.Collections.Generic;

namespace DLE.Dispatch
{
    /// <summary>
    /// The switch inventory: every junction on the railway by registry index (the game's
    /// own ordered array, identical on every machine), with live branch state. Pure game
    /// data: works with no signals mod installed. Board throws ride Junction.Switch,
    /// which the Multiplayer mod already syncs; manual lever throws reach us through the
    /// game's own Switched event, no patching needed.
    /// </summary>
    public static class JunctionBook
    {
        /// <summary>Fields are lower-case on purpose: these rows go to the board as JSON.</summary>
        public class JunctionInfo
        {
            public int index;      // position in the game's ordered junction array
            public string id;      // junctionIdLong, e.g. W-0507 or S-0362-IMW
            public float x;
            public float z;
            public int branch;     // selectedBranch
            public int branches;   // outBranches.Count
        }

        /// <summary>Bumped on every switch throw and on railway appear/disappear, so
        /// callers can skip rebuilding payloads for a railway that has not moved.</summary>
        public static int Version;

        /// <summary>Counts successful rebuilds. A reload of the SAME save rebuilds the
        /// same railway under a possibly different world origin, so anything that bakes
        /// positions in (the board's geometry copy, TrackMap's bytes) keys its staleness
        /// off this, not off the track hash.</summary>
        public static int BuildCount { get; private set; }

        private static Junction[] _junctions = Array.Empty<Junction>();

        /// <summary>The live array, registry-ordered. TrackMap builds its switch-leg
        /// geometry from this so ONE indexing rules every feed.</summary>
        internal static Junction[] Junctions
        {
            get { EnsureHooked(); return _junctions; }
        }

        public static List<JunctionInfo> All()
        {
            EnsureHooked();
            var outp = new List<JunctionInfo>(_junctions.Length);
            var move = WorldMover.currentMove;
            for (int i = 0; i < _junctions.Length; i++)
            {
                var j = _junctions[i];
                if (j == null) continue;
                var p = j.position - move;
                outp.Add(new JunctionInfo
                {
                    index = i,
                    id = j.junctionData.junctionIdLong,
                    x = (float)Math.Round(p.x, 1),
                    z = (float)Math.Round(p.z, 1),
                    branch = j.selectedBranch,
                    branches = j.outBranches?.Count ?? 0,
                });
            }
            return outp;
        }

        /// <summary>
        /// Build the inventory and subscribe to throws. Callable repeatedly: a dead
        /// first entry means the old world's junctions were destroyed, so rebuild and
        /// resubscribe against the new world's array.
        /// </summary>
        public static void EnsureHooked()
        {
            if (_junctions.Length > 0 && _junctions[0] != null) return;
            int had = _junctions.Length;
            try
            {
                var reg = SingletonBehaviour<RailTrackRegistryBase>.Instance;
                _junctions = reg != null ? reg.OrderedJunctions : Array.Empty<Junction>();
            }
            catch { _junctions = Array.Empty<Junction>(); }
            foreach (var j in _junctions)
            {
                if (j == null) continue;
                j.Switched -= OnSwitched;  // resubscribe-safe across reloads
                j.Switched += OnSwitched;
            }
            if (_junctions.Length > 0)
            {
                Version++;
                BuildCount++;
                Main.Log($"[Rails] junction book built: {_junctions.Length} switches.");
            }
            // A railway that disappeared is a change too: without this bump a client
            // polling by version would keep showing the dead world's switches.
            else if (had > 0) Version++;
        }

        private static void OnSwitched(Junction.SwitchMode mode, int branch) => Version++;

        public class ThrowResult
        {
            public int Status = 200;
            public string Error;
            public JunctionInfo Junction;
        }

        /// <summary>
        /// Throw a switch from the board: to the given branch, or the next one when none
        /// is given. Refused while a car stands over it, because moving the points under a
        /// car derails it. Junction.Switch fires the same Switched event as the lever, so
        /// the Multiplayer mod relays it to every client.
        /// </summary>
        public static ThrowResult Throw(int index, int? branch)
        {
            EnsureHooked();
            if (index < 0 || index >= _junctions.Length || _junctions[index] == null)
                return new ThrowResult { Status = 404, Error = $"no switch with index {index}" };
            var j = _junctions[index];
            var id = j.junctionData.junctionIdLong;
            int count = j.outBranches?.Count ?? 0;
            if (count < 2) return new ThrowResult { Status = 409, Error = $"{id} has nowhere else to go" };

            int target = branch ?? (j.selectedBranch + 1) % count;
            if (target < 0 || target >= count)
                return new ThrowResult { Status = 400, Error = $"{id} has branches 0 to {count - 1}" };

            if (target != j.selectedBranch)
            {
                if (CarOver(j, out var carId))
                    return new ThrowResult { Status = 409, Error = $"{carId} is standing on {id}" };
                j.Switch(Junction.SwitchMode.REGULAR, (byte)target);
                Main.LogAlways($"[Rails] board threw {id} to branch {target}.");
            }
            return new ThrowResult { Junction = All().Find(r => r.index == index) };
        }

        // A car whose body reaches the junction point, with a few metres of margin for
        // the bogie and coupler overhang.
        private static bool CarOver(Junction j, out string carId)
        {
            carId = null;
            var pos = j.position;
            var reg = TrainCarRegistry.Instance;
            if (reg?.logicCarToTrainCar == null) return false;
            foreach (var tc in reg.logicCarToTrainCar.Values)
            {
                if (tc == null) continue;
                float half = 10f;
                try { if (tc.logicCar != null) half = tc.logicCar.length / 2f; } catch { }
                if (UnityEngine.Vector3.Distance(tc.transform.position, pos) < half + 4f)
                {
                    try { carId = tc.ID; } catch { carId = "a car"; }
                    return true;
                }
            }
            return false;
        }
    }
}
