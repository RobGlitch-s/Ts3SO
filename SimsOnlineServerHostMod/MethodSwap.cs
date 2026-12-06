using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Socializing;

namespace SimsOnlineServerHost
{
    // Startup method swap (Session L spike, 2026-10-22; the sims3-modernization mods/ts3fixes mechanism, see
    // docs/engine/sims3-modernization-crossref.md "Method replacement without a fork build"). At startup, before the
    // world loads, a game method's MonoMethod header (40 bytes at MethodHandle.Value; the name word at +0x18 stays) is
    // replaced by a mod method's, and a stub method of the mod receives the game method's header, so the original stays
    // callable through the stub. The interpreter caches a method's transformed code by its MonoMethod, and resolves a
    // callee's RuntimeMethod when the caller is transformed (+0x14 of the MonoMethod), so the swap takes only on a
    // method that no transformed caller has resolved yet: a loaded world is too late, OnStartupApp is early enough.
    // The stub form must never run on a method whose +0x14 is nonzero: the stub would inherit that RuntimeMethod,
    // whose method is the target, whose header is then the replacement's, and the replacement would call itself.
    //
    // The spike's target is the fork's PresenterHook.StreamOwnsIdle(Sim): the server's game calls it for every Sim's
    // standing posture (SkipIdleCallbacks, SkipIdleRequest) and, with presenter mode off there, it answers false. The
    // replacement counts the calls and answers through the stub, so the server's behaviour is unchanged and the count
    // shows the swap took. The switch is the package tunable kMethodSwap (Initializer.cs): make-mod writes it True into
    // the package's Current_Tuning when SIMSONLINE_METHOD_SWAP=1 is set on the build (`SIMSONLINE_METHOD_SWAP=1 python
    // scripts/quick_loop.py run --mod --boot`), and the game's tuning loader sets the field before any mod code runs.
    // A boot sends the mod no bridge command before LOAD_SAVE and TS3's runtime has no environment reads, so a runtime
    // tune cannot reach it in time; the tunable swap.stream-owns-idle is read too, for a boot path that one day relays a
    // tune first. Status in SACS_RECORDER status: methodSwap=off|on|skipped:<why>|error:<type>,methodSwapHits=N.
    //
    // The second swap is the player-scope gate on the game's send-home: Sim.MakeSimGoHomeInCarOrBoat's full
    // overload, where every MakeSimGoHome of a Sim with a home lot ends (141 call sites: situations, lot rules, socials,
    // careers). On the server a claimed Sim is not the selected one, so the game treats it as an NPC: placed on a
    // community lot it got GoHome at High priority (ForcePushPriority, non-selectable) within a second, over and over
    // (scratch/GoHomeWhyProbe.cs, run 20261022-031048). The replacement refuses, for a Sim whose household holds a Sim in
    // SET_SIM_SCOPE's claimed set (ServerHostMain.IsScopeHousehold; the household, as the fork's H1 makes the
    // whole household selectable, so a housemate such as Pablo is held like Jennifer), a push below UserDirected (ForcePushPriority's NonCriticalNPCBehavior for a
    // selectable Sim) or at High (its default for a non-selectable one: High ranks above UserDirected, so the first gate,
    // below UserDirected only, let the unselected player's GoHome through, GoHomeGateProbe 2026-10-22). Privacy and the
    // critical levels above it still pass; every other Sim, the server's own NPCs and townies included, goes through the
    // original. On a client the rule is the presenter's instead (Main, 2026-10-22): a puppet's interactions come from the
    // server, so the client's own game never sends one home, whoever it is (the fork's PresenterHook.IsPuppet: presenter
    // on and not the player's own Sim; it answers false on the server, where presenter mode is off).
    // Status: goHomeSwap=off|on|skipped:<why>,goHomeCalls=N,goHomeRefused=N,goHomePuppets=N,goHomeLast=<FirstName>/<id>/<level>.
    //
    // The third swap is Sim.LoopIdle, with its own switch: the package tunable kLoopIdleSwap
    // (True unless SIMSONLINE_LOOPIDLE_SWAP=0 on the build) or the tunable swap.loop-idle. The game's routing code calls LoopIdle
    // when a route has to wait or make room at a portal (PortalComponent's lane wait and
    // PushSimsAtPortalDestRouteInterruptCallback, RoutingComponent.PushSims with waitForPushes, the steering
    // adaptor's push at the destination), and LoopIdle throws "Attempt to call LoopIdle from another thread" on any
    // task but the Sim's own. A client's copy walks on the presentation module's task (Walks: DoRoute with
    // ExecutionFromNonSimTaskIsSafe), so contention at a staircase or a door ended the copy's walk and it stood until
    // the walk-end snap (ride m3, both clients: 1.5 s into the porch climb, a 5.41 m snap). On a client, a call from
    // another task for a Sim with no sync target now returns without idling (the stream carries the server Sim's idle);
    // the server, the Sim's own task and a Sim in a synchronised pair go through the original. It is the first swap of
    // an instance method: the stub and the replacement are instance methods of LoopIdleShape with LoopIdle's own
    // shape (this, no parameters, void), so every caller's argument count stays right, and `this` is the Sim.
    // Status: loopIdleSwap=off|on|skipped:<why>|error:<type>,loopIdleCalls=N,loopIdleSkips=N,loopIdleLast=<sim id>.
    //
    // The fourth swap is Sim.SwitchToOutfitWithSpin(ClothesChangeReason) (2026-11-16), with its own switch: the package
    // tunable kOutfitReasonSwap (True unless SIMSONLINE_OUTFIT_SWAP=0 on the build) or the tunable swap.outfit-reason. It is the
    // game's entry for an outfit change it decides itself, by a reason: the weather, the room, going off the lot, work.
    // The route adaptor asks it before every route (SimScriptAdaptor: GoingOffLot, GoingOutside, LeavingRoom). A copy
    // walks its own plan and starts a route again at each of the server's legs, so a client's game asked at moments
    // the server's game did not, and decided by its own weather. Ride 050220 on boot claude-tick1, both clients: as
    // the copy left the porch stairs for its run to the car the client's game changed its outfit with the spin
    // (0.5 s, 18:02:27.5); the server's Sim did not change until 18:02:51. The copy's run began 0.9 s after the
    // server's, it walked 0.67 times the server's speed for 3 s and boarded 490 ms late (the scorer: pace, two
    // teleports, a slide of 6.89 m). A copy's outfit is the server's: the Ou line carries the category and index
    // (ServerHostMain.ReplayOutfit) and the spin streams as animation. On a client the call now returns without
    // changing anything unless outfit.own-change is 1; the server goes through the original. The other overloads
    // (a category, an outfit key, a helper: interactions and the replay) are untouched.
    // Status: outfitSwap=off|on|skipped:<why>|error:<type>,outfitCalls=N,outfitSkips=N,outfitLast=<sim id>/<reason>.
    internal static class MethodSwap
    {
        internal const string TunableName = "swap.stream-owns-idle";
        private const int kHeader = 40;
        private const int kName = 0x18;
        private const int kCompiled = 0x14;

        public static long Hits;
        private static string sStatus = "off";

        public static long GoHomeCalls;
        public static long GoHomeRefused;
        public static long GoHomePuppets;
        private delegate bool IdTest(ulong id);
        private static IdTest sIsPuppet;
        private static bool sPuppetResolved;
        public static string GoHomeLast = "-"; // the last call's Sim and level (which Sims a client's own game sends home)
        private static string sGoHomeStatus = "off";

        internal const string LoopIdleTunableName = "swap.loop-idle";
        public static long LoopIdleCalls;
        public static long LoopIdleSkips;
        public static ulong LoopIdleLast; // the last Sim whose LoopIdle from another task was skipped
        private static string sLoopIdleStatus = "off";

        internal const string OutfitTunableName = "swap.outfit-reason";
        public static long OutfitCalls;
        public static long OutfitSkips;
        public static string OutfitLast = "-"; // the last copy whose own outfit change was skipped, and the reason
        private static string sOutfitStatus = "off";

        // The fourth swap is the client authority gate without the gameplay fork (W2, 2026-12-05). The fork puts its gate
        // inside the interaction queue's one insert method: on a client, a Sim the client does not own queues only what
        // the server sent, and a refused player pick is parked for the mod to send to the server (DrainUserIntents).
        // Without the fork nothing produced a pick, so a no-fork client's clicks ran in its own game and never reached
        // the server. This swap puts the same gate in front of that method: the decision and its state are the fork's
        // own class, compiled into the mod as NoForkAuthorityHook (scripts/nofork_hook_sync.py), which
        // ServerHostMain.AuthorityHook() answers with when the fork's type is absent. The gate is asked before the
        // method's own first lines (the fork asks a few lines in, before the insert-time test); a refused insert gets
        // the fork's answer: the failure callback, and false.
        // Installed only when the fork's AuthorityHook is absent. Switch: the package tunable kInsertGateSwap (True
        // unless SIMSONLINE_INSERT_SWAP=0 on the build). No runtime tunable: a swap is taken at startup or not at all.
        // Status: insertSwap=off|on|skipped:<why>|error:<type>,insertCalls=N,insertBlocked=N,insertParked=N.
        public static long InsertCalls;   // inserts the gate was asked about (mode not off)
        public static long InsertBlocked; // refused
        public static long InsertParked;  // refused player picks parked for the server
        private static string sInsertStatus = "off";
        private static FieldInfo sQueueActor;
        private static FieldInfo sEntryFlags;
        private static MethodInfo sEntryFailure;

        // The fifth swap is the stuck-check gate without the gameplay fork (2026-12-06). The game arms a stuck check for
        // every Sim each day; when it fires on a Sim that has not moved it searches routes on the Sim's lot and resets the
        // Sim after three failed rounds. On a client every Sim's check is the server's (docs/design/client-stuck-check.md:
        // suite 8's client 3 spent 7.1 s on one failed search for a wild horse copy). The fork asks
        // AuthorityHook.SkipStuckCheck at the top of LotManager.RunStuckCheckHelper.RunStuckCheck; this swap asks the same
        // gate (NoForkAuthorityHook) in front of that method. Installed with the insert-gate swap and under its switch
        // (kInsertGateSwap), only when the fork's AuthorityHook is absent.
        // Status: stuckSwap=off|on|skipped:<why>|error:<type>; the gate's counters are in the authority status.
        private static string sStuckStatus = "off";

        // The sixth swap is the daily-work gate without the gameplay fork (2026-12-06, docs/design/client-daily-work.md).
        // The fork asks AuthorityHook.SkipDailyWork at the top of each daily job's alarm callback that the server owns:
        // LotManager.CleanUpLotsAndInventories (the venue cleanup), AlienUtils.AlienVisitationCallBack,
        // PetPoolManager.AlarmCallBack and PetAdoption.RefreshCallBack. This swap asks the same gate (NoForkAuthorityHook)
        // in front of each, all four or none. Installed with the insert-gate swap and under its switch, only when the
        // fork's AuthorityHook is absent. The fork's alarm watch has no swap: it sits inside AlarmManager's loop.
        // Status: dailySwap=off|on|skipped:<why>|error:<type>; the gate's counters are in the authority status.
        private static string sDailyStatus = "off";

        // Without the fork's alarm watch the stall words still name these jobs and the stuck check: each swap's hook
        // notes its game method's name (taken from the method at install, Type.Method) around the game's own run.
        private static string[] sDailyNames = new string[] { "-", "-", "-", "-" };
        private static string sStuckName = "-";

        // The seventh swap is the conversation-mirror rule without the gameplay fork (2026-12-06). On a client the Cv
        // replay builds the server's conversations with no social-group situation, and the engine's own leave path ends
        // in a call on that situation: suite 9 (no fork), conv-client-cancel, the cancel threw NullReferenceException.
        // The fork's conversation-mirror slice asks PresenterHook.StreamOwnsConversation at the membership entries; this
        // swap asks the same rule (StreamOwnsConversation below) in front of all four of them, all or none:
        // SocialComponent.LeaveConversation (the HUD's and the posture's cancel), SocialComponent.JoinConversationWith
        // (no join into such a conversation), Conversation.AddSim (the stream sets the members of a conversation it owns;
        // the engine's add would end in SocialGroupSituation.SimAddedToConversation on the missing situation) and
        // Conversation.RemoveSim (a destroyed copy only comes off the member list; with one member left that member's
        // conversation ends). The fork's AddSim edit returns before the method's first statement, so the hook in front
        // of the whole method is the same rule. Installed with the insert-gate swap and under its switch, only when the
        // fork's AuthorityHook is absent. Status: convSwap=off|on|skipped:<why>|error:<type>, convSkips=N.
        private static string sConvStatus = "off";
        public static long ConversationCallsSkipped;

        // The exit-reason watch (2026-12-06, docs/design/copy-walk-stair-ends.md): observation only.
        // A Sim's exit reasons are written by three methods of Sim and nothing else: AddExitReason, RemoveExitReason and
        // ClearExitReasons. Each is swapped for a hook that, for a Sim the motion watch is watching and only when the
        // call changes the flags, notes the change and its callers in the watch's events, then runs the game's method
        // through its stub unchanged. Suite 8: a copy carried ExitReason.Default from the car's get-out, and the stair
        // action it then ran cancelled the copy's walk; this names who left it. Switch: the package tunable
        // kExitReasonWatch (True unless SIMSONLINE_EXIT_WATCH=0 on the build), on the server and the clients alike.
        // Status: exitWatch=off|on|skipped:<why>|error:<type>,exitNotes=N.
        private static string sExitWatchStatus = "off";
        public static long ExitNotes;
        // Copies whose saved exit reasons a client dropped at its world load (ServerHostMain.DropLoadedExitReasons).
        public static long SavedExitReasonsDropped;

        // True once Install has decided the insert-gate swap (taken or not).
        internal static bool InstallRan;

        // True once the insert-gate swap took: the mod's own gate class stands in for the fork's.
        internal static bool InsertGateOn
        {
            get { return sInsertStatus == "on"; }
        }

        // The queue's insert method's shape: an instance method, (entry, index), bool. After Install `this` is the
        // InteractionQueue in both.
        public sealed class InsertShape
        {
            // Receives the insert method's header; its own body never runs after Install.
            public bool Stub(InteractionInstance entry, int index)
            {
                InsertCalls += 0;
                return false;
            }

            // Runs under the insert method's MonoMethod.
            public bool Hook(InteractionInstance entry, int index)
            {
                bool refused = false;
                try
                {
                    if (NoForkAuthorityHook.Mode != 0 && entry != null)
                    {
                        object self = this;
                        Sim actor = sQueueActor.GetValue(self) as Sim;
                        if (actor != null)
                        {
                            InsertCalls++;
                            int flags = Convert.ToInt32(sEntryFlags.GetValue(entry), CultureInfo.InvariantCulture);
                            InteractionDefinition definition = entry.InteractionDefinition;
                            string name = definition != null ? definition.GetType().FullName : entry.GetType().FullName;
                            if (!NoForkAuthorityHook.AllowInsert(actor.ObjectId.Value, flags, entry.Id, entry.GroupId, name))
                            {
                                refused = true;
                                InsertBlocked++;
                                int parked = NoForkAuthorityHook.UserIntentSequence;
                                NoForkAuthorityHook.OfferUserIntent(entry, flags);
                                if (NoForkAuthorityHook.UserIntentSequence != parked)
                                {
                                    InsertParked++;
                                }

                                sEntryFailure.Invoke(entry, new object[] { entry.InstanceActor });
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // The gate must never break an insert: an insert it did not refuse goes to the game's own method.
                    SwallowedErrors.Note();
                }

                return refused ? false : Stub(entry, index);
            }
        }

        // RunStuckCheckHelper.RunStuckCheck's shape: an instance method, (Sim), void. After Install `this` is the helper.
        public sealed class StuckCheckShape
        {
            // Receives the stuck check's header; its own body never runs after Install.
            public void Stub(Sim sim)
            {
                sStuckStatus += string.Empty;
            }

            // Runs under the stuck check's MonoMethod.
            public void Hook(Sim sim)
            {
                try
                {
                    if (NoForkAuthorityHook.Mode != 0 && sim != null && NoForkAuthorityHook.SkipStuckCheck(sim.ObjectId.Value))
                    {
                        return;
                    }
                }
                catch (Exception)
                {
                    // The gate must never break the check: anything it did not skip goes to the game's own method.
                    SwallowedErrors.Note();
                }

                // Named for the stall words (no-fork alarm note): the server's checks, and a client's in Observe.
                int token = NoForkAuthorityHook.AlarmBegin(sStuckName);
                try
                {
                    Stub(sim);
                }
                finally
                {
                    NoForkAuthorityHook.AlarmEnd(token);
                }
            }
        }

        // The four daily jobs' shapes: static methods, no parameters, void. Each stub receives one job's header.
        public static class DailyWorkShape
        {
            public static void CleanupStub()
            {
                sDailyStatus += string.Empty;
            }

            public static void AlienStub()
            {
                sDailyStatus += string.Empty;
            }

            public static void PoolStub()
            {
                sDailyStatus += string.Empty;
            }

            public static void AdoptionStub()
            {
                sDailyStatus += string.Empty;
            }

            public static void CleanupHook()
            {
                if (!Skip(NoForkAuthorityHook.DailyLotCleanup))
                {
                    int token = NoForkAuthorityHook.AlarmBegin(sDailyNames[0]);
                    try
                    {
                        CleanupStub();
                    }
                    finally
                    {
                        NoForkAuthorityHook.AlarmEnd(token);
                    }
                }
            }

            public static void AlienHook()
            {
                if (!Skip(NoForkAuthorityHook.DailyAlienVisit))
                {
                    int token = NoForkAuthorityHook.AlarmBegin(sDailyNames[1]);
                    try
                    {
                        AlienStub();
                    }
                    finally
                    {
                        NoForkAuthorityHook.AlarmEnd(token);
                    }
                }
            }

            public static void PoolHook()
            {
                if (!Skip(NoForkAuthorityHook.DailyPetPoolRefill))
                {
                    int token = NoForkAuthorityHook.AlarmBegin(sDailyNames[2]);
                    try
                    {
                        PoolStub();
                    }
                    finally
                    {
                        NoForkAuthorityHook.AlarmEnd(token);
                    }
                }
            }

            public static void AdoptionHook()
            {
                if (!Skip(NoForkAuthorityHook.DailyPetAdoptionRefresh))
                {
                    int token = NoForkAuthorityHook.AlarmBegin(sDailyNames[3]);
                    try
                    {
                        AdoptionStub();
                    }
                    finally
                    {
                        NoForkAuthorityHook.AlarmEnd(token);
                    }
                }
            }

            private static bool Skip(int work)
            {
                try
                {
                    return NoForkAuthorityHook.Mode != 0 && NoForkAuthorityHook.SkipDailyWork(work);
                }
                catch (Exception)
                {
                    // The gate must never break the job: anything it did not skip goes to the game's own method.
                    SwallowedErrors.Note();
                    return false;
                }
            }
        }

        // Sim's three exit-reason writers' shapes: instance methods, (ExitReason) or (), void. After Install `this` is a Sim.
        public sealed class ExitReasonShape
        {
            // Receive the game methods' headers; their own bodies never run after Install.
            public void AddStub(ExitReason reason)
            {
                ExitNotes += 0;
            }

            public void RemoveStub(ExitReason reason)
            {
                ExitNotes += 0;
            }

            public void ClearStub()
            {
                ExitNotes += 0;
            }

            // Run under the game methods' MonoMethods.
            public void AddHook(ExitReason reason)
            {
                object self = this;
                Sim sim = self as Sim;
                if (sim != null && MotionWatch.Watching(sim.ObjectId.Value) && (sim.ExitReason & reason) != reason)
                {
                    NoteExit(sim, "add " + ExitWord(reason), sim.ExitReason | reason);
                }

                AddStub(reason);
            }

            public void RemoveHook(ExitReason reason)
            {
                object self = this;
                Sim sim = self as Sim;
                if (sim != null && MotionWatch.Watching(sim.ObjectId.Value) && (sim.ExitReason & reason) != ExitReason.None)
                {
                    NoteExit(sim, "remove " + ExitWord(reason), sim.ExitReason & ~reason);
                }

                RemoveStub(reason);
            }

            public void ClearHook()
            {
                object self = this;
                Sim sim = self as Sim;
                if (sim != null && MotionWatch.Watching(sim.ObjectId.Value) && sim.ExitReason != ExitReason.None)
                {
                    NoteExit(sim, "clear", ExitReason.None);
                }

                ClearStub();
            }
        }

        // The flags as one word: the names, or the number for a value with no single name (Default is every flag).
        private static string ExitWord(ExitReason reason)
        {
            return reason.ToString().Replace(", ", "+") + "=" + ((int)reason).ToString(CultureInfo.InvariantCulture);
        }

        private static void NoteExit(Sim sim, string what, ExitReason after)
        {
            try
            {
                ExitNotes++;
                MotionWatch.Note(sim.ObjectId.Value, "exit " + what + ": " + ExitWord(sim.ExitReason) + " -> " + ExitWord(after)
                    + " by " + MotionWatch.Callers(6));
            }
            catch (Exception)
            {
                // The watch must never break the game's write: the stub runs after this either way.
                SwallowedErrors.Note();
            }
        }

        // The fork's PresenterHook.StreamOwnsConversation, for a client without the fork: a conversation with no
        // social-group situation is one the Cv replay built (the engine's own always have one), and the stream owns it.
        // A client only (the gate's mode is off on the server); never throws.
        internal static bool StreamOwnsConversation(Conversation conv)
        {
            try
            {
                if (NoForkAuthorityHook.Mode == 0 || conv == null || conv.SocialGroupSituation != null)
                {
                    return false;
                }

                ConversationCallsSkipped++;
                return true;
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
                return false;
            }
        }

        // SocialComponent's leave and join: instance methods, `this` is the component after Install.
        public sealed class SocialShape
        {
            public void LeaveStub()
            {
                ConversationCallsSkipped += 0;
            }

            public bool JoinStub(Sim target)
            {
                return target == null;
            }

            public void LeaveHook()
            {
                object self = this;
                SocialComponent social = self as SocialComponent;
                if (social != null && StreamOwnsConversation(social.Conversation))
                {
                    return; // the server's Sim leaves it, not this copy
                }

                LeaveStub();
            }

            public bool JoinHook(Sim target)
            {
                object self = this;
                SocialComponent social = self as SocialComponent;
                if (social != null && (StreamOwnsConversation(social.Conversation)
                    || (target != null && target.SocialComponent != null && StreamOwnsConversation(target.SocialComponent.Conversation))))
                {
                    return false;
                }

                return JoinStub(target);
            }
        }

        // Conversation.AddSim and RemoveSim: instance methods, (Sim), void; `this` is the conversation after Install.
        public sealed class ConversationShape
        {
            public void AddStub(Sim sim)
            {
                ConversationCallsSkipped += 0;
            }

            public void AddHook(Sim sim)
            {
                object self = this;
                Conversation conv = self as Conversation;
                if (conv != null && StreamOwnsConversation(conv))
                {
                    return; // the stream sets the members of a conversation it owns
                }

                AddStub(sim);
            }

            public void RemoveStub(Sim sim)
            {
                ConversationCallsSkipped += 0;
            }

            public void RemoveHook(Sim sim)
            {
                object self = this;
                Conversation conv = self as Conversation;
                if (conv != null && StreamOwnsConversation(conv))
                {
                    // Members is the conversation's own member list.
                    ICollection<Sim> members = conv.Members;
                    members.Remove(sim);
                    if (members.Count == 1)
                    {
                        Sim last = null;
                        foreach (Sim member in members)
                        {
                            last = member;
                        }

                        members.Clear();
                        if (last != null && last.SocialComponent != null && last.SocialComponent.Conversation == conv)
                        {
                            last.SocialComponent.Conversation = null;
                            last.SocialComponent.UpdateSocializingUI();
                        }
                    }

                    return;
                }

                RemoveStub(sim);
            }
        }

        // Sim.LoopIdle's shape: an instance method, no parameters, void. After Install `this` is a Sim in both.
        public sealed class LoopIdleShape
        {
            // Receives LoopIdle's header; its own body never runs after Install.
            public void Stub()
            {
                LoopIdleLast = 0;
            }

            // Runs under LoopIdle's MonoMethod.
            public void Hook()
            {
                object self = this;
                Sim sim = self as Sim;
                LoopIdleCalls++;
                if (ShouldSkipLoopIdle(sim))
                {
                    LoopIdleSkips++;
                    LoopIdleLast = sim.ObjectId.Value;
                    try
                    {
                        MotionWatch.Note(LoopIdleLast, "LoopIdle from another task skipped (a route's wait or push at a portal)");
                    }
                    catch (Exception)
                    {
                        // Diagnostic MotionWatch logging must never abort the animation swap hook.
                        SwallowedErrors.Note();
                    }

                    return;
                }

                Stub();
            }
        }

        // Sim.SwitchToOutfitWithSpin(ClothesChangeReason)'s shape: an instance method, one parameter, void. After
        // Install `this` is a Sim in both.
        public sealed class OutfitReasonShape
        {
            // Receives the game method's header; its own body never runs after Install.
            public void Stub(Sim.ClothesChangeReason reason)
            {
                OutfitLast = "-";
            }

            // Runs under the game method's MonoMethod.
            public void Hook(Sim.ClothesChangeReason reason)
            {
                object self = this;
                Sim sim = self as Sim;
                OutfitCalls++;
                if (sim != null && !ServerHostMain.IsServerRole && Tunables.Get("outfit.own-change", 0.0) < 1.0)
                {
                    OutfitSkips++;
                    try
                    {
                        OutfitLast = sim.ObjectId.Value.ToString(CultureInfo.InvariantCulture) + "/" + reason.ToString();
                        MotionWatch.Note(sim.ObjectId.Value, "outfit change of the client's own game skipped (" + reason.ToString() + "): the server's outfit line decides");
                    }
                    catch (Exception)
                    {
                        // Diagnostic MotionWatch logging must never abort the outfit swap hook.
                        SwallowedErrors.Note();
                    }

                    return;
                }

                Stub(reason);
            }
        }

        // Receives StreamOwnsIdle's header; its own body never runs after Install.
        public static bool StreamOwnsIdleStub(Sim sim)
        {
            return sim == null && sim != null;
        }

        // Runs under StreamOwnsIdle's MonoMethod: the count, then the original's answer.
        public static bool StreamOwnsIdleHook(Sim sim)
        {
            Hits++;
            return StreamOwnsIdleStub(sim);
        }

        // Receives MakeSimGoHomeInCarOrBoat's header; its own body never runs after Install.
        public static bool GoHomeStub(Sim sim, IOwnableVehicle ownableVehicle, bool pushAsContinuation, InteractionPriority priority,
            Sim.WalkStyle walkStyle, Callback startedCallback, Callback completedCallback, Callback failedCallback)
        {
            return sim == null && sim != null;
        }

        // Runs under MakeSimGoHomeInCarOrBoat's MonoMethod: a claimed Sim goes home only when its player says so.
        public static bool GoHomeHook(Sim sim, IOwnableVehicle ownableVehicle, bool pushAsContinuation, InteractionPriority priority,
            Sim.WalkStyle walkStyle, Callback startedCallback, Callback completedCallback, Callback failedCallback)
        {
            GoHomeCalls++;
            GoHomeLast = (sim != null ? sim.FirstName + "/" + sim.ObjectId.Value.ToString(CultureInfo.InvariantCulture) : "null") + "/" + priority.Level;
            if (sim != null && IsPuppet(sim.ObjectId.Value))
            {
                GoHomePuppets++;
                return false;
            }

            InteractionPriorityLevel level = priority.Level;
            bool engineSendHome = level < InteractionPriorityLevel.UserDirected || level == InteractionPriorityLevel.High;
            if (sim != null && engineSendHome && ServerHostMain.IsScopeHousehold(sim))
            {
                GoHomeRefused++;
                return false;
            }

            return GoHomeStub(sim, ownableVehicle, pushAsContinuation, priority, walkStyle, startedCallback, completedCallback, failedCallback);
        }

        // Pure decision helper for LoopIdle guard: only a presenter-owned copy called off the Sim's task skips.
        internal static bool ShouldSkipLoopIdleDecision(
            bool hasSim,
            bool isServerRole,
            bool hasSyncTarget,
            bool isSimTask,
            bool hasPuppetHook,
            bool isPuppet,
            bool isActiveActor)
        {
            if (!hasSim || isServerRole || hasSyncTarget || isSimTask)
            {
                return false;
            }

            return hasPuppetHook ? isPuppet : !isActiveActor;
        }

        private static bool ShouldSkipLoopIdle(Sim sim)
        {
            if (sim == null || ServerHostMain.IsServerRole || sim.SynchronizationTarget != null
                || Sims3.SimIFace.Simulator.CurrentTask == sim.ObjectId)
            {
                return false;
            }

            EnsurePuppetResolved();
            bool hasPuppetHook = sIsPuppet != null;
            bool isPuppet = hasPuppetHook && IsPuppet(sim.ObjectId.Value);
            bool isActiveActor = !hasPuppetHook && object.ReferenceEquals(sim, Sim.ActiveActor);
            return ShouldSkipLoopIdleDecision(true, false, false, false, hasPuppetHook, isPuppet, isActiveActor);
        }

        private static void EnsurePuppetResolved()
        {
            if (sPuppetResolved)
            {
                return;
            }

            sPuppetResolved = true;
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "Sims3GameplaySystems")
                    {
                        continue;
                    }

                    Type hook = asm.GetType("SimsOnline.Hooks.PresenterHook", false);
                    MethodInfo m = hook == null ? null : hook.GetMethod("IsPuppet", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(ulong) }, null);
                    if (m != null)
                    {
                        sIsPuppet = (IdTest)Delegate.CreateDelegate(typeof(IdTest), m);
                    }
                }
            }
            catch (Exception)
            {
                // Stock or incompatible gameplay assembly: fall back to non-puppet mode without breaking MethodSwap.
                SwallowedErrors.Note();
                sIsPuppet = null;
            }
        }

        // PresenterHook.IsPuppet, resolved on the first call (the fork's type; no fork: never a puppet).
        internal static bool IsPuppet(ulong simId)
        {
            EnsurePuppetResolved();
            try
            {
                return sIsPuppet != null && sIsPuppet(simId);
            }
            catch (Exception)
            {
                // PresenterHook reflection probe must fail closed (treat as non-puppet).
                SwallowedErrors.Note();
                return false;
            }
        }

        internal static string Describe()
        {
            return "methodSwap=" + sStatus + ",methodSwapHits=" + Hits.ToString(CultureInfo.InvariantCulture)
                + ",goHomeSwap=" + sGoHomeStatus + ",goHomeCalls=" + GoHomeCalls.ToString(CultureInfo.InvariantCulture)
                + ",goHomeRefused=" + GoHomeRefused.ToString(CultureInfo.InvariantCulture) + ",goHomePuppets=" + GoHomePuppets.ToString(CultureInfo.InvariantCulture) + ",goHomeLast=" + GoHomeLast
                + ",loopIdleSwap=" + sLoopIdleStatus + ",loopIdleCalls=" + LoopIdleCalls.ToString(CultureInfo.InvariantCulture)
                + ",loopIdleSkips=" + LoopIdleSkips.ToString(CultureInfo.InvariantCulture) + ",loopIdleLast=" + LoopIdleLast.ToString(CultureInfo.InvariantCulture)
                + ",outfitSwap=" + sOutfitStatus + ",outfitCalls=" + OutfitCalls.ToString(CultureInfo.InvariantCulture)
                + ",outfitSkips=" + OutfitSkips.ToString(CultureInfo.InvariantCulture) + ",outfitLast=" + OutfitLast
                + ",insertSwap=" + sInsertStatus + ",insertCalls=" + InsertCalls.ToString(CultureInfo.InvariantCulture)
                + ",insertBlocked=" + InsertBlocked.ToString(CultureInfo.InvariantCulture)
                + ",insertParked=" + InsertParked.ToString(CultureInfo.InvariantCulture)
                + ",gateMode=" + NoForkAuthorityHook.Mode.ToString(CultureInfo.InvariantCulture)
                + ",convSwap=" + sConvStatus + ",convSkips=" + ConversationCallsSkipped.ToString(CultureInfo.InvariantCulture)
                + ",stuckSwap=" + sStuckStatus
                + ",exitWatch=" + sExitWatchStatus + ",exitNotes=" + ExitNotes.ToString(CultureInfo.InvariantCulture)
                + ",savedExitDropped=" + SavedExitReasonsDropped.ToString(CultureInfo.InvariantCulture) + ",dailySwap=" + sDailyStatus
                + ",hudModel=" + NoForkHudModel.Status + ",hudLeaves=" + NoForkAuthorityHook.LeaveIntentSequence.ToString(CultureInfo.InvariantCulture)
                + ",hudCancels=" + NoForkAuthorityHook.CancelIntentSequence.ToString(CultureInfo.InvariantCulture);
        }

        private static bool Wanted()
        {
            return Initializer.MethodSwapWanted || Tunables.Get(TunableName, 0.0) >= 1.0;
        }

        private static int RuntimeMethodWord(MethodBase m)
        {
            return Marshal.ReadInt32(m.MethodHandle.Value, kCompiled);
        }

        // Their SwapMethod: the replacement's header over the original's, bytes 0..0x17 and 0x1c..0x27.
        private static void Swap(MethodBase original, MethodBase replacement)
        {
            IntPtr o = original.MethodHandle.Value;
            byte[] repl = new byte[kHeader];
            Marshal.Copy(replacement.MethodHandle.Value, repl, 0, kHeader);
            Marshal.Copy(repl, 0, o, kName);
            Marshal.Copy(repl, kName + 4, new IntPtr(o.ToInt32() + kName + 4), kHeader - kName - 4);
        }

        // OnStartupApp, after the startup commands and before the bridge pump: the swap, when wanted and safe.
        internal static void Install()
        {
            if (Initializer.LoopIdleSwapWanted || Tunables.Get(LoopIdleTunableName, 0.0) >= 1.0)
            {
                sLoopIdleStatus = InstallLoopIdle();
            }

            if (Initializer.OutfitReasonSwapWanted || Tunables.Get(OutfitTunableName, 0.0) >= 1.0)
            {
                sOutfitStatus = InstallOutfitReason();
            }

            if (Initializer.ExitReasonWatchWanted)
            {
                sExitWatchStatus = InstallExitReasonWatch();
            }

            if (Initializer.InsertGateSwapWanted)
            {
                sInsertStatus = InstallInsertGate();
                sConvStatus = InstallConversation();
                sStuckStatus = InstallStuckCheck();
                sDailyStatus = InstallDailyWork();

                // No fork, no H1: the server's game takes a claimed Sim for an NPC and sends it home at High priority.
                // Suite 9 (20261206-054136, no fork): Gunther, player 3's Sim, was pushed home three times and stood
                // 459 m from his start. The go-home gate is on the stock game's own method, so without the fork it goes
                // in with the insert-gate swap, not only under the kMethodSwap spike switch. Beside the fork, H1 holds.
                if (!ForkPresent())
                {
                    sGoHomeStatus = InstallGoHome();
                }
            }

            // From here AuthorityHook() may settle on "no gate": a lookup before this (the startup commands run first)
            // would have cached the absence of a swap that was still to come.
            InstallRan = true;

            try
            {
                if (!Wanted())
                {
                    sStatus = "off";
                    return;
                }

                if (sGoHomeStatus == "off")
                {
                    sGoHomeStatus = InstallGoHome();
                }

                Type hook = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems")
                    {
                        hook = asm.GetType("SimsOnline.Hooks.PresenterHook", false);
                    }
                }

                if (hook == null)
                {
                    sStatus = "skipped:no-fork";
                    return;
                }

                MethodInfo target = hook.GetMethod("StreamOwnsIdle", BindingFlags.Public | BindingFlags.Static);
                MethodInfo stub = typeof(MethodSwap).GetMethod("StreamOwnsIdleStub", BindingFlags.Public | BindingFlags.Static);
                MethodInfo repl = typeof(MethodSwap).GetMethod("StreamOwnsIdleHook", BindingFlags.Public | BindingFlags.Static);
                if (target == null || stub == null || repl == null)
                {
                    sStatus = "skipped:no-method";
                    return;
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    sStatus = "skipped:resolved-already";
                    return;
                }

                Swap(stub, target);
                Swap(target, repl);
                sStatus = "on";
            }
            catch (Exception ex)
            {
                sStatus = "error:" + ex.GetType().Name;
            }
        }

        // The stock game's own instance method, so no fork is needed; the status for Describe.
        // The queue's private insert method (entry, index) -> bool, with the gate in front of it. Not installed beside
        // the gameplay fork: its own gate sits inside the method already.
        private static string InstallInsertGate()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems" && asm.GetType("SimsOnline.Hooks.AuthorityHook", false) != null)
                    {
                        return "skipped:fork";
                    }
                }

                BindingFlags hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                BindingFlags shape = BindingFlags.Public | BindingFlags.Instance;
                Type[] parameters = new Type[] { typeof(InteractionInstance), typeof(int) };
                MethodInfo target = typeof(InteractionQueue).GetMethod("InsertInteraction", hidden, null, parameters, null);
                MethodInfo stub = typeof(InsertShape).GetMethod("Stub", shape, null, parameters, null);
                MethodInfo repl = typeof(InsertShape).GetMethod("Hook", shape, null, parameters, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                FieldInfo actor = typeof(InteractionQueue).GetField("mActor", hidden);
                FieldInfo flags = typeof(InteractionInstance).GetField("mFlags", hidden);
                MethodInfo failure = null;
                foreach (MethodInfo candidate in typeof(InteractionInstance).GetMethods(hidden))
                {
                    if (candidate.Name == "CallCallbackOnFailure" && candidate.GetParameters().Length == 1)
                    {
                        failure = candidate;
                        break;
                    }
                }

                if (actor == null || flags == null || failure == null)
                {
                    return "skipped:no-member";
                }

                if (target.IsVirtual || target.IsStatic || target.ReturnType != typeof(bool))
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                sQueueActor = actor;
                sEntryFlags = flags;
                sEntryFailure = failure;
                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The lot manager's stuck check (private, in its nested helper class) with the gate in front of it. Not installed
        // beside the gameplay fork: its own gate sits inside the method already.
        private static string InstallStuckCheck()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems" && asm.GetType("SimsOnline.Hooks.AuthorityHook", false) != null)
                    {
                        return "skipped:fork";
                    }
                }

                BindingFlags hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                BindingFlags shape = BindingFlags.Public | BindingFlags.Instance;
                Type[] parameters = new Type[] { typeof(Sim) };
                Type helper = typeof(LotManager).GetNestedType("RunStuckCheckHelper", BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo target = helper == null ? null : helper.GetMethod("RunStuckCheck", hidden, null, parameters, null);
                MethodInfo stub = typeof(StuckCheckShape).GetMethod("Stub", shape, null, parameters, null);
                MethodInfo repl = typeof(StuckCheckShape).GetMethod("Hook", shape, null, parameters, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (target.IsVirtual || target.IsStatic || target.ReturnType != typeof(void))
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                sStuckName = helper.Name + "." + target.Name;
                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The four daily jobs with the gate in front of each, all or none. Not installed beside the gameplay fork.
        private static string InstallDailyWork()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems" && asm.GetType("SimsOnline.Hooks.AuthorityHook", false) != null)
                    {
                        return "skipped:fork";
                    }
                }

                BindingFlags hidden = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                BindingFlags shape = BindingFlags.Public | BindingFlags.Static;
                Type[] none = Type.EmptyTypes;
                MethodInfo[] targets = new MethodInfo[]
                {
                    typeof(LotManager).GetMethod("CleanUpLotsAndInventories", hidden, null, none, null),
                    typeof(AlienUtils).GetMethod("AlienVisitationCallBack", hidden, null, none, null),
                    typeof(Sims3.Gameplay.PetSystems.PetPoolManager).GetMethod("AlarmCallBack", hidden, null, none, null),
                    typeof(Sims3.Gameplay.PetSystems.PetAdoption).GetMethod("RefreshCallBack", hidden, null, none, null),
                };
                string[] jobs = new string[] { "Cleanup", "Alien", "Pool", "Adoption" };
                MethodInfo[] stubs = new MethodInfo[jobs.Length];
                MethodInfo[] hooks = new MethodInfo[jobs.Length];
                for (int i = 0; i < jobs.Length; i++)
                {
                    stubs[i] = typeof(DailyWorkShape).GetMethod(jobs[i] + "Stub", shape, null, none, null);
                    hooks[i] = typeof(DailyWorkShape).GetMethod(jobs[i] + "Hook", shape, null, none, null);
                    if (targets[i] == null || stubs[i] == null || hooks[i] == null)
                    {
                        return "skipped:no-method";
                    }

                    if (!targets[i].IsStatic || targets[i].ReturnType != typeof(void))
                    {
                        return "skipped:shape";
                    }

                    if (RuntimeMethodWord(targets[i]) != 0 || RuntimeMethodWord(stubs[i]) != 0)
                    {
                        return "skipped:resolved-already";
                    }
                }

                for (int i = 0; i < jobs.Length; i++)
                {
                    sDailyNames[i] = targets[i].DeclaringType.Name + "." + targets[i].Name;
                    Swap(stubs[i], targets[i]);
                    Swap(targets[i], hooks[i]);
                }

                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The three writers, all or none (a half-installed watch would name some writers and hide others).
        private static string InstallExitReasonWatch()
        {
            try
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                Type[] one = new Type[] { typeof(ExitReason) };
                MethodInfo[] targets = new MethodInfo[]
                {
                    typeof(Sim).GetMethod("AddExitReason", flags, null, one, null),
                    typeof(Sim).GetMethod("RemoveExitReason", flags, null, one, null),
                    typeof(Sim).GetMethod("ClearExitReasons", flags, null, Type.EmptyTypes, null),
                };
                MethodInfo[] stubs = new MethodInfo[]
                {
                    typeof(ExitReasonShape).GetMethod("AddStub", flags, null, one, null),
                    typeof(ExitReasonShape).GetMethod("RemoveStub", flags, null, one, null),
                    typeof(ExitReasonShape).GetMethod("ClearStub", flags, null, Type.EmptyTypes, null),
                };
                MethodInfo[] hooks = new MethodInfo[]
                {
                    typeof(ExitReasonShape).GetMethod("AddHook", flags, null, one, null),
                    typeof(ExitReasonShape).GetMethod("RemoveHook", flags, null, one, null),
                    typeof(ExitReasonShape).GetMethod("ClearHook", flags, null, Type.EmptyTypes, null),
                };
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] == null || stubs[i] == null || hooks[i] == null)
                    {
                        return "skipped:no-method";
                    }

                    // Sim implements the three for IActor, so in IL they are virtual and final: no class can override
                    // them, and the JIT calls a final method directly, the stub's call from its hook included (the stub
                    // takes the target's flags). A virtual method that is not final is still refused. Suites 11 and 12
                    // logged exitWatch=skipped:shape on every game: the plain IsVirtual test refused these, and the watch
                    // never ran.
                    if ((targets[i].IsVirtual && !targets[i].IsFinal) || targets[i].IsStatic || targets[i].ReturnType != typeof(void))
                    {
                        return "skipped:shape";
                    }

                    if (RuntimeMethodWord(targets[i]) != 0 || RuntimeMethodWord(stubs[i]) != 0)
                    {
                        return "skipped:resolved-already";
                    }
                }

                for (int i = 0; i < targets.Length; i++)
                {
                    Swap(stubs[i], targets[i]);
                    Swap(targets[i], hooks[i]);
                }

                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The four conversation entries with the rule in front of each, all or none. Not installed beside the fork.
        private static string InstallConversation()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems" && asm.GetType("SimsOnline.Hooks.AuthorityHook", false) != null)
                    {
                        return "skipped:fork";
                    }
                }

                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                Type[] none = Type.EmptyTypes;
                Type[] oneSim = new Type[] { typeof(Sim) };
                MethodInfo[] targets = new MethodInfo[]
                {
                    typeof(SocialComponent).GetMethod("LeaveConversation", flags, null, none, null),
                    typeof(SocialComponent).GetMethod("JoinConversationWith", flags, null, oneSim, null),
                    typeof(Conversation).GetMethod("AddSim", flags, null, oneSim, null),
                    typeof(Conversation).GetMethod("RemoveSim", flags, null, oneSim, null),
                };
                MethodInfo[] stubs = new MethodInfo[]
                {
                    typeof(SocialShape).GetMethod("LeaveStub", flags, null, none, null),
                    typeof(SocialShape).GetMethod("JoinStub", flags, null, oneSim, null),
                    typeof(ConversationShape).GetMethod("AddStub", flags, null, oneSim, null),
                    typeof(ConversationShape).GetMethod("RemoveStub", flags, null, oneSim, null),
                };
                MethodInfo[] hooks = new MethodInfo[]
                {
                    typeof(SocialShape).GetMethod("LeaveHook", flags, null, none, null),
                    typeof(SocialShape).GetMethod("JoinHook", flags, null, oneSim, null),
                    typeof(ConversationShape).GetMethod("AddHook", flags, null, oneSim, null),
                    typeof(ConversationShape).GetMethod("RemoveHook", flags, null, oneSim, null),
                };
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] == null || stubs[i] == null || hooks[i] == null)
                    {
                        return "skipped:no-method";
                    }

                    if (targets[i].IsVirtual || targets[i].IsStatic || targets[i].ReturnType != stubs[i].ReturnType)
                    {
                        return "skipped:shape";
                    }

                    if (RuntimeMethodWord(targets[i]) != 0 || RuntimeMethodWord(stubs[i]) != 0)
                    {
                        return "skipped:resolved-already";
                    }
                }

                for (int i = 0; i < targets.Length; i++)
                {
                    Swap(stubs[i], targets[i]);
                    Swap(targets[i], hooks[i]);
                }

                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        private static string InstallLoopIdle()
        {
            try
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                MethodInfo target = typeof(Sim).GetMethod("LoopIdle", flags, null, Type.EmptyTypes, null);
                MethodInfo stub = typeof(LoopIdleShape).GetMethod("Stub", flags, null, Type.EmptyTypes, null);
                MethodInfo repl = typeof(LoopIdleShape).GetMethod("Hook", flags, null, Type.EmptyTypes, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (target.IsVirtual || target.IsStatic)
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        private static string InstallOutfitReason()
        {
            try
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                Type[] shape = new Type[] { typeof(Sim.ClothesChangeReason) };
                MethodInfo target = typeof(Sim).GetMethod("SwitchToOutfitWithSpin", flags, null, shape, null);
                MethodInfo stub = typeof(OutfitReasonShape).GetMethod("Stub", flags, null, shape, null);
                MethodInfo repl = typeof(OutfitReasonShape).GetMethod("Hook", flags, null, shape, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (target.IsVirtual || target.IsStatic || target.ReturnType != typeof(void))
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The gameplay fork is loaded: its AuthorityHook is in the game's gameplay assembly.
        private static bool ForkPresent()
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name == "Sims3GameplaySystems" && asm.GetType("SimsOnline.Hooks.AuthorityHook", false) != null)
                {
                    return true;
                }
            }

            return false;
        }

        // The stock game's own method, so no fork is needed; the status for Describe.
        private static string InstallGoHome()
        {
            try
            {
                Type[] args = new Type[]
                {
                    typeof(Sim), typeof(IOwnableVehicle), typeof(bool), typeof(InteractionPriority), typeof(Sim.WalkStyle),
                    typeof(Callback), typeof(Callback), typeof(Callback),
                };
                BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                MethodInfo target = typeof(Sim).GetMethod("MakeSimGoHomeInCarOrBoat", flags, null, args, null);
                MethodInfo stub = typeof(MethodSwap).GetMethod("GoHomeStub", flags, null, args, null);
                MethodInfo repl = typeof(MethodSwap).GetMethod("GoHomeHook", flags, null, args, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }
    }
}
