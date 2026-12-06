using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // scripts/reset_start.py fills in the authoritative object IDs from this reset's placement.
    public class ResetStartProbe
    {
        private static readonly ulong[] ServerIds = { __SERVER_IDS__ };
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static Type Host()
        {
            Type host = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type candidate = assembly.GetType("SimsOnlineServerHost.ServerHostMain");
                if (candidate == null) continue;
                if (host != null) throw new InvalidOperationException("multiple host assemblies");
                host = candidate;
            }
            if (host == null) throw new InvalidOperationException("host unavailable");
            return host;
        }

        private static bool Finite(string value)
        {
            float number;
            return float.TryParse(value, NumberStyles.Float, Inv, out number)
                && !float.IsNaN(number) && !float.IsInfinity(number);
        }

        private const string MissingPosition = "0,-,-,-";
        private const string MissingWatermark = "0,0,0,-,-"; // applied, received, retired, last outcome, last reason

        private static string PositionReceipt(Type host, ulong serverId)
        {
            try
            {
                object copies = host.GetField("sCopyReconcile", Static).GetValue(null);
                string[] pz = (string[])copies.GetType().GetMethod("NewestPosition", Instance)
                    .Invoke(copies, new object[] { serverId });
                long sequence;
                ulong id;
                if (pz == null || pz.Length < 6 || pz[1] != "Pz"
                    || !long.TryParse(pz[0], NumberStyles.None, Inv, out sequence) || sequence <= 0
                    || !ulong.TryParse(pz[2], NumberStyles.None, Inv, out id) || id != serverId
                    || !Finite(pz[3]) || !Finite(pz[4]) || !Finite(pz[5])) return MissingPosition;
                return string.Join(",", new string[] { pz[0], pz[3], pz[4], pz[5] });
            }
            catch (Exception)
            {
                return MissingPosition;
            }
        }

        private static string FieldText(object value)
        {
            string text = Convert.ToString(value, Inv);
            if (string.IsNullOrEmpty(text) || text == "-") return "-";
            StringBuilder clean = new StringBuilder(text.Length);
            foreach (char c in text) clean.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '_');
            return clean.ToString();
        }

        private static string Watermark(Type host, ulong serverId)
        {
            string applied = "0";
            try
            {
                object ledger = host.GetField("sApplyLedger", Static).GetValue(null);
                object mark = ledger.GetType().GetMethod("Watermark", Instance)
                    .Invoke(ledger, new object[] { "Pz", serverId });
                Type type = mark.GetType();
                if (!(bool)type.GetField("Known", Instance).GetValue(mark)) return MissingWatermark;
                applied = ((long)type.GetField("Applied", Instance).GetValue(mark)).ToString(Inv);
                return string.Join(",", new string[] {
                    applied, ((long)type.GetField("Received", Instance).GetValue(mark)).ToString(Inv),
                    ((long)type.GetField("Retired", Instance).GetValue(mark)).ToString(Inv),
                    FieldText(type.GetField("LastOutcome", Instance).GetValue(mark)),
                    FieldText(type.GetField("LastWhy", Instance).GetValue(mark))
                });
            }
            catch (Exception)
            {
                return applied + ",0,0,-,-";
            }
        }

        // Server only: the game's own idle check at the Sim's place (what Sim's idle logic asks before it pushes an
        // autonomous Terrain.RouteAway, Route.IsOkToIdleAtCurrentLocation with Sim.kPortalIntersectRadius) and the head of
        // its queue. Suite 12 two-lots-apart: a RouteAway queued from Pablo's start 1.19 m off it during the reset (as
        // PR 401 found for Jennifer); the flags name what the game objects to there.
        private static string IdleCheck(Sim sim)
        {
            try
            {
                RouteIsOkToIdleFlags flags = Route.IsOkToIdleAtCurrentLocation(sim.ObjectId, new ulong[] { sim.ObjectId.Value },
                    Sim.kPortalIntersectRadius, sim.SimDescription.AgeGenderSpecies);
                object head = sim.InteractionQueue == null ? null : sim.InteractionQueue.GetHeadInteraction();
                return FieldText(flags.ToString()) + "," + ((int)flags).ToString(Inv) + "," + (head == null ? "-" : FieldText(head.GetType().Name));
            }
            catch (Exception)
            {
                return "-,-1,-";
            }
        }

        public static string Run()
        {
            Type host = Host();
            string role = (string)host.GetField("sCurrentRole", Static).GetValue(null);
            if (role != "server" && role != "client") return "ok=false;err=unknown role";
            MethodInfo resolve = role == "client" ? host.GetMethod("ReplayObjectForModules", Static) : null;
            if (role == "client" && resolve == null) return "ok=false;err=copy resolver unavailable";
            StringBuilder result = new StringBuilder("ok=true");
            foreach (ulong serverId in ServerIds)
            {
                ObjectGuid local = role == "server" ? new ObjectGuid(serverId)
                    : (ObjectGuid)resolve.Invoke(null, new object[] { serverId });
                Sim sim = local.IsValid ? local.ObjectFromId<Sim>() : null;
                if (sim == null || sim.SimDescription == null)
                {
                    string reason = !local.IsValid ? "unresolved object" : sim == null ? "no instantiated Sim" : "no SimDescription";
                    result.Append(";missing").Append(serverId.ToString(Inv)).Append('=').Append(reason);
                    continue;
                }
                Vector3 pos = sim.Position;
                result.Append(";actor").Append(serverId.ToString(Inv)).Append('=')
                    .Append(sim.ObjectId.Value.ToString(Inv)).Append(',')
                    .Append(sim.SimDescription.SimDescriptionId.ToString(Inv)).Append(',')
                    .Append(pos.x.ToString("R", Inv)).Append(',').Append(pos.y.ToString("R", Inv))
                    .Append(',').Append(pos.z.ToString("R", Inv)).Append(',')
                    .Append(role == "server" ? MissingPosition : PositionReceipt(host, serverId)).Append(',')
                    .Append(role == "server" ? MissingWatermark : Watermark(host, serverId));
                if (role == "server")
                {
                    result.Append(";idle").Append(serverId.ToString(Inv)).Append('=').Append(IdleCheck(sim));
                }
            }
            return result.ToString();
        }
    }
}
