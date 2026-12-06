using System;
using System.Collections.Generic;

namespace SimsOnline.DedicatedServer.Authority;

/// <summary>
/// Tracks one in-flight remote dialog raised by the server TS3 host for a claimed Sim.
/// </summary>
public sealed record PendingRemoteDialog(
    int RequestId,
    ulong SimObjectId,
    int OwnerPlayerId,
    string Kind);

/// <summary>
/// Thread-safe registry of in-flight remote dialogs awaiting a player's <c>AnswerDialog</c>.
/// Written from the bridge event reader thread when <c>DialogRequested</c> arrives and
/// consumed/cancelled under <see cref="AuthoritativeSession"/> command handling on answer,
/// claim release, leave, or disconnect so stale/non-owner answers fail closed and abandoned
/// server Sim tasks resolve immediately with their default fallback.
/// </summary>
public sealed class PendingRemoteDialogTracker
{
    private readonly object _lock = new();
    private readonly Dictionary<int, PendingRemoteDialog> _pending = new();

    /// <summary>
    /// True when <paramref name="kind"/> blocks a server Sim task awaiting an answer.
    /// One-way kinds (<c>Sting</c>, <c>Notification</c>, <c>Message</c>) never expect an answer.
    /// </summary>
    public static bool RequiresAnswer(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return false;
        }

        return !string.Equals(kind, "Sting", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "Notification", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "Message", StringComparison.OrdinalIgnoreCase);
    }

    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>
    /// Records an answerable dialog as pending for <paramref name="ownerPlayerId"/>.
    /// Returns false without recording if <paramref name="kind"/> is one-way.
    /// </summary>
    public bool TryTrack(int requestId, ulong simObjectId, int ownerPlayerId, string kind)
    {
        if (!RequiresAnswer(kind))
        {
            return false;
        }

        lock (_lock)
        {
            _pending[requestId] = new PendingRemoteDialog(requestId, simObjectId, ownerPlayerId, kind);
            return true;
        }
    }

    /// <summary>
    /// Atomically verifies that <paramref name="requestId"/> is pending and matches both
    /// <paramref name="simObjectId"/> and <paramref name="playerId"/>, removing it on success.
    /// Mismatched owner or Sim checks leave the legitimate owner's pending dialog intact.
    /// </summary>
    public bool TryValidateAndTake(
        int requestId,
        ulong simObjectId,
        int playerId,
        out PendingRemoteDialog? pending,
        out string? rejectionReason)
    {
        lock (_lock)
        {
            if (!_pending.TryGetValue(requestId, out PendingRemoteDialog? existing))
            {
                pending = null;
                rejectionReason = $"Dialog request {requestId} is not pending or was already resolved.";
                return false;
            }

            if (existing.SimObjectId != simObjectId)
            {
                pending = null;
                rejectionReason = $"Dialog request {requestId} belongs to Sim 0x{existing.SimObjectId:X16}, not 0x{simObjectId:X16}.";
                return false;
            }

            if (existing.OwnerPlayerId != playerId)
            {
                pending = null;
                rejectionReason = $"Dialog request {requestId} belongs to player {existing.OwnerPlayerId}, not player {playerId}.";
                return false;
            }

            _pending.Remove(requestId);
            pending = existing;
            rejectionReason = null;
            return true;
        }
    }

    public IReadOnlyList<PendingRemoteDialog> DrainBySim(ulong simObjectId)
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return Array.Empty<PendingRemoteDialog>();
            }

            List<PendingRemoteDialog> drained = new();
            foreach (PendingRemoteDialog entry in _pending.Values)
            {
                if (entry.SimObjectId == simObjectId)
                {
                    drained.Add(entry);
                }
            }

            foreach (PendingRemoteDialog entry in drained)
            {
                _pending.Remove(entry.RequestId);
            }

            return drained;
        }
    }

    public IReadOnlyList<PendingRemoteDialog> DrainByPlayer(int playerId)
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return Array.Empty<PendingRemoteDialog>();
            }

            List<PendingRemoteDialog> drained = new();
            foreach (PendingRemoteDialog entry in _pending.Values)
            {
                if (entry.OwnerPlayerId == playerId)
                {
                    drained.Add(entry);
                }
            }

            foreach (PendingRemoteDialog entry in drained)
            {
                _pending.Remove(entry.RequestId);
            }

            return drained;
        }
    }

    public IReadOnlyList<PendingRemoteDialog> DrainByPlayerOrSims(int playerId, IReadOnlyList<ulong> simObjectIds)
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return Array.Empty<PendingRemoteDialog>();
            }

            HashSet<ulong> sims = simObjectIds.Count > 0 ? new HashSet<ulong>(simObjectIds) : new HashSet<ulong>();
            List<PendingRemoteDialog> drained = new();
            foreach (PendingRemoteDialog entry in _pending.Values)
            {
                if (entry.OwnerPlayerId == playerId || sims.Contains(entry.SimObjectId))
                {
                    drained.Add(entry);
                }
            }

            foreach (PendingRemoteDialog entry in drained)
            {
                _pending.Remove(entry.RequestId);
            }

            return drained;
        }
    }

    public IReadOnlyList<PendingRemoteDialog> DrainAll()
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return Array.Empty<PendingRemoteDialog>();
            }

            List<PendingRemoteDialog> drained = new(_pending.Values);
            _pending.Clear();
            return drained;
        }
    }
}
