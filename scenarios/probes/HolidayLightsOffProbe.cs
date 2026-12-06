using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario holiday-lights): the holiday house lights on Jennifer's lot off again
    // (Lot.SetHolidayHouseLightsColor(false, ...), what Lot.TryTurnOffHolidayHouseLights does).
    public class HolidayLightsOffProbe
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

                jennifer.LotCurrent.SetHolidayHouseLightsColor(false, false, 0, 0f, 0f, 0f);
                return "ok=" + !World.LotAreHolidayHouseLightsEnabled(jennifer.LotCurrent.LotId);
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
