using System;
using System.Collections.Generic;
using System.Globalization;
#if !CARD55_PURE && !NETCOREAPP
using Sims3.SimIFace;
#endif

namespace SimsOnlineServerHost
{
    // PURE C#2 scoping rules for BoundaryState.Lines (linked into DedicatedServer.Tests).
    internal static class BoundarySnapshotScope
    {
        internal static bool ShouldIncludeRememberedKind(
            string kind,
            ulong obj,
            Dictionary<ulong, bool> targets,
            bool includeGlobalAndProps,
            bool isPropValid,
            bool vehicleConcerns,
            bool audioChildConcerns)
        {
            if (targets == null)
            {
                return true;
            }

            if (includeGlobalAndProps && (kind == "Wl" || kind == "En"))
            {
                return true;
            }

            if (targets.ContainsKey(obj) || vehicleConcerns || audioChildConcerns)
            {
                return true;
            }

            return includeGlobalAndProps && isPropValid;
        }

        internal static bool IsTargetEffectLine(string line, Dictionary<ulong, bool> targets)
        {
            if (targets == null)
            {
                return true;
            }

            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            int first = line.IndexOf('|');
            int second = first < 0 ? -1 : line.IndexOf('|', first + 1);
            if (first <= 0 || second <= first + 1)
            {
                return false;
            }

            ulong parent;
            return ulong.TryParse(line.Substring(first + 1, second - first - 1), NumberStyles.None, CultureInfo.InvariantCulture, out parent)
                && targets.ContainsKey(parent);
        }
    }

    // PURE C#2 bounded key/order state store for BoundaryState (linked into DedicatedServer.Tests).
    internal sealed class BoundaryStateStore
    {
        internal const int DefaultCapacity = 16384;

        private readonly int mCapacity;
        private readonly LinkedList<KeyValuePair<string, string>> mOrder = new LinkedList<KeyValuePair<string, string>>();
        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, string>>> mByKey =
            new Dictionary<string, LinkedListNode<KeyValuePair<string, string>>>();
        private readonly Dictionary<string, string> mLastLine = new Dictionary<string, string>();
        internal long Remembered;
        internal long Repeats;
        internal long Swept;

        internal BoundaryStateStore() : this(DefaultCapacity)
        {
        }

        internal BoundaryStateStore(int capacity)
        {
            mCapacity = capacity > 0 ? capacity : DefaultCapacity;
        }

        internal int Count
        {
            get { return mOrder.Count; }
        }

        internal bool Repeat(string line, bool canSkip)
        {
            int a = line.IndexOf('|');
            int b = a < 0 ? -1 : line.IndexOf('|', a + 1);
            if (b < 0)
            {
                return false;
            }

            string obj = line.Substring(a + 1, b - a - 1);
            string last;
            if (canSkip && mLastLine.TryGetValue(obj, out last) && string.Equals(last, line, StringComparison.Ordinal))
            {
                Repeats++;
                return true;
            }

            if (mLastLine.Count >= mCapacity * 4)
            {
                mLastLine.Clear();
            }

            mLastLine[obj] = line;
            return false;
        }

        internal void Remember(string line, int keyFields)
        {
            Remember(line, keyFields, false);
        }

        internal void Remember(string line, int keyFields, bool updateInPlace)
        {
            RememberKey(KeyOf(line, keyFields), line, updateInPlace, null);
        }

        internal void RememberKey(string key, string line, bool updateInPlace, Predicate<ulong> isValidObject)
        {
            LinkedListNode<KeyValuePair<string, string>> node;
            if (mByKey.TryGetValue(key, out node) && node != null)
            {
                if (updateInPlace)
                {
                    node.Value = new KeyValuePair<string, string>(key, line);
                    Remembered++;
                    return;
                }

                mOrder.Remove(node);
            }

            if (mOrder.Count >= mCapacity && SweepDead(isValidObject) < mCapacity / 8)
            {
                while (mOrder.Count >= mCapacity - mCapacity / 8)
                {
                    LinkedListNode<KeyValuePair<string, string>> first = mOrder.First;
                    if (first == null)
                    {
                        break;
                    }

                    mByKey.Remove(first.Value.Key);
                    mOrder.RemoveFirst();
                }
            }

            mByKey[key] = mOrder.AddLast(new KeyValuePair<string, string>(key, line));
            Remembered++;
        }

        internal int SweepDead(Predicate<ulong> isValidObject)
        {
            Dictionary<string, bool> alive = new Dictionary<string, bool>();
            List<LinkedListNode<KeyValuePair<string, string>>> gone = new List<LinkedListNode<KeyValuePair<string, string>>>();
            for (LinkedListNode<KeyValuePair<string, string>> node = mOrder.First; node != null; node = node.Next)
            {
                string key = node.Value.Key;
                if (key.StartsWith("En|0|", StringComparison.Ordinal))
                {
                    continue;
                }

                int a = key.IndexOf('|');
                int b = a < 0 ? -1 : key.IndexOf('|', a + 1);
                string obj = b < 0 ? (a < 0 ? string.Empty : key.Substring(a + 1)) : key.Substring(a + 1, b - a - 1);
                bool valid;
                if (!alive.TryGetValue(obj, out valid))
                {
                    ulong id;
                    valid = ulong.TryParse(obj, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                        && (isValidObject == null || isValidObject(id));
                    alive[obj] = valid;
                }

                if (!valid)
                {
                    gone.Add(node);
                }
            }

            for (int i = 0; i < gone.Count; i++)
            {
                string key = gone[i].Value.Key;
                mByKey.Remove(key);
                mOrder.Remove(gone[i]);
                string[] parts = key.Split('|');
                if (parts.Length > 1)
                {
                    mLastLine.Remove(parts[1]);
                }
            }

            Swept += gone.Count;
            return gone.Count;
        }

        internal void ForgetKey(string key)
        {
            LinkedListNode<KeyValuePair<string, string>> node;
            if (mByKey.TryGetValue(key, out node) && node != null)
            {
                mByKey.Remove(key);
                mOrder.Remove(node);
            }
        }

        internal void Forget(string prefix)
        {
            if (mOrder.Count == 0)
            {
                return;
            }

            List<LinkedListNode<KeyValuePair<string, string>>> gone = new List<LinkedListNode<KeyValuePair<string, string>>>();
            for (LinkedListNode<KeyValuePair<string, string>> node = mOrder.First; node != null; node = node.Next)
            {
                if (node.Value.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    gone.Add(node);
                }
            }

            for (int i = 0; i < gone.Count; i++)
            {
                mByKey.Remove(gone[i].Value.Key);
                mOrder.Remove(gone[i]);
            }
        }

        internal void ForgetObject(ulong id)
        {
            mLastLine.Remove(id.ToString(CultureInfo.InvariantCulture));
            if (mOrder.Count == 0)
            {
                return;
            }

            string mark = "|" + id.ToString(CultureInfo.InvariantCulture) + "|";
            List<LinkedListNode<KeyValuePair<string, string>>> gone = new List<LinkedListNode<KeyValuePair<string, string>>>();
            for (LinkedListNode<KeyValuePair<string, string>> node = mOrder.First; node != null; node = node.Next)
            {
                string key = node.Value.Key + "|";
                int first = key.IndexOf('|');
                if (first >= 0 && key.IndexOf(mark, first, StringComparison.Ordinal) == first)
                {
                    gone.Add(node);
                }
            }

            for (int i = 0; i < gone.Count; i++)
            {
                mByKey.Remove(gone[i].Value.Key);
                mOrder.Remove(gone[i]);
            }
        }

        internal bool TryGetLine(string key, out string line)
        {
            LinkedListNode<KeyValuePair<string, string>> node;
            if (mByKey.TryGetValue(key, out node) && node != null)
            {
                line = node.Value.Value;
                return true;
            }

            line = string.Empty;
            return false;
        }

        internal List<string> OrderedLines()
        {
            List<string> lines = new List<string>(mOrder.Count);
            for (LinkedListNode<KeyValuePair<string, string>> node = mOrder.First; node != null; node = node.Next)
            {
                lines.Add(node.Value.Value);
            }
            return lines;
        }

        internal static string KeyOf(string line, int keyFields)
        {
            int at = -1;
            for (int i = 0; i < keyFields; i++)
            {
                at = line.IndexOf('|', at + 1);
                if (at < 0)
                {
                    return line;
                }
            }

            return line.Substring(0, at);
        }
    }

#if !CARD55_PURE && !NETCOREAPP
    // Late join for the engine boundaries (docs/architecture-deep-dive/boundary-seams.md). The stream carries changes; a client that
    // joins later never saw them (a prop's hidden flags or model, a meter's bone position, a looping sound, a walk under
    // way, a balloon on screen). Each recorder also keeps the latest line per state key here, in the order of last
    // change, and the late-join snapshot pages them out (SACS_RECORDER snapshot lists the pseudo driver Handle first;
    // snapshot-driver Handle pages these lines, kept to the snapshot's Sims and the props of interest). Inventory lines
    // come from a separate bounded current-state cache, scoped through the owner-to-target watch map. Live effects come
    // whole from VfxRecorder. Bounded: when full, the entries of objects that no longer exist go first (the server
    // records the whole town, and its passing props would otherwise push out a Sim's long-lived state), then the oldest.
    // A transform is not the last script placement but where each joining Sim and prop is when the snapshot is taken:
    // walks, animation and slots move objects without a call. The recorders also ask Repeat here before sending, so a call that repeats the object's previous line (a flag
    // set every frame, a run of resets) is not sent at all.
    internal static class BoundaryState
    {
        internal const uint Handle = 0xFFFFFFF0u;
        private static readonly BoundaryStateStore sStore = new BoundaryStateStore();
        private static readonly Predicate<ulong> sIsValidObject = new Predicate<ulong>(IsValidObject);

        internal static long Remembered
        {
            get { return sStore.Remembered; }
        }

        internal static long Repeats
        {
            get { return sStore.Repeats; }
        }

        internal static long Swept
        {
            get { return sStore.Swept; }
        }

        // True when the line repeats the object's previous boundary line with nothing recorded for the object in between:
        // a state setter called again with the same value. It changes nothing, so the recorder does not send it. canSkip
        // false only notes the line: an action (a clip played again, a transition restarted) or a transform (an animation
        // or a walk may have moved the object since).
        internal static bool Repeat(string line, bool canSkip)
        {
            try
            {
                return sStore.Repeat(line, canSkip);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
                return false;
            }
        }

        // Key: the line's first keyFields fields (kind|object|...), so a later change of the same state replaces it.
        internal static void Remember(string line, int keyFields)
        {
            Remember(line, keyFields, false);
        }

        internal static void Remember(string line, int keyFields, bool updateInPlace)
        {
            try
            {
                Remember(BoundaryStateStore.KeyOf(line, keyFields), line, updateInPlace);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        internal static void Remember(string key, string line, bool updateInPlace)
        {
            try
            {
                sStore.RememberKey(key, line, updateInPlace, sIsValidObject);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        internal static void ForgetKey(string key)
        {
            sStore.ForgetKey(key);
        }

        // Forget every key that starts with the prefix ("Au|obj|", "An|obj|q|").
        internal static void Forget(string prefix)
        {
            sStore.Forget(prefix);
        }

        // An object that no longer exists: all its state.
        internal static void ForgetObject(ulong id)
        {
            AudioRecorder.ForgetObjectHandles(id);
            sStore.ForgetObject(id);
        }

        // The snapshot's state lines ("0|" + line): first where each target and prop of interest is now (one transform,
        // not in a slot), then the remembered state of those objects, oldest change first. Live effects (VfxRecorder)
        // follow.
        internal static List<string> Lines(Dictionary<ulong, bool> targets)
        {
            return Lines(targets, true);
        }

        internal static List<string> Lines(Dictionary<ulong, bool> targets, bool includeGlobalAndProps)
        {
            List<string> lines = new List<string>();
            if (targets != null)
            {
                if (includeGlobalAndProps)
                {
                    // A joining copy starts from no animation of its own, as the server's Sim did: its save's machines (a Sim
                    // reading in the armchair the save left it in) are not the server's. A replayed StopAllAnimation clears
                    // them; the client restores only its standing and facial idles, and the history below plays onto that.
                    foreach (ulong id in targets.Keys)
                    {
                        lines.Add("0|Z|" + id.ToString(CultureInfo.InvariantCulture));
                    }
                }

                foreach (ulong id in targets.Keys)
                {
                    AddTransform(id, lines);
                }

                // each target in no conversation now says so (the ConversationState absence line), so a joining
                // copy drops one its save loaded that the server's Sim no longer holds: a conversation that ended while
                // its Sims were out of scope, or before any pass published it, left no end line to send.
                // The publisher's own read and rule mean a Sim it cannot read is never said to be absent here either.
                List<ConversationState> active = new List<ConversationState>();
                Dictionary<ulong, bool> unreadable = new Dictionary<ulong, bool>();
                ServerHostMain.ReadTargetConversations(targets.Keys, active, unreadable);
                List<string> absent = ConversationState.AbsenceLines(targets.Keys,
                    ConversationState.Talking(active, unreadable.Keys), null);
                for (int i = 0; i < absent.Count; i++)
                {
                    lines.Add("0|" + absent[i]);
                }
            }

            if (includeGlobalAndProps)
            {
                foreach (ulong id in SacsRecorder.Props.Keys)
                {
                    if (targets == null || !targets.ContainsKey(id))
                    {
                        AddTransform(id, lines);
                    }
                }
            }

            Dictionary<ulong, bool> announcedObjects = new Dictionary<ulong, bool>();
            Dictionary<ulong, bool> placedVehicles = new Dictionary<ulong, bool>();
            List<string> ordered = sStore.OrderedLines();
            for (int i = 0; i < ordered.Count; i++)
            {
                string line = ordered[i];
                if (line.StartsWith("Ob|", StringComparison.Ordinal))
                {
                    continue;
                }

                int first = line.IndexOf('|');
                int second = first < 0 ? -1 : line.IndexOf('|', first + 1);
                if (first <= 0 || second <= first + 1)
                {
                    continue;
                }

                string kind = line.Substring(0, first);
                ulong obj;
                if (!ulong.TryParse(line.Substring(first + 1, second - first - 1), NumberStyles.None, CultureInfo.InvariantCulture, out obj))
                {
                    continue;
                }

                string[] auFields = kind == "Au" ? line.Split('|') : null;
                bool isPropValid = includeGlobalAndProps && SacsRecorder.Props.ContainsKey(obj) && IsValidObject(obj);
                bool vehicleConcerns = kind == "Vs" && VehicleRecorder.Concerns(obj, targets);
                bool audioChild = auFields != null && AudioSyncProtocol.AnyChildIn(auFields, 0, targets, includeGlobalAndProps ? SacsRecorder.Props : null);
                bool relevant = BoundarySnapshotScope.ShouldIncludeRememberedKind(
                    kind, obj, targets, includeGlobalAndProps, isPropValid, vehicleConcerns, audioChild);
                if (!relevant)
                {
                    continue;
                }

                ulong vehicle = obj;
                if (kind == "Vh")
                {
                    int third = line.IndexOf('|', second + 1);
                    string vehField = third < 0 ? line.Substring(second + 1) : line.Substring(second + 1, third - second - 1);
                    ulong.TryParse(vehField, NumberStyles.None, CultureInfo.InvariantCulture, out vehicle);
                }

                if ((kind == "Vh" || kind == "Vs") && vehicle != 0uL)
                {
                    SacsRecorder.DescribeSnapshotObject(vehicle, lines, announcedObjects);
                    if (!placedVehicles.ContainsKey(vehicle))
                    {
                        // Where the vehicle is now (Ob SetTransform:m, read from the engine), once, before its riders.
                        placedVehicles[vehicle] = true;
                        AddTransform(vehicle, lines);
                    }
                }

                if (kind == "Hd")
                {
                    string[] hdFields = line.Split('|');
                    for (int h = 2; h < hdFields.Length; h++)
                    {
                        ulong heldId;
                        if (ulong.TryParse(hdFields[h], NumberStyles.None, CultureInfo.InvariantCulture, out heldId) && heldId != 0uL)
                        {
                            SacsRecorder.DescribeSnapshotObject(heldId, lines, announcedObjects);
                        }
                    }
                }

                if (auFields != null)
                {
                    SacsRecorder.AnnounceSnapshotAudio(auFields, 0, lines, announcedObjects);
                }

                lines.Add("0|" + line);
            }

            if (includeGlobalAndProps)
            {
                // Last-change order can put a nested owner before its parent. Replay the current inventory tree in
                // parent-first order, and never revive a cached smaller set after the owner's inventory overflowed.
                List<string> inventories = ServerHostMain.InventorySnapshotLines(targets);
                for (int i = 0; i < inventories.Count; i++)
                {
                    SacsRecorder.AnnounceInventoryObjects(inventories[i], lines, announcedObjects);
                    lines.Add("0|" + inventories[i]);
                }
            }

            List<string> effects = VfxRecorder.LiveLines(targets);
            for (int i = 0; i < effects.Count; i++)
            {
                if (includeGlobalAndProps || BoundarySnapshotScope.IsTargetEffectLine(effects[i], targets))
                {
                    lines.Add("0|" + effects[i]);
                }
            }

            return lines;
        }

        private static bool IsValidObject(ulong id)
        {
            try
            {
                return Objects.IsValid(new ObjectGuid(id));
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
                return false;
            }
        }

        private static void AddTransform(ulong id, List<string> lines)
        {
            string now = CurrentTransform(id);
            if (now != null)
            {
                lines.Add("0|" + now);
            }
        }

        // Ob|object|SetTransform:m|... read from the engine now; null when the object is gone or a Sim holds it (its slot
        // lines and the Sim's animation place it). An object in a slot of furniture is included: the clips that use it move
        // it within its slot without a call (a dining chair pulled out by a sit stayed pulled out on the server, while a
        // client that joined later had it pushed in from its save, so the next sit and the props near the Sim differed,
        // 2026-10-15), and a transform set on a slotted object becomes its offset in the parent's frame, still attached
        // (apply-state-mirror.md, native-slot-attach.md).
        internal static string CurrentTransform(ulong id)
        {
            try
            {
                ObjectGuid guid = new ObjectGuid(id);
                ObjectGuid parent = Objects.IsValid(guid) ? Slots.GetParentId(guid) : ObjectGuid.InvalidObjectGuid;
                if (!Objects.IsValid(guid) || (parent.IsValid && parent.ObjectFromId<Sims3.Gameplay.Actors.Sim>() != null))
                {
                    return null;
                }

                Matrix44 m = Objects.GetTransform(guid);
                return "Ob|" + id.ToString(CultureInfo.InvariantCulture) + "|SetTransform:m|" + V4(m.right) + "~" + V4(m.up) + "~" + V4(m.at) + "~" + V4(m.pos);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string V4(Vector4 v)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return v.x.ToString("R", c) + "~" + v.y.ToString("R", c) + "~" + v.z.ToString("R", c) + "~" + v.w.ToString("R", c);
        }

        internal static Dictionary<ulong, bool> LastTargets;
        private static List<string> sPagedLines;

        // Paged like a driver's history: from offset, within maxChars; next = -1 at the end.
        internal static List<string> Page(int offset, int maxChars, out int next)
        {
            if (offset <= 0 || sPagedLines == null)
            {
                sPagedLines = Lines(LastTargets);
            }

            List<string> all = sPagedLines;
            List<string> page = new List<string>();
            int chars = 0;
            int i = Math.Max(0, offset);
            for (; i < all.Count; i++)
            {
                if (page.Count > 0 && chars + all[i].Length + 1 > maxChars)
                {
                    break;
                }

                page.Add(all[i]);
                chars += all[i].Length + 1;
            }

            next = i < all.Count ? i : -1;
            if (next < 0)
            {
                sPagedLines = null;
            }

            return page;
        }

        internal static int Count
        {
            get { return sStore.Count; }
        }
    }
#endif
}
