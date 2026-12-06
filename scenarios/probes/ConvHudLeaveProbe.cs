using System;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.UI;

namespace SimsOnline.Scratch
{
    // n14: CLIENT side, the HUD's own entry for leaving the active Sim's conversation
    // (Responder.Instance.HudModel.CancelSocializing, what the conversation item calls), so the fork edit runs. With the
    // queue mirror shown, the fork parks a leave intent (AuthorityHook.LeaveIntents) that the mod sends to the server;
    // offered=true when the ring moved. conv-client-leave runs it on client 1 (Jennifer).
    public class ConvHudLeaveProbe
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

                int before = LeaveSequence();
                Responder.Instance.HudModel.CancelSocializing();
                int after = LeaveSequence();
                return "ok=true;actor=" + actor.FirstName + ";offered=" + (after > before ? "true" : "false") + ";leaveSeq=" + after;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }

        // AuthorityHook.LeaveIntentSequence, or -1 on a fork without the leave intent.
        private static int LeaveSequence()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type hook = assembly.GetType("SimsOnline.Hooks.AuthorityHook");
                FieldInfo field = hook == null ? null : hook.GetField("LeaveIntentSequence");
                if (field != null)
                {
                    return (int)field.GetValue(null);
                }
            }

            return -1;
        }
    }
}
