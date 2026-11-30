using UnityModManagerNet;

namespace DLE
{
    /// <summary>
    /// Host preferences only. World tuning (starting stock, production pace, pool size
    /// and packing, director tick) lives in economy.json's "settings" block; haul sizing
    /// for auto-generation is fixed in EconomyDirector, and dispatcher-picked hauls are
    /// never bound by it.
    /// </summary>
    public class Settings : UnityModManager.ModSettings, IDrawable
    {
        // The per-station number IS the cap (owner ruling 2026-08-27, #217): a map-wide
        // total silently stalled all generation once ~60 untaken orders piled up at
        // singleplayer pace, and nothing anywhere said why. Priority orders that bump
        // stale paper come later.
        [Draw("Available booklets per station")]
        public int MaxOpenBookletsPerStation = 10;

        // The password IS the switch: set one and the board serves on the network
        // (LAN, port-forward, or a tunnel); leave it blank and the board is host-only.
        [Draw("Board password (set one to serve the board on the network)")]
        public string BoardPassword = "";

        // Change it when another mod wants 7246 (#226); applies on the next world load.
        [Draw("Board port")]
        public int BoardPort = 7246;

        // 0.8 ships the board as a pure data display (owner, 2026-10-31): the AI runs
        // the valley, the page is for watching it. Off = every mutating API call is
        // refused and the page hides its levers; controls return with the 0.9 desk.
        [Draw("Board controls (off = read-only data display)")]
        public bool BoardControls = false;

        // Switches are the one lever the bare-bones board keeps: throw them from the map
        // even with Board controls off. Same password rules as the rest of the API.
        [Draw("Board switches (throw switches from the map)")]
        public bool BoardSwitches = true;

        // 0.9 paperwork shipped dark (owner, 2026-10-31): the sign desk has no home
        // until the 0.9 desk UI. Off = hauls skip signatures and play like 0.7.
        [Draw("Desk signatures (0.9 paperwork preview)")]
        public bool DeskSignatures = false;

        [Draw("Verbose logging")]
        public bool VerboseLogging = false;

        public override void Save(UnityModManager.ModEntry modEntry) =>
            UnityModManager.ModSettings.Save<Settings>(this, modEntry);

        public void OnChange() { }
    }
}
