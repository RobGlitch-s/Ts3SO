using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // CLIENT side, gives Gunther and Iliana a conversation the server's Sims do not hold, the way a client keeps
    // the one its save loaded after the server's ended before its first publishing pass (fresh boot 2026-11-01 00:21Z:
    // client 1 kept the save's Iliana+Jennifer, the server held none, and no Cv line ever named it). Built as the Cv
    // replay builds its own (the private constructor and mMembers), with no SocialGroupSituation. conv-seed-stale runs
    // it on client 1, then waits for the stream to end it. Reply: ok=true;seeded=Gunther+Iliana.
    public class ConvSeedStaleProbe
    {
        public static string Run()
        {
            try
            {
                Sim gunther = null;
                Sim iliana = null;
                foreach (Sim s in LotManager.Actors)
                {
                    if (s == null || s.SimDescription == null || s.SocialComponent == null)
                    {
                        continue;
                    }

                    if (s.FirstName == "Gunther")
                    {
                        gunther = s;
                    }
                    else if (s.FirstName == "Iliana")
                    {
                        iliana = s;
                    }
                }

                if (gunther == null || iliana == null)
                {
                    return "ok=false;why=missing:" + (gunther == null ? "Gunther" : "Iliana");
                }

                BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                ConstructorInfo ctor = typeof(Conversation).GetConstructor(any, null, Type.EmptyTypes, null);
                FieldInfo membersField = typeof(Conversation).GetField("mMembers", any);
                if (ctor == null || membersField == null)
                {
                    return "ok=false;why=no-conversation-ctor";
                }

                Conversation conv = (Conversation)ctor.Invoke(null);
                List<Sim> members = membersField.GetValue(conv) as List<Sim>;
                if (members == null)
                {
                    members = new List<Sim>();
                    membersField.SetValue(conv, members);
                }

                members.Clear();
                members.Add(gunther);
                members.Add(iliana);
                gunther.SocialComponent.Conversation = conv;
                iliana.SocialComponent.Conversation = conv;
                return "ok=true;seeded=Gunther+Iliana";
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
