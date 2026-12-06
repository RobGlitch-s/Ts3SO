using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // CLIENT, read-only (scenarios despawn-mid-walk and despawn-standing): this game shows a copy of the server's town Sim
    // Leaver (LeaverSpawnProbe) before the walk and the despawn; ok=false otherwise, so a copy that never came is not
    // read as one the despawn removed. Not the scenario's until: on a Sim name, whose id quick_loop keeps for the whole
    // run (each Leaver is a new object).
    public class LeaverShownProbe
    {
        public static string Run()
        {
            try
            {
                foreach (Sim s in LotManager.Actors)
                {
                    if (s != null && s.SimDescription != null && s.FirstName == "Leaver" && !s.HasBeenDestroyed
                        && World.ObjectGetHiddenFlags(s.ObjectId) == 0u)
                    {
                        return "ok=true;copy=" + s.ObjectId.Value;
                    }
                }

                return "ok=false;err=no shown Leaver copy";
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
