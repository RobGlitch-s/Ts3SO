using System;
using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    // RouteCtor owns the motion lifetime; the native engine owns each observed pose.
    // Weak routes must not keep a disposed native route or a whole town alive.
    internal sealed class RoutedObjectPoseCapture
    {
        internal delegate bool PoseReader(object route, out ulong owner, out string pose, out bool active);
        internal delegate bool PoseWriter(string pose);
        private sealed class Entry
        {
            internal WeakReference Route;
            internal ulong Owner;
            internal string Last;
            internal bool Final;
            internal string Pending;
            internal ulong PendingOwner;
        }

        private readonly int mCapacity;
        private readonly PoseReader mRead;
        private readonly PoseWriter mWrite;
        private readonly List<Entry> mRoutes = new List<Entry>();
        private readonly Dictionary<ulong, string> mLastByOwner = new Dictionary<ulong, string>();
        internal long Overflow;
        internal long Emitted;
        internal long Errors;
        internal int Count { get { return mRoutes.Count; } }

        internal RoutedObjectPoseCapture(int capacity, PoseReader read, PoseWriter write)
        {
            mCapacity = capacity;
            mRead = read;
            mWrite = write;
        }

        internal bool Watch(object route)
        {
            if (route == null) return false;
            for (int i = mRoutes.Count - 1; i >= 0; i--)
            {
                if (mRoutes[i].Final) continue;
                object old = mRoutes[i].Route.Target;
                if (object.ReferenceEquals(old, route)) return true;
                if (old == null) mRoutes.RemoveAt(i);
            }
            if (mRoutes.Count >= mCapacity) { Overflow++; return false; }
            Entry entry = new Entry();
            entry.Route = new WeakReference(route);
            mRoutes.Add(entry);
            return true;
        }

        private bool Write(Entry entry, ulong owner, string pose, bool final)
        {
            if (final)
            {
                entry.Final = true;
                entry.PendingOwner = owner;
                entry.Pending = pose;
            }
            // Finish may run between updates. Its newer pose cannot overtake an older
            // rejected final for this owner, either here or in the update loop.
            for (int i = 0; i < mRoutes.Count; i++)
            {
                Entry older = mRoutes[i];
                if (object.ReferenceEquals(older, entry)) break;
                if (older.Final && older.PendingOwner == owner) return true;
            }
            try
            {
                if (!mWrite(pose)) return true;
                entry.Owner = owner;
                entry.Last = pose;
                if (mLastByOwner.Count >= 512 && !mLastByOwner.ContainsKey(owner))
                {
                    mLastByOwner.Clear();
                }

                mLastByOwner[owner] = pose;
                Emitted++;
                return !final;
            }
            catch (Exception) { Errors++; return true; }
        }

        private bool Sample(Entry entry, bool finishing)
        {
            if (entry.Final) return Write(entry, entry.PendingOwner, entry.Pending, true);
            object route = entry.Route.Target;
            if (route == null) return false;
            ulong owner;
            string pose;
            bool active;
            try
            {
                if (!mRead(route, out owner, out pose, out active)) return false;
            }
            catch (Exception) { Errors++; return false; }
            if (owner != 0uL && pose != null && (owner != entry.Owner || pose != entry.Last))
            {
                string lastByOwner;
                if (mLastByOwner.TryGetValue(owner, out lastByOwner) && lastByOwner == pose)
                {
                    entry.Owner = owner;
                    entry.Last = pose;
                    return active && !finishing;
                }

                return Write(entry, owner, pose, finishing || !active);
            }
            return active && !finishing;
        }

        internal void Tick()
        {
            // An older final pose must precede the next route's newer pose for the same object.
            for (int i = 0; i < mRoutes.Count; )
            {
                if (!Sample(mRoutes[i], false)) mRoutes.RemoveAt(i);
                else i++;
            }
        }

        // Before changing the follower or destroying its native route, read its last valid pose.
        internal void Finish(object route)
        {
            for (int i = mRoutes.Count - 1; i >= 0; i--)
            {
                if (mRoutes[i].Final || !object.ReferenceEquals(mRoutes[i].Route.Target, route)) continue;
                if (!Sample(mRoutes[i], true)) mRoutes.RemoveAt(i);
            }
        }

        internal void Clear() { mRoutes.Clear(); mLastByOwner.Clear(); }
    }
}
