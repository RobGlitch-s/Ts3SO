using System;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario holiday-lights, docs/engine/seam-gaps-2026-10-25.md row 8): holiday house lights
    // on Jennifer's lot through the game's own Lot.SetHolidayHouseLightsColor (HolidayHouseLights' decorate interaction
    // and hourly trickle call it), then the lot's snow refresh World.LotSnowUpdate (SeasonalLotMarker's placement): two
    // lot-keyed Wl lines. HolidayLightsOffProbe turns the lights off again. var_lot names the lot.
    public class HolidayLightsProbe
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
                jennifer.LotCurrent.SetHolidayHouseLightsColor(true, false, 0, 1f, 0.25f, 0.25f);
                World.LotSnowUpdate(lot);
                return "ok=" + World.LotAreHolidayHouseLightsEnabled(lot) + ";var_lot=" + lot;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
