using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): the engine's own two-member conversation: Jennifer joins Iliana, after everyone of the four left any conversation.
    // Server-side driver for the conversation scenarios; read the result with scenarios/probes/ConversationProbe.cs.
    public class ConvPairProbe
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
                Sim j = Find("Jennifer"), i = Find("Iliana"), g = Find("Gunther"), p = Find("Pablo");
                Leave(j); Leave(i); Leave(g); Leave(p);
                bool joined = j.SocialComponent.JoinConversationWith(i);
                int count = j.SocialComponent.Conversation != null ? j.SocialComponent.Conversation.Members.Count : 0;
                return "ok=" + ((joined && count == 2) ? "true" : "false") + ";members=" + count;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
