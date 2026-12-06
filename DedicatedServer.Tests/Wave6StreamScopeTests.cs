#if !CARD55_PURE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnlineServerHost;

namespace DedicatedServer.Tests;

[TestFixture]
public sealed class Wave6StreamScopeTests
{
    private sealed class StubPresentationHost : IAuthoritativeSimulationHost
    {
        public readonly List<string> SacsCalls = new();
        public Func<IReadOnlyList<string>, string?>? SacsHandler;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task LoadSaveAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task LoadSaveViaMenuAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveGameAsync(string saveName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MergeLotStateAsync(LotExportBundle bundle, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<CommandResult> ApplyCommandAsync(ClientCommand command, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult(command.CommandId, true, null, Array.Empty<ServerEvent>()));
        public Task<SimulationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SimulationSnapshot(0L, "SunsetValley", "Test", GameSpeed.Normal, Array.Empty<SimSnapshot>(), Array.Empty<ObjectSnapshot>()));
        public Task<SimulationSnapshot> GetSnapshotSinceAsync(long sinceTick, CancellationToken cancellationToken) =>
            GetSnapshotAsync(cancellationToken);
        public Task SetServerAutonomyAsync(ulong simObjectId, bool disabled, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RegisterAutonomyGateAsync(ulong simObjectId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ClearAutonomyGateAsync(ulong simObjectId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<string?> SacsRecorderAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            SacsCalls.Add(string.Join(" ", args));
            return Task.FromResult(SacsHandler?.Invoke(args));
        }
    }

    [Test]
    public void NearObjectPolicy_EntersWithinRadiusAndEvictsBeyondHysteresisWhenAlive()
    {
        Dictionary<ulong, bool> near = new();
        string[] obLine = "10|Ob|500|SetTransform:m|1~0~0~0".Split('|');
        const float enterRadius = 25f;

        Assert.That(NearObjectPolicy.ExitRadius(enterRadius), Is.EqualTo(40f));
        Assert.That(NearObjectPolicy.ExitRadius(10f), Is.EqualTo(25f));
        Assert.That(NearObjectPolicy.ExitRadius(40f), Is.EqualTo(60f));

        // Outside enter radius: not added.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 25.1f, enterRadius, out bool added), Is.False);
        Assert.That(added, Is.False);
        Assert.That(near.ContainsKey(500uL), Is.False);

        // Inside enter radius: added and counted once.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 25.0f, enterRadius, out added), Is.True);
        Assert.That(added, Is.True);
        Assert.That(near.ContainsKey(500uL), Is.True);

        // Between enter (25m) and exit hysteresis (40m): kept without recounting.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 39.9f, enterRadius, out added), Is.True);
        Assert.That(added, Is.False);
        Assert.That(near.ContainsKey(500uL), Is.True);

        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 40.0f, enterRadius, out added), Is.True);
        Assert.That(near.ContainsKey(500uL), Is.True);

        // Alive object moving past hysteresis radius (40.1m): immediately evicted and not streamed.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 40.1f, enterRadius, out added), Is.False);
        Assert.That(added, Is.False);
        Assert.That(near.ContainsKey(500uL), Is.False);

        // Returning within enter radius re-adds cleanly.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 500uL, obLine, isValid: true, minDistance: 20.0f, enterRadius, out added), Is.True);
        Assert.That(added, Is.True);
        Assert.That(near.ContainsKey(500uL), Is.True);
    }

    [Test]
    public void NearObjectPolicy_InvalidObjectStaysStickyForStopDrainAndOd()
    {
        Dictionary<ulong, bool> near = new();
        string[] vxStart = "10|Vx|700|90|s|0|0".Split('|');
        string[] vxStop = "11|Vx|700|90|x|0".Split('|');
        string[] vxDispose = "12|Vx|700|90|d".Split('|');
        string[] auStop = "13|Au|700|x|5".Split('|');

        // Extinguished/invalid object not already tracked does not enter.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 701uL, vxStart, isValid: false, minDistance: float.PositiveInfinity, 25f, out _), Is.False);

        // Fire enters while valid.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 700uL, vxStart, isValid: true, minDistance: 5f, 25f, out _), Is.True);
        Assert.That(near.ContainsKey(700uL), Is.True);

        // Fire becomes invalid before Od: stays sticky so final stop/dispose lines drain.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 700uL, vxStop, isValid: false, minDistance: float.PositiveInfinity, 25f, out _), Is.True);
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 700uL, vxDispose, isValid: false, minDistance: float.PositiveInfinity, 25f, out _), Is.True);
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 700uL, auStop, isValid: false, minDistance: float.PositiveInfinity, 25f, out _), Is.True);
        Assert.That(near.ContainsKey(700uL), Is.True);
    }

    [Test]
    public void NearObjectPolicy_StopDisposeLinesDrainEvenBeyondHysteresisWithoutPinningAliveObject()
    {
        Dictionary<ulong, bool> near = new() { { 800uL, true } };
        string[] vxStop = "20|Vx|800|11|x|0".Split('|');
        string[] vxDispose = "21|Vx|800|11|d".Split('|');
        string[] auStop = "22|Au|800|x|9".Split('|');
        string[] auStopAll = "23|Au|800|z".Split('|');
        string[] auStopArray = "24|Au|800|y|9".Split('|');
        string[] odLine = "25|Od|800".Split('|');
        string[] obLine = "26|Ob|800|SetTransform:m|1~0".Split('|');

        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(vxStop), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(vxDispose), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(auStop), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(auStopAll), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(auStopArray), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(odLine), Is.True);
        Assert.That(NearObjectPolicy.IsStopOrDisposeLine(obLine), Is.False);

        // Stop/dispose lines for an already-near alive object beyond hysteresis drain without evicting prematurely.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 800uL, vxStop, isValid: true, minDistance: 80f, 25f, out _), Is.True);
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 800uL, auStop, isValid: true, minDistance: 80f, 25f, out _), Is.True);
        Assert.That(near.ContainsKey(800uL), Is.True);

        // Next regular transform/effect line beyond hysteresis evicts the alive object.
        Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, 800uL, obLine, isValid: true, minDistance: 80f, 25f, out _), Is.False);
        Assert.That(near.ContainsKey(800uL), Is.False);
    }

    [Test]
    public void NearObjectPolicy_TownTrafficPassingThroughParkStaysBounded()
    {
        Dictionary<ulong, bool> near = new();
        string[] obLine = "1|Ob|1|SetTransform:m|1~0".Split('|');
        for (ulong car = 1000uL; car < 1200uL; car++)
        {
            Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, car, obLine, isValid: true, minDistance: 12f, 25f, out _), Is.True);
            Assert.That(NearObjectPolicy.ShouldKeepOrAdd(near, 4096, car, obLine, isValid: true, minDistance: 55f, 25f, out _), Is.False);
        }

        Assert.That(near.Count, Is.EqualTo(0));
    }

    [Test]
    public void BoundarySnapshotScope_SeparatesFreshTargetFromJoinSnapshot()
    {
        Assert.That(NearObjectPolicy.ParseBoundaryTargetScope("fresh:10,20", out string raw, out bool freshOnly), Is.True);
        Assert.That(freshOnly, Is.True);
        Assert.That(raw, Is.EqualTo("10,20"));

        Assert.That(NearObjectPolicy.ParseBoundaryTargetScope("10,20", out raw, out freshOnly), Is.False);
        Assert.That(freshOnly, Is.False);
        Assert.That(raw, Is.EqualTo("10,20"));

        Dictionary<ulong, bool> targets = new() { { 20uL, true } };

        // Global En/Wl and already-known props are kept for joiners, omitted for fresh-target gathers.
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("En", 0uL, targets, includeGlobalAndProps: true, isPropValid: false, vehicleConcerns: false, audioChildConcerns: false), Is.True);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Wl", 5uL, targets, includeGlobalAndProps: true, isPropValid: false, vehicleConcerns: false, audioChildConcerns: false), Is.True);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Wd", 999uL, targets, includeGlobalAndProps: true, isPropValid: true, vehicleConcerns: false, audioChildConcerns: false), Is.True);

        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("En", 0uL, targets, includeGlobalAndProps: false, isPropValid: false, vehicleConcerns: false, audioChildConcerns: false), Is.False);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Wl", 5uL, targets, includeGlobalAndProps: false, isPropValid: false, vehicleConcerns: false, audioChildConcerns: false), Is.False);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Wd", 999uL, targets, includeGlobalAndProps: false, isPropValid: true, vehicleConcerns: false, audioChildConcerns: false), Is.False);

        // Fresh target's own state, vehicles, and target VFX remain included.
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("H", 20uL, targets, includeGlobalAndProps: false, isPropValid: false, vehicleConcerns: false, audioChildConcerns: false), Is.True);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Vp", 777uL, targets, includeGlobalAndProps: false, isPropValid: false, vehicleConcerns: true, audioChildConcerns: false), Is.True);
        Assert.That(BoundarySnapshotScope.ShouldIncludeRememberedKind("Au", 888uL, targets, includeGlobalAndProps: false, isPropValid: false, vehicleConcerns: false, audioChildConcerns: true), Is.True);

        Assert.That(BoundarySnapshotScope.IsTargetEffectLine("Vx|20|55|s|0|0", targets), Is.True);
        Assert.That(BoundarySnapshotScope.IsTargetEffectLine("Vx|999|55|s|0|0", targets), Is.False);
    }

    [Test]
    public void PresentationStream_FilterFreshTargetBoundaryLinesDropsGlobalAndJoinResets()
    {
        string[] input =
        {
            "0|Z|20",
            "0|Ob|20|SetTransform:m|1~0~0~0",
            "0|Cv|20|-",
            "0|Ob|999|SetTransform:m|1~0~0~0",
            "0|En|0|weather|0|0",
            "0|Wl|12|Feature:s|x",
            "0|O|888|Sims3.Gameplay.Objects.BookGeneral|1|2|3",
            "0|Iv|20|888|BookGeneral",
            "0|O|777|Sims3.Gameplay.Objects.Vehicles.CarSedan|1|2|3",
            "0|Vh|20|777|ride|0",
            "0|Vx|999|10|s|0|0",
            "0|Vx|20|11|s|0|0"
        };

        List<string> filtered = PresentationStream.FilterFreshTargetBoundaryLines(input, new ulong[] { 20uL });
        Assert.That(filtered, Is.EqualTo(new[]
        {
            "0|Ob|20|SetTransform:m|1~0~0~0",
            "0|Cv|20|-",
            "0|O|777|Sims3.Gameplay.Objects.Vehicles.CarSedan|1|2|3",
            "0|Vh|20|777|ride|0",
            "0|Vx|20|11|s|0|0"
        }));
    }

    [Test]
    public void AuthoritativeSession_FreshTargetGatherScopesBoundaryWhileJoinGatherRemainsFull()
    {
        StubPresentationHost host = new();
        AuthoritativeSession session = new(host);
        // The snapshots below name the stub host's world: a join reads the host's snapshot, and another world name
        // there is a world change, which resets the presentation targets (144b8c19).
        string fromNow = PresentationStream.FromNowCursor.ToString(CultureInfo.InvariantCulture);

        host.SacsHandler = args =>
        {
            switch (args[0])
            {
                case "ring-on":
                    return "recorder=on;ring=on";
                case "dump" when args[1] == fromNow:
                    return "seq=10;more=0\n";
                case "dump":
                    return "seq=" + args[1] + ";more=0\n";
                case "snapshot" when args[1] == "1":
                    return "drivers=4294967280,7";
                case "snapshot" when args[1] == "2":
                    return "drivers=4294967280,8";
                case "snapshot" when args[1] == "1,2":
                    return "drivers=4294967280,7,8";
                case "snapshot-driver" when args[1] == "4294967280":
                    // Simulate an unpatched/legacy boundary reply containing full join lines unless fresh-scoped.
                    bool isFresh = args.Count > 4 && args[4].StartsWith("fresh:", StringComparison.Ordinal);
                    if (isFresh)
                    {
                        return "lines=2;next=-1\n0|Ob|2|SetTransform:m|1~0~0~0\n0|Cv|2|-";
                    }
                    return "lines=5;next=-1\n0|Z|1\n0|En|0|weather|1\n0|Wl|1|floor\n0|Iv|1|-\n0|Ob|1|SetTransform:m|1~0~0~0";
                case "snapshot-driver" when args[1] == "7":
                    return "lines=1;next=-1;snapshot=" + args[3] + ";cursor=10\n0|A|7|1|1|2|3|0";
                case "snapshot-driver" when args[1] == "8":
                    return "lines=1;next=-1;snapshot=" + args[3] + ";cursor=10\n0|A|8|2|1|2|3|0";
                default:
                    return null;
            }
        };

        List<List<string>> broadcasts = new();
        Dictionary<int, List<string>> toPlayers = new();
        Task<bool> EnqueueBroadcast(IReadOnlyList<ServerEvent> events, CancellationToken _)
        {
            broadcasts.Add(events.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines).ToList());
            return Task.FromResult(true);
        }
        Task<bool> EnqueueToPlayer(int playerId, IReadOnlyList<ServerEvent> events, CancellationToken _)
        {
            if (!toPlayers.TryGetValue(playerId, out List<string>? list))
            {
                list = new List<string>();
                toPlayers[playerId] = list;
            }
            list.AddRange(events.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines));
            return Task.FromResult(true);
        }

        // 1. Initial player joins: _presentationTargets is empty so initial boundary (0|Z|1, En, Wl, Iv) is delivered.
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 1uL), CancellationToken.None).GetAwaiter().GetResult();
        session.UpdateInterestLotIndex(new SimulationSnapshot(1L, "SunsetValley", "Test", GameSpeed.Normal,
            new List<SimSnapshot> { new(1uL, "Jennifer", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL) },
            Array.Empty<ObjectSnapshot>()));
        for (int attempt = 0; attempt < 50 && broadcasts.Count == 0; attempt++)
        {
            session.PublishPresentationAsync(EnqueueBroadcast, CancellationToken.None, EnqueueToPlayer).GetAwaiter().GetResult();
            if (broadcasts.Count == 0) Thread.Sleep(10);
        }
        List<string> initialDelivered = broadcasts.SelectMany(b => b).ToList();
        Assert.That(initialDelivered, Does.Contain("0|Z|1"));
        Assert.That(initialDelivered, Does.Contain("0|En|0|weather|1"));

        // 2. Established session gains a fresh park NPC (Sim 2): boundary uses fresh:2 and omits 0|Z| / En / Wl / Iv.
        broadcasts.Clear();
        host.SacsCalls.Clear();
        session.UpdateInterestLotIndex(new SimulationSnapshot(2L, "SunsetValley", "Test", GameSpeed.Normal,
            new List<SimSnapshot>
            {
                new(1uL, "Jennifer", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL),
                new(2uL, "ParkNpc", 0uL, new Vector3Dto(5f, 0f, 5f), null, null, null, 1000uL)
            },
            Array.Empty<ObjectSnapshot>()));
        for (int attempt = 0; attempt < 50 && broadcasts.Count == 0; attempt++)
        {
            session.PublishPresentationAsync(EnqueueBroadcast, CancellationToken.None, EnqueueToPlayer).GetAwaiter().GetResult();
            if (broadcasts.Count == 0) Thread.Sleep(10);
        }

        Assert.That(host.SacsCalls.Any(c => c.StartsWith("snapshot-driver 4294967280 0 ", StringComparison.Ordinal) && c.Contains(" fresh:2 page:", StringComparison.Ordinal)), Is.True); // the boundary page asks for a bulk page (PR 318)
        List<string> freshDelivered = broadcasts.SelectMany(b => b).ToList();
        Assert.That(freshDelivered, Does.Contain("0|Ob|2|SetTransform:m|1~0~0~0"));
        Assert.That(freshDelivered, Does.Contain("0|Cv|2|-"));
        Assert.That(freshDelivered, Does.Contain("0|A|8|2|1|2|3|0"));
        Assert.That(freshDelivered.Any(l => l.StartsWith("0|Z|", StringComparison.Ordinal)), Is.False);
        Assert.That(freshDelivered.Any(l => l.StartsWith("0|En|", StringComparison.Ordinal)), Is.False);
        Assert.That(freshDelivered.Any(l => l.StartsWith("0|Wl|", StringComparison.Ordinal)), Is.False);
        Assert.That(freshDelivered.Any(l => l.StartsWith("0|Iv|", StringComparison.Ordinal)), Is.False);

        // 3. Late joiner (player 2) still gets full JoinGather boundary snapshot (0|Z|, En, Wl, Iv) privately.
        broadcasts.Clear();
        host.SacsCalls.Clear();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "bob"), CancellationToken.None).GetAwaiter().GetResult();
        session.UpdateInterestLotIndex(new SimulationSnapshot(3L, "SunsetValley", "Test", GameSpeed.Normal,
            new List<SimSnapshot>
            {
                new(1uL, "Jennifer", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL),
                new(2uL, "ParkNpc", 0uL, new Vector3Dto(5f, 0f, 5f), null, null, null, 1000uL)
            },
            Array.Empty<ObjectSnapshot>()));
        session.PublishPresentationAsync(EnqueueBroadcast, CancellationToken.None, EnqueueToPlayer).GetAwaiter().GetResult();
        Assert.That(toPlayers.ContainsKey(2), Is.True);
        Assert.That(toPlayers[2], Does.Contain("0|Z|1"));
        Assert.That(toPlayers[2], Does.Contain("0|En|0|weather|1"));
        Assert.That(toPlayers[2], Does.Contain("0|Wl|1|floor"));
        Assert.That(toPlayers[2], Does.Contain("0|Iv|1|-"));
        Assert.That(broadcasts, Is.Empty);
    }

    [Test]
    public void AuthoritativeSession_BoundaryPagesExceeding16PagesDoNotThrowPageLimit()
    {
        StubPresentationHost host = new();
        AuthoritativeSession session = new(host);
        string fromNow = PresentationStream.FromNowCursor.ToString(CultureInfo.InvariantCulture);

        host.SacsHandler = args =>
        {
            switch (args[0])
            {
                case "ring-on":
                    return "recorder=on;ring=on";
                case "dump" when args[1] == fromNow:
                    return "seq=10;more=0\n";
                case "dump":
                    return "seq=" + args[1] + ";more=0\n";
                case "snapshot":
                    return "drivers=4294967280,7";
                case "snapshot-driver" when args[1] == "4294967280":
                    int offset = int.Parse(args[2], CultureInfo.InvariantCulture);
                    int next = offset + 1 < 25 ? offset + 1 : -1;
                    return $"lines=1;next={next}\n0|Ob|{1000 + offset}|SetTransform:m|1~0~0~0";
                case "snapshot-driver" when args[1] == "7":
                    return "lines=1;next=-1;snapshot=" + args[3] + ";cursor=10\n0|A|7|1|1|2|3|0";
                default:
                    return null;
            }
        };

        List<List<string>> broadcasts = new();
        Task<bool> EnqueueBroadcast(IReadOnlyList<ServerEvent> events, CancellationToken _)
        {
            broadcasts.Add(events.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines).ToList());
            return Task.FromResult(true);
        }

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 1uL), CancellationToken.None).GetAwaiter().GetResult();
        session.UpdateInterestLotIndex(new SimulationSnapshot(1L, "W", "S", GameSpeed.Normal,
            new List<SimSnapshot> { new(1uL, "Jennifer", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL) },
            Array.Empty<ObjectSnapshot>()));

        Assert.DoesNotThrow(() =>
            session.PublishPresentationAsync(EnqueueBroadcast, CancellationToken.None).GetAwaiter().GetResult());
        List<string> delivered = broadcasts.SelectMany(b => b).ToList();
        Assert.That(delivered.Count(l => l.StartsWith("0|Ob|", StringComparison.Ordinal)), Is.EqualTo(25));
        Assert.That(delivered, Does.Contain("0|A|7|1|1|2|3|0"));
    }
}
#endif
