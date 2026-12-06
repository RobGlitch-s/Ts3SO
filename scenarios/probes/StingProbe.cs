using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario sting-owner, docs/engine/seam-gaps-2026-10-25.md row 4): a career sting for
    // Jennifer through the game's own Sim.ShowTNSAndPlayStingIfSelectable (how 131 career, skill, wish and event sites
    // play a sting and its notification: an object sound on the Sim, only while she is selectable). The sting is her
    // player's: it goes to client 1 only, as a remote dialog of kind Sting.
    public class StingProbe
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

                if (!jennifer.IsSelectable)
                {
                    return "ok=false;err=Jennifer is not selectable on the server (no sting plays)";
                }

                jennifer.ShowTNSAndPlayStingIfSelectable("SimsOnline seam-gaps row 4: a sting for Jennifer's player", (Sims3.UI.StyledNotification.NotificationStyle)2,
                    jennifer.ObjectId, ObjectGuid.InvalidObjectGuid, "sting_career_positive");
                return "ok=true;sim=" + jennifer.ObjectId.Value;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
