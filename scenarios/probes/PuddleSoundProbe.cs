using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario puddle-sound, docs/engine/seam-gaps-2026-10-25.md row 4): a puddle on the tile
    // 2 m in front of Jennifer through the game's own World.SetPuddle (what PuddleManager calls for a broken shower or
    // toilet), which plays puddle_grow at the tile (Audio.StartSound(name, position): an Au|0|t point-sound line) and sets
    // the floor feature (a Wl line). PuddleClearProbe takes it away again (puddle_shrink). var_lot and var_tile name it.
    public class PuddleSoundProbe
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
                    return "ok=false;err=no Jennifer on a lot";
                }

                Vector3 spot = jennifer.Position + jennifer.ForwardVector * 2f;
                LotLocation loc = LotLocation.Invalid;
                ulong lot = World.GetLotLocation(spot, ref loc);
                if (lot == 0uL || loc == LotLocation.Invalid)
                {
                    return "ok=false;err=no lot location 2 m in front of Jennifer";
                }

                bool had = World.HasPuddle(lot, loc);
                if (had)
                {
                    World.SetPuddle(lot, loc, false, true); // a puddle left by an earlier run: off first, so this one grows
                }

                World.SetPuddle(lot, loc, true, true);
                return "ok=" + World.HasPuddle(lot, loc) + ";had=" + had + ";var_lot=" + lot + ";var_tile=" + loc.mX + "~" + loc.mZ + "~" + loc.mLevel;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
