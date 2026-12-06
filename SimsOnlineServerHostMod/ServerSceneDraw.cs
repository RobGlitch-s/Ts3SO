using System;
using System.Globalization;
using Sims3.Gameplay;
using Sims3.SimIFace;
using Sims3.UI;

namespace SimsOnlineServerHost
{
    // The server game's 3D scene draw, off (2026-11-18). Nobody watches the server's window. The game's own switch,
    // GameUtils.EnableSceneDraw(false), sets the renderer's scene flag, which skips the frame's cull, sort and light
    // jobs and the scene, main, reflection and shadow passes. The loading screens use the same switch, so the services
    // (the frames the sim thread publishes, CAS Sim builds, thumbnails, lot streaming) and the sim thread keep running
    // with it off.
    //
    // The game turns the scene back on itself when it enters a state (InWorldState's startup, LiveModeState,
    // PlayFlowState, TravelUtil), each time just before it drops a loading screen. So this re-asserts the switch from
    // one place, the bridge pump's tick (ServerHostMain.BridgeAlarmTick), rather than at any of those call sites: on
    // the first tick in the world, whenever the game's state changes (the in-world sub-state, a loading screen up or
    // down, travel), and every RefreshMs as a backstop for a re-enable without a state change.
    //
    // Server only. The tunable render.scene-draw-off (default 0; 1 turns it off) is read only while this game holds
    // the server role and has no SimLink client ring. If the game later becomes a client, or the tunable goes back to
    // 0, the scene is turned back on once. Before the role arrives every game reads "server", which is why the client
    // ring is checked too, and why a client that never had the tunable set is never touched.
    //
    // Status field (SACS_RECORDER status): sceneDraw=off|on|game/wanted:N/applies:N/reapplied:N/refreshes:N/restores:N/state:<key>
    // off: this switched the scene off and holds it there; on: it turned the scene back on; game: it never acted.
    // applies: calls with false; reapplied: of them, after a state change; refreshes: the backstop's; restores: calls
    // with true. state: the state key the last call saw.
    internal static class ServerSceneDraw
    {
        internal const string Tunable = "render.scene-draw-off";
        private const int RefreshMs = 5000;
        private static readonly CachedTunable sOff = new CachedTunable(Tunable, 0f);

        private static bool sHeld;
        private static bool sEverActed;
        private static string sState = "-";
        private static int sLastCallMs;
        private static long sApplies;
        private static long sReapplied;
        private static long sRefreshes;
        private static long sRestores;
        private static string sLastError = "-";

        // This game should have its scene off: the tunable, the server role, no client ring.
        internal static bool Wanted
        {
            get { return sOff.Value > 0f && ServerHostMain.IsServerRole && !SimLinkShadow.ClientEnabled; }
        }

        // Once a pump tick. Cheap when nothing changes: a tunable read, a state key, one compare.
        internal static void Tick()
        {
            try
            {
                bool wanted = Wanted;
                if (!wanted && !sHeld)
                {
                    return;
                }

                if (!GameStates.IsInWorld())
                {
                    return; // loading, or leaving: the game drives the switch itself until it is back in the world
                }

                string state = StateKey();
                int now = System.Environment.TickCount;
                if (!wanted)
                {
                    GameUtils.EnableSceneDraw(true);
                    sHeld = false;
                    sRestores++;
                    sState = state;
                    sLastCallMs = now;
                    return;
                }

                bool changed = state != sState;
                bool due = unchecked(now - sLastCallMs) >= RefreshMs;
                if (sHeld && !changed && !due)
                {
                    return;
                }

                GameUtils.EnableSceneDraw(false);
                sApplies++;
                if (sHeld && changed)
                {
                    sReapplied++;
                }
                else if (sHeld)
                {
                    sRefreshes++;
                }

                sHeld = true;
                sEverActed = true;
                sState = state;
                sLastCallMs = now;
            }
            catch (Exception ex)
            {
                sLastError = ex.GetType().Name;
                SwallowedErrors.Note();
            }
        }

        // The game states that turn the scene back on: the in-world sub-state (live mode, edit town, play flow, build or
        // buy), a loading screen up or down, travel.
        private static string StateKey()
        {
            InWorldSubState sub = GameStates.GetInWorldSubState();
            return (sub == null ? "none" : sub.GetType().Name)
                + (LoadingScreenController.IsActiveAndNotShuttingDown() ? "+loading" : "")
                + (GameStates.IsTravelling ? "+travel" : "");
        }

        internal static string Describe()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            string mode = sHeld ? "off" : (sEverActed || sRestores > 0 ? "on" : "game");
            return "sceneDraw=" + mode + "/wanted:" + (Wanted ? "1" : "0") + "/applies:" + sApplies.ToString(c)
                + "/reapplied:" + sReapplied.ToString(c) + "/refreshes:" + sRefreshes.ToString(c)
                + "/restores:" + sRestores.ToString(c) + "/state:" + sState
                + (sLastError == "-" ? "" : "/error:" + sLastError);
        }
    }
}
