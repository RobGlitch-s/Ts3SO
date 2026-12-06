using System;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Interactions;

namespace SimsOnline.Scratch
{
    // SERVER: cancel everything Jennifer and Pablo are doing or have queued (so a test pick runs next).
    public class CancelAllProbe
    {
        public static string Run()
        {
            StringBuilder sb = new StringBuilder("ok=true");
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim.SimDescription == null || (sim.SimDescription.SimDescriptionId != 1737uL && sim.SimDescription.SimDescriptionId != 29207uL)) continue;
                try
                {
                    int before = sim.InteractionQueue == null ? -1 : sim.InteractionQueue.Count;
                    if (sim.InteractionQueue != null) sim.InteractionQueue.CancelAllInteractions();
                    sb.Append(";").Append(sim.FirstName).Append("=").Append(before);
                }
                catch (Exception ex)
                {
                    sb.Append(";").Append(sim.FirstName).Append("=err:").Append(ex.GetType().Name);
                }
            }
            return sb.ToString();
        }
    }
}
