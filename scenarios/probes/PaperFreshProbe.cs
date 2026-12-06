using System;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Miscellaneous;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario two-paper-refused, part A step 3): the paper nearest Pablo within
    // 3 m (PaperPlaceProbe's, which every client holds a copy of) made new again (mIsOld false), so the server's own test passes on it and the server clears the
    // refusals it holds for it. PaperOldProbe makes it old again (Newspaper.MakeOld).
    public class PaperFreshProbe
    {

        public static string Run()
        {
            try
            {
                Sims3.Gameplay.Actors.Sim pablo = PaperFreshProbeNear.Pablo();
                Newspaper paper = pablo == null ? null : PaperFreshProbeNear.Find(pablo, 3f);
                FieldInfo old = typeof(Newspaper).GetField("mIsOld", BindingFlags.Instance | BindingFlags.NonPublic);
                if (paper == null || old == null)
                {
                    return "err=" + (paper == null ? "no paper within 3 m of Pablo" : "no mIsOld");
                }

                bool was = paper.IsOld;
                old.SetValue(paper, false);
                return "ok=" + (paper.IsReadable ? "true" : "false") + ";wasOld=" + was + ";readable=" + paper.IsReadable;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
    internal static class PaperFreshProbeNear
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
