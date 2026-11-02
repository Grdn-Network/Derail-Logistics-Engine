using DV.Utils;
using System;
using System.Collections.Generic;

namespace DLE.Dispatch
{
    /// <summary>
    /// The switch inventory: every junction on the railway by registry index (the game's
    /// own ordered array, identical on every machine), with live branch state. Pure game
    /// data: works with no signals mod installed. Dispatcher throws come later and ride
    /// Junction.Switch, which the Multiplayer mod already syncs; manual lever throws
    /// reach us through the game's own Switched event, no patching needed.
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
    }
}
