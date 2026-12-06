using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // ANY GAME, read-only (scenario holiday-lights): ok=true when this game draws holiday house lights on the lot Jennifer
    // (or her copy) stands on (World.LotAreHolidayHouseLightsEnabled; lots have the same id on every game).
    public class HolidayLightsCheckProbe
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

                ulong lot = jennifer.LotCurrent.LotId;
                return "ok=" + World.LotAreHolidayHouseLightsEnabled(lot) + ";lot=" + lot;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
