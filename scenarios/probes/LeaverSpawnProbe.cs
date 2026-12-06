using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenarios despawn-mid-walk and despawn-standing): a town Sim named Leaver beside Jennifer,
    // made the game's own way (Genetics.MakeSim into the NPC household, SimDescription.Instantiate, as the wishing well
    // makes one). The clients get it as a Sim copy like any server Sim. Each run reuses the description an earlier run
    // made (its Sim was destroyed by LeaverDespawnProbe), so runs add no Sims to the town. var_leaver is its object id.
    public class LeaverSpawnProbe
    {
        public static string Run()
        {
            try
            {
                Sim jennifer = null;
                foreach (Sim s in LotManager.Actors)
                {
                    if (s != null && s.SimDescription != null && s.FirstName == "Leaver")
                    {
                        return "ok=true;made=0;reused=sim;var_leaver=" + s.ObjectId.Value;
                    }

                    if (s != null && s.SimDescription != null && s.FirstName == "Jennifer")
                    {
                        jennifer = s;
                    }
                }

                if (jennifer == null)
                {
                    return "ok=false;err=no Jennifer";
                }

                if (Household.NpcHousehold == null)
                {
                    Household.CreateNpcHousehold();
                }

                SimDescription description = null;
                foreach (SimDescription d in Household.NpcHousehold.SimDescriptions)
                {
                    if (d != null && d.FirstName == "Leaver" && d.CreatedSim == null)
                    {
                        description = d;
                        break;
                    }
                }

                int made = 0;
                if (description == null)
                {
                    description = Genetics.MakeSim(CASAgeGenderFlags.Adult);
                    if (description == null)
                    {
                        return "ok=false;err=MakeSim gave none";
                    }

                    description.FirstName = "Leaver";
                    description.LastName = "Scenario";
                    Household.NpcHousehold.Add(description);
                    made = 1;
                }

                Vector3 at = jennifer.Position + jennifer.ForwardVector * 2f;
                Sim leaver = description.Instantiate(at);
                if (leaver == null)
                {
                    return "ok=false;err=Instantiate gave none;made=" + made;
                }

                return "ok=true;made=" + made + ";var_leaver=" + leaver.ObjectId.Value;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
