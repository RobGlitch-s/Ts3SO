using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario despawn-standing, the control for despawn-mid-walk): the town Sim Leaver
    // (LeaverSpawnProbe) is destroyed the game's own way (Sim.Destroy) while it stands, so each client's copy has no walk
    // run out and is destroyed at once (CopyLeaving destroyedNow). Walking: ok=false, nothing destroyed.
    public class LeaverDespawnStandingProbe
    {
        public static string Run()
        {
            try
            {
                foreach (Sim s in LotManager.Actors)
                {
                    if (s == null || s.SimDescription == null || s.FirstName != "Leaver")
                    {
                        continue;
                    }

                    if (s.IsRouting)
                    {
                        return "ok=false;err=Leaver is walking;id=" + s.ObjectId.Value;
                    }

                    ulong id = s.ObjectId.Value;
                    s.Destroy();
                    return "ok=true;routing=0;destroyed=" + id;
                }

                return "ok=false;err=no Leaver";
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
