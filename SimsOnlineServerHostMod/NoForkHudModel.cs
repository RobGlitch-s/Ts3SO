using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.UI;
using Sims3.SimIFace;
using Sims3.UI.CAS;
using Sims3.UI.Hud;

namespace SimsOnlineServerHost
{
    // W2 no-fork HUD (shared note w2-no-fork-hud-queue-design.md). With the insert gate on, a no-fork client's own
    // queue stays empty, and the HUD reads that queue through the one interface it has for it (IHudModel). The fork
    // edits ten of the game model's members to serve the mod's mirror of the server's queue and to park the HUD's
    // cancel and leave for the server. Without the fork this subclass does the same: it lists the interface again and
    // answers those ten members itself, from NoForkAuthorityHook's fields (which ShowMirroredQueue fills and
    // UpdateQueueMirror drains, unchanged). Every other member maps to the game's inherited method. With no mirror
    // shown for the active Sim each of the ten gives the game's own answer.
    //
    // Install: the responder creates its model lazily into one private field. On the mod's tick, while that field is
    // empty and the insert-gate swap stands in for the fork's gate, the mod puts this model there. A model the game
    // made first holds event subscriptions and is left alone ("late"). A shutdown clears the field; the same check
    // installs again. Status: hudModel=off|on|late|skipped:<why>|error:<type> (MethodSwap.Describe).
    public class NoForkHudModel : HudModel, IHudModel
    {
        private static FieldInfo sModelField;
        private static string sStatus = "off";
        public static long Installs;

        internal static string Status
        {
            get { return sStatus; }
        }

        // Once per mod tick. Cheap after the first: one field read.
        internal static void TryInstall(bool swapGate)
        {
            if (!swapGate)
            {
                if (sStatus == "off")
                {
                    sStatus = "skipped:no-swap-gate";
                }

                return;
            }

            try
            {
                Responder responder = Responder.Instance;
                if (responder == null)
                {
                    return;
                }

                if (sModelField == null)
                {
                    sModelField = typeof(Responder).GetField("mHudModel", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (sModelField == null || !sModelField.FieldType.IsAssignableFrom(typeof(NoForkHudModel)))
                    {
                        sStatus = "skipped:no-field";
                        sModelField = null;
                        return;
                    }
                }

                object model = sModelField.GetValue(responder);
                if (model is NoForkHudModel)
                {
                    sStatus = "on";
                    return;
                }

                if (model != null)
                {
                    if (sStatus != "on")
                    {
                        sStatus = "late";
                    }

                    return;
                }

                sModelField.SetValue(responder, new NoForkHudModel());
                Installs++;
                sStatus = "on";
            }
            catch (Exception ex)
            {
                sStatus = "error:" + ex.GetType().Name;
            }
        }

        // The display queue the mod set for the active Sim, or null (no mirror shown: the game's answers).
        private static List<IInteractionInstance> Mirrored()
        {
            Sim active = Sim.ActiveActor;
            if (NoForkAuthorityHook.DisplayQueue == null || active == null || active.ObjectId.Value != NoForkAuthorityHook.DisplayQueueSim)
            {
                return null;
            }

            return NoForkAuthorityHook.DisplayQueue as List<IInteractionInstance>;
        }

        private static bool MirroredHas(ulong interactionId)
        {
            List<IInteractionInstance> mirrored = Mirrored();
            if (mirrored == null)
            {
                return false;
            }

            foreach (IInteractionInstance item in mirrored)
            {
                if (item != null && item.Id == interactionId)
                {
                    return true;
                }
            }

            return false;
        }

        // The server's Sim's conversation partner, as this client's Sim, or null.
        private static Sim MirroredPartner()
        {
            ulong partner = NoForkAuthorityHook.DisplaySocialPartner;
            Sim sim = partner == 0uL ? null : GameObject.GetObject<Sim>(new ObjectGuid(partner));
            return sim == null || sim.HasBeenDestroyed ? null : sim;
        }

        List<IInteractionInstance> IHudModel.GetInteractionList()
        {
            List<IInteractionInstance> mirrored = Mirrored();
            return mirrored != null ? new List<IInteractionInstance>(mirrored) : GetInteractionList();
        }

        IInteractionInstance IHudModel.GetCurrentInteraction()
        {
            List<IInteractionInstance> mirrored = Mirrored();
            if (mirrored != null)
            {
                return mirrored.Count > 0 ? mirrored[0] : null;
            }

            return GetCurrentInteraction();
        }

        bool IHudModel.IsInteractionCancellableByPlayer(ulong interactionID)
        {
            return MirroredHas(interactionID) || IsInteractionCancellableByPlayer(interactionID);
        }

        bool IHudModel.CancelInteraction(ulong interactionID)
        {
            if (MirroredHas(interactionID))
            {
                NoForkAuthorityHook.OfferCancelIntent(interactionID);
                return true;
            }

            return CancelInteraction(interactionID);
        }

        // The HUD's conversation item: while the mirror is shown the click parks a leave intent (when the server says the
        // Sim is in a conversation) and is never handed to the puppet's own queue, as with the fork.
        void IHudModel.CancelSocializing()
        {
            if (Mirrored() != null)
            {
                if (NoForkAuthorityHook.DisplayPostureSocializing && Sim.ActiveActor != null)
                {
                    NoForkAuthorityHook.OfferLeaveConversation(Sim.ActiveActor.ObjectId.Value);
                }

                return;
            }

            CancelSocializing();
        }

        bool IHudModel.IsNestedInteractionForCurrentPosture(IInteractionInstance iinstance)
        {
            if (iinstance is QueueMirrorItem)
            {
                Predicate<object> nested = NoForkAuthorityHook.DisplayNested;
                return nested != null && nested(iinstance);
            }

            return IsNestedInteractionForCurrentPosture(iinstance);
        }

        bool IHudModel.IsPostureSocializing
        {
            get { return Mirrored() != null ? NoForkAuthorityHook.DisplayPostureSocializing : IsPostureSocializing; }
        }

        bool IHudModel.IsSocializing
        {
            get
            {
                if (Mirrored() != null)
                {
                    Sim partner = MirroredPartner();
                    return partner != null && partner.IsHuman;
                }

                return IsSocializing;
            }
        }

        ISimDescription IHudModel.TalkedToSimDesc
        {
            get
            {
                if (Mirrored() != null)
                {
                    Sim partner = MirroredPartner();
                    return partner == null ? null : (ISimDescription)(object)partner.SimDescription;
                }

                return TalkedToSimDesc;
            }
        }

        ThumbnailKey IHudModel.TalkedToSimThumbnail
        {
            get
            {
                if (Mirrored() != null)
                {
                    Sim partner = MirroredPartner();
                    return partner == null ? ThumbnailKey.kInvalidThumbnailKey : partner.GetThumbnailKey();
                }

                return TalkedToSimThumbnail;
            }
        }
    }
}
