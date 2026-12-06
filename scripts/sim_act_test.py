"""sim_act.py's "NOT running" line: python -m unittest scripts.sim_act_test"""
from __future__ import annotations

import contextlib
import io
import sys
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import sim_act  # noqa: E402

BODY = "-- DIAG_RUN --\n  ok = true\n  actorId = 7\n  picked = SocialInteractionA\n"


class NotRunning(unittest.TestCase):
    """2026-10-31: the whole stack read Pause and the line blamed the queue ("add --clear, and --hold"). A tick that did
    not move over the wait says the game is paused (the probe, the queue and DIAG_STATE mocked: no game reached)."""

    def run_act(self, ticks: list[str | None]) -> str:
        out = io.StringIO()
        with mock.patch.object(sim_act, "run_probe", return_value=BODY),                 mock.patch.object(sim_act, "queue_head", return_value=("SocialInteractionA", "queued")),                 mock.patch.object(sim_act, "game_tick", side_effect=ticks), mock.patch.object(sim_act.time, "sleep"),                 contextlib.redirect_stdout(out):
            self.assertEqual(sim_act.main(["Pablo", "sim:Jennifer", "Chat", "--wait", "0.001"]), 2)
        return out.getvalue()

    def test_a_still_tick_says_the_game_is_paused(self) -> None:
        text = self.run_act(["500", "500"])
        self.assertIn("the game is paused (tick did not move, 500)", text)
        self.assertNotIn("still behind", text)

    def test_a_moving_tick_still_blames_the_queue(self) -> None:
        self.assertIn("still behind the current interaction", self.run_act(["500", "530"]))

    def test_no_tick_read_keeps_the_old_hints(self) -> None:
        self.assertIn("still behind the current interaction", self.run_act([None]))
        self.assertIn("the pick left the queue", sim_act.not_running_hint("empty", "5", "6"))


class OrphanedSocializingPosture(unittest.TestCase):
    """two-park-meet RESET-FAILED on Iliana (20261205-234018): 'left in SocializingPosture (its stand-up ran and it did
    not get up)'. An orphaned SocializingPosture fails every queued interaction's posture transition, its stand-up
    (LeaveConversationImmediately) too, so --stand unwinds it with a null posture first, then reads the posture."""

    def test_the_orphan_is_unwound_before_the_posture_read_and_the_stand_up(self) -> None:
        src = sim_act.TEMPLATE
        orphan = src.index('actor.Posture.GetType().Name == "SocializingPosture"')
        self.assertIn("actor.InteractionQueue.RunningInteraction == null", src[orphan:orphan + 300])
        self.assertIn("actor.InteractionQueue.TransitionInteraction == null", src[orphan:orphan + 300])
        unwind = src.index("actor.Posture = null;", orphan)
        self.assertLess(unwind, src.index('sb.Append(";posture=")'))
        self.assertLess(unwind, src.index("actor.Posture.GetStandingTransition()"))
        self.assertIn('";orphan=SocializingPosture"', src)


class ReactionReading(unittest.TestCase):
    """Suite 13 conv-client-cancel: after the park place the server's Jennifer had a ReactionInteraction queued, the reset
    cleared it, and she and Iliana still ended 5.9 m off with an idle check of Ok. The actor read names what a queued
    reaction reacts to (the game's ReactionInteraction runs its Sim to that target, autonomy or not)."""

    def test_every_actor_read_names_its_reactions(self) -> None:
        src = sim_act.TEMPLATE
        self.assertIn('"mLookAtTarget"', src)
        self.assertIn('"mRouteToTarget"', src)
        self.assertIn('";reaction="', src)
        self.assertLess(src.index('.Append(";above=")'), src.index(".Append(Reactions(actor));"))
        self.assertLess(src.index(".Append(Reactions(actor));"), src.index('sb.Append(";cleared=1");'))

    def test_the_printed_summary_keeps_the_reaction(self) -> None:
        # Suite 14 conv-client-cancel: the reset logged "was=ReactionInteraction" with no source, because the summary's
        # key list dropped the reaction field. It is printed as one token, so scenarios.act_fields still reads the line.
        import inspect
        main_src = inspect.getsource(sim_act)
        self.assertIn('summary += " reaction=" + fields["reaction"].replace(" ", "/")', main_src)
        import scenarios
        line = "actor=Iliana was=ReactionInteraction queued=1 reaction=Cheer@Sim:1/963.49,1057.11/2.3/m,route=1"
        self.assertEqual(scenarios.act_fields(line)["reaction"], "Cheer@Sim:1/963.49,1057.11/2.3/m,route=1")
        self.assertEqual(scenarios.act_fields(line)["queued"], "1")


class QueueSituationLeave(unittest.TestCase):
    """Suite 14 conv-client-cancel: Iliana came to the reset in a town Play Tag game. The clear cancelled its interaction,
    but PlayTagInteraction.Cleanup leaves the game only outside a yielding context, so the game pushed its interaction on
    her again at the park. The clear takes the actor out of each situation behind its queue with the engine's own
    participant-gone call before it cancels."""

    def test_clear_leaves_the_queues_situations_by_the_engines_call_first(self) -> None:
        src = sim_act.TEMPLATE
        body = src[src.index("private static string LeaveQueueSituations(Sim actor)"):src.index("private static string Short(string type)")]
        self.assertIn("root.NotifyParticipantDeleted(actor);", body)
        self.assertIn("s.Interactions", body)  # a situation that forced a queued interaction
        self.assertIn("typeof(Situation).IsAssignableFrom(field.FieldType)", body)  # one a queued interaction holds
        self.assertIn("situations.Contains(held)", body)  # only situations the actor is in
        self.assertNotIn("PlayTag", body)  # by structure, not a game's name
        clear = src.index("sb.Append(LeaveQueueSituations(actor));")
        self.assertLess(clear, src.index("actor.InteractionQueue.CancelAllInteractions(); // --clear alone"))

    def test_the_printed_summary_keeps_what_was_left(self) -> None:
        import inspect
        self.assertIn('summary += " left=" + fields["left"]', inspect.getsource(sim_act))


class IdleLogicHold(unittest.TestCase):
    """Suite 12 two-hud-server-away and two-lots-apart: Sim.RunIdleLogic, armed by the reset's own clear and stand-up,
    queued a Terrain.RouteAway after the place and left the Sim 1.19 m off its start. The clear takes the Sim's
    IdleLogicTimer alarm off through the engine's call when it leaves the Sim idle."""

    def test_the_alarm_goes_by_the_engines_call_and_the_handle_is_left_invalid(self) -> None:
        src = sim_act.TEMPLATE
        body = src[src.index("private static string HoldIdleLogic(Sim actor)"):src.index("private static string Short(string type)")]
        self.assertIn('GetField("mIdleLogicTimer"', body)
        self.assertIn("actor.RemoveAlarm(handle);", body)
        # AddOrResetAlarm re-arms only an invalid handle; a removed one left in place would be rescheduled dead.
        self.assertIn("field.SetValue(actor, Sims3.Gameplay.Utilities.AlarmHandle.kInvalidHandle);", body)

    def test_only_an_idle_cleared_sim_and_after_the_stand_up_is_decided(self) -> None:
        src = sim_act.TEMPLATE
        call = src.index("sb.Append(HoldIdleLogic(actor));")
        guard = src.rindex("if (Clear && actor.InteractionQueue.Count == 0 && (actor.Posture == null || actor.Posture == actor.Standing))", 0, call)
        self.assertLess(src.index('sb.Append(";stand=")'), guard)

    def test_the_printed_summary_keeps_it(self) -> None:
        import inspect
        self.assertIn('summary += " idleLogic=" + fields["idleLogic"]', inspect.getsource(sim_act))


if __name__ == "__main__":
    unittest.main()
