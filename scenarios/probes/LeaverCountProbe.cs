using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER or CLIENT, read-only (scenarios despawn-mid-walk and despawn-standing): how many Sims named Leaver this game
    // still has, hidden or not (a copy CopyLeaving still holds counts). After the despawn every game must read leavers=0.
    public class LeaverCountProbe
    {
        public static string Run()
        {
            try
            {
                int count = 0;
                int hidden = 0;
                foreach (Sim s in LotManager.Actors)
                {
                    if (s != null && s.SimDescription != null && s.FirstName == "Leaver" && !s.HasBeenDestroyed)
                    {
                        count++;
                        if (World.ObjectGetHiddenFlags(s.ObjectId) != 0u)
                        {
                            hidden++;
                        }
                    }
                }

                return "ok=true;leavers=" + count + ";hidden=" + hidden;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
