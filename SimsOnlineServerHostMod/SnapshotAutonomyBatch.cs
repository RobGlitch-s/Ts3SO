using System;
using System.Globalization;

namespace SimsOnline.Handlers
{
    // The fixed shell advertises and serves this verb across handler reloads.
    public static class SnapshotAutonomyBatch
    {
        public const int MaxIds = 16;
        public const string Capability = "snapshot-autonomy-batch=16";
        public const string Command = "SUPPRESS_AUTONOMY_BATCH";

        public static bool TryParseIds(string payload, out ulong[] ids)
        {
            ids = new ulong[0];
            if (String.IsNullOrEmpty(payload) || payload.Length > MaxIds * 21 - 1) return false;
            string[] fields = payload.Split(',');
            if (fields.Length > MaxIds) return false;
            ulong[] parsed = new ulong[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i];
                if (field.Length == 0 || field.Length > 20) return false;
                for (int j = 0; j < field.Length; j++)
                {
                    if (field[j] < '0' || field[j] > '9') return false;
                }
                ulong id;
                if (!UInt64.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                    || id == 0 || Array.IndexOf(parsed, id, 0, i) >= 0) return false;
                parsed[i] = id;
            }
            ids = parsed;
            return true;
        }

        public const string JoinReset = "join";

        internal static bool ReleasesForReset(string[] parts)
        {
            return parts.Length == 4 && parts[2] == "presentation-reset" && parts[3] == JoinReset;
        }

        internal const int PendingTicks = 240;

        internal enum PendingAction { Wait, Apply, Discard }

        internal static PendingAction PendingBaseline(int age, bool bindingCurrent, bool nativeOwned,
            ulong expectedDescription, ulong currentDescription)
        {
            if (age > PendingTicks || !bindingCurrent || nativeOwned) return PendingAction.Discard;
            if (expectedDescription == 0 || expectedDescription == currentDescription) return PendingAction.Apply;
            // A full alias reset can omit a still-current mapping until the next chunk arrives.
            return currentDescription == 0 ? PendingAction.Wait : PendingAction.Discard;
        }

        internal struct Position
        {
            internal ulong Id;
            internal float X, Y, Z;
        }

        internal static bool TryPositions(string role, string[] parts, out Position[] positions)
        {
            positions = new Position[0];
            if (role != "client" || parts.Length != 3 || parts[2].Length > MaxIds * 96) return false;
            string[] rows = parts[2].Split(';');
            if (rows.Length > MaxIds) return false;
            Position[] result = new Position[rows.Length];
            string[] rawIds = new string[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                string[] fields = rows[i].Split(':');
                if (fields.Length != 4 || !Coordinate(fields[1], out result[i].X)
                    || !Coordinate(fields[2], out result[i].Y) || !Coordinate(fields[3], out result[i].Z)) return false;
                rawIds[i] = fields[0];
            }
            ulong[] ids;
            if (!TryParseIds(String.Join(",", rawIds), out ids)) return false;
            for (int i = 0; i < ids.Length; i++) result[i].Id = ids[i];
            positions = result;
            return true;
        }

        internal static bool ApplyAfterGuard(ulong id, Converter<ulong, char> suppress, Action<ulong> position)
        {
            if (suppress(id) != 'A') return false;
            position(id);
            return true;
        }

        private static bool Coordinate(string value, out float coordinate)
        {
            return Single.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate)
                && !Single.IsNaN(coordinate) && !Single.IsInfinity(coordinate);
        }

        internal static bool TrySuppress(string role, string[] parts, Converter<ulong, char> suppress, out string result)
        {
            if (role != "client")
            {
                result = Command + " requires the client role.";
                return false;
            }
            ulong[] ids;
            if (parts.Length != 3 || !TryParseIds(parts[2], out ids))
            {
                result = Command + " requires 1 to 16 distinct nonzero Sim IDs.";
                return false;
            }
            char[] statuses = new char[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                try { statuses[i] = suppress(ids[i]); }
                catch (Exception) { statuses[i] = 'F'; }
            }
            result = new string(statuses);
            return true;
        }
    }
}
