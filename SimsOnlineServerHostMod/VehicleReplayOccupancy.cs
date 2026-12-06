using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // An ordered view of explicit vehicle rides. A Vp can also describe an empty car.
    public sealed class VehicleReplayOccupancy
    {
        private struct Rider
        {
            public string Vehicle;
            public long Tick;
            public bool Riding;
            public bool Released;
        }

        private struct Sample
        {
            public int Row;
            public int Payload;
            public long Ride;
        }

        private struct Vehicle
        {
            public int Count;
            public long Ride;
        }

        private static readonly bool[] EmptyMask = new bool[0];
        private static readonly Dictionary<string, Sample> NoSamples = new Dictionary<string, Sample>();
        private readonly Dictionary<string, Rider> riders = new Dictionary<string, Rider>();
        private readonly Dictionary<string, Vehicle> vehicles = new Dictionary<string, Vehicle>();
        private long nextRide;

        public bool HasRiders { get { return vehicles.Count != 0; } }
        public bool HasHistory { get { return riders.Count != 0; } }

        public VehicleReplayOccupancy Copy()
        {
            VehicleReplayOccupancy copy = new VehicleReplayOccupancy();
            foreach (KeyValuePair<string, Rider> rider in riders) copy.riders.Add(rider.Key, rider.Value);
            foreach (KeyValuePair<string, Vehicle> vehicle in vehicles) copy.vehicles.Add(vehicle.Key, vehicle.Value);
            copy.nextRide = nextRide;
            return copy;
        }

        // Also works on a JSON animation envelope without decoding ordinary traffic.
        public bool MayChange(string text)
        {
            return text != null && (text.IndexOf("|Vh|", StringComparison.Ordinal) >= 0
                || (HasRiders && (text.IndexOf("|U|", StringComparison.Ordinal) >= 0
                    || text.IndexOf("|T|", StringComparison.Ordinal) >= 0
                    || text.IndexOf("|Tx|", StringComparison.Ordinal) >= 0
                    || text.IndexOf("|B|", StringComparison.Ordinal) >= 0)));
        }

        public void Observe(string line)
        {
            Update(line, true);
        }

        public bool WouldChange(string line)
        {
            return Update(line, false);
        }

        private bool Update(string line, bool apply)
        {
            if (String.IsNullOrEmpty(line)) return false;
            int start = line.IndexOf('|') + 1;
            if (start == 0 || start >= line.Length) return false;
            char kind = line[start];
            if (kind != 'V' && (!HasRiders || (kind != 'U' && kind != 'T' && kind != 'B'))) return false;
            if (!MayChange(line)) return false;
            string[] f = line.Split('|');
            if (f.Length < 3) return false;
            string sim = f[2], vehicle = f.Length > 3 ? f[3] : String.Empty;
            Rider old;
            bool known = riders.TryGetValue(sim, out old);
            if (f[1] == "Vh")
            {
                ulong simId, vehicleId; uint seat; long tick;
                if (f.Length != 7 || !ulong.TryParse(sim, NumberStyles.None, CultureInfo.InvariantCulture, out simId)
                    || simId == 0 || !ulong.TryParse(vehicle, NumberStyles.None, CultureInfo.InvariantCulture, out vehicleId)
                    || !uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out seat)
                    || !long.TryParse(f[6], NumberStyles.None, CultureInfo.InvariantCulture, out tick)
                    || (f[5] != "enter" && f[5] != "ride" && f[5] != "release")
                    || (f[5] == "ride" && vehicleId == 0)) return false;
                if (known && (tick < old.Tick || (tick == old.Tick && old.Released && f[5] != "release")
                    || (f[5] == "release" && old.Vehicle != "0" && old.Vehicle != vehicle))) return false;
                bool riding = f[5] == "ride";
                bool released = f[5] == "release";
                if (known && tick == old.Tick && old.Vehicle == vehicle && old.Riding == riding && old.Released == released)
                    return false;
                if (!apply) return true;
                if (old.Riding && (!riding || old.Vehicle != vehicle)) Remove(old.Vehicle);
                if (riding && (!old.Riding || old.Vehicle != vehicle))
                {
                    Vehicle car;
                    if (!vehicles.TryGetValue(vehicle, out car)) car.Ride = ++nextRide;
                    car.Count++;
                    vehicles[vehicle] = car;
                }
                Rider current = new Rider();
                current.Vehicle = vehicle;
                current.Tick = tick;
                current.Riding = riding;
                current.Released = released;
                riders[sim] = current;
                return true;
            }
            bool unparent = f[1] == "U" && (f.Length == 3 || old.Vehicle == vehicle);
            bool reparent = (f[1] == "T" && f.Length >= 7 || (f[1] == "Tx" || f[1] == "B") && f.Length >= 14)
                && old.Vehicle != vehicle;
            if (old.Riding && (unparent || reparent))
            {
                if (!apply) return true;
                Remove(old.Vehicle);
                old.Riding = false;
                old.Released = true;
                riders[sim] = old;
                return true;
            }
            return false;
        }

        private void Remove(string vehicle)
        {
            Vehicle car = vehicles[vehicle];
            car.Count--;
            if (car.Count == 0) vehicles.Remove(vehicle);
            else vehicles[vehicle] = car;
        }

        // Advance in wire order, tagging both sides of each change. During a dwell the
        // first and last poses beside motion remain anchors; identical parked refreshes fold.
        public bool[] MovingPoseRows(IList<string> lines)
        {
            bool[] keep = EmptyMask;
            Dictionary<string, Sample> previous = NoSamples;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                Observe(line);
                if (!HasRiders || String.IsNullOrEmpty(line)) continue;
                int kindStart = line.IndexOf('|') + 1;
                if (kindStart == 0 || kindStart + 2 >= line.Length) continue;
                bool vp = line[kindStart] == 'V' && line[kindStart + 1] == 'p';
                bool ob = line[kindStart] == 'O' && line[kindStart + 1] == 'b';
                if ((!vp && !ob) || line[kindStart + 2] != '|') continue;
                int kindEnd = line.IndexOf('|', kindStart);
                int objectEnd = line.IndexOf('|', kindEnd + 1);
                if (objectEnd < 0) continue;
                string vehicle = line.Substring(kindEnd + 1, objectEnd - kindEnd - 1);
                Vehicle car;
                if (!vehicles.TryGetValue(vehicle, out car)) continue;
                if (ob && line.IndexOf("|SetTransform:m|", objectEnd, StringComparison.Ordinal) != objectEnd)
                    continue;
                int payload = line.IndexOf('|', objectEnd + 1);
                if (payload < 0) continue;
                if (previous == NoSamples) previous = new Dictionary<string, Sample>();
                string key = (vp ? "Vp|" : "Ob|") + vehicle;
                Sample last;
                if (keep.Length == 0) keep = new bool[lines.Count];
                if (previous.TryGetValue(key, out last) && last.Ride == car.Ride)
                {
                    string old = lines[last.Row];
                    // Vp ticks and recording sequences change even when the transform is identical.
                    if (old.Length - last.Payload != line.Length - payload
                        || String.CompareOrdinal(old, last.Payload, line, payload, line.Length - payload) != 0)
                    {
                        keep[last.Row] = true;
                        keep[i] = true;
                    }
                }
                else keep[i] = true; // first wire time of a dwell can precede this batch's next movement
                Sample current = new Sample();
                current.Row = i;
                current.Payload = payload;
                current.Ride = car.Ride;
                previous[key] = current;
            }
            return keep;
        }
    }
}
