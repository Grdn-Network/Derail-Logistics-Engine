using System;
using System.Collections.Generic;
using System.Linq;

namespace DLE.Dispatch
{
    /// <summary>
    /// DLE's link to the DV Signals mod (the WhistleWiz framework, v1.1.3+). Signals are
    /// ITS objects, not ours: they exist in the world, drivers read them, and the
    /// framework drives them on its own automatic logic. DLE reads them and, when a
    /// dispatcher holds one, takes it to FullManual at stop; releasing hands it straight
    /// back to automatic.
    ///
    /// The framework ships no API assembly; its public surface IS the API, so every type
    /// touching Signals.Game sits in DleSignalsBridge.dll and this core assembly holds
    /// nothing but plain data and delegates (#163 taught that lesson the hard way). No
    /// signals mod means no signals on the board: DLE does not invent its own.
    ///
    /// The board speaks semantics (stop/caution/clear), never pack aspect ids: packs own
    /// the looks, the framework owns the logic, and which pack a player loaded must not
    /// matter to dispatch.
    /// </summary>
    public static class SignalsLink
    {
        /// <summary>Plain snapshot of one signal, free of any Signals.Game type. Fields
        /// are lower-case on purpose: these rows go to the board as JSON.</summary>
        public class SignalInfo
        {
            public string key;        // framework signal name, #n-suffixed on collision
            public float x;
            public float z;
            public string state;      // stop | caution | clear | off (semantic, pack-free)
            public string aspectId;   // the pack's own aspect id, display and diagnosis only
            public bool held;         // operation mode != Automatic (a dispatcher owns it)
            public string type;       // framework SignalType role: Mainline, Entry, Exit,
                                      // ExitPax, ExitMainline, Spacing, Shunting, Distant,
                                      // Repeater, Other, NotSet
            public string junctionId; // game junctionIdLong when junction-anchored, else null
        }

        // Filled in by the bridge; all null when the Signals mod is absent.
        public static Func<List<SignalInfo>> GetAllFn;
        public static Func<string, bool> HoldFn;     // FullManual at stop
        public static Func<string, bool> ReleaseFn;  // back to Automatic

        /// <summary>Bumped by the bridge whenever any signal changes, so callers can
        /// skip rebuilding payloads for a railway that has not moved.</summary>
        public static int Version;

        public static bool Available => GetAllFn != null;
        public static bool Armed { get; private set; }
        private static bool _reported;
        private static bool _dead;
        private static bool _readFailReported;

        public static List<SignalInfo> All()
        {
            if (GetAllFn == null) return new List<SignalInfo>();
            try { return GetAllFn() ?? new List<SignalInfo>(); }
            catch (Exception ex)
            {
                // First failure goes to the always-on log: a surface mismatch against a
                // newer DVSignals would otherwise hide behind verbose logging while the
                // board reports available with an empty list.
                if (!_readFailReported)
                {
                    _readFailReported = true;
                    Main.LogAlways($"[Signals] read failed ({ex.GetType().Name}: {ex.Message}); likely a DVSignals build DLE was not built against. The signals list stays empty.");
                }
                else Main.Log($"[Signals] read failed: {ex.Message}");
                return new List<SignalInfo>();
            }
        }

        public static bool Hold(string key)
        {
            if (HoldFn == null) return false;
            try { return HoldFn(key); }
            catch (Exception ex) { Main.Log($"[Signals] hold failed: {ex.Message}"); return false; }
        }

        public static bool Release(string key)
        {
            if (ReleaseFn == null) return false;
            try { return ReleaseFn(key); }
            catch (Exception ex) { Main.Log($"[Signals] release failed: {ex.Message}"); return false; }
        }

        /// <summary>
        /// Arm the link if the Signals framework is loaded. Callable repeatedly: mods
        /// load in whatever order UMM pleases, so a first attempt can legitimately find
        /// nothing and a later one succeed. Unrecoverable failures latch instead.
        /// </summary>
        public static void TryInit()
        {
            if (Armed || _dead) return;
            try
            {
                // The old community fork ships a Signals.Game.dll too, with different
                // internals and no Signal class; with both mods present either can be
                // loaded, so probe every candidate for the framework's marker type.
                var candidates = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => a.GetName().Name == "Signals.Game").ToList();
                if (candidates.Count == 0)
                {
                    if (!_reported)
                    {
                        _reported = true;
                        Main.Log("[Signals] the DV Signals mod is not loaded; the Rails map will show switches only.");
                    }
                    return;
                }
                var game = candidates.FirstOrDefault(a => a.GetType("Signals.Game.Signal") != null);
                if (game == null)
                {
                    if (!_reported)
                    {
                        _reported = true;
                        Main.LogAlways("[Signals] an unsupported DV Signals build is installed; DLE needs WhistleWiz DVSignals v1.1.3 or newer. The Rails map will show switches only.");
                    }
                    return;
                }
                var dir = System.IO.Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
                var path = System.IO.Path.Combine(dir, "DleSignalsBridge.dll");
                if (!System.IO.File.Exists(path))
                {
                    _dead = true;
                    Main.LogAlways("[Signals] DleSignalsBridge.dll is missing from the mod folder; signals disabled.");
                    return;
                }
                var asm = System.Reflection.Assembly.LoadFrom(path);
                var type = asm.GetType("DLE.Dispatch.SignalsBridge");
                var init = type?.GetMethod("Init", System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.Static);
                if (init == null)
                {
                    _dead = true;
                    Main.LogAlways("[Signals] DleSignalsBridge.dll has no entry point; signals disabled.");
                    return;
                }
                init.Invoke(null, null);
                Armed = true;
                Main.LogAlways($"[Signals] DV Signals framework linked; {All().Count} signal(s) visible to dispatch.");
            }
            catch (Exception ex)
            {
                _dead = true;
                Main.LogAlways($"[Signals] link failed ({ex.GetType().Name}: {ex.Message}); signals disabled.");
            }
        }
    }
}
