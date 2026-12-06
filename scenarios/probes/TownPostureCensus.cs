using System;
using System.Globalization;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // A single simulator callback enumerates every instantiated Sim on this endpoint.
    // SimDescriptionId is stable across copies; ObjectId is local diagnostic evidence.
    public class TownPostureCensus
    {
        private static string Text(string value)
        {
            const string hex = "0123456789abcdef";
            StringBuilder text = new StringBuilder();
            if (value != null) foreach (char c in value)
            {
                text.Append(hex[(c >> 12) & 15]).Append(hex[(c >> 8) & 15])
                    .Append(hex[(c >> 4) & 15]).Append(hex[c & 15]);
            }
            return text.ToString();
        }

        public static string Run()
        {
            StringBuilder rows = new StringBuilder();
            int count = 0;
            string phase = "enumeration";
            try
            {
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim == null) continue;
                ulong id = 0uL;
                string stage = "identity";
                try
                {
                if (sim.HasBeenDestroyed) continue;
                id = sim.SimDescription == null ? 0uL : sim.SimDescription.SimDescriptionId;
                stage = "posture";
                string kind = sim.Posture == null ? "" : sim.Posture.GetType().Name;
                string puppet = "";
                if (kind.EndsWith("PuppetPosture", StringComparison.Ordinal))
                {
                    System.Reflection.PropertyInfo name = sim.Posture.GetType().GetProperty("Name");
                    if (name != null) puppet = name.GetValue(sim.Posture, null) as string ?? "";
                }
                stage = "holder";
                ulong holder = sim.Posture == null || sim.Posture.Container == null ? 0uL : sim.Posture.Container.ObjectId.Value;
                stage = "state";
                StringBuilder row = new StringBuilder();
                row.Append("\nsim|").Append(id).Append('|').Append(sim.ObjectId.Value)
                    .Append('|').Append(Text(sim.SimDescription == null ? "" : sim.SimDescription.FullName)).Append('|').Append(sim.InWorld ? 1 : 0)
                    .Append('|').Append(World.ObjectGetHiddenFlags(sim.ObjectId).ToString("x", CultureInfo.InvariantCulture))
                    .Append('|').Append(sim.LotCurrent == null ? 0uL : sim.LotCurrent.LotId)
                    .Append('|').Append(Text(kind)).Append('|').Append(Text(puppet))
                    .Append('|').Append(holder == sim.ObjectId.Value ? 0uL : holder);
                rows.Append(row.ToString());
                }
                catch (Exception error)
                {
                    rows.Append("\nissue|").Append(id).Append('|').Append(sim.ObjectId.Value).Append('|')
                        .Append(stage).Append('|').Append(error.GetType().Name);
                }
                count++;
            }
            phase = "world";
            string world = Text(World.GetWorldFileName());
            phase = "format";
            return "version=2;count=" + count + ";world=" + world + rows.ToString();
            }
            catch (Exception error)
            {
                return "!census " + phase + ": " + error.GetType().Name;
            }
        }
    }
}
