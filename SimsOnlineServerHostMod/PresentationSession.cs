// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // A client-side store of delayed or per-session presentation work (internal documentation, piece 1).
    internal interface ISessionOwned
    {
        // The store's name in the report (resetDropped:<name>=n, stale:<name>=n).
        string Name { get; }

        // Empties the store for the session newGeneration begins and returns how many items it held. Work the store
        // takes after this is stamped with newGeneration.
        int Drop(int newGeneration);
    }

    // One line a store dropped or rejected, for the caller's skip record.
    internal delegate void SessionLineSink(string line);

    // A store's drop as a method: empties it for newGeneration and returns how many items it held.
    internal delegate int SessionDrop(int newGeneration);

    // A server id's binding moved (Rebound): piece 5's StreamedSet hears it (a bound id becomes lost, an absent one
    // awaiting, so a late SPAWN_SIM's next line applies).
    internal delegate void SessionRebound(ulong serverId);

    // An owner made of a name and a drop method, for a store kept in plain static fields.
    internal sealed class SessionOwner : ISessionOwned
    {
        private readonly string mName;
        private readonly SessionDrop mDrop;

        internal SessionOwner(string name, SessionDrop drop)
        {
            mName = name;
            mDrop = drop;
        }

        public string Name
        {
            get { return mName; }
        }

        public int Drop(int newGeneration)
        {
            return mDrop == null ? 0 : mDrop(newGeneration);
        }
    }

    // Client side: the one owner of the presentation session (internal documentation, piece 1: reset generations).
    //
    // ResetPresentation used to clear what it knew of, and four delayed stores were not on its list: a line delay
    // batch queued before the reset applied after it, to the aliases and drivers the reset rebuilt. Now every store of
    // delayed work registers here once, Begin drops them all, and each item carries the generation it was queued under,
    // so an item that escaped the drop (taken out before the reset, applied after) is rejected when it would apply.
    //
    // Rules (unit tests in DedicatedServer.Tests/PresentationSessionTests.cs):
    //   - Begin bumps the generation first, then calls Drop on every owner, in the order they registered, and keeps
    //     each owner's dropped count. An owner that throws is counted and the rest still drop.
    //   - An item is stale when its stamp is not the current generation. Stale work is never applied or re-queued.
    //   - A binding generation per server id: it moves only when that id's server-to-local alias changes, so work that
    //     resolved its target when it was queued can tell that the target was replaced. A re-set to the same local
    //     object is no change. Bindings never go back, not even at Begin.
    //   - retiredNative counts native-backed work a reset could not end (a task the game still runs): other code adds
    //     to it, nothing here cancels or completes native work.
    internal sealed class PresentationSession
    {
        // The client's session. Tests make their own.
        internal static readonly PresentationSession Current = new PresentationSession();

        private int mGeneration;
        private long mResets;
        private string mLastReason = "-";
        private readonly List<ISessionOwned> mOwners = new List<ISessionOwned>();
        private readonly List<string> mNames = new List<string>(); // report order: owners, then names seen only in NoteStale
        private readonly Dictionary<string, long> mDropped = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mStale = new Dictionary<string, long>();
        private readonly Dictionary<ulong, int> mBindings = new Dictionary<ulong, int>();
        private int mAllRebinds;
        private long mRebinds;
        private long mRetiredNative;
        private long mDropErrors;
        // The binding hooks, one per owner name (piece 5: StreamedSet; piece 7: BaselineTxnStore), called in the order
        // they were first registered.
        private readonly List<string> mHookNames = new List<string>();
        private readonly List<SessionRebound> mHooks = new List<SessionRebound>();

        // Registers a store with a binding hook (piece 5: StreamedSet): it joins the session as Register does, and every
        // Rebound(serverId) is told to it. One hook per owner name; a later registration under the same name replaces it
        // (a reloaded owner).
        internal void Register(ISessionOwned owner, SessionRebound rebound)
        {
            Register(owner);
            if (owner != null)
            {
                OnRebound(owner.Name, rebound);
            }
        }

        // Sets the binding hook named name (null removes it). Piece 7 lane C: the hooks are kept side by side, so the
        // baseline transactions hear a rebind as well as the streamed set does.
        internal void OnRebound(string name, SessionRebound rebound)
        {
            string key = name ?? "-";
            int at = mHookNames.IndexOf(key);
            if (rebound == null)
            {
                if (at >= 0)
                {
                    mHookNames.RemoveAt(at);
                    mHooks.RemoveAt(at);
                }

                return;
            }

            if (at >= 0)
            {
                mHooks[at] = rebound;
                return;
            }

            mHookNames.Add(key);
            mHooks.Add(rebound);
        }

        internal int Generation
        {
            get { return mGeneration; }
        }

        internal long Resets
        {
            get { return mResets; }
        }

        // Registers a store once. A store registered under a name already taken replaces the old one (a reloaded
        // presentation module registers its stores again). The store joins the current session at once: a store
        // first used after a reset must not stamp its work with an older generation.
        internal void Register(ISessionOwned owner)
        {
            if (owner == null)
            {
                return;
            }

            string name = owner.Name ?? "-";
            for (int i = 0; i < mOwners.Count; i++)
            {
                if (object.ReferenceEquals(mOwners[i], owner))
                {
                    return;
                }

                if ((mOwners[i].Name ?? "-") == name)
                {
                    mOwners.RemoveAt(i);
                    break;
                }
            }

            mOwners.Add(owner);
            NoteName(name);
            try
            {
                int held = owner.Drop(mGeneration);
                if (held > 0)
                {
                    Add(mDropped, name, held);
                }
            }
            catch (Exception)
            {
                mDropErrors++;
            }
        }

        // A new session: the generation moves first, so nothing a store releases while it drops counts as current,
        // then every store drops what it holds. Returns how many items they dropped.
        internal int Begin(string reason)
        {
            mGeneration++;
            mResets++;
            mLastReason = string.IsNullOrEmpty(reason) ? "-" : reason;
            mSuspended.Clear(); // everything bound to the old session is stale now anyway
            int total = 0;
            ISessionOwned[] owners = mOwners.ToArray();
            for (int i = 0; i < owners.Length; i++)
            {
                try
                {
                    int dropped = owners[i].Drop(mGeneration);
                    if (dropped > 0)
                    {
                        Add(mDropped, owners[i].Name ?? "-", dropped);
                        total += dropped;
                    }
                }
                catch (Exception)
                {
                    mDropErrors++;
                }
            }

            return total;
        }

        internal bool IsStale(int stampedGeneration)
        {
            return stampedGeneration != mGeneration;
        }

        internal void NoteStale(string owner)
        {
            NoteStale(owner, 1);
        }

        internal void NoteStale(string owner, int items)
        {
            if (items <= 0)
            {
                return;
            }

            string name = owner ?? "-";
            NoteName(name);
            Add(mStale, name, items);
        }

        // The check at apply for work that resolves its target when it applies: true when it was queued under the
        // current session. Otherwise it is counted as stale under owner, each line goes to rejected, and false.
        internal bool Admit(string owner, int stampedGeneration, string[] lines, SessionLineSink rejected)
        {
            if (!IsStale(stampedGeneration))
            {
                return true;
            }

            int count = lines == null ? 0 : lines.Length;
            NoteStale(owner, count > 0 ? count : 1);
            for (int i = 0; rejected != null && i < count; i++)
            {
                rejected(lines[i]);
            }

            return false;
        }

        // The alias of serverId changed (set, replaced or removed). Returns its new binding generation.
        internal int Rebound(ulong serverId)
        {
            int binding;
            mBindings.TryGetValue(serverId, out binding);
            binding++;
            mBindings[serverId] = binding;
            mRebinds++;
            for (int i = 0; i < mHooks.Count; i++)
            {
                try
                {
                    mHooks[i](serverId);
                }
                catch (Exception)
                {
                    mDropErrors++;
                }
            }

            return binding + mAllRebinds;
        }

        // Moves the binding of every id whose alias differs between before and after (set, removed or pointed at
        // another target); an id re-set to the same target keeps its binding. Returns how many moved.
        internal int ReboundChanged<T>(Dictionary<ulong, T> before, Dictionary<ulong, T> after)
        {
            EqualityComparer<T> same = EqualityComparer<T>.Default;
            int moved = 0;
            foreach (KeyValuePair<ulong, T> was in before)
            {
                T now;
                if (!after.TryGetValue(was.Key, out now) || !same.Equals(now, was.Value))
                {
                    Rebound(was.Key);
                    moved++;
                }
            }

            foreach (KeyValuePair<ulong, T> now in after)
            {
                if (!before.ContainsKey(now.Key))
                {
                    Rebound(now.Key);
                    moved++;
                }
            }

            return moved;
        }

        // How long an alias a reset removed may wait to come back unchanged before its binding moves. A full snapshot
        // resends the whole table with reset on its first chunk of 64 pairs (SimAliasTracker), so with more Sims than
        // that, the ids in the later chunks are removed by the first command and set again by the next ones, the same
        // Sims each time. Moving their bindings would reject the deferred work of every Sim past the 64th on every full
        // snapshot (a riding Sim's deferred positions among them).
        internal const long AliasSettleMs = 2000;

        private sealed class Suspension
        {
            public ulong Target;
            public long SinceMs;
        }

        private readonly Dictionary<ulong, Suspension> mSuspended = new Dictionary<ulong, Suspension>();

        // Aliases a reset removed that have not come back yet.
        internal int Suspended
        {
            get { return mSuspended.Count; }
        }

        // A reset removed serverId's alias to target: its binding waits (Resumed, Settle) instead of moving now.
        internal void Suspend(ulong serverId, ulong target, long nowMs)
        {
            if (mSuspended.ContainsKey(serverId))
            {
                return; // the first removal stands: its target and its deadline
            }

            Suspension s = new Suspension();
            s.Target = target;
            s.SinceMs = nowMs;
            mSuspended[serverId] = s;
        }

        // serverId's alias was set again. True when it was suspended with the same target: the binding stays. False
        // otherwise (not suspended, or back to another target): the caller moves the binding.
        internal bool Resumed(ulong serverId, ulong target)
        {
            Suspension s;
            if (!mSuspended.TryGetValue(serverId, out s))
            {
                return false;
            }

            mSuspended.Remove(serverId);
            return s.Target == target;
        }

        // Moves the binding of every suspension at least AliasSettleMs old: those aliases did not come back. Cheap when
        // nothing waits. Returns how many moved.
        internal int Settle(long nowMs)
        {
            if (mSuspended.Count == 0)
            {
                return 0;
            }

            List<ulong> due = new List<ulong>();
            foreach (KeyValuePair<ulong, Suspension> s in mSuspended)
            {
                if (nowMs - s.Value.SinceMs >= AliasSettleMs)
                {
                    due.Add(s.Key);
                }
            }

            for (int i = 0; i < due.Count; i++)
            {
                mSuspended.Remove(due[i]);
                Rebound(due[i]);
            }

            return due.Count;
        }

        // Moves the binding of every suspension, whatever its age (the next reset command comes first).
        internal int SettleAll()
        {
            int n = mSuspended.Count;
            foreach (ulong id in mSuspended.Keys)
            {
                Rebound(id);
            }

            mSuspended.Clear();
            return n;
        }

        // One alias command's effect on the bindings (SET_SIM_ALIASES, SPAWN_SIM, DESPAWN_SIM). before and after are the
        // table around the command; reset: the command cleared the table first; named: the ids the command itself set
        // or removed (null: none). Leftover suspensions of an earlier reset move first. An id the reset removed and the
        // command did not name is suspended; every other change moves its binding, except an id that comes back
        // suspended to the same target. Returns how many bindings moved.
        internal int AliasesChanged(Dictionary<ulong, ulong> before, Dictionary<ulong, ulong> after, bool reset, Dictionary<ulong, bool> named, long nowMs)
        {
            int moved = reset ? SettleAll() : 0;
            foreach (KeyValuePair<ulong, ulong> was in before)
            {
                ulong now;
                if (after.TryGetValue(was.Key, out now))
                {
                    if (now != was.Value)
                    {
                        Rebound(was.Key);
                        moved++;
                    }

                    continue;
                }

                if (reset && (named == null || !named.ContainsKey(was.Key)))
                {
                    Suspend(was.Key, was.Value, nowMs);
                    continue;
                }

                Rebound(was.Key);
                moved++;
            }

            foreach (KeyValuePair<ulong, ulong> now in after)
            {
                if (!before.ContainsKey(now.Key) && !Resumed(now.Key, now.Value))
                {
                    Rebound(now.Key);
                    moved++;
                }
            }

            return moved;
        }

        // Every alias may have changed at once.
        internal void ReboundAll()
        {
            mAllRebinds++;
            mRebinds++;
        }

        internal int BindingGeneration(ulong serverId)
        {
            int binding;
            mBindings.TryGetValue(serverId, out binding);
            return binding + mAllRebinds;
        }

        // True when work stamped with (session, binding) for serverId may still apply to the target it resolved.
        internal bool BindingCurrent(ulong serverId, int stampedGeneration, int stampedBinding)
        {
            return !IsStale(stampedGeneration) && BindingGeneration(serverId) == stampedBinding;
        }

        // Native-backed work a reset left running, for the report.
        internal void NoteRetiredNative(int count)
        {
            if (count > 0)
            {
                mRetiredNative += count;
            }
        }

        internal long Dropped(string owner)
        {
            long n;
            return owner != null && mDropped.TryGetValue(owner, out n) ? n : 0;
        }

        internal long Stale(string owner)
        {
            long n;
            return owner != null && mStale.TryGetValue(owner, out n) ? n : 0;
        }

        // session:<generation>,resets:<n>/last:<reason>,resetDropped:<owner>=n/...,stale:<owner>=n/...,
        // rebinds:<n>/suspended:<n>,retiredNative:<n>,dropErrors:<n>. Owners with nothing to count read 0; no owners read "-".
        internal string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "session:" + mGeneration.ToString(c) + ",resets:" + mResets.ToString(c) + "/last:" + mLastReason
                + ",resetDropped:" + Counts(mDropped) + ",stale:" + Counts(mStale) + ",rebinds:" + mRebinds.ToString(c)
                + "/suspended:" + mSuspended.Count.ToString(c)
                + ",retiredNative:" + mRetiredNative.ToString(c) + ",dropErrors:" + mDropErrors.ToString(c);
        }

        private string Counts(Dictionary<string, long> counts)
        {
            if (mNames.Count == 0)
            {
                return "-";
            }

            string text = "";
            for (int i = 0; i < mNames.Count; i++)
            {
                long n;
                counts.TryGetValue(mNames[i], out n);
                text += (i == 0 ? "" : "/") + mNames[i] + "=" + n.ToString(CultureInfo.InvariantCulture);
            }

            return text;
        }

        private void NoteName(string name)
        {
            if (!mNames.Contains(name))
            {
                mNames.Add(name);
            }
        }

        private static void Add(Dictionary<string, long> counts, string name, long n)
        {
            long seen;
            counts.TryGetValue(name, out seen);
            counts[name] = seen + n;
        }
    }
}
