// C#2 ONLY: source-linked into offline tests; native reads are supplied by the recorder.
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    internal static class AdoptedStateSnapshot
    {
        internal const int Marker = 0x19500000;
        internal const int Stride = 18;

        // Only states absent from recorded history need a native entry. Existing E/R paths remain intact.
        internal static List<string> Lines(uint driver, IDictionary<uint, ulong> actors,
            ICollection<ulong> recordedActors, int read, IList<uint> words)
        {
            List<string> lines = new List<string>();
            if ((read & unchecked((int)0xffff0000)) != Marker) return lines;
            int count = read & 0xffff;
            if (count > 64 || words.Count != count * Stride) return lines;
            CultureInfo c = CultureInfo.InvariantCulture;
            for (int i = 0; i < count; i++)
            {
                int at = i * Stride;
                ulong actor;
                if (!actors.TryGetValue(words[at], out actor) || recordedActors.Contains(actor)
                    || words[at + 1] == 0u || words[at + 2] == 0u || words[at + 3] == 0u) continue;
                lines.Add("E|" + driver.ToString(c) + "|" + words[at].ToString(c) + "|" + words[at + 3].ToString(c));
            }
            return lines;
        }
    }
}
