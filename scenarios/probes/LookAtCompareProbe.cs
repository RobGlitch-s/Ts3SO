using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // ANY GAME, read-only (scenario two-look-at, docs/engine/seam-gaps-2026-10-25.md row 2): where Jennifer and Pablo look
    // while they chat. ok=true only when each Sim this game shows the server's way looks at the other:
    //   server (PresenterHook.Mode off): the Sim's own LookAtManager has a look-at task on its partner;
    //   client, a puppet: the copy's own LookAtManager holds no look-at of its own (the presenter-lookats gate) and the
    //   stream's look-at (LookAtRecorder.ClientTargetOf, the server's Lk lines) is on the partner's copy.
    // A client's own Sim is skipped (its player's game, not the stream's). Prints each Sim's targets by first name.
    public class LookAtCompareProbe
    {
        private static Type Find(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name, false);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }

        private static string NameOf(ulong id)
        {
            if (id == 0uL)
            {
                return "-";
            }

            Sim sim = Sims3.Gameplay.Abstracts.GameObject.GetObject<Sim>(new ObjectGuid(id));
            return sim != null ? sim.FirstName : "obj" + id;
        }

        public static string Run()
        {
            try
            {
                Type hook = Find("SimsOnline.Hooks.PresenterHook");
                FieldInfo modeField = hook == null ? null : hook.GetField("Mode");
                bool server = modeField == null || (int)modeField.GetValue(null) == 0;
                MethodInfo isPuppet = hook == null ? null : hook.GetMethod("IsPuppet", new Type[] { typeof(ulong) });
                Type recorder = Find("SimsOnlineServerHost.LookAtRecorder");
                MethodInfo clientTarget = recorder == null ? null : recorder.GetMethod("ClientTargetOf", BindingFlags.Public | BindingFlags.Static);
                MethodInfo sinceLookAt = recorder == null ? null : recorder.GetMethod("MsSinceLookAt", BindingFlags.Public | BindingFlags.Static);
                FieldInfo slots = typeof(LookAtManager).GetField("mLookAt", BindingFlags.NonPublic | BindingFlags.Instance);

                Dictionary<string, Sim> pair = new Dictionary<string, Sim>();
                foreach (Sim s in Sims3.Gameplay.Queries.GetObjects<Sim>())
                {
                    if (s.FirstName == "Jennifer" || s.FirstName == "Pablo")
                    {
                        pair[s.FirstName] = s;
                    }
                }

                if (pair.Count < 2)
                {
                    return "ok=false;err=Jennifer and Pablo not both here";
                }

                StringBuilder sb = new StringBuilder();
                bool ok = true;
                int checkedSims = 0;
                foreach (KeyValuePair<string, Sim> entry in pair)
                {
                    Sim sim = entry.Value;
                    Sim partner = pair[entry.Key == "Jennifer" ? "Pablo" : "Jennifer"];
                    ILookAtTask[] own = sim.LookAtManager == null || slots == null ? null : slots.GetValue(sim.LookAtManager) as ILookAtTask[];
                    List<string> ownTargets = new List<string>();
                    bool ownOnPartner = false;
                    for (int i = 0; own != null && i < own.Length; i++)
                    {
                        if (own[i] != null)
                        {
                            ownTargets.Add(i + ":" + NameOf(own[i].TargetObjectId));
                            ownOnPartner |= own[i].TargetObjectId == partner.ObjectId.Value;
                        }
                    }

                    bool puppet = !server && isPuppet != null && (bool)isPuppet.Invoke(null, new object[] { sim.ObjectId.Value });
                    ulong streamed = clientTarget == null ? 0uL : (ulong)clientTarget.Invoke(null, new object[] { sim.ObjectId.Value });
                    // A chat's look-at lasts its animation only: a look-at on the partner in the last 20 s counts too.
                    int since = sinceLookAt == null ? -1 : (int)sinceLookAt.Invoke(null, new object[] { sim.ObjectId.Value, partner.ObjectId.Value });
                    bool recent = since >= 0 && since < 20000;
                    sb.Append(";").Append(entry.Key).Append("=").Append(server ? "server" : puppet ? "puppet" : "own")
                        .Append(",own:").Append(ownTargets.Count == 0 ? "-" : string.Join("/", ownTargets.ToArray()))
                        .Append(",stream:").Append(NameOf(streamed)).Append(",partnerMsAgo:").Append(since);
                    if (server)
                    {
                        checkedSims++;
                        ok &= ownOnPartner || recent;
                    }
                    else if (puppet)
                    {
                        checkedSims++;
                        ok &= ownTargets.Count == 0 && (streamed == partner.ObjectId.Value || recent);
                    }
                }

                return "ok=" + (ok && checkedSims > 0 ? "true" : "false") + ";side=" + (server ? "server" : "client") + ";checked=" + checkedSims + sb;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
