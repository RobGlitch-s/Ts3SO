using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Routing;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;

namespace SimsOnlineServerHost
{
    // . Observe at the shared posture/action boundary; Start at RouteCtor. No vehicle
    // interaction is run on a client. Native steering bypasses IObjects setters, so Publish samples
    // the active vehicle's actual transform, not the last script SetPosition call.
    internal static class VehicleRecorder
    {
        private sealed class Ride
        {
            internal ulong Vehicle;
            internal uint Seat;
            internal string Phase;
        }

        private sealed class Moving
        {
            internal WeakReference Route;
            internal uint Handle;
            internal Vector3 LastPosition;
        }

        private static readonly Dictionary<ulong, Ride> sRides = new Dictionary<ulong, Ride>();
        private static readonly Dictionary<ulong, Moving> sVehicles = new Dictionary<ulong, Moving>();
        private static readonly Dictionary<ulong, ulong> sReleasedVehicles = new Dictionary<ulong, ulong>();
        private static readonly Queue<ulong> sReleasedOrder = new Queue<ulong>();
        private const int MaxReleasedVehicles = 256;
        private static readonly CultureInfo C = CultureInfo.InvariantCulture;

        private static void NoteReleasedVehicle(ulong vehicleId, ulong simId)
        {
            if (vehicleId == 0uL || simId == 0uL)
            {
                return;
            }

            if (!sReleasedVehicles.ContainsKey(vehicleId))
            {
                while (sReleasedOrder.Count >= MaxReleasedVehicles)
                {
                    ulong oldest = sReleasedOrder.Dequeue();
                    sReleasedVehicles.Remove(oldest);
                }

                sReleasedOrder.Enqueue(vehicleId);
            }

            sReleasedVehicles[vehicleId] = simId;
        }

        // Returns true when a dismount ("release") line was emitted so PublishPositions emits
        // an authoritative standing Pz right after the vehicle release.
        internal static bool Observe(Sim sim)
        {
            if (!SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn || sim == null)
            {
                return false;
            }

            try
            {
                SittingInVehicle posture = sim.Posture as SittingInVehicle;
                Vehicle vehicle = posture == null ? null : posture.Container as Vehicle;
                if (vehicle != null && vehicle.HasBeenDestroyed)
                {
                    vehicle = null;
                }
                // GetInVehicleRouteAction is internal in the shipped gameplay assembly.
                RouteAction action = sim.RoutingComponent == null ? null : sim.RoutingComponent.GetCurrentRouteAction();
                bool entering = action != null
                    && action.GetType().FullName == "Sims3.Gameplay.Routing.GetInVehicleRouteAction";
                Ride previous;
                sRides.TryGetValue(sim.ObjectId.Value, out previous);
                if (vehicle == null && !entering && previous == null)
                {
                    return false;
                }

                Ride next = new Ride();
                next.Vehicle = vehicle == null ? 0uL : vehicle.ObjectId.Value;
                next.Seat = posture == null ? 0u : (uint)posture.SeatSlot;
                next.Phase = vehicle != null ? "ride" : entering ? "enter" : "release";
                if (next.Phase == "release")
                {
                    next.Vehicle = previous.Vehicle;
                    next.Seat = previous.Seat;
                }

                if (previous != null && previous.Vehicle == next.Vehicle && previous.Seat == next.Seat
                    && previous.Phase == next.Phase)
                {
                    return false;
                }

                string line = "Vh|" + sim.ObjectId.Value.ToString(C) + "|" + next.Vehicle.ToString(C)
                    + "|" + next.Seat.ToString(C) + "|" + next.Phase + "|" + SimClock.CurrentTicks.ToString(C);
                SacsRecorder.RingLine(line);
                if (next.Phase == "release")
                {
                    NoteReleasedVehicle(next.Vehicle, sim.ObjectId.Value);
                    sRides.Remove(sim.ObjectId.Value);
                    BoundaryState.ForgetKey("Vh|" + sim.ObjectId.Value.ToString(C));
                    return true;
                }
                else
                {
                    if (next.Vehicle != 0uL)
                    {
                        sReleasedVehicles[next.Vehicle] = sim.ObjectId.Value;
                    }

                    sRides[sim.ObjectId.Value] = next;
                    BoundaryState.Remember(line, 2);
                    if (vehicle != null && !sVehicles.ContainsKey(next.Vehicle))
                    {
                        Moving moving = new Moving();
                        Vector3 pos = vehicle.Position;
                        if (!VehicleTravel.IsOutOfWorldPosition(pos.x, pos.y, pos.z))
                        {
                            moving.LastPosition = pos;
                        }
                        sVehicles[next.Vehicle] = moving;
                    }
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }

            return false;
        }

        internal static void Start(Sims3.SimIFace.Route route)
        {
            if (!SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn)
            {
                return;
            }

            try
            {
                IScriptProxy follower = route.Follower;
                Vehicle vehicle = follower == null ? null : follower.ObjectId.ObjectFromId<Vehicle>();
                if (vehicle == null || !route.PlanResult.Succeeded())
                {
                    return;
                }

                ulong id = vehicle.ObjectId.Value;
                RouteMotionRecorder.ArmFollower(id); // the drive is recorded where the native follower reports it (Rm, Re)
                Moving moving;
                if (!sVehicles.TryGetValue(id, out moving))
                {
                    moving = new Moving();
                    sVehicles[id] = moving;
                }

                moving.Route = new WeakReference(route);
                moving.Handle = route.Handle;
                Vector3 startPos = vehicle.Position;
                if (!VehicleTravel.IsOutOfWorldPosition(startPos.x, startPos.y, startPos.z))
                {
                    moving.LastPosition = startPos;
                }
                Vector3 goal = route.PlanResult.mDestination;
                string line = "Vs|" + id.ToString(C) + "|"
                    + (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond).ToString(C)
                    + "|" + goal.x.ToString("R", C) + "|" + goal.y.ToString("R", C) + "|" + goal.z.ToString("R", C)
                    + "|" + ServerHostMain.RouteWaypointsForStream(route) + "|" + route.Handle.ToString(C);
                SacsRecorder.RingLine(line);
                BoundaryState.Remember(line, 2);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // Call from the server's simulator-update pump, after Observe for that update: a drive's end (Ve) and the
        // vehicles to forget. No pose is polled here: a routed vehicle's transform is recorded at the IObjects seam
        // (RoutedObjectPoseCapture, Ob SetTransform:m), and the client's object playout plays that record.
        internal static void Publish()
        {
            if (!SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn)
            {
                return;
            }

            try
            {
                long tick = SimClock.CurrentTicks;
                List<ulong> gone = new List<ulong>();
                foreach (KeyValuePair<ulong, Moving> pair in sVehicles)
                {
                    Vehicle vehicle = new ObjectGuid(pair.Key).ObjectFromId<Vehicle>();
                    Moving moving = pair.Value;
                    bool inWorld = vehicle != null
                        && !VehicleTravel.IsOutOfWorldPosition(vehicle.Position.x, vehicle.Position.y, vehicle.Position.z);
                    Vector3 p = inWorld ? vehicle.Position : moving.LastPosition;
                    if (inWorld)
                    {
                        moving.LastPosition = p;
                    }
                    Sims3.SimIFace.Route route = moving.Route == null ? null : moving.Route.Target as Sims3.SimIFace.Route;
                    if (moving.Route != null && (vehicle == null || route == null || !route.IsActive))
                    {
                        SacsRecorder.RingLine("Ve|" + pair.Key.ToString(C) + "|" + tick.ToString(C)
                            + "|" + p.x.ToString("R", C) + "|" + p.y.ToString("R", C) + "|" + p.z.ToString("R", C)
                            + "|" + moving.Handle.ToString(C));
                        BoundaryState.ForgetKey("Vs|" + pair.Key.ToString(C));
                        moving.Route = null;
                    }

                    bool occupied = false;
                    foreach (Ride ride in sRides.Values)
                    {
                        if (ride.Vehicle == pair.Key)
                        {
                            occupied = true;
                            break;
                        }
                    }

                    if (vehicle == null || (moving.Route == null && !occupied))
                    {
                        gone.Add(pair.Key);
                    }
                }

                for (int i = 0; i < gone.Count; i++)
                {
                    sVehicles.Remove(gone[i]);
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        internal static void Reset()
        {
            foreach (ulong sim in sRides.Keys)
            {
                BoundaryState.ForgetKey("Vh|" + sim.ToString(C));
            }
            foreach (ulong vehicle in sVehicles.Keys)
            {
                BoundaryState.ForgetKey("Vs|" + vehicle.ToString(C));
            }
            sRides.Clear();
            sVehicles.Clear();
            sReleasedVehicles.Clear();
            sReleasedOrder.Clear();
        }

        internal static bool Concerns(ulong vehicle, Dictionary<ulong, bool> targets)
        {
            if (targets == null)
            {
                return true;
            }
            foreach (KeyValuePair<ulong, Ride> ride in sRides)
            {
                if (ride.Value.Vehicle == vehicle && targets.ContainsKey(ride.Key))
                {
                    return true;
                }
            }
            ulong releasedRider;
            if (sReleasedVehicles.TryGetValue(vehicle, out releasedRider) && targets.ContainsKey(releasedRider))
            {
                return true;
            }
            return false;
        }
    }
}
