using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    // Client: the newest prop state line (H or Pl) the replay skipped because this client has no copy of the server's object
    // (or of a Pl line's parent) yet, per object and kind, until the object resolves. A newer line for the same key
    // supersedes it. Bounded: the oldest key goes when full. Pure, so the tests link it.
    // (docs/design/state-resend-join-only.md: the 10 s full resend used to bring such state again.)
    internal sealed class HeldPropLines
    {
        public const int Capacity = 256;
        private readonly Dictionary<string, string[]> mLines = new Dictionary<string, string[]>();
        private readonly List<string> mOrder = new List<string>();

        public int Count
        {
            get { return mLines.Count; }
        }

        public static string Key(string kind, string serverObjectId)
        {
            return kind + "|" + serverObjectId;
        }

        // Kinds held: the state lines. T, Tx, B and U are events (their order matters), and a bone placement's offset
        // comes in its B line.
        public static bool Holds(string kind, string[] f)
        {
            if (kind == "H")
            {
                return f != null && f.Length > 3;
            }

            return kind == "Pl" && f != null && f.Length >= 6 && f[5] != "1";
        }

        public void Hold(string kind, string[] f)
        {
            string key = Key(kind, f[2]);
            if (mLines.ContainsKey(key))
            {
                mOrder.Remove(key);
            }
            else if (mLines.Count >= Capacity && mOrder.Count > 0)
            {
                mLines.Remove(mOrder[0]);
                mOrder.RemoveAt(0);
            }

            mLines[key] = f;
            mOrder.Add(key);
        }

        // A line for this key applied: whatever was held for it is older.
        public void Supersede(string kind, string serverObjectId)
        {
            string key = Key(kind, serverObjectId);
            if (mLines.Remove(key))
            {
                mOrder.Remove(key);
            }
        }

        // The held lines, oldest first, as a copy (the caller removes what it applied).
        public List<string[]> Lines()
        {
            List<string[]> lines = new List<string[]>(mOrder.Count);
            for (int i = 0; i < mOrder.Count; i++)
            {
                lines.Add(mLines[mOrder[i]]);
            }

            return lines;
        }

        public void Clear()
        {
            mLines.Clear();
            mOrder.Clear();
        }
    }
}
