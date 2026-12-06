// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests (Linked\RouteMotionLines.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO engine types.
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // The Rm line of RouteMotionRecorder (Boundary: IWorld, route motion): one Sim's root, rung when it differs from the
    // last root sent for that Sim, so a pause or a stand is a stretch with no lines. The same for a walk and for a route
    // that turns its Sim in place (RouteRecorder.OpenTurn): the place stays, the facing changes as the follower turns it.
    // Engine-free, so the tests read what each update sends.
    internal sealed class RouteMotionLines
    {
        private readonly Dictionary<ulong, float[]> mSent = new Dictionary<ulong, float[]>();

        public int Count { get { return mSent.Count; } }

        // Rm|sim|x|y|z|fx|fz for this root, or null when it is the root last sent for the Sim.
        public string Line(ulong id, float x, float y, float z, float fx, float fz)
        {
            float[] last;
            if (mSent.TryGetValue(id, out last) && last[0] == x && last[1] == y && last[2] == z && last[3] == fx && last[4] == fz)
            {
                return null;
            }

            if (last == null)
            {
                last = new float[5];
                mSent[id] = last;
            }

            last[0] = x;
            last[1] = y;
            last[2] = z;
            last[3] = fx;
            last[4] = fz;
            CultureInfo c = CultureInfo.InvariantCulture;
            return "Rm|" + id.ToString(c) + "|" + x.ToString("R", c) + "|" + y.ToString("R", c) + "|" + z.ToString("R", c)
                + "|" + fx.ToString("R", c) + "|" + fz.ToString("R", c);
        }

        // The Sims with nothing open any more are forgotten (their next root goes out in full).
        public void KeepOnly(List<ulong> open)
        {
            if (mSent.Count <= open.Count)
            {
                return;
            }

            List<ulong> closed = new List<ulong>();
            foreach (ulong id in mSent.Keys)
            {
                if (!open.Contains(id)) closed.Add(id);
            }

            for (int i = 0; i < closed.Count; i++)
            {
                mSent.Remove(closed[i]);
            }
        }
    }
}
