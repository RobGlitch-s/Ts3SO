using System;
using System.Reflection;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Objects.Miscellaneous;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER or CLIENT, read-only (scenario two-paper-refused, part A step 3): every newspaper within 20 m of
    // Pablo with its full id, distance, old and flattened flags and readability (Newspaper.IsReadable is
    // !mIsOld && !mIsFlattened). Each game delivers papers of its own, so the ids differ between games except the papers
    // the save holds; the scenario names the one both have.
    public class PaperStateProbe
    {
        public static string Run()
        {
            try
            {
                Sim pablo = null;
                foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
                {
                    if (sim.SimDescription != null && sim.SimDescription.FirstName == "Pablo")
                    {
                        pablo = sim;
                        break;
                    }
                }

                if (pablo == null)
                {
                    return "err=no Pablo";
                }

                FieldInfo flattened = typeof(Newspaper).GetField("mIsFlattened", BindingFlags.Instance | BindingFlags.NonPublic);
                StringBuilder sb = new StringBuilder("ok=true");
                foreach (Newspaper paper in Sims3.Gameplay.Queries.GetObjects<Newspaper>(pablo.Position, 20f))
                {
                    sb.Append(";paper=").Append(paper.ObjectId.Value)
                        .Append(",m=").Append(((paper.Position - pablo.Position).Length()).ToString("0.0"))
                        .Append(",old=").Append(paper.IsOld)
                        .Append(",flat=").Append(flattened == null ? "?" : Convert.ToString(flattened.GetValue(paper)))
                        .Append(",readable=").Append(paper.IsReadable)
                        .Append(",inUse=").Append(paper.InUse);
                }

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
