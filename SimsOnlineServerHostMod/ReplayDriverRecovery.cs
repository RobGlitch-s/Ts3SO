// C#2 ONLY: source-linked into the controller test project; no engine types.
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // A native handle can expire while its server lifetime continues. Rebuild the same lifetime,
    // including its last accepted state, before applying the next call to its replacement.
    internal static class ReplayDriverRecovery
    {
        internal static List<string> Lines(uint server, string acquire, ReplaySetupCache setup,
            ReplayStateCache states, string next)
        {
            List<string> lines = new List<string>();
            lines.Add(acquire);
            lines.AddRange(setup.Lines(server));
            uint actor;
            uint state;
            if (states.TryGet(server, out actor, out state))
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                lines.Add("0|E|" + server.ToString(c) + "|" + actor.ToString(c) + "|" + state.ToString(c));
            }

            lines.Add(next);
            return lines;
        }
    }
}
