using Signals.Game;
using Signals.Game.Controllers;
using System;
using System.Collections.Generic;
// The game's own Assembly-CSharp has a global Signal type that outranks the
// using-import, so the framework's Signal needs a distinct alias.
using WizSignal = Signals.Game.Signal;

namespace DLE.Dispatch
{
    /// <summary>
    /// The only DLE code that touches Signals.Game (the WhistleWiz framework, pinned
    /// v1.1.3). It lives in its own assembly so the core mod loads perfectly well without
    /// the DV Signals mod installed; DLE loads this by reflection once the framework is
    /// confirmed present, and it hands the core plain data and delegates in return.
    ///
    /// Semantics, not aspect ids: stop = the current aspect disallows passing, clear =
    /// the signal's always-true fallback (last index), caution = anything between. Packs
    /// own the looks; which one a player loaded must not matter to dispatch.
    ///
    /// Holding takes a signal to FullManual at its most restrictive aspect, index 0 by
    /// the framework's own ordering rule. The call order is deliberate: ChangeAspect
    /// first, mode and override after, because the framework's MP relay serializes
    /// CurrentAspectIndex into its override packets, not the override itself, and the
    /// other order syncs a stale value to clients. Release hands the signal back to
    /// Automatic and forces one controller update, because the ~1s tick skips signals
    /// beyond 1.5 km of the camera and a released signal must not stay red for a
    /// dispatcher who is nowhere near it.
    /// </summary>
    public static class SignalsBridge
    {
        // The full read is EXPENSIVE (hundreds of controllers with position math), and
        // the old board paid it every push tick: 43ms a tick on the owner's lag meter.
        // The list is built once per world and kept fresh by the framework's own change
        // events instead, so a read is a cached list and an aspect change is O(1).
        //
        // Events resolve rows by Signal IDENTITY, never by name: names can collide
        // (the default pack names every station's first entry signal the same), and the
        // collision-suffixed string keys exist only for the HTTP surface.
        private static List<SignalsLink.SignalInfo> _cache;
        private static Dictionary<WizSignal, SignalsLink.SignalInfo> _bySignal;
        private static Dictionary<string, WizSignal> _live;
        private static object _builtFor;  // the SignalManager the cache was built from
        private static bool _faultReported;

        public static void Init()
        {
            SignalsLink.GetAllFn = GetAll;
            SignalsLink.HoldFn = Hold;
            SignalsLink.ReleaseFn = Release;
            // Static Action FIELDS on the framework, not events: += only. The handlers
            // run inside the framework's own call stack (its update coroutine, junction
            // dispatch), so they must never throw: a DLE bug must not kill the Signals
            // mod. The bodies live in named methods so even a JIT failure against a
            // changed future surface lands in the catch instead of upstream.
            SignalManager.AspectChanged += (signal, aspect) =>
            { try { OnAspectChanged(signal); } catch (Exception ex) { Fault(ex); } };
            SignalManager.OperationModeChanged += (signal, mode) =>
            { try { OnModeChanged(signal, mode); } catch (Exception ex) { Fault(ex); } };
        }

        private static void OnAspectChanged(WizSignal signal)
        {
            if (signal == null || _bySignal == null || !_bySignal.TryGetValue(signal, out var si)) return;
            Apply(si, signal);
            SignalsLink.Version++;
        }

        private static void OnModeChanged(WizSignal signal, SignalOperationMode mode)
        {
            if (signal == null || _bySignal == null || !_bySignal.TryGetValue(signal, out var si)) return;
            si.held = mode != SignalOperationMode.Automatic;
            SignalsLink.Version++;
        }

        private static void Fault(Exception ex)
        {
            if (_faultReported) return;
            _faultReported = true;
            Main.LogAlways($"[Signals] bridge event handler failed ({ex.GetType().Name}: {ex.Message}); live signal updates degraded until reload.");
        }

        private static SignalManager Manager()
        {
            if (!SignalManager.Running) return null;
            // Running is a framework latch that survives exit-to-menu, and reading
            // Instance AUTO-CREATES a stray manager outside a session. The station list
            // is this codebase's world-liveness check (empty at the menu, filled in
            // every live world, no cameras involved so a headless host still works).
            if (StationController.allStations == null || StationController.allStations.Count == 0) return null;
            var mgr = SignalManager.Instance;
            return mgr == null ? null : mgr;
        }

        private static void DropCache()
        {
            if (_cache != null) SignalsLink.Version++;
            _cache = null; _bySignal = null; _live = null; _builtFor = null;
        }

        private static List<SignalsLink.SignalInfo> GetAll()
        {
            var mgr = Manager();
            if (mgr == null)
            {
                DropCache();
                return new List<SignalsLink.SignalInfo>();
            }
            if (_cache != null && ReferenceEquals(_builtFor, mgr)) return _cache;

            var outp = new List<SignalsLink.SignalInfo>();
            var byKey = new Dictionary<string, SignalsLink.SignalInfo>(StringComparer.Ordinal);
            var bySignal = new Dictionary<WizSignal, SignalsLink.SignalInfo>();
            var live = new Dictionary<string, WizSignal>(StringComparer.Ordinal);
            var move = WorldMover.currentMove;
            foreach (var controller in mgr.AllControllers)
            {
                if (controller == null || !controller.Exists) continue;
                string junctionId = null;
                if (controller is JunctionSignalController jc && jc.Junction != null)
                    junctionId = jc.Junction.junctionData.junctionIdLong;
                var p = controller.Position - move;
                var x = (float)Math.Round(p.x, 1);
                var z = (float)Math.Round(p.z, 1);
                foreach (var signal in controller.AllSignals)
                {
                    if (signal == null) continue;
                    var key = signal.Name;
                    // Names are deterministic but not unique; suffix collisions the
                    // same way the old fork did. The suffixed key is the HTTP id.
                    if (byKey.ContainsKey(key))
                    {
                        int n = 2;
                        while (byKey.ContainsKey($"{key}#{n}")) n++;
                        key = $"{key}#{n}";
                    }
                    var si = new SignalsLink.SignalInfo
                    {
                        key = key,
                        x = x,
                        z = z,
                        type = controller.Type.ToString(),
                        junctionId = junctionId,
                    };
                    Apply(si, signal);
                    outp.Add(si);
                    byKey[key] = si;
                    bySignal[signal] = si;
                    live[key] = signal;
                }
            }
            // An empty registry means the world is still generating; drop any previous
            // world's cache and stay uncached so the next poll rebuilds.
            if (outp.Count == 0)
            {
                DropCache();
                return outp;
            }
            _cache = outp; _bySignal = bySignal; _live = live; _builtFor = mgr;
            SignalsLink.Version++;
            return outp;
        }

        private static void Apply(SignalsLink.SignalInfo si, WizSignal signal)
        {
            var aspect = signal.CurrentAspect;
            si.aspectId = aspect?.Id;
            si.held = signal.Operation != SignalOperationMode.Automatic;
            if (signal.IsOff || aspect == null) si.state = "off";
            else if (aspect.DisallowPassing) si.state = "stop";
            else si.state = signal.CurrentAspectIndex >= signal.AllAspects.Length - 1 ? "clear" : "caution";
        }

        private static bool Hold(string key)
        {
            var s = Find(key);
            if (s == null || s.AllAspects == null || s.AllAspects.Length == 0) return false;
            s.ChangeAspect(0);
            s.ChangeOperationMode(SignalOperationMode.FullManual);
            // The default override is already 0 (most restrictive), and re-setting an
            // unchanged override is a framework no-op; only a leftover non-zero
            // override needs resetting, and the aspect is already current when its
            // packet is built.
            if (s.ManualOverrideAspect != 0) s.SetAspectOverride(0);
            return true;
        }

        private static bool Release(string key)
        {
            var s = Find(key);
            if (s == null) return false;
            s.ChangeOperationMode(SignalOperationMode.Automatic);
            s.Controller?.Update(false, true);
            return true;
        }

        private static WizSignal Find(string key)
        {
            var mgr = Manager();
            if (mgr == null) return null;
            if (_live == null || !ReferenceEquals(_builtFor, mgr)) GetAll();
            return _live != null && _live.TryGetValue(key, out var s) ? s : null;
        }
    }
}
