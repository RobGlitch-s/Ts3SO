using System;
using System.Collections.Generic;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): every game's view of who talks with whom, for the conversation scenarios
    // (conv-group-leave, conv-client-cancel). Run it on any game: probe:server|1|2|3:scenarios/probes/ConversationProbe.cs.
    // Reply: convs=<Sim>:<members of the conversation it holds, sorted, '+'-joined, or none>,... for the named Sims,
    // stale=N (a Sim whose conversation does not list it: the mirror left it on a conversation it left), streamBuilt=N
    // (conversations with no SocialGroupSituation: on a client the Cv replay's own; on the server always 0).
    // ok=false when stale > 0, so a probe step on it fails the scenario.
    public class ConversationProbe
    {
        private static readonly string[] Names = { "Gunther", "Iliana", "Jennifer", "Pablo" };

        public static string Run()
        {
            try
            {
                Dictionary<string, string> held = new Dictionary<string, string>();
                Dictionary<Conversation, bool> seen = new Dictionary<Conversation, bool>();
                int stale = 0;
                int streamBuilt = 0;
                foreach (Sim s in LotManager.Actors)
                {
                    if (s == null || s.SimDescription == null || s.SocialComponent == null)
                    {
                        continue;
                    }

                    Conversation conv = s.SocialComponent.Conversation;
                    if (conv == null)
                    {
                        continue;
                    }

                    if (!seen.ContainsKey(conv))
                    {
                        seen[conv] = true;
                        if (conv.SocialGroupSituation == null)
                        {
                            streamBuilt++;
                        }
                    }

                    List<string> members = new List<string>();
                    bool listed = false;
                    foreach (Sim m in conv.Members)
                    {
                        if (m == s)
                        {
                            listed = true;
                        }

                        members.Add(m == null ? "null" : m.FirstName);
                    }

                    if (!listed)
                    {
                        stale++;
                    }

                    members.Sort(StringComparer.Ordinal);
                    held[s.FirstName] = (listed ? "" : "STALE-") + string.Join("+", members.ToArray());
                }

                StringBuilder sb = new StringBuilder();
                sb.Append(stale == 0 ? "ok=true" : "ok=false").Append(";stale=").Append(stale)
                  .Append(";streamBuilt=").Append(streamBuilt).Append(";convs=");
                for (int i = 0; i < Names.Length; i++)
                {
                    string members;
                    sb.Append(i == 0 ? "" : ",").Append(Names[i]).Append(':')
                      .Append(held.TryGetValue(Names[i], out members) ? members : "none");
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
