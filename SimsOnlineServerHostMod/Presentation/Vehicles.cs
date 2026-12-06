using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // display only. Never PutInDriver/PutInPassenger, DoRoute, or construct a
    // SittingInVehicle posture: those execute gameplay. The server supplies the seat and poses.
    internal static class Vehicles
    {
        private sealed class Attachment
        {
            internal ObjectGuid Sim;
            internal ObjectGuid Vehicle;
            internal uint Seat;
        }

        private static readonly VehicleTravel sTravel = new VehicleTravel();
        private static readonly Dictionary<ulong, Attachment> sAttached = new Dictionary<ulong, Attachment>();
        private static readonly Dictionary<ulong, VehicleTravel.Pose> sApplied = new Dictionary<ulong, VehicleTravel.Pose>();
        private static readonly Dictionary<ulong, long> sExternallyDetachedTicks = new Dictionary<ulong, long>();
        private static long sErrors;

        private static class PlayoutHooks
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static bool OwnsVehicle(ulong localVehicle)
            {
                return localVehicle != 0uL && VehiclePlayoutBridge.OwnsObject(localVehicle);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static bool IsPlayoutDriven(ulong localVehicle)
            {
                return localVehicle != 0uL && VehiclePlayoutBridge.IsPlayoutDriven(localVehicle);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Barrier(ObjectGuid localVehicle)
            {
                VehiclePlayoutBridge.BarrierForObject(localVehicle);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void EndVehicleRoute(ObjectGuid localVehicle, long endTick)
            {
                VehiclePlayoutBridge.EndVehicleRoute(localVehicle, endTick);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void NoteRiderVehicle(ulong localSim, ulong localVehicle)
            {
                VehiclePlayoutBridge.NoteRiderVehicle(localSim, localVehicle);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void SetRiderActive(ulong localSim, bool active)
            {
                VehiclePlayoutBridge.SetRiderActive(localSim, active);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void ClearRiders()
            {
                VehiclePlayoutBridge.ClearRiders();
            }
        }

        private static bool PlayoutOwnsVehicle(ulong localVehicle)
        {
            try
            {
                return PlayoutHooks.OwnsVehicle(localVehicle);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool PlayoutDrivesVehicle(ulong localVehicle)
        {
            try
            {
                return PlayoutHooks.IsPlayoutDriven(localVehicle);
            }
            catch (Exception)
            {
                return PlayoutOwnsVehicle(localVehicle);
            }
        }

        private static void PlayoutBarrier(ObjectGuid localVehicle)
        {
            if (!localVehicle.IsValid)
            {
                return;
            }

            try
            {
                PlayoutHooks.Barrier(localVehicle);
            }
            catch (Exception)
            {
                // Older shell without VehiclePlayoutBridge: no-op.
            }
        }

        private static void PlayoutEndVehicleRoute(ObjectGuid localVehicle, long endTick)
        {
            if (!localVehicle.IsValid)
            {
                return;
            }

            try
            {
                PlayoutHooks.EndVehicleRoute(localVehicle, endTick);
            }
            catch (Exception)
            {
                PlayoutBarrier(localVehicle);
            }
        }

        private static void PlayoutNoteRiderVehicle(ulong localSim, ulong localVehicle)
        {
            if (localSim == 0uL)
            {
                return;
            }

            try
            {
                PlayoutHooks.NoteRiderVehicle(localSim, localVehicle);
            }
            catch (Exception)
            {
                // Older shell without VehiclePlayoutBridge: no-op.
            }
        }

        private static void PlayoutSetRiderActive(ulong localSim, bool active)
        {
            if (localSim == 0uL)
            {
                return;
            }

            try
            {
                PlayoutHooks.SetRiderActive(localSim, active);
            }
            catch (Exception)
            {
                // Older shell without VehiclePlayoutBridge: no-op.
            }
        }

        private static void PlayoutClearRiders()
        {
            try
            {
                PlayoutHooks.ClearRiders();
            }
            catch (Exception)
            {
                // Older shell without VehiclePlayoutBridge: no-op.
            }
        }

        internal static bool HoldsPosition(ulong localSim)
        {
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                if (rider.Phase != "release" && PresentationApi.ReplayObject(rider.Sim).Value == localSim)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsOutOfWorld(Vector3 p)
        {
            return VehicleTravel.IsOutOfWorldPosition(p.x, p.y, p.z);
        }

        private static bool IsVehicleReady(ObjectGuid localVehicle, out GameObject vehicleObj)
        {
            vehicleObj = null;
            if (!localVehicle.IsValid || !Sims3.SimIFace.Objects.IsValid(localVehicle))
            {
                return false;
            }

            vehicleObj = localVehicle.ObjectFromId<GameObject>();
            if (vehicleObj == null || vehicleObj.HasBeenDestroyed)
            {
                return false;
            }

            return !IsOutOfWorld(vehicleObj.Position) && World.ObjectGetHiddenFlags(localVehicle) == 0u;
        }

        internal static bool EscapeStrandedForSim(ObjectGuid localSim, bool serverStandingOrReleased)
        {
            return EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, serverStandingOrReleased);
        }

        private static bool DetachSimFromSlot(ObjectGuid simObj)
        {
            bool detached = Slots.DetachFromSlot(simObj);
            if (detached && simObj.ObjectFromId<Sim>() != null)
            {
                World.AddObjectToScene(simObj);
            }
            return detached;
        }

        private static bool EscapeStrandedParent(ObjectGuid localSim, ObjectGuid releasedVehicle, bool serverStandingOrReleased)
        {
            if (!localSim.IsValid)
            {
                return false;
            }

            ObjectGuid parent = Slots.GetParentId(localSim);
            if (!parent.IsValid)
            {
                return false;
            }

            Sim sim = localSim.ObjectFromId<Sim>();
            GameObject parentObj = parent.ObjectFromId<GameObject>();
            bool parentValid = Sims3.SimIFace.Objects.IsValid(parent) && parentObj != null && !parentObj.HasBeenDestroyed;
            bool parentOutOfWorld = parentValid && IsOutOfWorld(parentObj.Position);
            bool simOutOfWorld = sim != null && IsOutOfWorld(sim.Position);
            bool parentHidden = parentValid && World.ObjectGetHiddenFlags(parent) != 0u;
            bool parentIsVehicle = parentObj is PresentationObject || parentObj is Vehicle;
            bool parentIsSim = parentObj is Sim;
            bool serverOnObject = PresentationApi.ServerSimOnObject(localSim.Value);
            bool matchesReleased = releasedVehicle.IsValid && parent == releasedVehicle;

            if (!VehicleTravel.IsStrandedParent(true, parentValid, parentOutOfWorld, simOutOfWorld,
                parentHidden, parentIsVehicle, serverStandingOrReleased, matchesReleased, parentIsSim, serverOnObject))
            {
                return false;
            }

            DetachSimFromSlot(localSim);
            ForgetAttached(localSim, parent);
            return true;
        }

        private static void ForgetAttached(ObjectGuid localSim, ObjectGuid parent)
        {
            List<ulong> removeKeys = null;
            foreach (KeyValuePair<ulong, Attachment> pair in sAttached)
            {
                if (pair.Value.Sim == localSim && (!parent.IsValid || pair.Value.Vehicle == parent))
                {
                    (removeKeys = removeKeys ?? new List<ulong>()).Add(pair.Key);
                }
            }

            if (removeKeys != null)
            {
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    sAttached.Remove(removeKeys[i]);
                }
            }
        }

        internal static bool Replay(string[] fields)
        {
            if (fields == null || fields.Length < 3)
            {
                return false;
            }

            if (!sTravel.Apply(fields))
            {
                return false;
            }

            if (fields[1] == "Vh")
            {
                ulong serverSim = ulong.Parse(fields[2], CultureInfo.InvariantCulture);
                ulong localSim = PresentationApi.ReplayObject(serverSim).Value;
                ulong serverVehicle = ulong.Parse(fields[3], CultureInfo.InvariantCulture);
                ObjectGuid localVehicle = serverVehicle != 0uL
                    ? PresentationApi.ReplayObject(serverVehicle)
                    : ObjectGuid.InvalidObjectGuid;
                long detachedTick;
                if (fields[5] != "release" && sExternallyDetachedTicks.TryGetValue(serverSim, out detachedTick))
                {
                    long vhTick;
                    if (long.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out vhTick)
                        && vhTick > detachedTick)
                    {
                        sExternallyDetachedTicks.Remove(serverSim);
                    }
                }

                Walks.ForgetMirror(localSim);
                if (sTravel.Holds(serverSim))
                {
                    Walks.TakeVehicleOwnership(localSim);
                    PlayoutSetRiderActive(localSim, true);
                    if (localVehicle.IsValid)
                    {
                        PlayoutNoteRiderVehicle(localSim, localVehicle.Value);
                    }
                }

                if (fields[5] == "release")
                {
                    PlayoutSetRiderActive(localSim, false);
                    if (localVehicle.IsValid)
                    {
                        PlayoutBarrier(localVehicle);
                    }
                }
            }
            else if (fields[1] == "Ve")
            {
                ulong serverVehicle = ulong.Parse(fields[2], CultureInfo.InvariantCulture);
                if (serverVehicle != 0uL)
                {
                    long endTick;
                    long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out endTick);
                    PlayoutEndVehicleRoute(PresentationApi.ReplayObject(serverVehicle), endTick);
                }
            }

            Tick();
            if (fields[1] == "Vh" && fields[5] == "release")
            {
                ulong releasedLocalSim = PresentationApi.ReplayObject(ulong.Parse(fields[2], CultureInfo.InvariantCulture)).Value;
                PlayoutNoteRiderVehicle(releasedLocalSim, 0uL);
                Walks.ReleaseVehicleOwnership(releasedLocalSim);
            }
            return true;
        }

        private static void Detach(Attachment attachment)
        {
            if (Slots.GetParentId(attachment.Sim) == attachment.Vehicle)
            {
                DetachSimFromSlot(attachment.Sim);
            }
        }

        private static long UtcMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        internal static bool ReleaseIfStale(ulong localSim)
        {
            long nowMs = UtcMs();
            bool serverStanding = PresentationApi.ServerSimStanding(localSim);
            List<VehicleTravel.Rider> released = null;
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                if (rider.Phase != "ride" && rider.Phase != "enter")
                {
                    continue;
                }

                ObjectGuid simObj = PresentationApi.ReplayObject(rider.Sim);
                if (!simObj.IsValid || simObj.Value != localSim)
                {
                    continue;
                }

                ObjectGuid vehObj = rider.Vehicle == 0uL
                    ? ObjectGuid.InvalidObjectGuid
                    : PresentationApi.ReplayObject(rider.Vehicle);
                if (sTravel.ObserveRideState(rider.Sim, vehObj.IsValid, serverStanding, nowMs))
                {
                    (released = released ?? new List<VehicleTravel.Rider>()).Add(rider);
                }
            }

            if (released == null)
            {
                return false;
            }

            ObjectGuid simGuid = new ObjectGuid(localSim);
            for (int i = 0; i < released.Count; i++)
            {
                VehicleTravel.Rider r = released[i];
                Attachment old;
                if (sAttached.TryGetValue(r.Sim, out old))
                {
                    Detach(old);
                    sAttached.Remove(r.Sim);
                }

                EscapeStrandedParent(simGuid, PresentationApi.ReplayObject(r.Vehicle), true);
            }

            Walks.ReleaseVehicleOwnership(localSim);
            PlayoutSetRiderActive(localSim, false);
            PlayoutNoteRiderVehicle(localSim, 0uL);
            return true;
        }

        internal static void Tick()
        {
            // A drive's end pose (Ve) before its passengers are attached.
            foreach (KeyValuePair<ulong, VehicleTravel.Pose> pair in sTravel.Poses)
            {
                try
                {
                    ObjectGuid localVehObj = PresentationApi.ReplayObject(pair.Key);
                    GameObject vehicle = localVehObj.ObjectFromId<GameObject>();
                    VehicleTravel.Pose applied;
                    if (vehicle == null || vehicle.HasBeenDestroyed
                        || (sApplied.TryGetValue(pair.Key, out applied) && ReferenceEquals(applied, pair.Value)))
                    {
                        continue;
                    }

                    if (PlayoutOwnsVehicle(localVehObj.Value) || PlayoutDrivesVehicle(localVehObj.Value))
                    {
                        sApplied[pair.Key] = pair.Value;
                        continue;
                    }

                    VehicleTravel.Pose p = pair.Value;
                    if (!IsOutOfWorld(new Vector3(p.X, p.Y, p.Z)))
                    {
                        vehicle.SetPosition(new Vector3(p.X, p.Y, p.Z));
                    }
                    if (p.ForwardX * p.ForwardX + p.ForwardZ * p.ForwardZ > 0f)
                    {
                        vehicle.SetForward(new Vector3(p.ForwardX, 0f, p.ForwardZ));
                    }

                    sApplied[pair.Key] = p;
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }

            long nowMs = UtcMs();
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                try
                {
                    Attachment old;
                    sAttached.TryGetValue(rider.Sim, out old);
                    ObjectGuid localSim = PresentationApi.ReplayObject(rider.Sim);
                    ObjectGuid localVehicle = rider.Vehicle == 0uL
                        ? ObjectGuid.InvalidObjectGuid
                        : PresentationApi.ReplayObject(rider.Vehicle);
                    bool releasedStale = false;
                    if (rider.Phase == "ride" || rider.Phase == "enter")
                    {
                        bool serverStanding = localSim.IsValid && PresentationApi.ServerSimStanding(localSim.Value);
                        releasedStale = sTravel.ObserveRideState(rider.Sim, localVehicle.IsValid, serverStanding, nowMs);
                    }

                    if (rider.Phase != "release" && localSim.IsValid)
                    {
                        PresentationApi.MarkStreamPositioned(localSim.Value);
                    }

                    if (old != null && (rider.Phase != "ride" || old.Sim != localSim
                        || old.Vehicle != localVehicle || old.Seat != rider.Seat))
                    {
                        Detach(old);
                        sAttached.Remove(rider.Sim);
                        old = null;
                    }

                    if (releasedStale && localSim.IsValid)
                    {
                        PlayoutSetRiderActive(localSim.Value, false);
                        PlayoutNoteRiderVehicle(localSim.Value, 0uL);
                        Walks.ReleaseVehicleOwnership(localSim.Value);
                    }

                    // Escape copies attached via an earlier raw T or missed U when the ride ends or enters,
                    // even if the vehicle object was destroyed/hidden or moved out of world (-20000).
                    if (rider.Phase == "release" && localSim.IsValid)
                    {
                        PlayoutSetRiderActive(localSim.Value, false);
                        PlayoutNoteRiderVehicle(localSim.Value, 0uL);
                        EscapeStrandedParent(localSim, localVehicle, true);
                        continue;
                    }

                    if (rider.Phase != "ride" || !localSim.IsValid || !localVehicle.IsValid)
                    {
                        if (rider.Phase == "enter" && localSim.IsValid)
                        {
                            PlayoutSetRiderActive(localSim.Value, true);
                            if (localVehicle.IsValid)
                            {
                                PlayoutNoteRiderVehicle(localSim.Value, localVehicle.Value);
                            }
                        }
                        continue;
                    }

                    PlayoutSetRiderActive(localSim.Value, true);
                    PlayoutNoteRiderVehicle(localSim.Value, localVehicle.Value);

                    Sim sim = localSim.ObjectFromId<Sim>();
                    GameObject vehicleObj;
                    if (sim == null || !IsVehicleReady(localVehicle, out vehicleObj))
                    {
                        if (old != null)
                        {
                            Detach(old);
                            sAttached.Remove(rider.Sim);
                        }
                        EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, false);
                        if (Slots.GetParentId(localSim) == localVehicle)
                        {
                            DetachSimFromSlot(localSim);
                        }
                        continue;
                    }

                    // A pre-existing streamed slot attachment is also ours to release, and a stranded
                    // parent (missing, -20000, or hidden vehicle) must not block the ride or trap the copy.
                    ObjectGuid parent = Slots.GetParentId(localSim);
                    if (old != null && old.Vehicle == localVehicle && parent != localVehicle)
                    {
                        // U| / external detach already dismounted this copy from its vehicle before Vh|release.
                        long prevDetached;
                        if (!sExternallyDetachedTicks.TryGetValue(rider.Sim, out prevDetached) || rider.Tick > prevDetached)
                        {
                            sExternallyDetachedTicks[rider.Sim] = rider.Tick;
                        }
                        sAttached.Remove(rider.Sim);
                        old = null;
                        if (PresentationApi.ServerSimStanding(localSim.Value) || !PresentationApi.ServerSimOnObject(localSim.Value))
                        {
                            PlayoutBarrier(localVehicle);
                            PlayoutSetRiderActive(localSim.Value, false);
                            PlayoutNoteRiderVehicle(localSim.Value, 0uL);
                            sTravel.ForceRelease(rider.Sim);
                            Walks.ReleaseVehicleOwnership(localSim.Value);
                            continue;
                        }
                    }

                    long detachedTickForRide;
                    bool hasDetachedForRide = sExternallyDetachedTicks.TryGetValue(rider.Sim, out detachedTickForRide);
                    if (VehicleTravel.ShouldSkipReattachAfterDetach(hasDetachedForRide, detachedTickForRide, rider.Tick))
                    {
                        continue;
                    }

                    if (parent.IsValid && parent != localVehicle)
                    {
                        if (EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, false))
                        {
                            parent = Slots.GetParentId(localSim);
                        }
                        if (parent.IsValid && parent != localVehicle)
                        {
                            continue;
                        }
                    }

                    // Do not race RouteSlotCoordinator's pending T fence or an active native route run
                    // while boarding; attaching here before T replays causes first-slot-apply-failed fault.
                    bool alreadyOnVehicle = parent == localVehicle;
                    if (VehicleTravel.ShouldDeferVehicleSlotAttach(alreadyOnVehicle, Walks.HasPendingAttachment(localSim.Value)))
                    {
                        continue;
                    }

                    if (!alreadyOnVehicle
                        && (int)Slots.AttachToSlot(localSim, localVehicle, rider.Seat, true, false) != 0)
                    {
                        continue;
                    }

                    Attachment next = new Attachment();
                    next.Sim = localSim;
                    next.Vehicle = localVehicle;
                    next.Seat = rider.Seat;
                    sAttached[rider.Sim] = next;
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }
        }

        internal static void Reset()
        {
            foreach (Attachment attachment in sAttached.Values)
            {
                try
                {
                    Detach(attachment);
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }

            sAttached.Clear();
            sApplied.Clear();
            sExternallyDetachedTicks.Clear();
            sTravel.Clear();
            PlayoutClearRiders();
        }

        internal static string Report()
        {
            return "attached:" + sAttached.Count.ToString(CultureInfo.InvariantCulture)
                + "/errors:" + sErrors.ToString(CultureInfo.InvariantCulture);
        }
    }
}
