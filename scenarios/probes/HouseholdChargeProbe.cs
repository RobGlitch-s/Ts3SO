using System;
using Sims3.Gameplay.CAS;

namespace SimsOnline.Scratch
{
    // A purchase's charge to the Langeraks: Household.ModifyFamilyFunds(-150), the funnel buy mode, bills and the
    // phone's orders all pay through (docs/fork-native-integration.md, slice 8). Run it on the server only
    // (two-families-buy, ); a client's money gate blocks it there. The clients get the new funds through the
    // claimed Sims' details (SimDetailsWire funds, APPLY_SIM_DETAILS).
    //   python scripts/bridgectl.py --endpoint 127.0.0.1:34029 probe scenarios/probes/HouseholdChargeProbe.cs
    public class HouseholdChargeProbe
    {
        private const string Name = "Langerak";
        private const int Price = 150;

        public static string Run()
        {
            try
            {
                foreach (Household h in Household.sHouseholdList)
                {
                    if (h == null || !string.Equals(h.Name, Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int before = h.FamilyFunds;
                    h.ModifyFamilyFunds(-Price);
                    return "ok=" + (h.FamilyFunds == before - Price ? "true" : "false") + ";household=" + h.HouseholdId
                        + ";before=" + before + ";after=" + h.FamilyFunds + ";var_langerakFunds=" + h.FamilyFunds;
                }

                return "ok=false;err=no household " + Name;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
