using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): everyone of the four leaves any conversation (the scenarios leave none behind for the next).
    // Server-side driver for the conversation scenarios; read the result with scenarios/probes/ConversationProbe.cs.
    public class ConvEndProbe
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
                return "ok=true";
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
