import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

try:
    from . import front_door_walk as walk
    from .front_door_walk import accepted_command, failed_interaction, score
except ImportError:
    import front_door_walk as walk
    from front_door_walk import accepted_command, failed_interaction, score


class FrontDoorWalkTests(unittest.TestCase):
    @staticmethod
    def readings(x, y, z, description=123):
        return {r: {"position": [x, y, z], "object": 42, "description": description}
                for r in ("server", "client1", "client2")}

    def test_wire_height_and_matching_ground_positions_do_not_prove_arrival(self):
        target = [1264.473, 49.725, 1204.412]
        before = self.readings(1240, 48.975, 1204)
        ground = self.readings(target[0], 48.975, target[2])
        self.assertTrue(score(before["server"]["position"], target,
                              [r["position"] for r in ground.values()], "accepted")["passed"])
        self.assertFalse(walk.elevated_score(before, ground, target, .1)["within_target"])
        raised = self.readings(target[0] - 1.8, target[1], target[2])
        self.assertTrue(walk.elevated_score(before, raised, target, .1)["within_target"])
        raised["client2"]["position"][1] -= .11
        self.assertFalse(walk.elevated_score(before, raised, target, .1)["within_target"])

    def test_direct_queue_requires_a_correlated_ack_and_two_settled_readings(self):
        args = SimpleNamespace(endpoints=["a", "b", "c"], actor=42, public="public", player=2,
                               target=[4, 1, 0], height_tolerance=.1, timeout=10)
        conn = Mock()
        ack = {"$type": "command_accepted", "commandId": "receipt"}
        conn.command.return_value = True, None, ack
        before, target = self.readings(0, 0, 0), self.readings(4, 1, 0)
        result = {}
        with patch.object(walk, "read_actors", side_effect=[before, target, target]) as sample, \
                patch.object(walk.simctl, "Conn", return_value=conn) as connect, patch.object(walk.time, "sleep"):
            walk.elevated_queue(args, result)
        connect.assert_called_once_with("public", 30, wire="json", player_id=2, join=False)
        self.assertEqual(sample.call_count, 3)
        self.assertEqual(result["acknowledgement"], ack)
        self.assertEqual(result["verdict"], "PASS_COMMAND_AND_POSITIONS")
        self.assertEqual(conn.command.call_args.kwargs["interaction"]["targetPosition"], {"x": 4, "y": 1, "z": 0})
        conn.command.return_value = False, "not owned", None
        with patch.object(walk, "read_actors", return_value=before), patch.object(walk.simctl, "Conn", return_value=conn):
            result = {}
            walk.elevated_queue(args, result)
            self.assertEqual(result["verdict"], "FAIL")

    def test_roles_must_observe_same_sim_description(self):
        a, b = self.readings(0, 0, 0)["server"], self.readings(0, 0, 0, 321)["server"]
        with patch.object(walk, "native_actor", side_effect=lambda endpoint, _: a if endpoint != "c" else b):
            with self.assertRaisesRegex(ValueError, "same Sim description"):
                walk.read_actors(["a", "b", "c"], 42)

    def test_native_failure_must_match_the_actor_and_queued_gohere(self):
        rows = [{"kind": "interaction_queued", "payload": {"actorObjectId": 42, "interactionId": 7,
                 "interactionKey": "Sims3.Gameplay.Core.Terrain+GoHere+SameLotDefinition"}},
                {"kind": "interaction_failed", "payload": {"actorObjectId": 43, "interactionId": 7}},
                {"kind": "interaction_failed", "payload": {"actorObjectId": 42, "interactionId": 8}}]
        self.assertIsNone(failed_interaction(rows, 42, "accepted"))
        failure = {"actorObjectId": 42, "interactionId": 7, "reason": "native route failed"}
        rows.append({"kind": "interaction_failed", "payload": failure})
        self.assertEqual(failed_interaction(rows, 42, "accepted"), failure)
        self.assertIsNone(failed_interaction(rows, 42, None))

    def test_an_unrelated_or_unaccepted_command_never_counts(self):
        receipts = [{"kind": "intent_forwarded", "payload": {"actor": 42, "commandId": "a"}},
                    {"kind": "command_accepted", "payload": {"commandId": "b"}}]
        self.assertIsNone(accepted_command(receipts, 42))
        receipts.append({"kind": "command_accepted", "payload": {"commandId": "a"}})
        self.assertEqual(accepted_command(receipts, 42), "a")
        self.assertIsNone(accepted_command(receipts, 43))
        non_gohere = [{"kind": "intent_forwarded", "payload": {"actor": 42, "commandId": "c", "key": "Sims3.Gameplay.Objects.Electronics.PhoneSmart+BrowseTheWeb+Definition"}},
                      {"kind": "command_accepted", "payload": {"commandId": "c"}}]
        self.assertIsNone(accepted_command(non_gohere, 42))
        gohere = [{"kind": "user_intent_forwarded", "payload": {"actor": 42, "commandId": "d", "type": "Terrain+GoHere+SameLotDefinition", "name": "Go Here"}},
                  {"kind": "command_accepted", "payload": {"commandId": "d"}}]
        self.assertEqual(accepted_command(gohere, 42), "d")

    def test_real_command_movement_target_and_both_views_are_required(self):
        before, target = [0, 0, 0], [2, 0, 0]
        positions = [[2, 0, 0], [2.01, 0, 0], [1.99, 0, 0]]
        self.assertTrue(score(before, target, positions, "a")["passed"])
        self.assertFalse(score(before, target, positions, None)["passed"])
        self.assertFalse(score(target, target, positions, "a")["passed"])
        self.assertFalse(score(before, [4.1, 0, 0], positions, "a")["passed"])
        self.assertFalse(score(before, target, positions[:2], "a")["passed"])
        positions[2] = [2.2, 0, 0]
        self.assertFalse(score(before, target, positions, "a")["passed"])

    def test_native_gohere_arrival_radius_does_not_relax_client_convergence(self):
        positions = [[3.1, 0, 0], [3.11, 0, 0], [3.09, 0, 0]]
        measured = score([0, 0, 0], [5, 0, 0], positions, "actual")
        self.assertTrue(measured["passed"])
        self.assertEqual(measured["native_arrival_radius_m"], 2.0)
        self.assertFalse(score([0, 0, 0], [5.2, 0, 0], positions, "actual")["passed"])
        positions[2] = [3.3, 0, 0]
        self.assertFalse(score([0, 0, 0], [5, 0, 0], positions, "actual")["passed"])


if __name__ == "__main__":
    unittest.main()
