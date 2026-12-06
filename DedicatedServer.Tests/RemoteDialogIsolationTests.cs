using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private sealed class DialogRecordingHost : IAuthoritativeSimulationHost
    {
        private readonly SimulationSnapshot _snapshot = new(
            1L,
            "MockWorld",
            "Mock.sims3",
            GameSpeed.Normal,
            new[]
            {
                new SimSnapshot(5uL, "AliceSim", 0uL, new Vector3Dto(1f, 0f, 1f), null, null, null, 1000uL),
                new SimSnapshot(6uL, "BobSim", 0uL, new Vector3Dto(2f, 0f, 2f), null, null, null, 1000uL),
            },
            Array.Empty<ObjectSnapshot>());

        public List<ClientCommand.AnswerDialog> DialogAnswers { get; } = new();
        public List<ulong> ClearedGates { get; } = new();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task LoadSaveAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task LoadSaveViaMenuAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveGameAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MergeLotStateAsync(LotExportBundle bundle, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<SimulationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) => Task.FromResult(_snapshot);
        public Task<SimulationSnapshot> GetSnapshotSinceAsync(long sinceTick, CancellationToken cancellationToken) => Task.FromResult(_snapshot);
        public Task SetServerAutonomyAsync(ulong simObjectId, bool disabled, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RegisterAutonomyGateAsync(ulong simObjectId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task ClearAutonomyGateAsync(ulong simObjectId, CancellationToken cancellationToken)
        {
            ClearedGates.Add(simObjectId);
            return Task.CompletedTask;
        }

        public Task<CommandResult> ApplyCommandAsync(ClientCommand command, CancellationToken cancellationToken)
        {
            if (command is ClientCommand.AnswerDialog answer)
            {
                DialogAnswers.Add(answer);
            }

            return Task.FromResult(CommandResult.Accepted(command.CommandId));
        }
    }

    [Test("RemoteDialogIsolation.DisconnectCancelsPendingDialogsWithDefaultFallback")]
    private static void RemoteDialogIsolationDisconnectCancelsPendingDialogsWithDefaultFallback()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();

        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(10, 5uL, "TwoButton", new[] { "Move in?", "Yes", "No" })),
            "First dialog request should be tracked.");
        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(11, 5uL, "StringInput", new[] { "Rename", "Name", "" })),
            "Second dialog request should be tracked.");
        Assert(session.PendingRemoteDialogCount == 2, "Both dialogs must be pending before disconnect.");

        CommandResult? disconnectResult = session.ReleasePlayerClaimsAndLeaveAsync(1, CancellationToken.None).GetAwaiter().GetResult();
        Assert(disconnectResult != null && disconnectResult.IsAccepted, "Disconnect cleanup must succeed.");
        Assert(session.PendingRemoteDialogCount == 0, "Disconnect must clear all pending dialogs for the player.");
        Assert(host.DialogAnswers.Count == 2
            && host.DialogAnswers.All(a => a.SimObjectId == 5uL && a.Answer == null)
            && host.DialogAnswers.Select(a => a.RequestId).OrderBy(id => id).SequenceEqual(new[] { 10, 11 }),
            "Disconnect must resolve both pending dialogs immediately with default fallback (Answer = null).");

        // Rejoin and attempt a late answer for request 10 -> must fail closed.
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult late = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 10, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!late.IsAccepted, "Late AnswerDialog after disconnect fallback must be rejected deterministically.");
        Assert(host.DialogAnswers.Count == 2, "Rejected late answer must not reach host.");
    }

    [Test("RemoteDialogIsolation.LeaveSessionCancelsPendingDialogsWithDefaultFallback")]
    private static void RemoteDialogIsolationLeaveSessionCancelsPendingDialogsWithDefaultFallback()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(20, 5uL, "AcceptCancel", new[] { "Confirm?" })),
            "Dialog request must be tracked.");

        CommandResult leave = session.HandleCommandAsync(new ClientCommand.LeaveSession(Guid.NewGuid(), 1), CancellationToken.None).GetAwaiter().GetResult();
        Assert(leave.IsAccepted, "LeaveSession must be accepted.");
        Assert(session.PendingRemoteDialogCount == 0, "LeaveSession must drain pending dialogs.");
        Assert(host.DialogAnswers.Count == 1
            && host.DialogAnswers[0].RequestId == 20
            && host.DialogAnswers[0].SimObjectId == 5uL
            && host.DialogAnswers[0].Answer == null,
            "LeaveSession must immediately send default fallback AnswerDialog(Answer = null).");
    }

    [Test("RemoteDialogIsolation.ReleaseSimAndClaimSwitchIsolatePendingDialogs")]
    private static void RemoteDialogIsolationReleaseSimAndClaimSwitchIsolatePendingDialogs()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "bob"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();

        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(30, 5uL, "ThreeButton", new[] { "Pick", "A", "B", "C" })),
            "Pending dialog registered for player 1.");

        // Player 1 releases Sim 5 before answering -> dialog 30 immediately resolves with default fallback.
        CommandResult released = session.HandleCommandAsync(new ClientCommand.ReleaseSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        Assert(released.IsAccepted, "ReleaseSim must succeed.");
        Assert(session.PendingRemoteDialogCount == 0, "Releasing ownership must drain pending dialogs for the Sim.");
        Assert(host.DialogAnswers.Count == 1 && host.DialogAnswers[0].RequestId == 30 && host.DialogAnswers[0].Answer == null,
            "ReleaseSim must cancel pending dialog with default fallback.");

        // Player 2 claims Sim 5: neither former owner (1) nor new owner (2) may answer old dialog 30.
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 2, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult oldOwnerLate = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 30, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult newOwnerOldReq = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 2, 30, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!oldOwnerLate.IsAccepted && !newOwnerOldReq.IsAccepted,
            "Neither former owner nor new owner may answer a dialog from a prior claim.");

        // New dialog 31 for player 2 succeeds only for player 2.
        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(31, 5uL, "AcceptCancel", new[] { "Ok?" })),
            "New claim owner gets new pending dialog.");
        CommandResult wrongPlayer = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 31, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult rightPlayer = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 2, 31, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!wrongPlayer.IsAccepted && rightPlayer.IsAccepted, "Only the new owner answers dialog 31.");
        Assert(host.DialogAnswers.Count == 2 && host.DialogAnswers[1].RequestId == 31 && host.DialogAnswers[1].Answer == "1",
            "Host received player 2's answer for dialog 31.");
    }

    [Test("RemoteDialogIsolation.UnclaimedAndOneWayDialogsNeverTrackOrAcceptAnswers")]
    private static void RemoteDialogIsolationUnclaimedAndOneWayDialogsNeverTrackOrAcceptAnswers()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();

        Assert(!session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(40, 99uL, "TwoButton", new[] { "Q", "Y", "N" })),
            "Unclaimed Sim dialog must not register as pending.");
        Assert(!session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(41, 5uL, "Sting", new[] { "sting_career", "5" })),
            "Sting is one-way and must not track as pending.");
        Assert(!session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(42, 5uL, "Notification", new[] { "Hello" })),
            "Notification is one-way and must not track as pending.");
        Assert(!session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(43, 5uL, "Message", new[] { "Title", "Body" })),
            "Message is one-way and must not track as pending.");
        Assert(session.PendingRemoteDialogCount == 0, "No pending dialogs should be recorded.");

        CommandResult answerUnclaimed = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 40, 99uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult answerOneWay = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 41, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!answerUnclaimed.IsAccepted && !answerOneWay.IsAccepted,
            "Answering an unclaimed Sim dialog or one-way dialog must be rejected.");

        session.HandleCommandAsync(new ClientCommand.ReleaseSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.DialogAnswers.Count == 0, "One-way dialogs must not emit fallback DIALOG_ANSWER on release.");
    }

    [Test("RemoteDialogIsolation.WrongSimOrNonOwnerDoesNotConsumeLegitimatePendingDialog")]
    private static void RemoteDialogIsolationWrongSimOrNonOwnerDoesNotConsumeLegitimatePendingDialog()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "bob"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 6uL), CancellationToken.None).GetAwaiter().GetResult();

        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(50, 5uL, "TwoButton", new[] { "Q", "Y", "N" })),
            "Dialog 50 registered for Sim 5.");

        // Wrong SimObjectId by same owner must reject WITHOUT consuming dialog 50.
        CommandResult wrongSim = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 50, 6uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!wrongSim.IsAccepted && session.PendingRemoteDialogCount == 1,
            "Wrong SimObjectId must reject without consuming pending dialog 50.");

        // Non-owner must reject WITHOUT consuming dialog 50.
        CommandResult wrongOwner = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 2, 50, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!wrongOwner.IsAccepted && session.PendingRemoteDialogCount == 1,
            "Non-owner must reject without consuming pending dialog 50.");

        // Unknown request id must reject.
        CommandResult unknown = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 999, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(!unknown.IsAccepted, "Unknown requestId must fail closed.");

        // Legitimate owner on the matching Sim answers once and succeeds; duplicate fails.
        CommandResult valid = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 50, 5uL, "0"), CancellationToken.None).GetAwaiter().GetResult();
        CommandResult duplicate = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 50, 5uL, "1"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(valid.IsAccepted && !duplicate.IsAccepted && session.PendingRemoteDialogCount == 0,
            "Valid answer succeeds once; duplicate late answer fails.");
    }

    [Test("RemoteDialogIsolation.ReconnectSupersedingLeaseCancelsPriorDialogs")]
    private static void RemoteDialogIsolationReconnectSupersedingLeaseCancelsPriorDialogs()
    {
        DialogRecordingHost host = new();
        AuthoritativeSession session = new(host);
        Guid leaseA = Guid.NewGuid();
        Guid leaseB = Guid.NewGuid();

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None, leaseA).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 5uL), CancellationToken.None, leaseA).GetAwaiter().GetResult();
        Assert(session.TryRegisterPendingDialog(new ServerEvent.DialogRequested(60, 5uL, "AcceptCancel", new[] { "Wait?" })),
            "Dialog 60 registered on lease A.");

        // Reconnect with lease B before lease A's disconnect cleanup runs.
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None, leaseB).GetAwaiter().GetResult();
        Assert(session.PendingRemoteDialogCount == 0, "Superseding reconnect must cancel pending dialogs from prior connection.");
        Assert(host.DialogAnswers.Count == 1 && host.DialogAnswers[0].RequestId == 60 && host.DialogAnswers[0].Answer == null,
            "Superseded prior-connection dialog must immediately resolve with default fallback.");

        CommandResult oldLeaseAnswer = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 60, 5uL, "1"), CancellationToken.None, leaseA).GetAwaiter().GetResult();
        CommandResult newLeaseStale = session.HandleCommandAsync(new ClientCommand.AnswerDialog(Guid.NewGuid(), 1, 60, 5uL, "1"), CancellationToken.None, leaseB).GetAwaiter().GetResult();
        Assert(!oldLeaseAnswer.IsAccepted && !newLeaseStale.IsAccepted,
            "Neither superseded lease nor reconnected lease may answer cancelled prior-connection dialog.");
    }
}
