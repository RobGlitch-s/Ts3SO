using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Mirroring;

internal sealed class StreetPresentationInterest
{
    // Match the Rust presentation stream's street interest policy.
    private const float EnterRadius = 60f;
    private const float ExitRadius = 90f;
    private const long DwellMilliseconds = 1500;
    private Dictionary<ulong, long> _nearSince = new();

    internal HashSet<ulong> SelectTargets(IReadOnlyDictionary<ulong, int> claims,
        IReadOnlyList<SimSnapshot> sims, IReadOnlySet<ulong> previousTargets, long now)
    {
        if (claims.Count == 0)
        {
            _nearSince.Clear();
            return new();
        }

        HashSet<ulong> targets = PresentationStream.Targets(claims, sims, previousTargets);
        var observers = sims.Where(sim => sim.LotId == MirroringInterestScope.WorldLotId && claims.ContainsKey(sim.ObjectId))
            .Select(sim => sim.Position).ToArray();
        if (observers.Length == 0)
        {
            _nearSince.Clear();
            return targets;
        }

        Dictionary<ulong, long> near = new();
        foreach (SimSnapshot sim in sims)
        {
            if (sim.LotId != MirroringInterestScope.WorldLotId || claims.ContainsKey(sim.ObjectId))
                continue;

            float nearest = float.PositiveInfinity;
            foreach (var observer in observers)
            {
                float dx = sim.Position.X - observer.X;
                float dz = sim.Position.Z - observer.Z;
                float squaredDistance = dx * dx + dz * dz;
                if (squaredDistance < nearest) nearest = squaredDistance;
            }

            if (nearest <= ExitRadius * ExitRadius && previousTargets.Contains(sim.ObjectId))
                targets.Add(sim.ObjectId);

            if (nearest <= EnterRadius * EnterRadius)
            {
                long entered = _nearSince.GetValueOrDefault(sim.ObjectId, now);
                near[sim.ObjectId] = entered;
                if (now - entered >= DwellMilliseconds) targets.Add(sim.ObjectId);
            }
        }
        _nearSince = near;
        return targets;
    }
}
