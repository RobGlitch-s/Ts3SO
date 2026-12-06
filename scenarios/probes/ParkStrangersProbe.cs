using System;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // Jennifer, Iliana and Gunther strangers again on this game (Relationship.RemoveRelationship for each pair),
    // so a park meet's Friendly Introductions are offered on every run: the reset does not clear relationships, and a
    // met pair is offered no introduction. Run it on every game: probe:server|1|2|3:scenarios/probes/ParkStrangersProbe.cs
    // (two-families-visit uses it too). Since the Rl line carries the long-term state live.
    public class ParkStrangersProbe
    {
        private static readonly string[] Names = { "Jennifer", "Iliana", "Gunther" };

        public static string Run()
        {
            try
            {
                Sim[] sims = new Sim[Names.Length];
                foreach (Sim s in LotManager.Actors)
                {
                    for (int i = 0; i < Names.Length; i++)
                    {
                        if (s != null && s.SimDescription != null && s.FirstName == Names[i])
                        {
                            sims[i] = s;
                        }
                    }
                }

                StringBuilder sb = new StringBuilder("ok=true;removed=");
                int removed = 0;
                for (int i = 0; i < sims.Length; i++)
                {
                    for (int j = i + 1; j < sims.Length; j++)
                    {
                        if (sims[i] == null || sims[j] == null)
                        {
                            continue;
                        }

                        Relationship r = Relationship.Get(sims[i], sims[j], false);
                        if (r != null)
                        {
                            Relationship.RemoveRelationship(r);
                            sb.Append(removed == 0 ? "" : ",").Append(Names[i]).Append('+').Append(Names[j]);
                            removed++;
                        }
                    }
                }

                return sb.Append(removed == 0 ? "-" : "").ToString();
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
