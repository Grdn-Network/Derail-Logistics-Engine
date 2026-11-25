using DV.Utils;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace DLE.Dispatch
{
    /// <summary>
    /// The Rails map data: the real railway, read-only. Geometry comes from the game's
    /// own registries and is built ONCE per world (the scan-once rule), cached as
    /// serialized bytes keyed by the track hash. Traffic (consists, occupied tracks) is
    /// sampled per request and rides the board's 2 second payload cache. Live switch and
    /// signal state ride their own feeds (JunctionBook, SignalsLink). Nothing here
    /// mutates anything.
    /// </summary>
    internal static class TrackMap
    {
        // The whole railway is drawn, yards included (owner ruling): an earlier build
        // hid everything near stations and the map looked like it had holes in it. It
        // did. Zoom is what makes a yard workable; the picture is the actual railway.
        private const float ThinMeters = 10f;   // drop points closer than this together
        private const float StubMeters = 500f;  // how far a switch leg is sampled
        private const float StubThin = 12f;     // drop stub points closer than this

        private static byte[] _geometryBytes;
        private static string _geometryHash;
        // The board keeps the geometry it fetched, so staleness needs something the
        // track hash cannot give: loading a second save rebuilds the same railway with
        // the same hash, but the game may place the world at a different origin, which
        // this payload bakes in. JunctionBook.BuildCount is that something; it rides
        // the payload as `epoch` and the live junctions feed carries it too, so the
        // board refetches the moment they disagree.
        private static int _builtBook = -1;

        public static byte[] GeometryBytes()
        {
            string hash = null;
            try { hash = SingletonBehaviour<RailTrackRegistryBase>.Instance?.TracksHash; } catch { }
            // No hash, or a world still streaming in, means no railway worth baking:
            // the registry goes live SECONDS before stations and track names do, and a
            // map built in that window has no labels and no occupied paint. Answer
            // empty and stay unmemoized so the first ready world builds fresh.
            bool worldReady = false;
            try { worldReady = WorldStreamingInit.Instance != null && WorldStreamingInit.IsLoaded; } catch { }
            if (string.IsNullOrEmpty(hash) || !worldReady)
                return Encoding.UTF8.GetBytes("{\"hash\":null,\"epoch\":0,\"lines\":[],\"stations\":[],\"junctions\":[],\"bounds\":null}");
            var junctions = JunctionBook.Junctions;
            if (_geometryBytes != null && _geometryHash == hash && _builtBook == JunctionBook.BuildCount)
                return _geometryBytes;

            var move = WorldMover.currentMove;
            var names = new Dictionary<RailTrack, string>();
            try
            {
                foreach (var kv in RailTrackRegistry.LogicToRailTrack)
                    if (kv.Value != null && kv.Key?.ID != null) names[kv.Value] = kv.Key.ID.FullDisplayID;
            }
            catch { }

            // Station anchors, kept as labels on the map.
            var stations = new List<object>();
            foreach (var f in Economy.EconomyState.Instance.Facilities.Values.ToList())
            {
                var sc = StationController.GetStationByYardID(f.YardId);
                if (sc == null) continue;
                var sp = sc.transform.position - move;
                stations.Add(new { id = f.YardId, x = (float)Math.Round(sp.x, 1), z = (float)Math.Round(sp.z, 1) });
            }

            // EVERY rail goes out, as its REAL polyline: yards, sidings, the lot (full
            // RD, owner ruling). No synthetic double-track spreading: an earlier build
            // tried fanning parallels apart and drew combs. Real geometry, drawn heavy,
            // reads better, and zoom resolves parallels. Each line keeps its id so
            // occupied blocks paint and named tracks label themselves.
            var lines = new List<float[]>();
            var lineTrack = new List<string>();
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            var run = new List<float>();
            string runTrack = null;
            void Flush()
            {
                if (run.Count >= 4) { lines.Add(run.ToArray()); lineTrack.Add(runTrack); }
                run.Clear();
            }
            foreach (var rt in SingletonBehaviour<RailTrackRegistryBase>.Instance.OrderedRailtracks)
            {
                if (rt == null || rt.curve == null || rt.curve.pointCount < 2) continue;
                names.TryGetValue(rt, out var id);
                run.Clear();
                runTrack = id;
                float lx = 0f, lz = 0f; bool have = false;
                for (int i = 0; i < rt.curve.pointCount; i++)
                {
                    var bp = rt.curve[i];
                    if (bp == null) continue;
                    var p = bp.position - move;
                    // Thin the jitter: anything inside ThinMeters of the last kept point
                    // adds noise and payload without changing the drawn shape.
                    if (have && (p.x - lx) * (p.x - lx) + (p.z - lz) * (p.z - lz) < ThinMeters * ThinMeters) continue;
                    run.Add((float)Math.Round(p.x, 1));
                    run.Add((float)Math.Round(p.z, 1));
                    lx = p.x; lz = p.z; have = true;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                }
                // The LAST point always goes in, even when thinning would drop it: a
                // track's ends are its junctions, and the board matches line ends to
                // junction positions, so an endpoint ten metres short of its junction
                // reads as a track that does not reach its own switch.
                var endBp = rt.curve[rt.curve.pointCount - 1];
                if (endBp != null && have)
                {
                    var ep = endBp.position - move;
                    if ((ep.x - lx) * (ep.x - lx) + (ep.z - lz) * (ep.z - lz) > 0.01f)
                    {
                        run.Add((float)Math.Round(ep.x, 1));
                        run.Add((float)Math.Round(ep.z, 1));
                    }
                }
                Flush();
            }
            var lineOut = new List<object>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
                lineOut.Add(new { id = lineTrack[i], pts = lines[i] });

            // Switch geometry rides here, built once, never re-sent on live polls: a
            // short piece of every leg out of a junction, trunk included, each starting
            // AT the junction and running outward. The board paints the selected leg
            // solid and the others grey, so a dispatcher sees where a switch IS pointing
            // and where it COULD point without clicking anything (owner ruling). ONE
            // ordering rules every feed: the game's registry index, shared with the live
            // /api/v1/junctions rows and any future throw endpoint. The heading is the
            // approach rail's, so a glyph stands square to the way its track runs, and
            // all coordinates are ABSOLUTE, fixed at build: caching frame-relative
            // positions once slid every disc off the railway a little per origin shift.
            int stubFaults = 0;
            var js = new List<object>(junctions.Length);
            for (int i = 0; i < junctions.Length; i++)
            {
                var j = junctions[i];
                if (j == null) continue;
                var p = j.position - move;
                // dx/dz is the approach rail's AXIS, not a direction: its sense depends
                // on which end of the track the junction holds. Orient with it; never
                // route or face anything by it.
                float dx = 1f, dz = 0f;
                var approach = j.inBranch?.track;
                if (approach != null) Heading(approach, j.inBranch.first, out dx, out dz);
                var legs = new List<object>();
                try { BuildStubs(j, legs); } catch { stubFaults++; }
                js.Add(new
                {
                    index = i,
                    id = j.junctionData.junctionIdLong,
                    x = (float)Math.Round(p.x, 1),
                    z = (float)Math.Round(p.z, 1),
                    dx = (float)Math.Round(dx, 3),
                    dz = (float)Math.Round(dz, 3),
                    legs,
                });
            }

            var epoch = JunctionBook.BuildCount;
            // A build with missing pieces is served but NEVER baked: memoizing a map
            // without stations, names or switch legs would keep it broken all session.
            // It also says so: the board keeps a map until the epoch moves, so a
            // partial map stamped with a good epoch would stick just as surely there.
            bool partial = stations.Count == 0 || names.Count == 0 || stubFaults > 0;
            var payload = new
            {
                hash,
                epoch,
                partial,
                lines = lineOut,
                stations,
                junctions = js,
                bounds = new { minX, maxX, minZ, maxZ }
            };
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
            if (partial)
            {
                Main.Log($"[TrackMap] built against a world still settling ({stations.Count} station(s), "
                    + $"{names.Count} track name(s), {stubFaults} leg fault(s)); serving unmemoized.");
                return bytes;
            }
            _geometryBytes = bytes;
            _geometryHash = hash;
            _builtBook = epoch;
            Main.LogAlways($"[TrackMap] network built: {lineOut.Count} rail line(s), {js.Count} switch(es), "
                + $"{stations.Count} station(s), {_geometryBytes.Length / 1024}KB; the whole railway, yards included.");
            return _geometryBytes;
        }

        /// <summary>Unit heading of a rail at the end in question, so a mark standing on
        /// it can be pushed square to the way it runs.</summary>
        private static void Heading(RailTrack t, bool atFirstEnd, out float dx, out float dz)
        {
            dx = 1f; dz = 0f;
            try
            {
                var c = t.curve;
                int n = c.pointCount;
                if (n < 2) return;
                var a = atFirstEnd ? c[0].position : c[n - 2].position;
                var b = atFirstEnd ? c[1].position : c[n - 1].position;
                float ex = b.x - a.x, ez = b.z - a.z;
                float len = Mathf.Sqrt(ex * ex + ez * ez);
                if (len > 0.001f) { dx = ex / len; dz = ez / len; }
            }
            catch { }
        }

        private static void BuildStubs(Junction j, List<object> into)
        {
            var outs = j.outBranches;
            if (j.inBranch != null) AddStub(j.inBranch, -1, into);
            if (outs == null) return;
            for (int b = 0; b < outs.Count; b++) AddStub(outs[b], b, into);
        }

        private static void AddStub(Junction.Branch br, int leg, List<object> into)
        {
            if (br?.track?.curve == null) return;
            var move = WorldMover.currentMove;
            var c = br.track.curve;
            int n = c.pointCount;
            var pts = new List<float>();
            float run = 0f;
            Vector3 prev = default, kept = default; bool have = false;
            for (int k = 0; k < n && run < StubMeters; k++)
            {
                // Walk outward from the end that touches the junction.
                var bp = br.first ? c[k] : c[n - 1 - k];
                if (bp == null) continue;
                var q = bp.position - move;
                if (have) run += Vector3.Distance(prev, q);
                prev = q;
                // The first point IS the junction and always goes in; the rest are
                // thinned, because half a kilometre of raw curve points on every leg of
                // six hundred junctions is payload that says nothing new.
                if (have && Vector3.Distance(kept, q) < StubThin) continue;
                kept = q; have = true;
                pts.Add((float)Math.Round(q.x, 1));
                pts.Add((float)Math.Round(q.z, 1));
            }
            if (pts.Count >= 4)
            {
                into.Add(new
                {
                    branch = leg,
                    pts = pts.ToArray(),
                });
            }
        }

        public static object TrafficPayload()
        {
            // JobsManager and TrainCarRegistry AUTO-CREATE when read outside a world
            // (their AllowAutoCreate names them), and a board left on the Rails lens
            // keeps polling this through exit-to-menu and the next load, including a
            // former host's board while that machine loads into someone else's session.
            // No live world, no reads: answer an empty picture.
            bool live = false;
            try
            {
                live = WorldStreamingInit.Instance != null && WorldStreamingInit.IsLoaded
                    && StationController.allStations != null && StationController.allStations.Count > 0;
            }
            catch { }
            if (!live) return new { consists = new List<object>(), occupied = new List<string>() };
            try
            {
                var move = WorldMover.currentMove;
                var jobsManager = SingletonBehaviour<DV.Logic.Job.JobsManager>.Instance;

                // One pass over the jobs table instead of a linear GetJobOfCar scan per
                // car: at 360 cars that was 360 walks of every job's car list (#211).
                Dictionary<DV.Logic.Job.Car, string> carJobs = null;
                if (jobsManager != null)
                {
                    carJobs = new Dictionary<DV.Logic.Job.Car, string>();
                    foreach (var kv in jobsManager.jobToJobCars)
                    {
                        if (kv.Key == null || kv.Value == null) continue;
                        foreach (var jc in kv.Value)
                            if (jc != null) carJobs[jc] = kv.Key.ID;
                    }
                }

                var consists = new List<object>();
                var seen = new HashSet<Trainset>();
                var occupied = new HashSet<string>(StringComparer.Ordinal);
                foreach (var kv in TrainCarRegistry.Instance.logicCarToTrainCar)
                {
                    var car = kv.Key;
                    var tc = kv.Value;
                    if (car?.CurrentTrack?.ID?.FullDisplayID is string tid) occupied.Add(tid);
                    if (tc == null || tc.trainset == null || seen.Contains(tc.trainset)) continue;
                    seen.Add(tc.trainset);
                    var cars = tc.trainset.cars;
                    if (cars == null || cars.Count == 0) continue;
                    // Every car for itself (owner ruling, the RD way): true position,
                    // true length, its own heading, its own job. The board draws the
                    // vehicle, not a line between two ends.
                    var carsOut = new List<object>(cars.Count);
                    foreach (var c in cars)
                    {
                        if (c == null) continue;
                        var p = c.transform.position - move;
                        var f = c.transform.forward;
                        string jid = null;
                        if (c.logicCar != null && carJobs != null)
                            carJobs.TryGetValue(c.logicCar, out jid);
                        float len = 20f;
                        try { if (c.logicCar != null) len = c.logicCar.length; } catch { }
                        string type = null;
                        try { type = c.carLivery != null ? c.carLivery.id : null; } catch { }
                        string cid = null;
                        try { cid = c.ID; } catch { }
                        carsOut.Add(new
                        {
                            x = (float)Math.Round(p.x, 1),
                            z = (float)Math.Round(p.z, 1),
                            dx = (float)Math.Round(f.x, 2),
                            dz = (float)Math.Round(f.z, 2),
                            len = (float)Math.Round(len, 1),
                            loco = c.IsLoco,
                            id = cid,
                            type,
                            job = jid,
                        });
                    }
                    if (carsOut.Count > 0) consists.Add(new { cars = carsOut });
                }
                return new { consists, occupied = occupied.ToList() };
            }
            catch
            {
                // Menu or a world mid-teardown: an empty picture, not an error page.
                return new { consists = new List<object>(), occupied = new List<string>() };
            }
        }
    }
}
