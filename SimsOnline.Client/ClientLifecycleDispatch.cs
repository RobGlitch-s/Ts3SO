using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.Client;

/// <summary>
/// Orders native lifecycle commands against the receive-time animation fast path.
/// One instance belongs to one connection. Completion means dispatch finished, not native success.
/// Source-linked into DedicatedServer.Tests.
/// </summary>
internal sealed class ClientLifecycleDispatch : IDisposable
{
    private readonly object _gate;
    private readonly Func<string, string> _trackBridgeAnimation;
    private readonly Dictionary<string, int> _pending = new(ReferenceEqualityComparer.Instance);
    private int _pendingCount;
    private bool _stopping;

    public ClientLifecycleDispatch(object gate, Func<string, string> trackBridgeAnimation)
    {
        _gate = gate;
        _trackBridgeAnimation = trackBridgeAnimation;
    }

    public int Pending { get { lock (_gate) return _pendingCount; } }
    public bool Stopping { get { lock (_gate) return _stopping; } }

    /// <param name="takeHeldPrefix">Given the ids a lifecycle control concerns: the held stream lines that must go
    /// ahead of it as one bridge event, or null when none of the held lines concerns them (RingHoldScope).</param>
    public bool Enqueue(string received, Func<IReadOnlyList<ulong>, string?> takeHeldPrefix,
        Func<string, bool, string> observe, Func<string, bool> write, Action<string> abandonBridge,
        bool routeAtReceipt = true)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            if (LifecycleIds(received) is { } controlIds)
            {
                // Earlier held animation of the same object must precede this control, including a later despawn.
                string? prefix = takeHeldPrefix(controlIds);
                if (prefix != null)
                {
                    bool prefixQueued = false;
                    try { prefixQueued = write(prefix); }
                    finally { if (!prefixQueued) abandonBridge(prefix); }
                    if (!prefixQueued) return false;
                }

                _pending.TryGetValue(received, out int count);
                _pending[received] = count + 1;
                _pendingCount++;
            }

            string dispatched = received;
            bool queued = false;
            try
            {
                // While controls wait, the observer holds the animation of their objects (RingHoldScope); the next
                // control's held prefix, or the flush after the last control, releases it in order.
                // Early join replies bypass receive-time routing but their animations still fence
                // newer ring events until the join drain has awaited their bridge dispatch.
                dispatched = !routeAtReceipt && received.Contains("\"sim_animation\"", StringComparison.Ordinal)
                    ? _trackBridgeAnimation(received) : observe(received, _pendingCount > 0);
                queued = write(dispatched);
                return queued;
            }
            finally
            {
                if (!queued)
                {
                    Complete(received);
                    abandonBridge(dispatched);
                }
            }
        }
    }

    /// <summary>
    /// Whether the whole stream waits in the ring hold instead of going into the ring now: something that arrived
    /// before it (a lifecycle control, a bridge-routed animation, or lines already held) is not applied yet. It never
    /// answers "send it over the bridge": that is what kept the ring out for good under a steady stream. The
    /// controller asks it only for bridge-routed animation; a waiting control holds its own object's lines
    /// (RingHoldScope), not every Sim's.
    /// </summary>
    internal static bool HoldsForOrder(bool lifecyclePending, int heldLines, long bridgeInFlight) =>
        lifecyclePending || heldLines > 0 || bridgeInFlight > 0;

    public async Task<T> DispatchAsync<T>(string line, Func<Task<T>> dispatch, Action<string>? afterDispatch = null)
    {
        T result;
        try { result = await dispatch(); }
        finally { Complete(line); }
        afterDispatch?.Invoke(line);
        return result;
    }

    private void Complete(string line)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(line, out int count)) return;
            if (count == 1) _pending.Remove(line);
            else _pending[line] = count - 1;
            _pendingCount--;
        }
    }

    /// <summary>The ids a lifecycle control concerns (its Sim's object and description), null for any other line.</summary>
    internal static IReadOnlyList<ulong>? LifecycleIds(string line)
    {
        // Normal animation and snapshot traffic needs no extra decode here.
        if (!line.Contains("\"sim_description_data\"", StringComparison.Ordinal)
            && !line.Contains("\"sim_spawned\"", StringComparison.Ordinal)
            && !line.Contains("\"sim_despawned\"", StringComparison.Ordinal)) return null;
        try
        {
            return PublicProtocolCodec.DecodeEvent(line) switch
            {
                ServerEvent.SimDescriptionData data => new[] { data.SimDescriptionId },
                ServerEvent.SimSpawned spawned => new[] { spawned.SimObjectId, spawned.SimDescriptionId },
                ServerEvent.SimDespawned despawned => new[] { despawned.SimObjectId, despawned.SimDescriptionId },
                _ => null,
            };
        }
        catch
        {
            // The ordinary dispatch path reports malformed frames.
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopping = true;
            _pending.Clear();
            _pendingCount = 0;
        }
    }
}
