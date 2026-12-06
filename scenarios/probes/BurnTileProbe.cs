using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Controllers;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario burnt-floor, docs/engine/seam-gaps-2026-10-25.md row 5): the floor tile 2 m in
    // front of Jennifer burnt by the game's own FireManager.BurnTile (what a fire's state change calls, Fire.cs
    // StateChangeObjects), so World.SetFloorFeatures goes out as a lot-keyed Wl line. A fire in a scenario's seconds
    // does not burn a tile (fire-near, 2026-10-25: no Wl line in 60 s). Mode "clean" (the class's Mode field, set by a
    // second run with the probe's rerun) is not needed: the reset's lot repair does not clear burns, so the scenario
    // burns the same tile every run. var_lot and var_tile name it.
    public class BurnTileProbe
    {
        public static string Run()
        {
            try
            {
                Sim jennifer = null;
                foreach (Sim s in Sims3.Gameplay.Queries.GetObjects<Sim>())
                {
                    if (s.FirstName == "Jennifer")
                    {
                        jennifer = s;
                        break;
                    }
                }

                if (jennifer == null || jennifer.LotCurrent == null)
                {
                    return "err=no Jennifer on a lot";
                }

                Vector3 spot = jennifer.Position + jennifer.ForwardVector * 2f;
                LotLocation loc = LotLocation.Invalid;
                ulong lot = World.GetLotLocation(spot, ref loc);
                if (lot == 0uL || loc == LotLocation.Invalid)
                {
                    return "err=no lot location 2 m in front of Jennifer";
                }

                FireManager.BurnTile(lot, loc);
                return "ok=true;var_lot=" + lot + ";var_tile=" + loc.mX + "~" + loc.mZ + "~" + loc.mLevel;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
