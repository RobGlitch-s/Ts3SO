using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): the Sim that left starts a conversation with a fourth (Gunther joins Pablo): on a client the start line must not reuse the group conversation.
    // Server-side driver for the conversation scenarios; read the result with scenarios/probes/ConversationProbe.cs.
    public class ConvGroupRejoinProbe
    {
        private static Sim Find(string name)
        {
            foreach (Sim s in LotManager.Actors)
            {
                if (s != null && s.SimDescription != null && s.FirstName == name)
                {
                    return s;
                }
            }

            throw new InvalidOperationException("no " + name);
        }

        private static void Leave(Sim s)
        {
            if (s.SocialComponent.Conversation != null)
            {
                s.SocialComponent.LeaveConversation();
            }
        }

        public static string Run()
        {
            try
            {
                Sim g = Find("Gunther"), p = Find("Pablo");
                bool joined = g.SocialComponent.JoinConversationWith(p);
                int count = g.SocialComponent.Conversation != null ? g.SocialComponent.Conversation.Members.Count : 0;
                return "ok=" + ((joined && count == 2) ? "true" : "false") + ";members=" + count;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
