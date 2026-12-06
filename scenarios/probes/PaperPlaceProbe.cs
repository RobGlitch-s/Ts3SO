using System;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Miscellaneous;
using Sims3.Gameplay;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario two-paper-refused, part A step 3): a newspaper made with the game's own
    // GlobalFunctions.CreateObject (as DeliverNewspaper makes one) a metre in front of Pablo, then made old with
    // Newspaper.MakeOld. The stream gives each client a copy of it, and the copy's old flag stays false: the divergence
    // the scenario tests, the same on every boot (a delivered paper's id and time are not). Reuses a paper already
    // within 3 m of Pablo. ok=true once an old paper is there; var_paper is its id, for the scenario's id:{paper}.
    public class PaperPlaceProbe
    {
        public static string Run()
        {
            try
            {
                Sim pablo = PaperNear.Pablo();
                if (pablo == null)
                {
                    return "err=no Pablo";
                }

                Newspaper paper = PaperNear.Find(pablo, 3f);
                bool made = paper == null;
                if (made)
                {
                    Vector3 spot = pablo.Position + pablo.ForwardVector * 1f;
                    paper = GlobalFunctions.CreateObject("Newspaper", spot, pablo.Level, pablo.ForwardVector) as Newspaper;
                    if (paper == null)
                    {
                        return "err=CreateObject gave no Newspaper";
                    }
                }

                if (!paper.IsOld)
                {
                    paper.MakeOld();
                }

                return "ok=" + (paper.IsOld ? "true" : "false") + ";var_paper=" + paper.ObjectId.Value + ";made=" + made
                    + ";m=" + (paper.Position - pablo.Position).Length().ToString("0.0") + ";readable=" + paper.IsReadable;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }

    internal static class PaperNear
    {
        internal static Sim Pablo()
        {
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim.SimDescription != null && sim.SimDescription.FirstName == "Pablo")
                {
                    return sim;
                }
            }

            return null;
        }

        // The paper nearest the Sim within radius metres, or null.
        internal static Newspaper Find(Sim sim, float radius)
        {
            Newspaper best = null;
            float bestM = radius;
            foreach (Newspaper paper in Sims3.Gameplay.Queries.GetObjects<Newspaper>(sim.Position, radius))
            {
                float m = (paper.Position - sim.Position).Length();
                if (m <= bestM)
                {
                    best = paper;
                    bestM = m;
                }
            }

            return best;
        }
    }
}
