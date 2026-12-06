// C#2 ONLY: source-linked into DedicatedServer.Tests; no engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // A caller's paged history must describe one instant, even while the native driver keeps changing.
    internal sealed class DriverHistoryPages
    {
        internal const int Capacity = 64;
        private sealed class Snapshot
        {
            internal long Cursor;
            internal List<string> Lines;
            internal string Scope;
        }

        private readonly Dictionary<string, Snapshot> mSnapshots = new Dictionary<string, Snapshot>();
        private readonly Queue<string> mOrder = new Queue<string>();
        private readonly int mCapacity;

        internal DriverHistoryPages() : this(Capacity) { }
        internal DriverHistoryPages(int capacity)
        {
            if (capacity < 1 || capacity > Capacity) throw new ArgumentException("invalid history capacity");
            mCapacity = capacity;
        }

        internal static string TargetScope(ulong[] ids)
        {
            if (ids == null || ids.Length > 256) throw new ArgumentException("invalid boundary target scope");
            List<ulong> sorted = new List<ulong>(ids);
            sorted.Sort();
            List<string> parts = new List<string>();
            ulong previous = 0uL;
            for (int i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] == 0uL) throw new ArgumentException("zero boundary target");
                if (sorted[i] != previous) parts.Add(sorted[i].ToString(CultureInfo.InvariantCulture));
                previous = sorted[i];
            }
            return parts.Count == 0 ? "-" : string.Join(",", parts.ToArray());
        }

        private static string Key(string token, uint handle)
        {
            if (token == null || token.Length != 32) throw new ArgumentException("snapshot token must be 32 lowercase hex characters");
            for (int i = 0; i < token.Length; i++)
            {
                char ch = token[i];
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) throw new ArgumentException("invalid snapshot token");
            }
            return token + ":" + handle.ToString(CultureInfo.InvariantCulture);
        }

        internal bool Contains(string token, uint handle) { return mSnapshots.ContainsKey(Key(token, handle)); }

        internal bool ContainsScoped(string token, uint handle, string scope)
        {
            Snapshot snapshot;
            if (!mSnapshots.TryGetValue(Key(token, handle), out snapshot)) return false;
            if (snapshot.Scope != scope) throw new ArgumentException("snapshot target scope changed");
            return true;
        }

        internal void Capture(string token, uint handle, long cursor, List<string> lines)
        {
            CaptureScoped(token, handle, cursor, lines, null);
        }

        internal void CaptureScoped(string token, uint handle, long cursor, List<string> lines, string scope)
        {
            string key = Key(token, handle);
            ContainsScoped(token, handle, scope);
            if (mSnapshots.ContainsKey(key)) return; // Retransmission of page zero keeps its original instant.
            if (cursor < 0) throw new ArgumentException("negative snapshot cursor");
            if (scope != null)
            {
                long chars = 0L;
                for (int i = 0; i < lines.Count; i++) chars += lines[i].Length + 1;
                if (lines.Count > 32768 || chars > 2097152L) throw new ArgumentException("boundary snapshot exceeds capture bound");
            }
            while (mOrder.Count >= mCapacity) mSnapshots.Remove(mOrder.Dequeue());
            Snapshot snapshot = new Snapshot();
            snapshot.Cursor = cursor;
            snapshot.Lines = new List<string>(lines);
            snapshot.Scope = scope;
            mSnapshots.Add(key, snapshot);
            mOrder.Enqueue(key);
        }

        internal List<string> PageScoped(string token, uint handle, string scope, int offset, int maxChars, out int next, out long cursor)
        {
            if (!ContainsScoped(token, handle, scope)) throw new InvalidOperationException("snapshot expired or missing");
            return Page(token, handle, offset, maxChars, true, out next, out cursor);
        }

        internal void Clear() { mSnapshots.Clear(); mOrder.Clear(); }

        internal List<string> Page(string token, uint handle, int offset, int maxChars, out int next, out long cursor)
        {
            return Page(token, handle, offset, maxChars, false, out next, out cursor);
        }

        private List<string> Page(string token, uint handle, int offset, int maxChars, bool strict, out int next, out long cursor)
        {
            Snapshot snapshot;
            if (!mSnapshots.TryGetValue(Key(token, handle), out snapshot)) throw new InvalidOperationException("snapshot expired or missing");
            if (offset < 0 || offset > snapshot.Lines.Count || maxChars <= 0) throw new ArgumentException("invalid snapshot page");
            cursor = snapshot.Cursor;
            next = -1;
            List<string> page = new List<string>();
            int chars = 0;
            for (int i = offset; i < snapshot.Lines.Count; i++)
            {
                if (strict && snapshot.Lines[i].Length + 1 > maxChars) throw new InvalidOperationException("boundary record exceeds page bound");
                if (strict && chars + snapshot.Lines[i].Length + 1 > maxChars) { next = i; break; }
                if (chars >= maxChars) { next = i; break; }
                page.Add(snapshot.Lines[i]);
                chars += snapshot.Lines[i].Length + 1;
            }
            return page;
        }
    }
}
