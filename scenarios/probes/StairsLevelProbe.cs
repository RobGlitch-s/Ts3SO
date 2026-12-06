using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER or CLIENT, reads only (scenario stairs-sit, W3 stairs): is this game's Jennifer above the ground floor?
    // ok when she stands at least 1.5 m above the ground floor at her spot (a storey is 3 m). Her Level is printed
    // too, but not judged: a client's copy is placed by position, and its Level may not follow.
    public class StairsLevelProbe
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

                if (jennifer == null)
                {
                    return "ok=false;err=no Jennifer";
                }

                Vector3 at = jennifer.Position;
                float ground = World.GetLevelHeight(at.x, at.z, 0);
                float above = at.y - ground;
                return "ok=" + (above >= 1.5f ? "true" : "false") + ";above=" + above.ToString("F2")
                    + ";level=" + jennifer.Level + ";y=" + at.y.ToString("F2") + ";ground=" + ground.ToString("F2")
                    + ";at=" + at.x.ToString("F1") + "," + at.z.ToString("F1")
                    + ";lot=" + (jennifer.LotCurrent != null ? jennifer.LotCurrent.LotId.ToString() : "-");
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
