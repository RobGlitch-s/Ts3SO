using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario despawn-mid-walk): the town Sim Leaver (LeaverSpawnProbe) is destroyed the
    // game's own way (Sim.Destroy) while it walks, so each client's copy is despawned with its walk run still out
    // (CopyLeaving: hidden, destroyed once the run returns; 2321a03f). Not walking: ok=false, nothing destroyed, so a
    // walk that never started is not read as a despawn result.
    public class LeaverDespawnProbe
    {
        // Straight-line metres to the route's end below which the copies' runs may return before the despawn reaches
        // them (the despawn takes about a second to arrive; a walk covers about 2 m of that).
        private const float MinLeft = 3f;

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

                    // Mid-walk means a route still being followed with distance left: IsRouting stays true through the
                    // turn at the end (suite 8 destroyed Leaver 0.4 s after it arrived, and every copy's run had already
                    // returned). GetDestination is the followed route's end point, false when no route is followed.
                    Vector3 dest;
                    if (s.RoutingComponent == null || !s.RoutingComponent.GetDestination(out dest))
                    {
                        return "ok=false;err=Leaver is not walking;id=" + s.ObjectId.Value;
                    }

                    float left = (dest - s.Position).Length();
                    if (left < MinLeft)
                    {
                        return "ok=false;err=Leaver is at its route's end;left=" + left.ToString("0.0") + ";id=" + s.ObjectId.Value;
                    }

                    ulong id = s.ObjectId.Value;
                    s.Destroy();
                    return "ok=true;routing=1;left=" + left.ToString("0.0") + ";destroyed=" + id;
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
