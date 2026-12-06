using System;
using System.Collections.Generic;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("Wave6.ConversationLotTopicsRoundTripAndValidation")]
    private static void Wave6ConversationLotTopicsRoundTripAndValidation()
    {
        const ulong parkLot = 9038443088839058560uL;
        const ulong secondLot = 7787005346371421056uL;

        ConversationState cs = new ConversationState();
        cs.SimA = 1001uL;
        cs.SimB = 1002uL;
        cs.InConversation = true;
        cs.WhoseTurn = 1001uL;
        cs.WhoTalkedLast = 0uL;

        Assert(!cs.AddLotTopic(0uL, "Visiting Park", true), "Zero lot id must be rejected.");
        Assert(!cs.AddLotTopic(parkLot, "", true), "Empty topic name must be rejected.");
        Assert(!cs.AddLotTopic(parkLot, "Bad:Topic", true), "Colon in topic name must be rejected.");
        Assert(!cs.AddLotTopic(parkLot, "Bad,Topic", true), "Comma in topic name must be rejected.");
        Assert(!cs.AddLotTopic(parkLot, "Bad|Topic", true), "Pipe in topic name must be rejected.");

        Assert(cs.AddLotTopic(parkLot, "Visiting Park", false), "Valid expired lot topic adds.");
        Assert(cs.AddLotTopic(parkLot, "Visiting Park", false), "Duplicate entry is idempotent.");
        Assert(cs.LotTopics.Count == 1, "Idempotent add keeps one entry.");
        Assert(cs.AddLotTopic(secondLot, "Outdoors", true), "Second lot topic adds.");

        string line = cs.Line();
        Assert(line == "Cv|1001|1002|1|1001|0|-|-|9038443088839058560:Visiting Park:0,7787005346371421056:Outdoors:1",
            "Expected 10-field Cv line with lot topics: " + line);

        ConversationState parsed;
        Assert(ConversationState.Parse(("12|" + line).Split('|'), out parsed), "10-field Cv line parses back.");
        Assert(parsed.LotTopics.Count == 2, "Parsed both lot topic entries.");

        ulong lotId;
        string topicType;
        bool active;
        Assert(ConversationState.TryParseLotTopic(parsed.LotTopics[0], out lotId, out topicType, out active)
            && lotId == parkLot && topicType == "Visiting Park" && !active,
            "First parsed entry carries lotId, topicType, and expired flag.");
        Assert(ConversationState.TryParseLotTopic(parsed.LotTopics[1], out lotId, out topicType, out active)
            && lotId == secondLot && topicType == "Outdoors" && active,
            "Second parsed entry carries lotId, topicType, and active flag.");

        ConversationState reject;
        Assert(!ConversationState.Parse("4|Cv|1001|1002|1|1001|0|-|-|extra".Split('|'), out reject),
            "Malformed 10th field without lot:topic:flag must still fail.");
        Assert(!ConversationState.Parse("4|Cv|1001|1002|1|1001|0|-|-|0:Visiting Park:1".Split('|'), out reject),
            "Zero lot id in 10th field must fail.");
        Assert(!ConversationState.Parse("4|Cv|1001|1002|1|1001|0|-|-|123:Visiting Park:2".Split('|'), out reject),
            "Non-binary active flag must fail.");
        Assert(ConversationState.Parse("4|Cv|1001|1002|1|1001|0|-|-|-".Split('|'), out reject)
            && reject.LotTopics.Count == 0,
            "Dash 10th field parses with zero lot topics.");
    }

    [Test("Wave6.ConversationLotTopicActivityAndRecencyReconcile")]
    private static void Wave6ConversationLotTopicActivityAndRecencyReconcile()
    {
        Assert(ConversationState.IsLotTopicActive(0f, 100f, 1f), "Zero-duration lot topic never expires.");
        Assert(ConversationState.IsLotTopicActive(4f, 12.0f, 8.0f), "Topic at exact 4.0h boundary stays active.");
        Assert(!ConversationState.IsLotTopicActive(4f, 12.05f, 8.0f), "Topic past 4.0h expires.");

        // Client still within 4h window when server has expired -> recency pushed past expiry.
        float expiredRecency = ConversationState.ReconcileTopicRecency(false, 4f, 12.0f, 8.5f);
        Assert(!ConversationState.IsLotTopicActive(4f, 12.0f, expiredRecency),
            "Expired server lot topic forces client topic expired.");

        // Early world clock (< duration) still produces expired recency without underflow failure.
        float earlyExpired = ConversationState.ReconcileTopicRecency(false, 4f, 1.0f, 0.5f);
        Assert(!ConversationState.IsLotTopicActive(4f, 1.0f, earlyExpired),
            "Early-clock expiry stays expired.");

        // Client drifted past 4h (or past 90% threshold) while server is still active -> refreshed.
        float refreshedExpired = ConversationState.ReconcileTopicRecency(true, 4f, 12.1f, 8.0f);
        Assert(ConversationState.IsLotTopicActive(4f, 12.1f, refreshedExpired),
            "Active server lot topic revives drifted client topic.");

        float refreshedFuture = ConversationState.ReconcileTopicRecency(true, 4f, 10.0f, 12.0f);
        Assert(refreshedFuture == 10.0f, "Future recency resets cleanly to client clock.");

        float kept = ConversationState.ReconcileTopicRecency(true, 4f, 9.0f, 8.0f);
        Assert(kept == 8.0f, "Fresh client topic within margin preserves its recency.");

        float zeroDur = ConversationState.ReconcileTopicRecency(false, 0f, 12.0f, 8.0f);
        Assert(zeroDur == 8.0f, "Zero-duration topic recency is untouched.");
    }

    [Test("Wave6.ConversationPublisherEmitsOnLotTopicExpiry")]
    private static void Wave6ConversationPublisherEmitsOnLotTopicExpiry()
    {
        ConversationPublisher pub = new ConversationPublisher();
        ConversationState initial = new ConversationState();
        initial.SimA = 1uL;
        initial.SimB = 2uL;
        initial.InConversation = true;
        initial.WhoseTurn = 1uL;
        initial.AddLotTopic(9038443088839058560uL, "Visiting Park", true);

        List<string> first = pub.Pass(new List<ConversationState> { initial }, false);
        Assert(first.Count == 1, "Initial publish emits Cv with active lot topic.");
        Assert(pub.Pass(new List<ConversationState> { initial }, false).Count == 0, "Unchanged state emits nothing.");

        ConversationState expired = new ConversationState();
        expired.SimA = 1uL;
        expired.SimB = 2uL;
        expired.InConversation = true;
        expired.WhoseTurn = 1uL;
        expired.AddLotTopic(9038443088839058560uL, "Visiting Park", false);

        List<string> updated = pub.Pass(new List<ConversationState> { expired }, false);
        Assert(updated.Count == 1 && updated[0].EndsWith(":Visiting Park:0", StringComparison.Ordinal),
            "Flipping lot topic from active to expired emits updated Cv line.");
    }

    [Test("Wave6.SeatedLateJoinSkipsRequestStateOnlyForSeatPostureHistory")]
    private static void Wave6SeatedLateJoinSkipsRequestStateOnlyForSeatPostureHistory()
    {
        const uint seatDriver = 101u;
        const uint otherDriver = 202u;

        Assert(CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: seatDriver),
            "History R line for the Sim's own seat posture machine with no bridge must use EnterState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: false,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: seatDriver),
            "Live R lines must keep using RequestState so stand-up transitions animate.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 99u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: seatDriver),
            "Bridged R lines must keep waiting/routing through RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: seatDriver,
            serverDriver: seatDriver),
            "Sims not seated on a containment slot must keep using RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: 0u,
            serverDriver: seatDriver),
            "Missing posture driver must keep using RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: otherDriver),
            "Secondary machines (phone/prop) on a seated Sim must keep using RequestState.");
    }

    [Test("Wave6.SourceContractsForMenuAndSeatedFixes")]
    private static void Wave6SourceContractsForMenuAndSeatedFixes()
    {
        string root = SolutionRoot();
        string hostMain = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(hostMain.Contains("AppendConversationLotTopics("),
            "ReadConversation must attach lot active topics.");
        Assert(hostMain.Contains("ReconcileConversationLotTopics("),
            "ReplayConversation must reconcile lot active topics.");
        Assert(hostMain.Contains("ShouldEnterSeatedJoinStateForLine("),
            "ApplyReplayBatch case 'R' must check seated late-join history lines.");
    }
}
