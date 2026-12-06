using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): the third member leaves the group (SocialComponent.LeaveConversation): Jennifer and Iliana keep talking, so the pair key Jennifer|Iliana stays the same.
    // Server-side driver for the conversation scenarios; read the result with scenarios/probes/ConversationProbe.cs.
    public class ConvGroupLeaveProbe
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
                Sim j = Find("Jennifer"), g = Find("Gunther");
                g.SocialComponent.LeaveConversation();
                int count = j.SocialComponent.Conversation != null ? j.SocialComponent.Conversation.Members.Count : 0;
                return "ok=" + ((g.SocialComponent.Conversation == null && count == 2) ? "true" : "false") + ";members=" + count;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
