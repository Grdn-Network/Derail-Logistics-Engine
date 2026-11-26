using DV.ThingTypes;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DLE.Economy
{
    /// <summary>
    /// Builds each freight station's FacilityDef from the game's own cargo groups, then
    /// applies the economy.json overlay: recipes, required machines, catalysts, storage
    /// totals and the living-demand flags (#100). Military yards are excluded.
    /// </summary>
    public static class RecipeProvider
    {
        // Military yards stay out of the economy for 0.1 (configurable later).
        public static readonly HashSet<string> ExcludedYards =
            new HashSet<string>(StringComparer.Ordinal) { "MB", "HMB", "MFMB" };

        // Floor for the config version: anything below 2 predates the machines/catalysts
        // economy. The real requirement is whatever economy.default.json ships with (see
        // RequiredConfigVersion), so the code and the shipped default can't drift apart.
        private const int MinConfigVersion = 2;

        /// <summary>The version a user economy.json must reach, or 0 (migrate nothing)
        /// when there's no usable default to migrate to.</summary>
        private static int RequiredConfigVersion(string defaultPath)
        {
            if (!File.Exists(defaultPath)) return 0;
            try
            {
                var shipped = JsonConvert.DeserializeObject<EconomyOverlay>(File.ReadAllText(defaultPath));
                if (shipped == null) return 0;
                return Math.Max(MinConfigVersion, shipped.configVersion);
            }
            catch (Exception ex)
            {
                // Copying an unreadable default over the user's file would leave them
                // with neither; keep theirs.
                Main.LogAlways($"[Economy] economy.default.json failed to parse ({ex.Message}); economy.json is left as it is.");
                return 0;
            }
        }

        public static Dictionary<string, FacilityDef> BuildFacilities()
        {
            var result = new Dictionary<string, FacilityDef>(StringComparer.Ordinal);

            foreach (var sc in StationController.allStations)
            {
                var yardId = sc.stationInfo.YardID;
                if (ExcludedYards.Contains(yardId)) continue;
                var ruleset = sc.proceduralJobsRuleset;
                if (ruleset == null) continue;

                var inputs = CargoesOf(ruleset.inputCargoGroups);
                var outputs = CargoesOf(ruleset.outputCargoGroups);
                if (inputs.Count == 0 && outputs.Count == 0) continue;

                var facility = new FacilityDef
                {
                    YardId = yardId,
                    Inputs = inputs,
                    Outputs = outputs,
                };

                // The vanilla route table, straight from the same objects the game
                // routes with: each output group names its destination stations.
                if (ruleset.outputCargoGroups != null)
                {
                    foreach (var group in ruleset.outputCargoGroups)
                    {
                        if (group?.cargoTypes == null || group.stations == null) continue;
                        var dests = group.stations
                            .Where(s => s?.stationInfo?.YardID != null)
                            .Select(s => s.stationInfo.YardID)
                            .Where(y => !ExcludedYards.Contains(y) && y != yardId)
                            .ToList();
                        if (dests.Count == 0) continue;
                        foreach (var cargo in group.cargoTypes)
                        {
                            if (!facility.RouteMap.TryGetValue(cargo, out var set))
                                facility.RouteMap[cargo] = set = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var d in dests) set.Add(d);
                        }
                    }
                }

                // Default recipe: consume one of each input to make one of each output.
                // The shipped economy.json replaces these with real recipes; a station
                // it does not cover keeps this derived placeholder.
                if (outputs.Count > 0 && inputs.Count > 0)
                {
                    facility.Recipes.Add(new RecipeDef
                    {
                        Inputs = inputs.Select(c => new CargoStack(c, 1f)).ToList(),
                        Outputs = outputs.Select(c => new CargoStack(c, 1f)).ToList(),
                    });
                }

                result[yardId] = facility;
            }

            // Second pass: vanilla authors routes on BOTH sides and they are not
            // perfectly symmetric (OWC's methane output group lists CS, OWN's does not,
            // while CS's input group names both wells as sources). A station's input
            // groups name their SOURCE stations, so each one is also a route from that
            // source here. The table is the union of both directions.
            foreach (var sc in StationController.allStations)
            {
                var destYard = sc.stationInfo.YardID;
                if (ExcludedYards.Contains(destYard)) continue;
                var groups = sc.proceduralJobsRuleset?.inputCargoGroups;
                if (groups == null) continue;
                foreach (var group in groups)
                {
                    if (group?.cargoTypes == null || group.stations == null) continue;
                    foreach (var srcController in group.stations)
                    {
                        var srcYard = srcController?.stationInfo?.YardID;
                        if (srcYard == null || srcYard == destYard) continue;
                        if (!result.TryGetValue(srcYard, out var srcFacility)) continue;
                        foreach (var cargo in group.cargoTypes)
                        {
                            if (!srcFacility.RouteMap.TryGetValue(cargo, out var set))
                                srcFacility.RouteMap[cargo] = set = new HashSet<string>(StringComparer.Ordinal);
                            set.Add(destYard);
                        }
                    }
                }
            }

            return result;
        }

        private static List<CargoType> CargoesOf(List<CargoGroup> groups)
        {
            var set = new List<CargoType>();
            if (groups == null) return set;
            foreach (var g in groups)
                if (g?.cargoTypes != null)
                    foreach (var c in g.cargoTypes)
                        if (!set.Contains(c)) set.Add(c);
            return set;
        }

        /// <summary>World tuning from economy.json's "settings" block; defaults when the
        /// file or block is absent. Refreshed by every ApplyOverlay (load and reload).</summary>
        public static TuningDef Tuning { get; private set; } = new TuningDef();

        public static void ApplyOverlay(Dictionary<string, FacilityDef> facilities, string modPath)
        {
            var path = Path.Combine(modPath, "economy.json");
            if (!File.Exists(path)) { Tuning = new TuningDef(); ApplyExclusions(facilities); return; }

            EconomyOverlay overlay;
            try
            {
                overlay = JsonConvert.DeserializeObject<EconomyOverlay>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                // Keep the last-good tuning: resetting it before the parse meant a single
                // stray comma reverted every rate to defaults on reload while the log
                // claimed the file was merely "ignored".
                Main.LogAlways($"[Economy] economy.json failed to parse, keeping the previous settings: {ex.Message}");
                ApplyExclusions(facilities);
                return;
            }

            // Config migration (#100): a file older than the shipped default can't describe
            // what the current economy needs. Back the user file up and start from the
            // shipped default. The backup is named by version, so a second migration
            // never overwrites the hand edits saved by the first.
            var defaultPath = Path.Combine(modPath, "economy.default.json");
            int required = RequiredConfigVersion(defaultPath);
            if (overlay != null && overlay.configVersion < required)
            {
                int was = overlay.configVersion;
                var backup = $"economy.json.v{was}.bak";
                var backupPath = Path.Combine(modPath, backup);
                // The default is staged beside economy.json and read back before the
                // user's file is touched, so a copy that fails part way (a full disk)
                // leaves a broken staging file, not a broken economy.json.
                var staged = path + ".new";
                try
                {
                    File.Copy(path, backupPath, overwrite: true);
                    File.Copy(defaultPath, staged, overwrite: true);
                    var fresh = JsonConvert.DeserializeObject<EconomyOverlay>(File.ReadAllText(staged));
                    // A default that still reads as too old would migrate again on the
                    // next load and overwrite this backup with a copy of itself.
                    if (fresh == null || fresh.configVersion < required)
                        throw new InvalidDataException("the copied default did not read back as configVersion " + required);
                    File.Delete(path);
                    File.Move(staged, path);
                    overlay = fresh;
                    Main.LogAlways($"[Economy] economy.json was configVersion {was}, older than the shipped default ({required}); replaced with the default. Your old file is {backup}; port custom edits into the new shape.");
                }
                catch (Exception ex)
                {
                    // Whichever step failed, economy.json must end up as the user's file.
                    try
                    {
                        if (!File.Exists(path) && File.Exists(backupPath)) File.Copy(backupPath, path);
                        if (File.Exists(staged)) File.Delete(staged);
                    }
                    catch { }
                    Main.LogAlways($"[Economy] could not migrate economy.json ({ex.Message}); running with the old file (configVersion {was}, the default is {required}).");
                }
            }

            if (overlay == null) { Tuning = new TuningDef(); ApplyExclusions(facilities); return; }
            Tuning = overlay.settings ?? new TuningDef();
            if (overlay.stations == null && overlay.defaults == null) { ApplyExclusions(facilities); return; }

            // Global defaults first: the baseline for every facility.
            if (overlay.defaults != null)
                foreach (var facility in facilities.Values)
                    ApplyDefaults(facility, overlay.defaults);

            if (overlay.stations != null)
                foreach (var kv in overlay.stations)
                {
                    if (!facilities.TryGetValue(kv.Key, out var facility))
                    {
                        // No auto-derived facility for this yard id: usually a typo. Say so,
                        // because the intended real station silently keeps its defaults.
                        Main.LogAlways($"[Economy] economy.json station '{kv.Key}' has no auto-derived facility (typo'd yard id?); its overrides apply to an inert entry.");
                        facility = new FacilityDef { YardId = kv.Key };
                        ApplyDefaults(facility, overlay.defaults);
                        facilities[kv.Key] = facility;
                    }
                    var so = kv.Value;
                    if (so.totalCap.HasValue) facility.TotalCap = so.totalCap.Value;
                    else if (so.defaultCap.HasValue) { facility.TotalCap = so.defaultCap.Value * 2f; _legacyDefaultCapSeen = true; }
                    if (so.caps != null) _legacyCapsSeen = true;
                    if (so.boosters != null) _legacyBoostersSeen = true;
                    if (so.recipes != null)
                        facility.Recipes = so.recipes.Select(ToRecipe).Where(r => r != null).ToList();
                    facility.Role = ParseRole(so.role, facility.Role);
                    if (so.remoteLoad.HasValue) facility.RemoteLoad = so.remoteLoad.Value;
                    if (so.remoteUnload.HasValue) facility.RemoteUnload = so.remoteUnload.Value;
                    if (so.remoteSecondsPerCar.HasValue) facility.RemoteSecondsPerCar = so.remoteSecondsPerCar.Value;
                    if (so.source.HasValue) facility.IsSource = so.source.Value;
                    if (so.consumesStock.HasValue) facility.ConsumesStock = so.consumesStock.Value;
                    if (so.emitsScrap.HasValue) facility.EmitsScrap = so.emitsScrap.Value;
                    if (so.importHub.HasValue) facility.IsImportHub = so.importHub.Value;
                    if (so.machines != null)
                        facility.Machines = so.machines
                            .Where(name => TryCargo(name, out _))
                            .Select(name => { TryCargo(name, out var c); return c; })
                            .ToList();
                    if (so.catalysts != null)
                        facility.Catalysts = so.catalysts
                            .Where(name => CargoCategories.TryGet(name, out _) || TryCargo(name, out _))
                            .ToList();
                    if (so.routes != null)
                        foreach (var route in so.routes)
                        {
                            // Route additions accept a cargo or a category; destinations
                            // ADD to the vanilla table, they never remove from it.
                            var cargos = CargoCategories.TryGet(route.Key, out var members)
                                ? (IEnumerable<CargoType>)members
                                : TryCargo(route.Key, out var single) ? new[] { single } : Array.Empty<CargoType>();
                            foreach (var cargo in cargos)
                            {
                                if (!facility.RouteMap.TryGetValue(cargo, out var set))
                                    facility.RouteMap[cargo] = set = new HashSet<string>(StringComparer.Ordinal);
                                foreach (var dest in route.Value ?? new List<string>())
                                    if (!string.IsNullOrEmpty(dest) && dest != facility.YardId)
                                        set.Add(dest);
                            }
                        }
                }

            if (_legacyCapsSeen)
            {
                Main.LogAlways("[Economy] economy.json still sets per-cargo 'caps': storage is ONE shared pool per station (#92), so those entries are ignored. Set 'totalCap' instead.");
                _legacyCapsSeen = false;
            }
            if (_legacyDefaultCapSeen)
            {
                Main.LogAlways("[Economy] economy.json still uses 'defaultCap': it now counts as HALF the station total (doubled on read, matching the storage conversion). Rename it to 'totalCap' with the doubled value to silence this.");
                _legacyDefaultCapSeen = false;
            }
            if (_legacyBoostersSeen)
            {
                Main.LogAlways("[Economy] economy.json still defines 'boosters': the 0.44 economy replaced them with 'machines' (required equipment) and 'catalysts'. The entries are ignored.");
                _legacyBoostersSeen = false;
            }

            foreach (var f in facilities.Values)
            {
                // A source produces on the clock: whatever recipe was auto-derived from
                // its cargo groups would gate production on deliveries, so it goes. Its
                // DEMAND narrows to what it actually uses: required machines plus
                // catalyst cargos (the raw derived inputs carry vanilla flavor nothing
                // at a source consumes, which mis-routed real hauls).
                if (f.IsSource)
                {
                    if (f.Recipes.Count > 0) f.Recipes.Clear();
                    f.Inputs = f.Machines
                        .Concat(CatalystCargos(f))
                        .Distinct()
                        .ToList();
                }
                // A consumer eats whatever arrives; a derived one-of-all-34 recipe is
                // noise that can never run. Overlay recipes (if any) survive.
                else if (f.ConsumesStock && !HasOverlayRecipes(overlay, f.YardId))
                {
                    f.Recipes.Clear();
                }
                // The import hub's derived 37-in-33-out placeholder likewise never runs;
                // its real behavior is the export-scaled import rate.
                if (f.IsImportHub) f.Recipes.Clear();

                // Machine and catalyst cargos must register as demand everywhere they
                // are used, or the director never routes replacement hauls there.
                foreach (var needed in f.Machines.Concat(CatalystCargos(f)))
                    if (!f.Inputs.Contains(needed))
                        f.Inputs.Add(needed);
            }

            // Warn when a role contradicts the station's derived economy, so a config
            // typo that silently strands stock or starves inputs is visible in the log.
            foreach (var f in facilities.Values)
            {
                if (f.Role == ServiceRole.Unload && f.Outputs.Count > 0)
                    Main.LogAlways($"[Economy] {f.YardId}: role=unload but it produces " +
                                   $"{string.Join(", ", f.Outputs)}; those never ship.");
                if (f.Role == ServiceRole.Load && f.Inputs.Count > 0)
                    Main.LogAlways($"[Economy] {f.YardId}: role=load but it consumes " +
                                   $"{string.Join(", ", f.Inputs)}; those never arrive.");
            }
            ApplyExclusions(facilities);
            WireEmptyContainers(facilities);
            WireCityScrap(facilities);
            NormalizeCategories(facilities);
            AuditRoutes(facilities);
            Main.Log($"[Economy] applied economy.json overlay ({overlay.stations?.Count ?? 0} station(s)).");
        }

        /// <summary>
        /// One-cargo bundles (#100 ruling): tools, electronics and chemicals collapse to
        /// their canonical cargo everywhere a facility references them, so outputs,
        /// demand, routes and recipes all point at the single pile the stock layer keeps.
        /// Route destinations merge across brands (the union of every brand's routes).
        /// </summary>
        private static void NormalizeCategories(Dictionary<string, FacilityDef> facilities)
        {
            foreach (var f in facilities.Values)
            {
                // Brands stay in the lists (owner ruling 2026-07-27). The harbor's import
                // rotation walks them to bring real variety into the world, and the board
                // groups them back into one row per family. Only PRODUCTION canonicalises,
                // so anything made inland is the domestic brand.
                f.Outputs = f.Outputs.Distinct().ToList();
                f.Inputs = f.Inputs.Distinct().ToList();

                foreach (var key in f.RouteMap.Keys.ToList())
                {
                    var canonical = CargoCategories.Canon(key);
                    if (canonical == key) continue;
                    if (!f.RouteMap.TryGetValue(canonical, out var set))
                        f.RouteMap[canonical] = set = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var dest in f.RouteMap[key]) set.Add(dest);
                    f.RouteMap.Remove(key);
                }

                foreach (var recipe in f.Recipes)
                {
                    foreach (var stack in recipe.Inputs)
                        if (stack.Category == null) stack.Cargo = CargoCategories.Canon(stack.Cargo);
                    foreach (var stack in recipe.Outputs)
                        stack.Cargo = CargoCategories.Canon(stack.Cargo);
                }
            }
        }

        /// <summary>
        /// The mod only works when every recipe input, machine and catalyst can actually
        /// ARRIVE where it is needed: a producer must exist whose route table reaches the
        /// consumer. Gaps log unconditionally, naming the fix (a "routes" entry in
        /// economy.json), instead of silently starving a recipe forever.
        /// </summary>
        private static void AuditRoutes(Dictionary<string, FacilityDef> facilities)
        {
            bool Reachable(string destYard, CargoType cargo) =>
                facilities.Values.Any(p =>
                    p.YardId != destYard && p.Outputs.Contains(cargo) && p.CanSend(cargo, destYard));

            bool AnyReachable(string destYard, IEnumerable<CargoType> members) =>
                members.Any(m => Reachable(destYard, m));

            foreach (var f in facilities.Values)
            {
                foreach (var recipe in f.Recipes)
                {
                    foreach (var input in recipe.Inputs)
                    {
                        bool ok = input.Category != null && CargoCategories.TryGet(input.Category, out var members)
                            ? AnyReachable(f.YardId, members)
                            : Reachable(f.YardId, input.Cargo) || f.Produces(input.Cargo);
                        if (!ok)
                            Main.LogAlways($"[Economy] ROUTE GAP: no producer routes {input.Display} to {f.YardId}; its recipe will starve. Add a \"routes\" entry in economy.json at the producing station.");
                    }
                }
                foreach (var machine in f.Machines)
                    if (!Reachable(f.YardId, machine))
                        Main.LogAlways($"[Economy] ROUTE GAP: no producer routes {machine} to {f.YardId}; the site cannot get replacement machines.");
                if (f.Catalysts.Count > 0 && !AnyReachable(f.YardId, CatalystCargos(f)))
                    Main.LogAlways($"[Economy] ROUTE GAP: no producer routes any catalyst ({string.Join(", ", f.Catalysts)}) to {f.YardId}.");

                // The other direction: something this station makes that no station on
                // its routes has a use for stays in its storage and, at a source, stops
                // production once storage fills. The import hub skips these on its own.
                if (f.IsImportHub) continue;
                foreach (var output in f.Outputs.Where(o => !CargoCategories.IsEmptyContainer(o) || f.ConsumesStock))
                    if (!f.HasTaker(facilities.Values, output))
                        Main.LogAlways($"[Economy] NO TAKER: nothing on {f.YardId}'s routes uses {output}; it will pile up there. Give a station on its route a recipe, machine or catalyst that uses it, or add a \"routes\" entry.");
            }
        }

        private static bool HasOverlayRecipes(EconomyOverlay overlay, string yardId) =>
            overlay.stations != null &&
            overlay.stations.TryGetValue(yardId, out var so) &&
            so.recipes != null && so.recipes.Count > 0;

        private static IEnumerable<CargoType> CatalystCargos(FacilityDef f)
        {
            foreach (var name in f.Catalysts)
            {
                if (CargoCategories.TryGet(name, out var members))
                    foreach (var m in members) yield return m;
                else if (Enum.TryParse<CargoType>(name, out var cargo))
                    yield return cargo;
            }
        }

        /// <summary>
        /// Spent containers ship back to the harbour (#116).
        ///
        /// Runs AFTER exclusions on purpose. The twelve Empty cargos stay excluded from
        /// the vanilla derivation, because letting them into the derived input lists would
        /// invent demand for empties at stations that only ever produce them. Instead any
        /// facility that consumes a containerised cargo gains the matching empty as an
        /// OUTPUT, routed to the import hub, so the director offers a run to clear them
        /// and nothing else changes.
        ///
        /// Storage is deliberately not special-cased: empties compete for the station
        /// total like any other cargo, so a yard nobody clears fills up and stops
        /// accepting deliveries. That pressure is the point (owner ruling 2026-07-27).
        /// </summary>
        /// <summary>
        /// A station flagged emitsScrap makes ScrapMetal and ScrapWood as it consumes,
        /// so both belong in its OUTPUTS: the board's options, the car spawner and the
        /// route fallback all read outputs, and scrap missing from them meant a city
        /// with a scrap pile it could never ship (the only hauls leaving were logi).
        /// </summary>
        private static void WireCityScrap(Dictionary<string, FacilityDef> facilities)
        {
            foreach (var f in facilities.Values)
            {
                if (!f.EmitsScrap) continue;
                if (!f.Outputs.Contains(DV.ThingTypes.CargoType.ScrapMetal)) f.Outputs.Add(DV.ThingTypes.CargoType.ScrapMetal);
                if (!f.Outputs.Contains(DV.ThingTypes.CargoType.ScrapWood)) f.Outputs.Add(DV.ThingTypes.CargoType.ScrapWood);
            }
        }

        private static void WireEmptyContainers(Dictionary<string, FacilityDef> facilities)
        {
            var hub = facilities.Values.FirstOrDefault(f => f.IsImportHub)?.YardId;
            if (hub == null)
            {
                Main.LogAlways("[Economy] no import hub in this world; empty containers have nowhere to go and stay unshippable.");
                return;
            }

            int wired = 0;
            foreach (var f in facilities.Values)
            {
                if (f.YardId == hub) continue; // the harbour is where they end up
                var empties = new HashSet<CargoType>();
                foreach (var input in f.Inputs)
                {
                    var empty = CargoCategories.EmptyLeftBy(input);
                    if (empty != null) empties.Add(empty.Value);
                }
                // Recipe inputs count too: a factory eats containers its accept-list may
                // describe as a category rather than a concrete cargo.
                foreach (var recipe in f.Recipes)
                    foreach (var stack in recipe.Inputs)
                        foreach (var member in stack.Category != null && CargoCategories.TryGet(stack.Category, out var ms)
                                     ? (IEnumerable<CargoType>)ms : new[] { stack.Cargo })
                        {
                            var empty = CargoCategories.EmptyLeftBy(member);
                            if (empty != null) empties.Add(empty.Value);
                        }

                foreach (var empty in empties)
                {
                    if (!f.Outputs.Contains(empty)) f.Outputs.Add(empty);
                    if (!f.RouteMap.TryGetValue(empty, out var dests))
                        f.RouteMap[empty] = dests = new HashSet<string>(StringComparer.Ordinal);
                    dests.Add(hub);
                    wired++;
                }
            }

            // The hub accepts every empty back, whatever brand it is.
            if (facilities.TryGetValue(hub, out var hubDef))
                foreach (var empty in CargoCategories.TryGet("EmptyContainers", out var all) ? all : new CargoType[0])
                    if (!hubDef.Inputs.Contains(empty)) hubDef.Inputs.Add(empty);

            if (wired > 0)
                Main.Log($"[Economy] empty containers wired: {wired} station-cargo route(s) back to {hub}.");
        }

        /// <summary>
        /// Strip excluded cargo (settings.excludedCargos) from every facility: outputs,
        /// inputs and recipes. A recipe left without inputs or outputs is removed;
        /// the facility then behaves as the source or sink it really is.
        /// </summary>
        private static void ApplyExclusions(Dictionary<string, FacilityDef> facilities)
        {
            var excluded = new HashSet<CargoType>();
            foreach (var name in Tuning.excludedCargos ?? new List<string>())
                if (TryCargo(name, out var c)) excluded.Add(c);
            if (excluded.Count == 0) return;
            foreach (var f in facilities.Values)
            {
                f.Outputs.RemoveAll(excluded.Contains);
                f.Inputs.RemoveAll(excluded.Contains);
                foreach (var key in f.RouteMap.Keys.Where(excluded.Contains).ToList())
                    f.RouteMap.Remove(key);
                foreach (var r in f.Recipes)
                {
                    r.Inputs.RemoveAll(s => s.Category == null && excluded.Contains(s.Cargo));
                    r.Outputs.RemoveAll(s => excluded.Contains(s.Cargo));
                }
                f.Recipes.RemoveAll(r => r.Inputs.Count == 0 || r.Outputs.Count == 0);
            }
        }

        private static bool _legacyCapsSeen;
        private static bool _legacyDefaultCapSeen;
        private static bool _legacyBoostersSeen;

        private static void ApplyDefaults(FacilityDef f, OverlayDefaults d)
        {
            if (d == null) return;
            f.Role = ParseRole(d.role, f.Role);
            if (d.remoteLoad.HasValue) f.RemoteLoad = d.remoteLoad.Value;
            if (d.remoteUnload.HasValue) f.RemoteUnload = d.remoteUnload.Value;
            if (d.remoteSecondsPerCar.HasValue) f.RemoteSecondsPerCar = d.remoteSecondsPerCar.Value;
            if (d.totalCap.HasValue) f.TotalCap = d.totalCap.Value;
            else if (d.defaultCap.HasValue) { f.TotalCap = d.defaultCap.Value * 2f; _legacyDefaultCapSeen = true; }
        }

        private static ServiceRole ParseRole(string s, ServiceRole fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            switch (s.Trim().ToLowerInvariant())
            {
                case "load": return ServiceRole.Load;
                case "unload": return ServiceRole.Unload;
                case "both": return ServiceRole.Both;
                default:
                    Main.LogAlways($"[Economy] unknown role '{s}' in economy.json, using {fallback}. Fix the typo or the override is silently ignored.");
                    return fallback;
            }
        }

        private static RecipeDef ToRecipe(RecipeOverlay ro)
        {
            var recipe = new RecipeDef();
            if (ro.inputs != null)
                foreach (var i in ro.inputs)
                {
                    // Inputs accept category names (Tools, Electronics, Clothing,
                    // Chemicals, Gases): any member brand satisfies and is consumed.
                    if (CargoCategories.TryGet(i.Key, out _))
                        recipe.Inputs.Add(new CargoStack(i.Key, i.Value));
                    else if (TryCargo(i.Key, out var cargo))
                        recipe.Inputs.Add(new CargoStack(cargo, i.Value));
                }
            if (ro.outputs != null)
                foreach (var o in ro.outputs)
                {
                    // Outputs stay concrete: production credits the vanilla-true
                    // domestic brand; the category applies when goods are USED.
                    if (CargoCategories.TryGet(o.Key, out _))
                        Main.LogAlways($"[Economy] recipe output '{o.Key}' is a category; outputs must be a concrete cargo. Entry skipped.");
                    else if (TryCargo(o.Key, out var cargo))
                        recipe.Outputs.Add(new CargoStack(cargo, o.Value));
                }
            return recipe;
        }

        private static bool TryCargo(string name, out CargoType cargo)
        {
            if (Enum.TryParse(name, out cargo)) return true;
            Main.LogAlways($"[Economy] unknown cargo '{name}' in economy.json, skipped. A typo here silently drops the entry.");
            return false;
        }
    }
}
