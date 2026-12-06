using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Socializing;

namespace SimsOnline.Scratch
{
    // (Session AE): CLIENT side, the HUD's cancel of the active Sim's conversation item, as HudModel.CancelSocializing
    // runs it (HudModel.cs:7143-7145: ActiveActor.InteractionQueue.CancelSocializing -> Posture.CancelSocializing ->
    // SocialComponent.LeaveConversation -> Conversation.RemoveSim -> FinishConversation). On a client the conversation is
    // the Cv replay's (no SocialGroupSituation), which the stream owns: the cancel must not throw and must leave it as the
    // server holds it (read back with scenarios/probes/ConversationProbe.cs). conv-client-cancel runs it on client 1 (Jennifer).
    public class ConvHudCancelProbe
    {
        public static string Run()
        {
            try
            {
                Sim actor = Sim.ActiveActor;
                if (actor == null)
                {
                    return "ok=false;why=no-active-actor";
                }

                Conversation before = actor.SocialComponent.Conversation;
                if (before == null)
                {
                    return "ok=false;why=no-conversation;actor=" + actor.FirstName;
                }

                actor.InteractionQueue.CancelSocializing(actor);
                Conversation after = actor.SocialComponent.Conversation;
                return "ok=true;actor=" + actor.FirstName + ";kept=" + (after == before ? "true" : "false")
                    + ";members=" + (after != null ? after.Members.Count : 0);
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
