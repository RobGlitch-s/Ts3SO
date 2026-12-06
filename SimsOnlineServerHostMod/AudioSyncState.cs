// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO auto-properties, NO string interpolation, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    internal delegate bool AudioObjectCheck(ulong serverObjectId);

    internal enum AudioStartDecision
    {
        StartFresh = 0,
        SuppressDuplicate = 1,
        UpdateArrayInPlace = 2,
        ReplaceExisting = 3
    }

    internal enum AudioUpdateDecision
    {
        NotTracked = 0,
        ApplyUpdate = 1,
        SuppressDuplicate = 2
    }

    internal enum AudioReplayOutcome
    {
        Applied = 0,
        Deferred = 1,
        Failed = 2
    }

    // Shared wire-format helpers for Au boundary lines across server (AudioRecorder / SacsRecorder / BoundaryState)
    // and client (ServerHostMain / ClientAudioState): child specs in sound arrays (a / A) and put/get targets (p / g).
    internal static class AudioSyncProtocol
    {
        internal static void ParseChildObjectIds(string childrenText, List<ulong> outIds)
        {
            if (outIds == null || string.IsNullOrEmpty(childrenText) || childrenText == "-")
            {
                return;
            }

            string[] parts = childrenText.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (string.IsNullOrEmpty(part))
                {
                    continue;
                }

                int tilde = part.IndexOf('~');
                string idText = tilde < 0 ? part : part.Substring(0, tilde);
                ulong id;
                if (ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0uL)
                {
                    AddUnique(outIds, id);
                }
            }
        }

        // All non-zero object IDs named by an Au line for O| object announcements (SacsRecorder.Emit & BoundaryState.Page).
        // kindIndex is 0 for BoundaryState ("Au|obj|op|...") or 1 for stream/ring lines ("seq|Au|obj|op|...").
        internal static void CollectAnnouncedObjects(string[] f, int kindIndex, List<ulong> outIds)
        {
            if (outIds == null || f == null || f.Length <= kindIndex + 2 || f[kindIndex] != "Au")
            {
                return;
            }

            ulong obj;
            if (ulong.TryParse(f[kindIndex + 1], NumberStyles.None, CultureInfo.InvariantCulture, out obj) && obj != 0uL)
            {
                AddUnique(outIds, obj);
            }

            int opIdx = kindIndex + 2;
            string op = f[opIdx];
            if ((op == "p" || op == "g") && f.Length > opIdx + 1)
            {
                ulong target;
                if (ulong.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out target) && target != 0uL)
                {
                    AddUnique(outIds, target);
                }
            }
            else if (op == "a" && f.Length > opIdx + 3)
            {
                ParseChildObjectIds(f[opIdx + 3], outIds);
            }
            else if (op == "A" && f.Length > opIdx + 2)
            {
                ParseChildObjectIds(f[opIdx + 2], outIds);
            }
        }

        // True when a sound-array line names at least one child present in targets or props.
        internal static bool AnyChildIn(string[] f, int kindIndex, Dictionary<ulong, bool> targets, Dictionary<ulong, bool> props)
        {
            if (f == null || f.Length <= kindIndex + 2 || f[kindIndex] != "Au")
            {
                return false;
            }

            int opIdx = kindIndex + 2;
            string op = f[opIdx];
            string children = null;
            if (op == "a" && f.Length > opIdx + 3)
            {
                children = f[opIdx + 3];
            }
            else if (op == "A" && f.Length > opIdx + 2)
            {
                children = f[opIdx + 2];
            }

            if (string.IsNullOrEmpty(children) || children == "-")
            {
                return false;
            }

            List<ulong> ids = new List<ulong>(8);
            ParseChildObjectIds(children, ids);
            for (int i = 0; i < ids.Count; i++)
            {
                ulong id = ids[i];
                if ((targets != null && targets.ContainsKey(id)) || (props != null && props.ContainsKey(id)))
                {
                    return true;
                }
            }

            return false;
        }

        // Server object IDs that must resolve on the client before executing an Au operation.
        // Returns false when the line is structurally invalid for its op.
        internal static bool CollectClientDependencies(string[] f, int kindIndex, List<ulong> outIds)
        {
            if (outIds == null || f == null || f.Length <= kindIndex + 2 || f[kindIndex] != "Au")
            {
                return false;
            }

            int objIdx = kindIndex + 1;
            int opIdx = kindIndex + 2;
            ulong obj;
            if (!ulong.TryParse(f[objIdx], NumberStyles.None, CultureInfo.InvariantCulture, out obj))
            {
                return false;
            }

            string op = f[opIdx];
            if (op == "t")
            {
                return obj == 0uL && f.Length >= opIdx + 6;
            }

            if (op == "x" || op == "y")
            {
                uint h;
                return f.Length >= opIdx + 2 && uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h);
            }

            if (op == "s")
            {
                uint h;
                return f.Length >= opIdx + 4 && uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h);
            }

            if (op == "q")
            {
                uint h;
                return f.Length >= opIdx + 3 && uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h);
            }

            if (op == "z")
            {
                return obj != 0uL && f.Length >= opIdx + 1;
            }

            if (op == "o" || op == "w")
            {
                uint h;
                if (obj == 0uL || f.Length < opIdx + 4 || !uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h))
                {
                    return false;
                }

                AddUnique(outIds, obj);
                return true;
            }

            if (op == "u")
            {
                if (obj == 0uL || f.Length < opIdx + 2)
                {
                    return false;
                }

                AddUnique(outIds, obj);
                return true;
            }

            if (op == "P" || op == "G")
            {
                if (obj == 0uL || f.Length < opIdx + 1)
                {
                    return false;
                }

                AddUnique(outIds, obj);
                return true;
            }

            if (op == "p" || op == "g")
            {
                ulong target;
                if (obj == 0uL || f.Length < opIdx + 2
                    || !ulong.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out target) || target == 0uL)
                {
                    return false;
                }

                AddUnique(outIds, obj);
                AddUnique(outIds, target);
                return true;
            }

            if (op == "a")
            {
                uint h;
                if (obj == 0uL || f.Length < opIdx + 4 || !uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h))
                {
                    return false;
                }

                ParseChildObjectIds(f[opIdx + 3], outIds);
                return true;
            }

            if (op == "A")
            {
                uint h;
                if (f.Length < opIdx + 3 || !uint.TryParse(f[opIdx + 1], NumberStyles.None, CultureInfo.InvariantCulture, out h))
                {
                    return false;
                }

                ParseChildObjectIds(f[opIdx + 2], outIds);
                return true;
            }

            return false;
        }

        internal static void AddUnique(List<ulong> list, ulong id)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == id)
                {
                    return;
                }
            }

            list.Add(id);
        }
    }

    // Server-side handle ledger and late-join BoundaryState retention planner (used by AudioRecorder).
    // Folds SoundArray updates (A) into the remembered start entry (a) in-place so late joiners receive
    // current children without resurrecting stale initial children or reordering past set-gain (q).
    internal sealed class ServerAudioHistory
    {
        internal const int HandleCapacity = 4096;

        private struct HandleEntry
        {
            public ulong Obj;
            public char Kind;
            public string EncodedName;
            public long Order;
        }

        private readonly Dictionary<uint, HandleEntry> mHandles = new Dictionary<uint, HandleEntry>();
        private readonly Dictionary<uint, ulong> mMirroredObjects;
        private long mOrder;

        internal ServerAudioHistory()
            : this(null)
        {
        }

        internal ServerAudioHistory(Dictionary<uint, ulong> mirroredObjects)
        {
            mMirroredObjects = mirroredObjects != null ? mirroredObjects : new Dictionary<uint, ulong>();
        }

        internal int Count
        {
            get { return mHandles.Count; }
        }

        internal void NoteStart(ulong obj, uint handle, char kind, string encodedName)
        {
            if (obj == 0uL || handle == 0u)
            {
                return;
            }

            if (!mHandles.ContainsKey(handle) && mHandles.Count >= HandleCapacity)
            {
                uint oldest = 0u;
                long oldestOrder = long.MaxValue;
                foreach (KeyValuePair<uint, HandleEntry> pair in mHandles)
                {
                    if (pair.Value.Order < oldestOrder)
                    {
                        oldest = pair.Key;
                        oldestOrder = pair.Value.Order;
                    }
                }

                if (oldest != 0u)
                {
                    mHandles.Remove(oldest);
                    mMirroredObjects.Remove(oldest);
                }
            }

            HandleEntry entry;
            entry.Obj = obj;
            entry.Kind = kind;
            entry.EncodedName = encodedName;
            entry.Order = ++mOrder;
            mHandles[handle] = entry;
            mMirroredObjects[handle] = obj;
        }

        internal bool TryGetObject(uint handle, out ulong obj)
        {
            HandleEntry entry;
            if (mHandles.TryGetValue(handle, out entry))
            {
                obj = entry.Obj;
                return true;
            }

            obj = 0uL;
            return false;
        }

        internal void RemoveHandle(uint handle)
        {
            mHandles.Remove(handle);
            mMirroredObjects.Remove(handle);
        }

        internal void RemoveObjectHandles(ulong obj, bool includeSoundArrays)
        {
            if (obj == 0uL || mHandles.Count == 0)
            {
                return;
            }

            List<uint> remove = new List<uint>();
            foreach (KeyValuePair<uint, HandleEntry> pair in mHandles)
            {
                if (pair.Value.Obj == obj && (includeSoundArrays || pair.Value.Kind != 'a'))
                {
                    remove.Add(pair.Key);
                }
            }

            for (int i = 0; i < remove.Count; i++)
            {
                mHandles.Remove(remove[i]);
                mMirroredObjects.Remove(remove[i]);
            }
        }

        internal void PlanBoundaryUpdate(
            ulong obj,
            string op,
            out string rememberLine,
            out int rememberKeyFields,
            out bool updateInPlace,
            out string[] forgetKeys,
            out string[] forgetPrefixes)
        {
            rememberLine = null;
            rememberKeyFields = 0;
            updateInPlace = false;
            forgetKeys = null;
            forgetPrefixes = null;

            if (obj == 0uL || string.IsNullOrEmpty(op))
            {
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            string prefix = "Au|" + obj.ToString(c) + "|";
            char kind = op[0];
            if ((kind == 'o' && op.EndsWith("|1", StringComparison.Ordinal)) || kind == 'w' || kind == 'a' || kind == 'q')
            {
                rememberLine = prefix + op;
                rememberKeyFields = 4;
                if (kind == 'a')
                {
                    EnsureArrayHandleFromOp(obj, op);
                }
            }
            else if (kind == 'A')
            {
                int first = op.IndexOf('|');
                int second = first < 0 ? -1 : op.IndexOf('|', first + 1);
                if (first >= 0 && second > first)
                {
                    string handleText = op.Substring(first + 1, second - first - 1);
                    string children = op.Substring(second + 1);
                    uint handle;
                    HandleEntry entry;
                    if (uint.TryParse(handleText, NumberStyles.None, c, out handle)
                        && mHandles.TryGetValue(handle, out entry)
                        && entry.Kind == 'a'
                        && entry.EncodedName != null)
                    {
                        string primaryPrefix = "Au|" + entry.Obj.ToString(c) + "|";
                        rememberLine = primaryPrefix + "a|" + handleText + "|" + entry.EncodedName + "|" + children;
                        rememberKeyFields = 4;
                        updateInPlace = true;
                        forgetKeys = new string[] { primaryPrefix + "A|" + handleText };
                        return;
                    }
                }

                rememberLine = prefix + op;
                rememberKeyFields = 4;
            }
            else if (kind == 'y' && op.Length > 2)
            {
                string handleText = op.Substring(2);
                forgetKeys = new string[]
                {
                    prefix + "a|" + handleText,
                    prefix + "A|" + handleText,
                    prefix + "q|" + handleText
                };
            }
            else if (kind == 'x' && op.Length > 2)
            {
                string handleText = op.Substring(2);
                uint handle;
                HandleEntry entry;
                if (uint.TryParse(handleText, NumberStyles.None, c, out handle) && mHandles.TryGetValue(handle, out entry) && entry.Kind == 'a')
                {
                    forgetKeys = new string[]
                    {
                        prefix + "o|" + handleText,
                        prefix + "w|" + handleText,
                        prefix + "a|" + handleText,
                        prefix + "A|" + handleText,
                        prefix + "q|" + handleText
                    };
                }
                else
                {
                    forgetKeys = new string[]
                    {
                        prefix + "o|" + handleText,
                        prefix + "w|" + handleText
                    };
                }
            }
            else if (kind == 'z')
            {
                forgetPrefixes = new string[] { prefix + "o|", prefix + "w|" };
            }
        }

        private void EnsureArrayHandleFromOp(ulong obj, string op)
        {
            string[] parts = op.Split('|');
            uint handle;
            if (parts.Length >= 4 && uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out handle) && !mHandles.ContainsKey(handle))
            {
                NoteStart(obj, handle, 'a', parts[2]);
            }
        }
    }

    // Client-side ownership and pending replay queue for Au lines (used by ServerHostMain).
    // Solves duplicate sequence-0 start suppression/ownership and n8 pending unmapped object/child retries.
    internal sealed class ClientAudioState
    {
        internal const int HandleCapacity = 2048;
        internal const int PendingCapacity = 512;

        private struct ActiveSound
        {
            public uint ServerHandle;
            public uint LocalHandle;
            public char Kind;
            public ulong ServerObj;
            public string BaseSignature;
            public string Children;
            public long MaxSeq;
            public long Order;
        }

        private struct PendingEntry
        {
            public string Line;
            public string[] Fields;
            public ulong ServerObj;
            public char Op;
            public uint ServerHandle;
            public ulong[] RequiredObjects;
            public string ReplaceKey;
            public string DedupKey;
            public bool HasUpdatedChildren;
        }

        private readonly Dictionary<uint, ActiveSound> mActive = new Dictionary<uint, ActiveSound>();
        private readonly Dictionary<uint, uint> mMirroredHandles;
        private readonly List<PendingEntry> mPending = new List<PendingEntry>();
        private long mNextOrder;
        private long mDuplicateSuppressed;
        private long mReplacedCount;
        private long mEvictedCount;
        private long mDeferredCount;
        private long mDroppedOverflowCount;

        internal ClientAudioState()
            : this(null)
        {
        }

        internal ClientAudioState(Dictionary<uint, uint> mirroredHandles)
        {
            mMirroredHandles = mirroredHandles != null ? mirroredHandles : new Dictionary<uint, uint>();
        }

        internal int ActiveCount
        {
            get { return mActive.Count; }
        }

        internal int PendingCount
        {
            get { return mPending.Count; }
        }

        internal long DuplicateSuppressed
        {
            get { return mDuplicateSuppressed; }
        }

        internal long ReplacedCount
        {
            get { return mReplacedCount; }
        }

        internal long EvictedCount
        {
            get { return mEvictedCount; }
        }

        internal long DeferredCount
        {
            get { return mDeferredCount; }
        }

        internal long DroppedOverflowCount
        {
            get { return mDroppedOverflowCount; }
        }

        internal static long ParseSeq(string[] f)
        {
            long seq = 0L;
            if (f != null && f.Length > 0)
            {
                long.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out seq);
            }

            return seq;
        }

        internal AudioStartDecision PlanStart(
            long seq,
            string[] f,
            out uint existingLocal,
            out char existingKind,
            out ulong existingObj)
        {
            existingLocal = 0u;
            existingKind = '\0';
            existingObj = 0uL;

            char kind;
            ulong serverObj;
            uint serverHandle;
            string baseSig;
            string children;
            if (!TryExtractStartIdentity(f, out kind, out serverObj, out serverHandle, out baseSig, out children))
            {
                return AudioStartDecision.StartFresh;
            }

            ActiveSound existing;
            if (!mActive.TryGetValue(serverHandle, out existing) || existing.LocalHandle == 0u)
            {
                return AudioStartDecision.StartFresh;
            }

            existingLocal = existing.LocalHandle;
            existingKind = existing.Kind;
            existingObj = existing.ServerObj;

            if (existing.Kind == kind && string.Equals(existing.BaseSignature, baseSig, StringComparison.Ordinal))
            {
                if (kind == 'a')
                {
                    bool sameChildren = string.Equals(existing.Children, children, StringComparison.Ordinal);
                    if ((seq == 0L && (existing.MaxSeq > 0L || sameChildren))
                        || (seq > 0L && seq <= existing.MaxSeq && sameChildren))
                    {
                        mDuplicateSuppressed++;
                        return AudioStartDecision.SuppressDuplicate;
                    }

                    return AudioStartDecision.UpdateArrayInPlace;
                }

                mDuplicateSuppressed++;
                return AudioStartDecision.SuppressDuplicate;
            }

            mActive.Remove(serverHandle);
            mMirroredHandles.Remove(serverHandle);
            mReplacedCount++;
            return AudioStartDecision.ReplaceExisting;
        }

        internal void RecordStarted(long seq, string[] f, uint localHandle)
        {
            if (localHandle == 0u)
            {
                return;
            }

            char kind;
            ulong serverObj;
            uint serverHandle;
            string baseSig;
            string children;
            if (!TryExtractStartIdentity(f, out kind, out serverObj, out serverHandle, out baseSig, out children))
            {
                return;
            }

            if (!mActive.ContainsKey(serverHandle) && mActive.Count >= HandleCapacity)
            {
                uint oldest = 0u;
                long oldestOrder = long.MaxValue;
                foreach (KeyValuePair<uint, ActiveSound> pair in mActive)
                {
                    if (pair.Value.Order < oldestOrder)
                    {
                        oldest = pair.Key;
                        oldestOrder = pair.Value.Order;
                    }
                }

                if (oldest != 0u)
                {
                    mActive.Remove(oldest);
                    mMirroredHandles.Remove(oldest);
                    mEvictedCount++;
                }
            }

            ActiveSound entry;
            entry.ServerHandle = serverHandle;
            entry.LocalHandle = localHandle;
            entry.Kind = kind;
            entry.ServerObj = serverObj;
            entry.BaseSignature = baseSig;
            entry.Children = children;
            entry.MaxSeq = seq > 0L ? seq : 0L;
            entry.Order = ++mNextOrder;
            mActive[serverHandle] = entry;
            mMirroredHandles[serverHandle] = localHandle;
        }

        internal AudioUpdateDecision PlanArrayUpdate(long seq, uint serverHandle, string children, out uint localHandle)
        {
            ActiveSound entry;
            if (!mActive.TryGetValue(serverHandle, out entry) || entry.Kind != 'a' || entry.LocalHandle == 0u)
            {
                localHandle = 0u;
                return AudioUpdateDecision.NotTracked;
            }

            localHandle = entry.LocalHandle;
            bool sameChildren = string.Equals(entry.Children, children, StringComparison.Ordinal);
            if ((seq == 0L && (entry.MaxSeq > 0L || sameChildren))
                || (seq > 0L && seq <= entry.MaxSeq && sameChildren))
            {
                mDuplicateSuppressed++;
                return AudioUpdateDecision.SuppressDuplicate;
            }

            return AudioUpdateDecision.ApplyUpdate;
        }

        internal void NoteArrayUpdated(long seq, uint serverHandle, string children)
        {
            ActiveSound entry;
            if (!mActive.TryGetValue(serverHandle, out entry) || entry.Kind != 'a')
            {
                return;
            }

            entry.Children = children;
            if (seq > entry.MaxSeq)
            {
                entry.MaxSeq = seq;
            }

            entry.Order = ++mNextOrder;
            mActive[serverHandle] = entry;
        }

        internal bool TryGetActiveHandle(uint serverHandle, out uint localHandle)
        {
            ActiveSound entry;
            if (mActive.TryGetValue(serverHandle, out entry) && entry.LocalHandle != 0u)
            {
                localHandle = entry.LocalHandle;
                return true;
            }

            localHandle = 0u;
            return false;
        }

        internal bool HasPendingHandle(uint serverHandle)
        {
            if (serverHandle == 0u)
            {
                return false;
            }

            for (int i = 0; i < mPending.Count; i++)
            {
                if (mPending[i].ServerHandle == serverHandle)
                {
                    return true;
                }
            }

            return false;
        }

        // If the sound array start (a) for this handle is still waiting in mPending for a child object,
        // fold the incoming UpdateSoundArray (A) children directly into the pending start entry.
        internal bool TryFoldPendingArrayUpdate(string[] f)
        {
            if (f == null || f.Length < 6 || f[3] != "A")
            {
                return false;
            }

            uint serverHandle;
            if (!uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out serverHandle) || serverHandle == 0u)
            {
                return false;
            }

            for (int i = 0; i < mPending.Count; i++)
            {
                PendingEntry pending = mPending[i];
                if (pending.Op == 'a' && pending.ServerHandle == serverHandle && pending.Fields != null && pending.Fields.Length >= 7)
                {
                    string[] updatedFields = new string[pending.Fields.Length];
                    for (int fi = 0; fi < pending.Fields.Length; fi++)
                    {
                        updatedFields[fi] = pending.Fields[fi];
                    }

                    updatedFields[6] = f[5];
                    List<ulong> deps = new List<ulong>(8);
                    AudioSyncProtocol.CollectClientDependencies(updatedFields, 1, deps);

                    pending.Fields = updatedFields;
                    pending.Line = string.Join("|", updatedFields);
                    pending.RequiredObjects = deps.ToArray();
                    pending.DedupKey = "start|" + updatedFields[4] + "|a|" + updatedFields[2] + "|" + updatedFields[5] + "|" + updatedFields[6];
                    pending.HasUpdatedChildren = true;
                    mPending[i] = pending;
                    return true;
                }
            }

            return false;
        }

        internal void BufferPending(string line, string[] f, ulong[] requiredObjects)
        {
            if (f == null || f.Length < 4 || string.IsNullOrEmpty(f[3]))
            {
                return;
            }

            ulong serverObj;
            ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out serverObj);
            char op = f[3][0];
            uint serverHandle = ParseHandleForOp(op, f);

            string dedupKey = null;
            string replaceKey = null;
            if (op == 'o' || op == 'w' || op == 'a' || op == 't')
            {
                char kind;
                ulong sObj;
                uint sHandle;
                string baseSig;
                string children;
                if (TryExtractStartIdentity(f, out kind, out sObj, out sHandle, out baseSig, out children))
                {
                    dedupKey = "start|" + sHandle.ToString(CultureInfo.InvariantCulture) + "|" + baseSig + "|" + (children ?? string.Empty);
                    replaceKey = "start|" + sHandle.ToString(CultureInfo.InvariantCulture);
                }
            }
            else if (op == 'A' && serverHandle != 0u && f.Length > 5)
            {
                replaceKey = "A|" + serverHandle.ToString(CultureInfo.InvariantCulture);
                if (ParseSeq(f) == 0L)
                {
                    dedupKey = "A|" + serverHandle.ToString(CultureInfo.InvariantCulture) + "|" + f[5];
                }
            }
            else if (op == 'q' && serverHandle != 0u)
            {
                replaceKey = "q|" + serverHandle.ToString(CultureInfo.InvariantCulture);
            }
            else if (op == 's' && serverHandle != 0u && f.Length > 5)
            {
                replaceKey = "s|" + serverHandle.ToString(CultureInfo.InvariantCulture) + "|" + f[5];
            }
            else if (op == 'u' && serverObj != 0uL)
            {
                replaceKey = "u|" + serverObj.ToString(CultureInfo.InvariantCulture);
            }

            PendingEntry next;
            next.Line = line != null ? line : string.Join("|", f);
            next.Fields = CloneFields(f);
            next.ServerObj = serverObj;
            next.Op = op;
            next.ServerHandle = serverHandle;
            next.RequiredObjects = requiredObjects != null ? requiredObjects : new ulong[0];
            next.ReplaceKey = replaceKey;
            next.DedupKey = dedupKey;
            next.HasUpdatedChildren = false;

            if (dedupKey != null)
            {
                for (int i = 0; i < mPending.Count; i++)
                {
                    if (string.Equals(mPending[i].DedupKey, dedupKey, StringComparison.Ordinal))
                    {
                        mDuplicateSuppressed++;
                        return;
                    }
                }
            }

            if (replaceKey != null)
            {
                for (int i = 0; i < mPending.Count; i++)
                {
                    if (string.Equals(mPending[i].ReplaceKey, replaceKey, StringComparison.Ordinal))
                    {
                        if (op == 'a' && mPending[i].HasUpdatedChildren && ParseSeq(f) == 0L)
                        {
                            mDuplicateSuppressed++;
                            return;
                        }

                        mPending[i] = next;
                        return;
                    }
                }
            }

            if (mPending.Count >= PendingCapacity)
            {
                mPending.RemoveAt(0);
                mDroppedOverflowCount++;
            }

            mPending.Add(next);
            mDeferredCount++;
        }

        internal bool HasReady(AudioObjectCheck isMapped)
        {
            if (isMapped == null || mPending.Count == 0)
            {
                return false;
            }

            Dictionary<uint, bool> blockedHandles = new Dictionary<uint, bool>();
            for (int i = 0; i < mPending.Count; i++)
            {
                PendingEntry entry = mPending[i];
                if (IsEntryReady(entry, isMapped, blockedHandles))
                {
                    return true;
                }

                if (entry.ServerHandle != 0u)
                {
                    blockedHandles[entry.ServerHandle] = true;
                }
            }

            return false;
        }

        internal List<string> TakeReady(AudioObjectCheck isMapped)
        {
            List<string> ready = new List<string>();
            if (isMapped == null || mPending.Count == 0)
            {
                return ready;
            }

            List<PendingEntry> remaining = new List<PendingEntry>();
            Dictionary<uint, bool> blockedHandles = new Dictionary<uint, bool>();
            for (int i = 0; i < mPending.Count; i++)
            {
                PendingEntry entry = mPending[i];
                if (IsEntryReady(entry, isMapped, blockedHandles))
                {
                    ready.Add(entry.Line);
                }
                else
                {
                    if (entry.ServerHandle != 0u)
                    {
                        blockedHandles[entry.ServerHandle] = true;
                    }

                    remaining.Add(entry);
                }
            }

            mPending.Clear();
            mPending.AddRange(remaining);
            return ready;
        }

        internal void CancelPendingForHandle(uint serverHandle)
        {
            if (serverHandle == 0u || mPending.Count == 0)
            {
                return;
            }

            for (int i = mPending.Count - 1; i >= 0; i--)
            {
                if (mPending[i].ServerHandle == serverHandle)
                {
                    mPending.RemoveAt(i);
                }
            }
        }

        internal void CancelPendingObjectSounds(ulong serverObj)
        {
            if (serverObj == 0uL || mPending.Count == 0)
            {
                return;
            }

            for (int i = mPending.Count - 1; i >= 0; i--)
            {
                PendingEntry entry = mPending[i];
                if (entry.ServerObj != serverObj)
                {
                    continue;
                }

                if (entry.Op == 'o' || entry.Op == 'w' || entry.Op == 'z' || entry.Op == 'u'
                    || entry.Op == 'p' || entry.Op == 'g' || entry.Op == 'P' || entry.Op == 'G')
                {
                    mPending.RemoveAt(i);
                }
                else if (entry.Op == 's' && !IsArrayHandleKnown(entry.ServerHandle))
                {
                    mPending.RemoveAt(i);
                }
            }
        }

        internal bool TakeForStop(uint serverHandle, out uint localHandle, out char kind, out ulong serverObj)
        {
            CancelPendingForHandle(serverHandle);
            ActiveSound entry;
            if (mActive.TryGetValue(serverHandle, out entry))
            {
                mActive.Remove(serverHandle);
                mMirroredHandles.Remove(serverHandle);
                localHandle = entry.LocalHandle;
                kind = entry.Kind;
                serverObj = entry.ServerObj;
                return localHandle != 0u;
            }

            localHandle = 0u;
            kind = '\0';
            serverObj = 0uL;
            return false;
        }

        internal void TakeForStopAllObject(ulong serverObj, List<uint> outLocalHandles, List<char> outKinds)
        {
            CancelPendingObjectSounds(serverObj);
            if (serverObj == 0uL || mActive.Count == 0)
            {
                return;
            }

            List<uint> remove = new List<uint>();
            foreach (KeyValuePair<uint, ActiveSound> pair in mActive)
            {
                if (pair.Value.ServerObj == serverObj && (pair.Value.Kind == 'o' || pair.Value.Kind == 'w'))
                {
                    remove.Add(pair.Key);
                    if (outLocalHandles != null && outKinds != null && pair.Value.LocalHandle != 0u)
                    {
                        outLocalHandles.Add(pair.Value.LocalHandle);
                        outKinds.Add(pair.Value.Kind);
                    }
                }
            }

            for (int i = 0; i < remove.Count; i++)
            {
                mActive.Remove(remove[i]);
                mMirroredHandles.Remove(remove[i]);
            }
        }

        // Server destroyed object serverObj (Od): retire/stop its active object sounds and drop object-scoped pending lines.
        // Pending sound arrays (a/A) remain until UpdateSoundArray removes the child or StopSoundArray (y) arrives.
        internal void DropObject(ulong serverObj, List<uint> outLocalHandles, List<char> outKinds)
        {
            TakeForStopAllObject(serverObj, outLocalHandles, outKinds);
            if (serverObj == 0uL || mPending.Count == 0)
            {
                return;
            }

            for (int i = mPending.Count - 1; i >= 0; i--)
            {
                PendingEntry entry = mPending[i];
                if ((entry.Op == 'p' || entry.Op == 'g') && ContainsId(entry.RequiredObjects, serverObj))
                {
                    mPending.RemoveAt(i);
                }
            }
        }

        internal List<string> PendingLinesSnapshot()
        {
            List<string> lines = new List<string>(mPending.Count);
            for (int i = 0; i < mPending.Count; i++)
            {
                lines.Add(mPending[i].Line);
            }

            return lines;
        }

        internal void TakeAllForReset(List<uint> outLocalHandles, List<char> outKinds, List<ulong> outServerObjs)
        {
            if (outLocalHandles != null && outKinds != null && outServerObjs != null)
            {
                foreach (KeyValuePair<uint, ActiveSound> pair in mActive)
                {
                    if (pair.Value.LocalHandle != 0u)
                    {
                        outLocalHandles.Add(pair.Value.LocalHandle);
                        outKinds.Add(pair.Value.Kind);
                        outServerObjs.Add(pair.Value.ServerObj);
                    }
                }
            }

            mActive.Clear();
            mMirroredHandles.Clear();
            mPending.Clear();
        }

        private bool IsArrayHandleKnown(uint serverHandle)
        {
            ActiveSound active;
            if (mActive.TryGetValue(serverHandle, out active) && active.Kind == 'a')
            {
                return true;
            }

            for (int i = 0; i < mPending.Count; i++)
            {
                PendingEntry entry = mPending[i];
                if (entry.ServerHandle == serverHandle && (entry.Op == 'a' || entry.Op == 'A'))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsEntryReady(PendingEntry entry, AudioObjectCheck isMapped, Dictionary<uint, bool> blockedHandles)
        {
            if (entry.ServerHandle != 0u && blockedHandles.ContainsKey(entry.ServerHandle))
            {
                return false;
            }

            for (int i = 0; i < entry.RequiredObjects.Length; i++)
            {
                ulong id = entry.RequiredObjects[i];
                if (id == 0uL || !isMapped(id))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ContainsId(ulong[] ids, ulong target)
        {
            for (int i = 0; ids != null && i < ids.Length; i++)
            {
                if (ids[i] == target)
                {
                    return true;
                }
            }

            return false;
        }

        private static uint ParseHandleForOp(char op, string[] f)
        {
            if (f.Length < 5)
            {
                return 0u;
            }

            if (op == 'o' || op == 'w' || op == 'a' || op == 'A' || op == 't' || op == 'q' || op == 's' || op == 'x' || op == 'y')
            {
                uint h;
                if (uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out h))
                {
                    return h;
                }
            }

            return 0u;
        }

        private static string[] CloneFields(string[] f)
        {
            string[] copy = new string[f.Length];
            for (int i = 0; i < f.Length; i++)
            {
                copy[i] = f[i];
            }

            return copy;
        }

        private static bool TryExtractStartIdentity(
            string[] f,
            out char kind,
            out ulong serverObj,
            out uint serverHandle,
            out string baseSignature,
            out string children)
        {
            kind = '\0';
            serverObj = 0uL;
            serverHandle = 0u;
            baseSignature = null;
            children = null;

            if (f == null || f.Length < 5 || f[1] != "Au" || string.IsNullOrEmpty(f[3]))
            {
                return false;
            }

            if (!ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out serverObj)
                || !uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out serverHandle)
                || serverHandle == 0u)
            {
                return false;
            }

            string op = f[3];
            if (op == "o" && serverObj != 0uL && f.Length >= 7)
            {
                kind = 'o';
                baseSignature = "o|" + f[2] + "|" + f[5] + "|" + f[6];
                return true;
            }

            if (op == "w" && serverObj != 0uL && f.Length >= 7)
            {
                kind = 'w';
                baseSignature = "w|" + f[2] + "|" + f[5] + "|" + f[6];
                return true;
            }

            if (op == "t" && serverObj == 0uL && f.Length >= 9)
            {
                kind = 't';
                baseSignature = "t|" + f[5] + "|" + f[6] + "|" + f[7] + "|" + f[8];
                return true;
            }

            if (op == "a" && serverObj != 0uL && f.Length >= 7)
            {
                kind = 'a';
                baseSignature = "a|" + f[2] + "|" + f[5];
                children = f[6];
                return true;
            }

            return false;
        }
    }
}
