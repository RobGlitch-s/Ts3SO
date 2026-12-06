using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Sims3.Gameplay.Actors;

namespace SimsOnlineServerHost
{
    // ROOT_MOTION <all|state|name part|object id> [off|on|read]: the root-motion switch (SimLink native version 21,
    // SimLink/src/rootmotion_logic.h; ). A switched-off Sim gets no root motion from the engine's animation step:
    // its clips neither move nor turn it, so position and facing come only from what the client places (the server's
    // record). Tooling for now: what switches copies, and when, is the recording design's call. Answers per Sim: 0 off,
    // 1000 on, or SimLink's error (-1 the step row is not installed, -2 no object, -3 no animation component, -4 no
    // motion block, -5 exception, -7 the set is full), or "unavailable" when this game's SimLink has no RootMotion
    // (older than 21, or SIMLINK_NOPATCH). `state` answers the row's install state, the native version, the objects
    // switched off so far and now, and the steps that skipped root motion.
    public static partial class ServerHostMain
    {
        private static void HandleRootMotion(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "ROOT_MOTION requires <all|state|name|object id> [off|on|read]."));
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            string target = command.Parts[2];
            string modeText = command.Parts.Length > 3 ? command.Parts[3].ToLowerInvariant() : "read";
            int mode = modeText == "off" ? 1 : modeText == "on" ? 0 : modeText == "read" ? 2 : -1;
            if (target == "state")
            {
                SendLine(BridgeCodec.AutonomyProbe(command.CorrelationId, "ok", "rootMotion " + RootMotionCall(0uL, 3)
                    + " version " + RootMotionCall(0uL, 4) + " switched " + RootMotionCall(0uL, 5) + " now "
                    + RootMotionCall(0uL, 7) + " skips " + RootMotionCall(0uL, 6)));
                return;
            }

            if (mode < 0)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "ROOT_MOTION mode is off, on or read."));
                return;
            }

            ulong id;
            bool byId = ulong.TryParse(target, NumberStyles.None, c, out id);
            StringBuilder report = new StringBuilder();
            int matched = 0;
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim == null || sim.HasBeenDestroyed)
                {
                    continue;
                }

                string name = sim.FullName ?? string.Empty;
                bool match = target == "all" || (byId ? sim.ObjectId.Value == id
                    : name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!match)
                {
                    continue;
                }

                matched++;
                report.Append(report.Length == 0 ? string.Empty : "; ").Append(name.Replace(';', ',')).Append('=')
                    .Append(RootMotionCall(sim.ObjectId.Value, mode));
            }

            SendLine(BridgeCodec.AutonomyProbe(command.CorrelationId, "ok", "mode=" + modeText + " matched="
                + matched.ToString(c) + (matched == 0 ? string.Empty : " " + report.ToString())));
        }

        // The call is resolved when this method first runs: a SimLink without RootMotion throws here, not in the handler.
        private static string RootMotionCall(ulong id, int mode)
        {
            try
            {
                return RootMotionNative(id, mode).ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                return "unavailable:" + ex.GetType().Name;
            }
        }

        // For the presentation module's walk windows (PresentationApi.RootMotion): SimLink's answer, or -100 when this
        // game's SimLink has no RootMotion.
        internal static int RootMotionSwitch(ulong id, int mode)
        {
            try
            {
                return RootMotionNative(id, mode);
            }
            catch (Exception)
            {
                return -100;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RootMotionNative(ulong id, int mode)
        {
            return SimLinkNative.RootMotion(id, mode);
        }
    }
}
