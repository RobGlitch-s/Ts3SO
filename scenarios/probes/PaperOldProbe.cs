using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Miscellaneous;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario two-paper-refused, part A step 3): the paper nearest Pablo within 3 m
    // (PaperPlaceProbe's) made old again with the game's own Newspaper.MakeOld, as PaperPlaceProbe left it
    // (PaperFreshProbe made it new). ok=true once it is old.
    public class PaperOldProbe
    {

        public static string Run()
        {
            try
            {
                Sims3.Gameplay.Actors.Sim pablo = PaperOldProbeNear.Pablo();
                Newspaper paper = pablo == null ? null : PaperOldProbeNear.Find(pablo, 3f);
                if (paper == null)
                {
                    return "err=no paper within 3 m of Pablo";
                }

                if (!paper.IsOld)
                {
                    paper.MakeOld();
                }

                return "ok=" + (paper.IsOld ? "true" : "false") + ";readable=" + paper.IsReadable;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
    internal static class PaperOldProbeNear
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
