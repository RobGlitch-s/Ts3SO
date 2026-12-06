using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario puddle-sound): the puddle PuddleSoundProbe made on the tile 2 m in front of
    // Jennifer taken away again through World.SetPuddle (puddle_shrink at the tile).
    public class PuddleClearProbe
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
                World.SetPuddle(lot, loc, false, true);
                return "ok=true;had=" + had;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
