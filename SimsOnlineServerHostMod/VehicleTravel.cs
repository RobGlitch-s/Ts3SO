// C#2 ONLY: source-linked into the controller tests; no engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // authoritative occupancy and transforms. A vehicle route ending is NOT a passenger
    // dismount: only the server's posture/action observation releases the passenger's position hold.
    public sealed class VehicleTravel
    {
        public sealed class Rider
        {
            public ulong Sim;
            public ulong Vehicle;
            public uint Seat;
            public string Phase;
            public long Tick;
            public bool SawNonStanding;
            public long RideObservedMs;
        }

        public sealed class Pose
        {
            public long Tick;
            public float X, Y, Z, ForwardX, ForwardZ;
        }

        private readonly Dictionary<ulong, Rider> mRiders = new Dictionary<ulong, Rider>();
        private readonly Dictionary<ulong, Pose> mPoses = new Dictionary<ulong, Pose>();
        private readonly Dictionary<ulong, uint> mRoutes = new Dictionary<ulong, uint>();

        public const float OutOfWorldCoordFloor = -10000f;
        public const long StaleRideStandingReleaseMs = 3000L;
        public const long StaleEnterStandingReleaseMs = 15000L;

        public static bool ShouldReleaseStaleRide(string phase, bool vehicleAliasValid,
            bool sawNonStanding, bool serverStanding, long rideObservedMs, long nowMs)
        {
            if (phase == "enter")
            {
                if (!serverStanding)
                {
                    return false;
                }

                return sawNonStanding || (rideObservedMs > 0L && nowMs - rideObservedMs >= StaleEnterStandingReleaseMs);
            }

            if (phase != "ride")
            {
                return false;
            }

            if (!vehicleAliasValid)
            {
                return true;
            }

            if (!serverStanding)
            {
                return false;
            }

            return sawNonStanding || (rideObservedMs > 0L && nowMs - rideObservedMs >= StaleRideStandingReleaseMs);
        }

        public static bool IsOutOfWorldPosition(float x, float y, float z)
        {
            return float.IsNaN(x) || float.IsInfinity(x)
                || float.IsNaN(y) || float.IsInfinity(y)
                || float.IsNaN(z) || float.IsInfinity(z)
                || x <= OutOfWorldCoordFloor || y <= OutOfWorldCoordFloor || z <= OutOfWorldCoordFloor;
        }

        public static bool NormalizeHeading(float fx, float fz, out float nfx, out float nfz)
        {
            nfx = 0f;
            nfz = 1f;
            if (float.IsNaN(fx) || float.IsInfinity(fx) || float.IsNaN(fz) || float.IsInfinity(fz))
            {
                return false;
            }

            double lenSq = (double)fx * fx + (double)fz * fz;
            if (lenSq <= 1e-12)
            {
                return false;
            }

            double inv = 1.0 / Math.Sqrt(lenSq);
            nfx = (float)(fx * inv);
            nfz = (float)(fz * inv);
            return true;
        }

        public static bool ShouldSkipReattachAfterDetach(bool hasDetachedTick, long detachedRideTick, long currentRideTick)
        {
            return hasDetachedTick && currentRideTick <= detachedRideTick;
        }

        // Detach any Sim copy whose parent is missing/destroyed, out-of-world (<= -10000),
        // a hidden vehicle, or a hidden/vehicle/Sim/stale parent once the server released or stood the Sim.
        public static bool IsStrandedParent(bool hasParent, bool parentValid, bool parentOutOfWorld,
            bool simOutOfWorld, bool parentHidden, bool parentIsVehicle, bool serverStandingOrReleased,
            bool parentMatchesReleasedVehicle)
        {
            return IsStrandedParent(hasParent, parentValid, parentOutOfWorld, simOutOfWorld,
                parentHidden, parentIsVehicle, serverStandingOrReleased, parentMatchesReleasedVehicle,
                false, true);
        }

        public static bool IsStrandedParent(bool hasParent, bool parentValid, bool parentOutOfWorld,
            bool simOutOfWorld, bool parentHidden, bool parentIsVehicle, bool serverStandingOrReleased,
            bool parentMatchesReleasedVehicle, bool parentIsSim, bool serverOnObject)
        {
            if (!hasParent)
            {
                return false;
            }

            if (!parentValid || parentOutOfWorld || simOutOfWorld || parentMatchesReleasedVehicle)
            {
                return true;
            }

            if (parentHidden && parentIsVehicle)
            {
                return true;
            }

            if (!serverStandingOrReleased)
            {
                return false;
            }

            return parentHidden || parentIsVehicle || parentIsSim || !serverOnObject;
        }

        public static bool ShouldDeferVehicleSlotAttach(bool alreadyAttachedToVehicle, bool hasActiveRunOrPendingFence)
        {
            return !alreadyAttachedToVehicle && hasActiveRunOrPendingFence;
        }

        public static bool IsRealLotId(ulong lotId)
        {
            return lotId != 0uL && lotId != ulong.MaxValue;
        }

        public static bool ShouldPromoteLotDetail(ulong currentLotId, ulong targetLotId, bool lowAutonomyLod)
        {
            return lowAutonomyLod || (IsRealLotId(targetLotId) && targetLotId != currentLotId);
        }

        public static bool ShouldReassignSimLot(ulong currentLotId, ulong actualLotId)
        {
            return actualLotId != 0uL && actualLotId != currentLotId;
        }

        public static bool CanAttachSimToParent(bool parentValid, bool parentOutOfWorld,
            bool parentHidden, bool parentIsVehicle)
        {
            return parentValid && !parentOutOfWorld && !(parentHidden && parentIsVehicle);
        }

        public static bool ShouldDetachChildSimOnParentHide(bool parentIsVehicle,
            bool serverStandingOrReleased, bool serverOnObject)
        {
            return parentIsVehicle || serverStandingOrReleased || !serverOnObject;
        }

        public static bool NeedsPositionCorrection(float curX, float curY, float curZ,
            float targetX, float targetY, float targetZ, float deadband)
        {
            if (IsOutOfWorldPosition(curX, curY, curZ))
            {
                return !IsOutOfWorldPosition(targetX, targetY, targetZ);
            }

            if (IsOutOfWorldPosition(targetX, targetY, targetZ))
            {
                return false;
            }

            double dx = (double)curX - targetX;
            double dy = (double)curY - targetY;
            double dz = (double)curZ - targetZ;
            return dx * dx + dy * dy + dz * dz > (double)deadband * deadband;
        }

        public static bool NeedsFacingCorrection(float curFx, float curFz,
            float targetFx, float targetFz, float minCos)
        {
            if (float.IsNaN(targetFx) || float.IsInfinity(targetFx)
                || float.IsNaN(targetFz) || float.IsInfinity(targetFz))
            {
                return false;
            }

            double targetLenSq = (double)targetFx * targetFx + (double)targetFz * targetFz;
            if (targetLenSq <= 0.01)
            {
                return false;
            }

            if (float.IsNaN(curFx) || float.IsInfinity(curFx)
                || float.IsNaN(curFz) || float.IsInfinity(curFz))
            {
                return true;
            }

            double curLenSq = (double)curFx * curFx + (double)curFz * curFz;
            if (curLenSq <= 0.0001)
            {
                return true;
            }

            double cos = ((double)curFx * targetFx + (double)curFz * targetFz) / Math.Sqrt(curLenSq * targetLenSq);
            return cos < (double)minCos;
        }

        public IEnumerable<Rider> Riders { get { return mRiders.Values; } }
        public IEnumerable<KeyValuePair<ulong, Pose>> Poses { get { return mPoses; } }

        public bool Holds(ulong sim)
        {
            Rider rider;
            return mRiders.TryGetValue(sim, out rider) && rider.Phase != "release";
        }

        public bool ObserveRideState(ulong sim, bool vehicleAliasValid, bool serverStanding, long nowMs)
        {
            Rider rider;
            if (!mRiders.TryGetValue(sim, out rider) || (rider.Phase != "ride" && rider.Phase != "enter"))
            {
                return false;
            }

            if (!serverStanding)
            {
                rider.SawNonStanding = true;
                if (rider.Phase == "enter")
                {
                    rider.RideObservedMs = 0L;
                }
            }
            else if (rider.RideObservedMs == 0L)
            {
                rider.RideObservedMs = nowMs;
            }

            if (!ShouldReleaseStaleRide(rider.Phase, vehicleAliasValid, rider.SawNonStanding,
                serverStanding, rider.RideObservedMs, nowMs))
            {
                return false;
            }

            rider.Phase = "release";
            return true;
        }

        public bool ForceRelease(ulong sim)
        {
            Rider rider;
            if (!mRiders.TryGetValue(sim, out rider) || rider.Phase == "release")
            {
                return false;
            }

            rider.Phase = "release";
            return true;
        }

        public bool TryRider(ulong sim, out Rider rider)
        {
            return mRiders.TryGetValue(sim, out rider);
        }

        public bool HasRoute(ulong vehicle)
        {
            return mRoutes.ContainsKey(vehicle);
        }

        public void Clear()
        {
            mRiders.Clear();
            mPoses.Clear();
            mRoutes.Clear();
        }

        private static bool U(string s, out ulong n)
        {
            return ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        }

        private static bool L(string s, out long n)
        {
            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        }

        private static bool F(string s, out float n)
        {
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n)
                && !float.IsNaN(n) && !float.IsInfinity(n);
        }

        // seq|Vh|sim|vehicle|seat|enter/ride/release|tick
        // seq|Vs|vehicle|startMs|goalX|goalY|goalZ|waypoints|route
        // seq|Ve|vehicle|tick|x|y|z|route
        public bool Apply(string[] f)
        {
            if (f == null || f.Length < 3)
            {
                return false;
            }

            ulong id;
            if (!U(f[2], out id) || id == 0uL)
            {
                return false;
            }

            if (f[1] == "Vh")
            {
                ulong vehicle, seat;
                long tick;
                if (f.Length != 7 || !U(f[3], out vehicle) || !U(f[4], out seat) || seat > uint.MaxValue
                    || !L(f[6], out tick) || (f[5] != "enter" && f[5] != "ride" && f[5] != "release")
                    || (f[5] == "ride" && vehicle == 0uL))
                {
                    return false;
                }

                Rider old;
                if (mRiders.TryGetValue(id, out old) && (tick < old.Tick
                    || (tick == old.Tick && old.Phase == "release" && f[5] != "release")
                    || (f[5] == "release" && old.Vehicle != 0uL && old.Vehicle != vehicle)))
                {
                    return false;
                }

                Rider rider = new Rider();
                rider.Sim = id;
                rider.Vehicle = vehicle;
                rider.Seat = (uint)seat;
                rider.Phase = f[5];
                rider.Tick = tick;
                mRiders[id] = rider;
                return true;
            }

            if (f[1] == "Vs" || f[1] == "Ve")
            {
                ulong route;
                int index = f[1] == "Vs" ? 8 : 7;
                if (f.Length != index + 1 || !U(f[index], out route) || route > uint.MaxValue)
                {
                    return false;
                }

                if (f[1] == "Vs")
                {
                    mRoutes[id] = (uint)route;
                    return true;
                }

                uint current;
                if (mRoutes.TryGetValue(id, out current) && current != (uint)route)
                {
                    return false;
                }

                Pose end = new Pose();
                if (!L(f[3], out end.Tick) || !F(f[4], out end.X) || !F(f[5], out end.Y) || !F(f[6], out end.Z))
                {
                    return false;
                }

                Pose previous;
                bool hasPrevious = mPoses.TryGetValue(id, out previous);
                if (!hasPrevious || end.Tick >= previous.Tick)
                {
                    // Ve carries a position only. The end pose takes no heading from an earlier pose: the playout
                    // has already shown the vehicle's own last transform, and an older heading would turn it back.
                    mPoses[id] = end;
                }

                mRoutes.Remove(id);
                return true;
            }

            return false;
        }
    }

    // Tracks recently dismounted Sims so post-release Pz/Po position and facing converge
    // immediately once standing (without sitting behind MirrorJoinTicks / MirrorAnimHold).
    public sealed class VehicleDismountTracker
    {
        public const long DismountApplyWindowMs = 3000L;
        public const long DismountMaxWaitMs = 30000L;

        private sealed class Entry
        {
            public long ReleasedAtMs;
            public long AppliedAtMs;
            public bool AppliedSinceRelease;
        }

        private readonly Dictionary<ulong, Entry> mEntries = new Dictionary<ulong, Entry>();

        public bool IsPending(ulong sim)
        {
            return mEntries.ContainsKey(sim);
        }

        public void Clear()
        {
            mEntries.Clear();
        }

        public void OnVehicleHold(ulong sim)
        {
            mEntries.Remove(sim);
        }

        public void OnVehicleRelease(ulong sim, long nowMs)
        {
            if (sim == 0uL)
            {
                return;
            }

            Entry entry = new Entry();
            entry.ReleasedAtMs = nowMs;
            mEntries[sim] = entry;
        }

        public bool ShouldApplyNow(ulong sim, bool holdsVehicle, bool isWalking, bool isRouting,
            bool serverOnObject, bool serverStanding, long nowMs)
        {
            Entry entry;
            if (!mEntries.TryGetValue(sim, out entry))
            {
                return false;
            }

            if (holdsVehicle || nowMs - entry.ReleasedAtMs > DismountMaxWaitMs)
            {
                mEntries.Remove(sim);
                return false;
            }

            if (entry.AppliedSinceRelease && nowMs - entry.AppliedAtMs > DismountApplyWindowMs)
            {
                mEntries.Remove(sim);
                return false;
            }

            return !isWalking && !isRouting && !serverOnObject && serverStanding;
        }

        public void MarkApplied(ulong sim, long nowMs)
        {
            Entry entry;
            if (!mEntries.TryGetValue(sim, out entry))
            {
                return;
            }

            if (!entry.AppliedSinceRelease)
            {
                entry.AppliedSinceRelease = true;
                entry.AppliedAtMs = nowMs;
            }
            else if (nowMs - entry.AppliedAtMs > DismountApplyWindowMs)
            {
                mEntries.Remove(sim);
            }
        }
    }
}
