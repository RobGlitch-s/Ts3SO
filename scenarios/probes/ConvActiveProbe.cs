using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;

namespace SimsOnline.Scratch
{
    // n14 (conv-client-leave): a gate before the HUD's leave. ok=true only while the server's Jennifer is in a
    // conversation of two or more in SocializingPosture, so the leave is tested where the server has a conversation to
    // end (the HUD offers its conversation item only then). Without it a chat that had not formed its conversation yet
    // let the scenario pass with the server's leave a no-op (run 20261101-003527).
    public class ConvActiveProbe
    {
        public static string Run()
        {
            try
            {
                foreach (Sim s in LotManager.Actors)
                {
                    if (s == null || s.SimDescription == null || s.FirstName != "Jennifer")
                    {
                        continue;
                    }

                    int members = s.SocialComponent != null && s.SocialComponent.Conversation != null
                        ? s.SocialComponent.Conversation.Members.Count : 0;
                    string posture = s.Posture == null ? "none" : s.Posture.GetType().Name;
                    bool active = members >= 2 && posture == "SocializingPosture";
                    return "ok=" + (active ? "true" : "false") + ";members=" + members + ";posture=" + posture;
                }

                return "ok=false;why=no Jennifer";
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
