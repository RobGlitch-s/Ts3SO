using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.InteractionsShared;
using Sims3.Gameplay.Objects;
using Sims3.Gameplay.Objects.Electronics;
using Sims3.Gameplay.Careers;
using Sims3.Gameplay.Skills;
using Sims3.Gameplay.EventSystem;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.ObjectComponents;
using Sims3.Gameplay.UI;
using Sims3.Gameplay.Objects.Seating;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.SimIFace.CustomContent;
using Sims3.Gameplay.Socializing;
using Sims3.UI.GameEntry;

namespace SimsOnlineServerHost
{
    public static partial class ServerHostMain
    {
        private static string BuildSimLifecycleReport()
        {
            SimLifecycleSample current = new SimLifecycleSample("current");
            RecordSimLifecycleSample(current);

            return "api=LotManager.Actors" +
                ";worldLoad=" + sWorldLoadSample.Encode() +
                ";loadingScreenDisposed=" + sLoadingScreenDisposedSample.Encode() +
                ";firstSnapshotRequest=" + sFirstSnapshotRequestSample.Encode() +
                ";current=" + current.Encode();
        }

        private static void RecordFirstSnapshotRequestSample(int snapshotSims)
        {
            if (sFirstSnapshotRequestSample.Seen)
            {
                return;
            }

            RecordSimLifecycleSample(sFirstSnapshotRequestSample, snapshotSims);
        }

        private static void RecordSimLifecycleSample(SimLifecycleSample sample)
        {
            RecordSimLifecycleSample(sample, CountSnapshotSims());
        }

        private static void RecordSimLifecycleSample(SimLifecycleSample sample, int snapshotSims)
        {
            sample.Seen = true;
            sample.Tick = SafeTick();
            sample.Actors = SafeActorCount();
            sample.VisibleActors = SafeVisibleActorCount();
            sample.SnapshotSims = snapshotSims;
        }

        private static int SafeActorCount()
        {
            try
            {
                return CountSimList(LotManager.Actors);
            }
            catch
            {
                return -1;
            }
        }

        private static int SafeVisibleActorCount()
        {
            try
            {
                return CountSimList(Sim.VisibleActors);
            }
            catch
            {
                return -1;
            }
        }

        private static int CountSimList(IList<Sim> sims)
        {
            if (sims == null)
            {
                return -1;
            }

            int count = 0;
            foreach (Sim sim in sims)
            {
                if (sim != null)
                {
                    count++;
                }
            }

            return count;
        }

        private static int CountSnapshotSims()
        {
            IList<Sim> actors = LotManager.Actors;
            if (actors == null)
            {
                return -1;
            }

            int count = 0;
            foreach (Sim sim in actors)
            {
                if (sim == null)
                {
                    continue;
                }

                try
                {
                    EncodeSimSnapshot(sim);
                    count++;
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            return count;
        }

        private static string[] SnapshotSims(long sinceTick, long currentTick)
        {
            // P3.3: update each Sim's change tracker first (so subsequent calls see the latest
            // state), then filter out entities unchanged since sinceTick when sinceTick >= 0.
            List<string> items = new List<string>();
            foreach (Sim sim in LotManager.Actors)
            {
                if (sim == null)
                {
                    continue;
                }

                try
                {
                    long changedTick = UpdateSimTracker(sim, currentTick);
                    if (sinceTick >= 0L && changedTick <= sinceTick)
                    {
                        continue;
                    }

                    items.Add(EncodeSimSnapshot(sim));
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            return items.ToArray();
        }

        private static string[] SnapshotObjects(long sinceTick, long currentTick)
        {
            List<string> items = new List<string>();
            List<GameObject> objects = SnapshotObjectSet(sinceTick, currentTick);
            for (int i = 0; i < objects.Count; i++)
            {
                try
                {
                    items.Add(EncodeObjectSnapshot(objects[i]));
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            return items.ToArray();
        }

        // The objects a snapshot carries: all of them for a full one, those that moved or changed lot since sinceTick
        // for a delta. One walk of the world's objects per snapshot (the binary encoder walked them twice, to count and
        // to write). With snapshot.scan-per-update above 0 a delta does not walk the world at all: a task checks that
        // many objects each simulator update, in turn, and the delta reads what it noticed. The walk asks the engine
        // for every object's position and lot, about 10,000 objects in a town, inside one frame of the server's game;
        // the state cadence asks for a delta every 2 s (two-lots-travel 2026-11-15: one 90 to 180 ms frame each 2 s).
        private static int SnapshotScanPerUpdate { get { return (int)Tunables.Get("snapshot.scan-per-update", 0.0); } }
        private const int ObjectChangesKept = 16384;
        private static GameObject[] sScanObjects;
        private static int sScanAt;
        private static bool sScanScheduled;
        private static DateTime sScanCycleDone = DateTime.MinValue;
        private static DateTime sScanLastAsked = DateTime.MinValue;
        // (object id, the tick after the one it was noticed in), oldest first; ticks before sScanFloorTick were dropped.
        private static readonly List<KeyValuePair<ulong, long>> sObjectChanges = new List<KeyValuePair<ulong, long>>();
        private static long sScanFloorTick = long.MaxValue;
        private static long sScanCycles, sScanDeltas, sScanWalks, sScanNoticed;

        private static List<GameObject> SnapshotObjectSet(long sinceTick, long currentTick)
        {
            SpanEnter(FrameLedger.Snapshot); // piece 7: the snapshot's walk of the world's objects
            try
            {
                return SnapshotObjectSetBody(sinceTick, currentTick);
            }
            finally
            {
                SpanLeave();
            }
        }

        private static List<GameObject> SnapshotObjectSetBody(long sinceTick, long currentTick)
        {
            List<GameObject> found = new List<GameObject>();
            int perUpdate = SnapshotScanPerUpdate;
            if (sinceTick >= 0L && perUpdate > 0)
            {
                sScanLastAsked = DateTime.UtcNow;
                if (!sScanScheduled)
                {
                    sScanScheduled = true;
                    Simulator.AddObject(new ObjectScanTask());
                }

                // Usable once the scan has been round the world recently and still holds everything since sinceTick.
                if (DateTime.UtcNow - sScanCycleDone < TimeSpan.FromSeconds(5) && sScanFloorTick <= sinceTick)
                {
                    sScanDeltas++;
                    Dictionary<ulong, bool> seen = new Dictionary<ulong, bool>();
                    for (int i = sObjectChanges.Count - 1; i >= 0 && sObjectChanges[i].Value > sinceTick; i--)
                    {
                        ulong id = sObjectChanges[i].Key;
                        if (seen.ContainsKey(id))
                        {
                            continue;
                        }

                        seen[id] = true;
                        GameObject changed = new ObjectGuid(id).ObjectFromId<GameObject>();
                        if (changed != null && !(changed is Sim))
                        {
                            found.Add(changed);
                        }
                    }

                    return found;
                }
            }

            sScanWalks++;
            GameObject[] objects = Sims3.Gameplay.Queries.GetObjects<GameObject>();
            if (objects == null)
            {
                return found;
            }

            for (int i = 0; i < objects.Length; i++)
            {
                GameObject obj = objects[i];
                if (obj == null || obj is Sim)
                {
                    continue;
                }

                try
                {
                    long changedTick = UpdateObjectTracker(obj, currentTick);
                    if (sinceTick >= 0L && changedTick <= sinceTick)
                    {
                        continue;
                    }

                    found.Add(obj);
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            if (perUpdate > 0 && sScanFloorTick > currentTick)
            {
                sScanFloorTick = currentTick; // this walk saw everything up to now: the scan carries on from here
            }

            return found;
        }

        // One simulator update of the scan; false ends it (turned off, or no delta asked for in a while).
        private static bool ObjectScanStep()
        {
            int perUpdate = SnapshotScanPerUpdate;
            if (perUpdate <= 0 || DateTime.UtcNow - sScanLastAsked > TimeSpan.FromSeconds(30))
            {
                sScanObjects = null;
                sScanCycleDone = DateTime.MinValue;
                sScanFloorTick = long.MaxValue;
                sObjectChanges.Clear();
                return false;
            }

            if (sScanObjects == null || sScanAt >= sScanObjects.Length)
            {
                if (sScanObjects != null)
                {
                    sScanCycleDone = DateTime.UtcNow;
                    sScanCycles++;
                }

                sScanObjects = Sims3.Gameplay.Queries.GetObjects<GameObject>();
                sScanAt = 0;
                if (sScanObjects == null)
                {
                    return true;
                }
            }

            long tick = SafeTick();
            int end = Math.Min(sScanAt + perUpdate, sScanObjects.Length);
            for (; sScanAt < end; sScanAt++)
            {
                GameObject obj = sScanObjects[sScanAt];
                if (obj == null || obj is Sim || obj.HasBeenDestroyed)
                {
                    continue;
                }

                try
                {
                    if (UpdateObjectTracker(obj, tick) == tick)
                    {
                        // Filed one tick later: a delta cut in this same tick before the scan got here must not lose it.
                        sObjectChanges.Add(new KeyValuePair<ulong, long>(obj.ObjectId.Value, tick + 1));
                        sScanNoticed++;
                    }
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            if (sObjectChanges.Count > ObjectChangesKept)
            {
                int drop = sObjectChanges.Count - ObjectChangesKept / 2;
                sScanFloorTick = sObjectChanges[drop - 1].Value;
                sObjectChanges.RemoveRange(0, drop);
            }

            return true;
        }

        internal static string ObjectScanReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "per_update:" + SnapshotScanPerUpdate.ToString(c) + "/cycles:" + sScanCycles.ToString(c) + "/deltas:" + sScanDeltas.ToString(c)
                + "/walks:" + sScanWalks.ToString(c) + "/noticed:" + sScanNoticed.ToString(c) + "/kept:" + sObjectChanges.Count.ToString(c);
        }

        private sealed class ObjectScanTask : Sims3.SimIFace.Task
        {
            public override void Simulate()
            {
                bool keep;
                SpanEnter(FrameLedger.Snapshot);
                try
                {
                    keep = ObjectScanStep();
                }
                catch (Exception)
                {
                    keep = false;
                    sScanObjects = null;
                    sScanCycleDone = DateTime.MinValue;
                }
                finally
                {
                    SpanLeave();
                }

                if (!keep)
                {
                    sScanScheduled = false;
                    Simulator.DestroyObject(ObjectId);
                }
            }
        }

        private static string EncodeSimSnapshot(Sim sim)
        {
            Vector3 position = sim.Position;
            ulong householdId = 0uL;
            Household household = sim.Household;
            if (household != null)
            {
                householdId = household.HouseholdId;
            }

            string currentInteractionId = "-";
            ulong interactionId = CurrentInteractionId(sim);
            if (interactionId != 0uL)
            {
                currentInteractionId = interactionId.ToString(CultureInfo.InvariantCulture);
            }

            string currentInteractionKey = "-";
            string interactionKey = CurrentInteractionKey(sim);
            if (interactionKey != null && interactionKey.Length > 0)
            {
                currentInteractionKey = BridgeCodec.EncodeText(interactionKey);
            }

            string lotId = "-";
            Lot simLot = sim.LotCurrent;
            if (simLot != null)
            {
                lotId = simLot.LotId.ToString(CultureInfo.InvariantCulture);
            }

            string queueCount = "-";
            if (sim.InteractionQueue != null)
            {
                queueCount = sim.InteractionQueue.Count.ToString(CultureInfo.InvariantCulture);
            }

            return WireSimObjectId(sim).ToString(CultureInfo.InvariantCulture) + ":" +
                BridgeCodec.EncodeText(SafeString(sim.FullName)) + ":" +
                householdId.ToString(CultureInfo.InvariantCulture) + ":" +
                Float(position.x) + ":" +
                Float(position.y) + ":" +
                Float(position.z) + ":" +
                currentInteractionId + ":" +
                currentInteractionKey + ":-:" +
                lotId + ":" +
                queueCount + ":" +
                (sim.SimDescription != null ? sim.SimDescription.SimDescriptionId.ToString(CultureInfo.InvariantCulture) : "-");
        }

        private static string EncodeObjectSnapshot(GameObject obj)
        {
            Vector3 position = obj.Position;
            string lotId = "-";
            Lot lot = obj.LotCurrent;
            if (lot != null)
            {
                lotId = lot.LotId.ToString(CultureInfo.InvariantCulture);
            }

            return obj.ObjectId.Value.ToString(CultureInfo.InvariantCulture) + ":" +
                BridgeCodec.EncodeText(obj.GetType().FullName) + ":" +
                Float(position.x) + ":" +
                Float(position.y) + ":" +
                Float(position.z) + ":" +
                lotId;
        }

        private static long UpdateSimTracker(Sim sim, long currentTick)
        {
            ulong id = sim.ObjectId.Value;
            Vector3 pos = sim.Position;
            ulong interactionId = CurrentInteractionId(sim);
            SimChangeTracker tracker;
            if (sSimTrackers.TryGetValue(id, out tracker))
            {
                if (!VectorEquals(tracker.LastPosition, pos) || tracker.LastInteractionId != interactionId)
                {
                    tracker.LastPosition = pos;
                    tracker.LastInteractionId = interactionId;
                    tracker.LastChangedTick = currentTick;
                }
            }
            else
            {
                tracker = new SimChangeTracker();
                tracker.LastPosition = pos;
                tracker.LastInteractionId = interactionId;
                tracker.LastChangedTick = currentTick;
                sSimTrackers[id] = tracker;
            }

            return tracker.LastChangedTick;
        }

        private static long UpdateObjectTracker(GameObject obj, long currentTick)
        {
            ulong id = obj.ObjectId.Value;
            Vector3 pos = obj.Position;
            ulong lotId = 0uL;
            Lot lot = obj.LotCurrent;
            if (lot != null)
            {
                lotId = lot.LotId;
            }

            ObjectChangeTracker tracker;
            if (sObjectTrackers.TryGetValue(id, out tracker))
            {
                if (!VectorEquals(tracker.LastPosition, pos) || tracker.LastLotId != lotId)
                {
                    tracker.LastPosition = pos;
                    tracker.LastLotId = lotId;
                    tracker.LastChangedTick = currentTick;
                }
            }
            else
            {
                tracker = new ObjectChangeTracker();
                tracker.LastPosition = pos;
                tracker.LastLotId = lotId;
                tracker.LastChangedTick = currentTick;
                sObjectTrackers[id] = tracker;
            }

            return tracker.LastChangedTick;
        }

        private static bool VectorEquals(Vector3 a, Vector3 b)
        {
            return a.x == b.x && a.y == b.y && a.z == b.z;
        }

        private static void ClearChangeTrackers()
        {
            sSimTrackers.Clear();
            sObjectTrackers.Clear();
            sObjectChanges.Clear();
            sScanObjects = null;
            sScanCycleDone = DateTime.MinValue;
            sScanFloorTick = long.MaxValue;
        }

        private static void SendChunkedSnapshot(string correlationId, string line)
        {
            if (TrySendBulkSnapshot(correlationId, line))
            {
                return;
            }

            if (line.Length <= MaxChunkPayloadChars
                && Encoding.UTF8.GetByteCount(line) <= BridgeMemoryBuffer.BufferSize - BridgeMemoryBuffer.HeaderSize)
            {
                SendLine(line);
                return;
            }

            int count = (line.Length + MaxChunkPayloadChars - 1) / MaxChunkPayloadChars;
            string[] lines = new string[count];
            for (int i = 0; i < count; i++)
            {
                int start = i * MaxChunkPayloadChars;
                int length = Math.Min(MaxChunkPayloadChars, line.Length - start);
                lines[i] = BridgeCodec.SnapshotChunk(correlationId, i, count, line.Substring(start, length));
            }

            SendLines(lines);
        }

        private static bool TrySendBulkSnapshot(string correlationId, string line)
        {
            if (!BridgeMemoryBuffer.MultiSlotEnabled || line == null || line.Length <= 0)
            {
                return false;
            }

            // Multi-megabyte snapshots stay on SNAPSHOT_CHUNK until bulk encoding uses
            // sub-slot byte steps per pump tick (524 KiB GetBytes per tick still blocks ~25s on mono).
            if (line.Length > BridgeSharedRegionLayout.BulkSlotPayloadMax)
            {
                return false;
            }

            byte[] payload = Encoding.UTF8.GetBytes(line);
            if (payload.Length <= 0 || payload.Length > BridgeSharedRegionLayout.BulkSlotPayloadMax)
            {
                return false;
            }

            if (!BridgeBulkBuffer.HasWritableHostSlots(1))
            {
                return false;
            }

            int slotIndex;
            uint crc32;
            if (!BridgeBulkBuffer.TryPublishHostBulk(correlationId, payload, out slotIndex, out crc32))
            {
                return false;
            }

            SendLine(BridgeCodec.BulkRefSnapshot(correlationId, slotIndex, payload.Length, crc32));
            return true;
        }

        // Phase 2b: publish raw binary bytes (SNAPSHOT2) into bulk slots. Unlike
        // TrySendBulkSnapshot, the payload is already a byte[] — no Encoding.UTF8.GetBytes
        // call that blocks the mono pump for ~25s on a 2 MiB string. Stripes across up to 4
        // bulk slots when the payload exceeds a single slot (512 KiB).
        private static bool TrySendBulkBytes(string correlationId, byte[] payload)
        {
            if (!BridgeMemoryBuffer.MultiSlotEnabled || payload == null || payload.Length <= 0)
            {
                return false;
            }

            if (payload.Length <= BridgeSharedRegionLayout.BulkSlotPayloadMax)
            {
                if (!BridgeBulkBuffer.HasWritableHostSlots(1))
                {
                    return false;
                }

                int slotIndex;
                uint crc32;
                if (!BridgeBulkBuffer.TryPublishHostBulk(correlationId, payload, out slotIndex, out crc32))
                {
                    return false;
                }

                SendLine(BridgeCodec.BulkRefSnapshot(correlationId, slotIndex, payload.Length, crc32));
                return true;
            }

            // Stripe across multiple bulk slots. Publish all slices first, then SendLines once —
            // SendLine in a loop on the pump thread deadlocks outbound drain ( Phase 2a).
            int partCount = (payload.Length + BridgeSharedRegionLayout.BulkSlotPayloadMax - 1) / BridgeSharedRegionLayout.BulkSlotPayloadMax;
            if (partCount > BridgeSharedRegionLayout.BulkSlotCount)
            {
                return false;
            }

            if (!BridgeBulkBuffer.HasWritableHostSlots(partCount))
            {
                return false;
            }

            string[] refLines = new string[partCount];
            for (int partIndex = 0; partIndex < partCount; partIndex++)
            {
                int offset = partIndex * BridgeSharedRegionLayout.BulkSlotPayloadMax;
                int length = Math.Min(BridgeSharedRegionLayout.BulkSlotPayloadMax, payload.Length - offset);

                int slotIndex;
                uint crc32;
                if (!BridgeBulkBuffer.TryPublishHostBulkBytes(correlationId, payload, offset, length, out slotIndex, out crc32))
                {
                    return false;
                }

                refLines[partIndex] = BridgeCodec.BulkRefSnapshotPart(correlationId, slotIndex, partIndex, partCount, payload.Length, crc32);
            }

            SendLines(refLines);
            return true;
        }

        private static string Float(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string Vector(Vector3 value)
        {
            return Float(value.x) + "," + Float(value.y) + "," + Float(value.z);
        }

        private static float Distance(Vector3 left, Vector3 right)
        {
            float x = left.x - right.x;
            float y = left.y - right.y;
            float z = left.z - right.z;
            return (float)Math.Sqrt((double)((x * x) + (y * y) + (z * z)));
        }

        private static string SafeString(string value)
        {
            return value == null ? string.Empty : value;
        }

        private static Sim FindSim(ulong objectId)
        {
            // W2 Sim identity: an id the server aliased names a person, not this process's object.
            // Resolve it by description only; an unrelated local object may hold the same id.
            // Piece 5: a rebuilt copy's server id names the rebuilt Sim (its client-local description), ahead of the alias.
            ulong rebuiltDescriptionId;
            if (sRebuildOverride.Count > 0 && sRebuildOverride.TryGetValue(objectId, out rebuiltDescriptionId))
            {
                return FindSimByDescription(rebuiltDescriptionId);
            }

            ulong aliasDescriptionId;
            if (sSimAliases.Count > 0 && sSimAliases.TryGetValue(objectId, out aliasDescriptionId))
            {
                return FindSimByDescription(aliasDescriptionId);
            }

            // An id a non-Sim object owns is no Sim's: object ids are unique in the process, so the Actors scan below
            // cannot match it. Every prop line (H, Pl, T, B) resolves its object and parent through here (ReplayObject),
            // and a full state resend (every 10 s and after a join) is ~240 such lines, each a scan of every Sim in town
            // that ends in a miss: stairs-sit 2026-12-05 (motion 015023), client frames of 150-280 ms with drain.lines.H
            // 35-43 ms and drain.lines.Pl 33-41 ms at each resend.
            ObjectGuid guid = new ObjectGuid(objectId);
            GameObject owner = guid.ObjectFromId<GameObject>();
            if (owner != null && !(owner is Sim))
            {
                return null;
            }

            // M4 prep: prefer LotManager.Actors linear scan so any Sim that
            // appears in SnapshotSims is also resolvable here. ObjectGuid.
            // ObjectFromId<Sim>() only resolves Sims currently active on a
            // lot, which silently fails for snapshot-enumerated Sims that
            // are off the active lot (e.g. Bebe Hart in Sunset Valley). The
            // proxy lookup remains as a defensive fallback for any Sim
            // outside the LotManager.Actors enumeration.
            foreach (Sim candidate in LotManager.Actors)
            {
                if (candidate != null && candidate.ObjectId.Value == objectId)
                {
                    return candidate;
                }
            }

            return guid.ObjectFromId<Sim>();
        }

        // The interaction the autonomy watcher reports for a Sim: prefer the engine's current
        // interaction, then the queue head, then the running interaction. CurrentInteractionId /
        // CurrentInteractionKey both project from this single resolution so the id, key, and
        // route destination all describe the SAME instance in one poll tick.
        private static InteractionInstance CurrentInteractionInstance(Sim sim)
        {
            if (sim == null || sim.InteractionQueue == null)
            {
                return null;
            }

            InteractionInstance interaction = sim.CurrentInteraction;
            if (interaction == null)
            {
                interaction = sim.InteractionQueue.GetHeadInteraction();
            }

            if (interaction == null)
            {
                interaction = sim.InteractionQueue.RunningInteraction;
            }

            return interaction;
        }

        private static ulong CurrentInteractionId(Sim sim)
        {
            InteractionInstance interaction = CurrentInteractionInstance(sim);
            return interaction == null ? 0uL : interaction.Id;
        }

        private static string CurrentInteractionKey(Sim sim)
        {
            InteractionInstance interaction = CurrentInteractionInstance(sim);
            if (interaction == null || interaction.InteractionDefinition == null)
            {
                return string.Empty;
            }

            return interaction.InteractionDefinition.GetType().FullName;
        }

        // does the Sim's current interaction target a world object? Stationary autonomous
        // interactions with a target (cook at stove, read a book, eat a plate, sit on a chair) carry
        // the object id + its position on the emit so the client puppet can walk-to-target. Wrapped
        // so a getter throwing mid-simulation cannot kill the pump; on any failure it answers FALSE
        // (the safe direction -- a missed stationary emit only leaves a puppet positionally correct
        // via the snapshot stream, whereas a wrong emit floods the bridge with an unreplayable line).
        private static bool CurrentInteractionHasTarget(Sim sim)
        {
            if (sim == null)
            {
                return false;
            }

            try
            {
                InteractionInstance interaction = CurrentInteractionInstance(sim);
                return interaction != null && interaction.Target != null;
            }
            catch
            {
                return false;
            }
        }

        // build the InteractionQueued wire line for a watched Sim's newly-changed
        // autonomous interaction. ROUTING interactions (GoHome / VisitCommunityLot /
        // FollowerMeetUpAtPoint / LeaderGoHereWith, per RoutingInteractionFilter) carry their route
        // destination so the mirror client can replay them as a GoHere-to-destination and the Sim
        // WALKS instead of teleport-sliding on the position stream. follow-up:
        // NON-ROUTING interactions that target a world object (GetBook, VisitObject, cook at a
        // stove, sit on a chair) also carry the target id + its position so the client puppet
        // walk-to-target replays them (step B below). Only interactions with NO target object keep
        // the no-target 3-arg emit (the translator drops them -- nothing to replay; the snapshot
        // stream carries position).
        //
        // Fail-closed: a routing interaction whose GetTargetPosition() is not a finite, in-world
        // point (Vector3.Invalid = +Inf, Vector3.OutOfWorld = -20000, or the route not yet planned)
        // falls back to the no-target emit rather than fabricating a destination.
        private static string BuildInteractionQueuedLine(Sim sim, ulong simObjectId, ulong interactionId)
        {
            return BuildInteractionQueuedLineForInstance(simObjectId, CurrentInteractionInstance(sim));
        }

        private static string BuildInteractionQueuedLineForInstance(ulong simObjectId, InteractionInstance interaction)
        {
            string interactionKey = (interaction == null || interaction.InteractionDefinition == null)
                ? string.Empty
                : interaction.InteractionDefinition.GetType().FullName;
            ulong interactionId = interaction == null ? 0uL : interaction.Id;

            if (interaction != null && RoutingInteractionFilter.IsRoutingInteraction(interactionKey))
            {
                Vector3 destination = interaction.GetTargetPosition();
                if (IsFiniteInWorldPosition(destination))
                {
                    ulong targetId = 0uL;
                    if (interaction.Target != null)
                    {
                        targetId = interaction.Target.ObjectId.Value;
                    }

                    return BridgeCodec.EventInteractionQueued(
                        simObjectId,
                        interactionId,
                        interactionKey,
                        targetId.ToString(CultureInfo.InvariantCulture),
                        "1",
                        Float(destination.x),
                        Float(destination.y),
                        Float(destination.z));
                }
            }

            // follow-up: non-routing autonomous interactions (GetBook, VisitObject, …) often
            // carry a target object. Emit its world position when readable so the mirror client can
            // walk-to-target via the existing GoHere apply path; when only the target id is known,
            // emit hasPosition=0 so the client resolves GameObject.Position at apply time.
            if (interaction != null && interaction.Target != null)
            {
                ulong targetId = interaction.Target.ObjectId.Value;
                Vector3 destination = interaction.GetTargetPosition();
                if (!IsFiniteInWorldPosition(destination))
                {
                    destination = interaction.Target.Position;
                }
                if (IsFiniteInWorldPosition(destination))
                {
                    return BridgeCodec.EventInteractionQueued(
                        simObjectId,
                        interactionId,
                        interactionKey,
                        targetId.ToString(CultureInfo.InvariantCulture),
                        "1",
                        Float(destination.x),
                        Float(destination.y),
                        Float(destination.z));
                }
                if (targetId != 0uL)
                {
                    return BridgeCodec.EventInteractionQueued(
                        simObjectId,
                        interactionId,
                        interactionKey,
                        targetId.ToString(CultureInfo.InvariantCulture),
                        "0",
                        "0",
                        "0",
                        "0");
                }
            }

            return BridgeCodec.EventInteractionQueued(simObjectId, interactionId, interactionKey);
        }

        // reject the engine's no-destination sentinels (Vector3.Invalid = +Inf on every
        // axis; Vector3.OutOfWorld = -20000 on every axis) and any NaN, so a routing interaction
        // with no planned route falls back to the no-target emit instead of shipping a garbage
        // GoHere endpoint. The +/-100000 bound is well outside any real Sims 3 world extent.
        private static bool IsFiniteInWorldPosition(Vector3 position)
        {
            if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z))
            {
                return false;
            }

            if (float.IsInfinity(position.x) || float.IsInfinity(position.y) || float.IsInfinity(position.z))
            {
                return false;
            }

            if (position.x <= -100000f || position.y <= -100000f || position.z <= -100000f)
            {
                return false;
            }

            if (position.x >= 100000f || position.y >= 100000f || position.z >= 100000f)
            {
                return false;
            }

            return true;
        }

        private static bool IsInteractionUserDirected(InteractionInstance interaction)
        {
            if (interaction == null)
            {
                return false;
            }

            try
            {
                InteractionPriority priority = interaction.GetPriority();
                return priority.Level == InteractionPriorityLevel.UserDirected;
            }
            catch
            {
                return true;
            }
        }

        private static InteractionInstance TryGetTransitionInteraction(Sim sim)
        {
            if (sim == null || sim.InteractionQueue == null)
            {
                return null;
            }

            try
            {
                return sim.InteractionQueue.TransitionInteraction;
            }
            catch
            {
                return null;
            }
        }

        private static void SeedClaimedTransitionSitBaseline(Sim sim, ulong simObjectId)
        {
            InteractionInstance transition = TryGetTransitionInteraction(sim);
            if (transition != null
                && transition.InteractionDefinition != null
                && SitTransitionEmitFilter.IsSitTransitionReplay(transition.InteractionDefinition.GetType().FullName))
            {
                sClaimedTransitionSitLastEmittedIds[simObjectId] = transition.Id;
            }
            else
            {
                sClaimedTransitionSitLastEmittedIds[simObjectId] = 0uL;
            }
        }

        // seat binding: Sit often runs as TransitionInteraction while ReadBook is the queue
        // head, so CurrentInteractionId never changes to Sit and the client picks the wrong chair.
        private static InteractionInstance TryTakeAutonomousTransitionSit(Sim sim, ulong simObjectId)
        {
            InteractionInstance transition = TryGetTransitionInteraction(sim);
            if (transition == null || transition.InteractionDefinition == null)
            {
                return null;
            }

            string interactionKey = transition.InteractionDefinition.GetType().FullName;
            if (!SitTransitionEmitFilter.IsSitTransitionReplay(interactionKey))
            {
                return null;
            }

            if (IsInteractionUserDirected(transition))
            {
                return null;
            }

            if (transition.Target == null)
            {
                return null;
            }

            ulong sitId = transition.Id;
            ulong lastEmitted = 0uL;
            if (sClaimedTransitionSitLastEmittedIds.TryGetValue(simObjectId, out lastEmitted)
                && !SitTransitionEmitFilter.ShouldEmitTransitionSit(lastEmitted, sitId))
            {
                return null;
            }

            sClaimedTransitionSitLastEmittedIds[simObjectId] = sitId;
            return transition;
        }

        private static void TryEmitClaimedTransitionSit(Sim sim, ulong simObjectId)
        {
            InteractionInstance transition = TryTakeAutonomousTransitionSit(sim, simObjectId);
            if (transition == null)
            {
                return;
            }

            SendInteractionReplayQueuedEvent(sim, simObjectId, transition);
        }

        // legacy DISABLE_AUTONOMY watch emits InteractionQueued (not replay bundles) for
        // queue-head changes, but book-chain Sit still runs as TransitionInteraction. Mirror the
        // claimed-Sim transition emit here so GetBook+Sit+ReadBook batches complete on the client.
        private static void TryEmitAutonomyWatchTransitionSit(Sim sim, ulong simObjectId)
        {
            InteractionInstance transition = TryTakeAutonomousTransitionSit(sim, simObjectId);
            if (transition == null)
            {
                return;
            }

            SendLine(BuildInteractionQueuedLineForInstance(simObjectId, transition));
        }

        private static void PollAutonomyWatchQueues()
        {
            if (sAutonomyWatchLastInteractionIds.Count == 0)
            {
                return;
            }

            List<ulong> keys = new List<ulong>(sAutonomyWatchLastInteractionIds.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                ulong simObjectId = keys[i];
                Sim sim = FindSim(simObjectId);
                if (sim == null)
                {
                    sAutonomyWatchLastInteractionIds.Remove(simObjectId);
                    sClaimedTransitionSitLastEmittedIds.Remove(simObjectId);
                    continue;
                }

                TryEmitAutonomyWatchTransitionSit(sim, simObjectId);

                ulong interactionId = CurrentInteractionId(sim);
                ulong previousId = sAutonomyWatchLastInteractionIds[simObjectId];
                if (interactionId != 0uL && interactionId != previousId)
                {
                    sAutonomyWatchLastInteractionIds[simObjectId] = interactionId;
                    // routing interactions carry their destination (8-arg) so the mirror
                    // walks; everything else keeps the no-target 3-arg emit (translator drops it).
                    SendLine(BuildInteractionQueuedLine(sim, simObjectId, interactionId));
                }
            }
        }

        // (pure-puppet Phase 1): emit a CLAIMED Sim's AUTONOMOUS interaction changes to the
        // mirror client, decoupled from the legacy autonomy-disabled watch set. PollAutonomyWatchQueues
        // only covers sAutonomyWatchLastInteractionIds (the superseded DISABLE_AUTONOMY path); under
        // a claimed Sim is tracked in sCommandGate WITH free will, so the host never emitted its
        // host-run autonomous interactions and the client puppet diverged (converged by position,
        // ran a different interaction). This poll closes that gap so the puppet replays what the host runs.
        //
        // EMITS ONLY AUTONOMOUS interactions. A UserDirected interaction at the queue head is a player
        // command, which the authoritative session already broadcasts to clients as the echo --
        // emitting it here too would double-replay it on the client (a second AddNext past the
        // anti-recapture guard). The last-seen id is still advanced for a UserDirected head so the NEXT
        // autonomous interaction (after the command drains) is detected as a change and emitted.
        //
        // Routing interactions carry their destination (BuildInteractionQueuedLine, 8-arg) so the client
        // replays them as a GoHere and the puppet WALKS; a stationary autonomous interaction with a
        // target object carries the target id + position ( step B) so the puppet
        // walk-to-targets it. A stationary interaction with no target emits the no-target 3-arg line
        // (the translator drops it -- routing/target-first scope, animation deferred for the no-target
        // registry slice).
        private static void PollClaimedSimInteractionEmit()
        {
            if (sCommandGate.TrackedCount == 0)
            {
                if (sClaimedInteractionLastIds.Count > 0)
                {
                    sClaimedInteractionLastIds.Clear();
                }
                if (sClaimedTransitionSitLastEmittedIds.Count > 0)
                {
                    sClaimedTransitionSitLastEmittedIds.Clear();
                }
                return;
            }

            List<ulong> keys = sCommandGate.TrackedSims();

            // Prune last-seen entries for Sims no longer claimed (released / left) so the dict cannot
            // grow unbounded and a re-claim re-seeds cleanly.
            if (sClaimedInteractionLastIds.Count > 0)
            {
                List<ulong> stale = null;
                foreach (ulong tracked in sClaimedInteractionLastIds.Keys)
                {
                    if (!keys.Contains(tracked))
                    {
                        if (stale == null)
                        {
                            stale = new List<ulong>();
                        }
                        stale.Add(tracked);
                    }
                }
                if (stale != null)
                {
                    for (int s = 0; s < stale.Count; s++)
                    {
                        sClaimedInteractionLastIds.Remove(stale[s]);
                        sClaimedTransitionSitLastEmittedIds.Remove(stale[s]);
                    }
                }
            }

            for (int i = 0; i < keys.Count; i++)
            {
                ulong simObjectId = keys[i];

                // Disjoint-by-design from the legacy autonomy-watch set, but guard defensively so a Sim
                // that is somehow in both is never emitted twice in one tick.
                if (sAutonomyWatchLastInteractionIds.ContainsKey(simObjectId))
                {
                    continue;
                }

                Sim sim = FindSim(simObjectId);
                if (sim == null)
                {
                    // Transient resolution miss (off-lot / mid-load) is NOT proof of non-existence
                    // (interactions.md Bebe Hart class). Keep the last-seen entry; the authoritative
                    // removal is the controller's UNGATE_AUTONOMY on release/leave/disconnect.
                    continue;
                }

                ulong interactionId = CurrentInteractionId(sim);

                bool seeded = sClaimedInteractionLastIds.ContainsKey(simObjectId);
                if (!seeded)
                {
                    // First sight after claim: seed the baseline WITHOUT emitting, mirroring the
                    // PollAutonomyWatchQueues / HandleDisableAutonomy seed-then-emit-on-change discipline.
                    sClaimedInteractionLastIds[simObjectId] = interactionId;
                    SeedClaimedTransitionSitBaseline(sim, simObjectId);
                    continue;
                }

                TryEmitClaimedTransitionSit(sim, simObjectId);

                ulong previousId = sClaimedInteractionLastIds[simObjectId];
                if (interactionId == 0uL || interactionId == previousId)
                {
                    continue;
                }

                // The interaction changed -- always advance the baseline so it is not re-detected.
                sClaimedInteractionLastIds[simObjectId] = interactionId;

                // Skip player-directed orders: the authoritative session emits those ( echo);
                // re-emitting here would double-replay on the client. Only host-chosen AUTONOMOUS
                // interactions need this decoupled emit.
                if (IsCurrentInteractionUserDirected(sim))
                {
                    continue;
                }

                SendInteractionReplayQueuedEvent(sim, simObjectId, CurrentInteractionInstance(sim));
            }
        }

        // (pure-puppet Phase 2): emit an UNCLAIMED tier-1 townie's AUTONOMOUS ROUTING
        // interaction to the mirror so the puppet WALKS the route instead of teleport-sliding on the
        // position stream. This is the THIRD, disjoint host emit:
        //   * PollAutonomyWatchQueues       -> legacy DISABLE_AUTONOMY watch set
        //   * PollClaimedSimInteractionEmit -> CLAIMED Sims ( command gate)
        //   * PollUnclaimedRoutingEmit      -> UNCLAIMED Sims on a tier-1 (claimed) lot   <-- this
        // Neither of the first two covers an unclaimed townie, so its host-run routes were never
        // mirrored -- the Phase 2 autonomous-townie case ( was only unit-proven). Scope +
        // routing-only gating keep this off the single-frame bridge floor: only Sims on a lot
        // some player can see, only routing interactions (which carry a replayable destination).
        // UnclaimedRoutingEmitFilter.ShouldEmit owns the pure membership decision; this method owns the
        // engine side effects.
        //
        // SAFE vs the autonomy churn area: the client already SUPPRESSES a mirrored (unclaimed) townie's
        // local AI on first snapshot sight (MirrorEngine.OnMirroredSnapshotSims), so a replayed host
        // route does NOT fight a local-AI route. The controller re-filters per client
        // (MirroringInterestScope.ShouldMirrorInteractionQueued, keyed on the same claimed-lot set), so a
        // client with no claim on this lot still never receives it -- the host scope here only spares the
        // bridge, it is not the authority on per-client visibility.
        private static void PollUnclaimedRoutingEmit()
        {
            // No claims -> no interest lots -> nothing to emit (mirror is in full-world bootstrap anyway).
            // Clear stale last-emitted records so a fresh claim re-seeds cleanly.
            if (sCommandGate.TrackedCount == 0)
            {
                if (sUnclaimedRoutingLastEmittedIds.Count > 0)
                {
                    sUnclaimedRoutingLastEmittedIds.Clear();
                }
                return;
            }

            // Pass 1: the tier-1 interest-lot set = lots that currently host a CLAIMED Sim. Resolved in a
            // single LotManager.Actors scan (no per-claim FindSim re-scan).
            List<ulong> interestLots = new List<ulong>();
            foreach (Sim candidate in LotManager.Actors)
            {
                if (candidate == null)
                {
                    continue;
                }
                if (!sCommandGate.IsTracked(candidate.ObjectId.Value))
                {
                    continue;
                }
                Lot claimedLot = candidate.LotCurrent;
                if (claimedLot != null)
                {
                    ulong claimedLotId = claimedLot.LotId;
                    if (claimedLotId != 0uL && !interestLots.Contains(claimedLotId))
                    {
                        interestLots.Add(claimedLotId);
                    }
                }
            }

            // No resolvable claimed lot this tick (claimed Sims mid-load / off-lot): emit nothing, but do
            // NOT clear the dedupe records -- a transient resolution miss is not proof of anything.
            if (interestLots.Count == 0)
            {
                return;
            }

            // Pass 2: emit each eligible unclaimed townie's newly-seen autonomous routing interaction.
            foreach (Sim sim in LotManager.Actors)
            {
                if (sim == null)
                {
                    continue;
                }

                ulong simObjectId = sim.ObjectId.Value;
                bool isClaimed = sCommandGate.IsTracked(simObjectId);
                bool isLegacyWatched = sAutonomyWatchLastInteractionIds.ContainsKey(simObjectId);

                // A Sim now covered by another emit must not also carry a stale unclaimed record.
                if (isClaimed || isLegacyWatched)
                {
                    if (sUnclaimedRoutingLastEmittedIds.ContainsKey(simObjectId))
                    {
                        sUnclaimedRoutingLastEmittedIds.Remove(simObjectId);
                    }
                    continue;
                }

                bool onInterestLot = false;
                Lot simLot = sim.LotCurrent;
                if (simLot != null)
                {
                    ulong simLotId = simLot.LotId;
                    onInterestLot = simLotId != 0uL && interestLots.Contains(simLotId);
                }

                string interactionKey = CurrentInteractionKey(sim);
                bool isRouting = RoutingInteractionFilter.IsRoutingInteraction(interactionKey);
                bool hasTargetObject = CurrentInteractionHasTarget(sim);

                if (!UnclaimedRoutingEmitFilter.ShouldEmit(onInterestLot, isClaimed, isLegacyWatched, isRouting, hasTargetObject))
                {
                    continue;
                }

                // Emit once per distinct interaction id (dedupe-by-emitted-id): the FIRST sight of
                // a townie's new interaction id IS the event, unlike the claimed poll's seed-then-change
                // (an unclaimed Sim is only watched WHILE acting on an interest lot, so seeding would
                // miss its current activity).
                ulong interactionId = CurrentInteractionId(sim);
                if (interactionId == 0uL)
                {
                    continue;
                }

                ulong lastEmitted;
                if (sUnclaimedRoutingLastEmittedIds.TryGetValue(simObjectId, out lastEmitted)
                    && lastEmitted == interactionId)
                {
                    continue;
                }

                // Defensive: never replay a UserDirected head through the autonomous path. An unclaimed
                // Sim should not have one, but the engine queues UserDirected interactions the player
                // never clicked; a directed order is the session echo's job, not this emit.
                if (IsCurrentInteractionUserDirected(sim))
                {
                    continue;
                }

                sUnclaimedRoutingLastEmittedIds[simObjectId] = interactionId;
                SendLine(BuildInteractionQueuedLine(sim, simObjectId, interactionId));
            }
        }

        // is the Sim's CURRENT interaction a player-directed (UserDirected) one? Keeps the
        // claimed-Sim autonomous emit (PollClaimedSimInteractionEmit) from double-emitting directed
        // orders that the authoritative session already echoes. Wrapped so a getter throwing
        // mid-simulation cannot kill the pump; on any failure it answers TRUE (suppress the emit) -- the
        // safe direction, since a missed autonomous emit only delays a puppet animation whereas a
        // wrongly-emitted directed order double-replays.
        private static bool IsCurrentInteractionUserDirected(Sim sim)
        {
            if (sim == null)
            {
                return false;
            }

            InteractionInstance instance = CurrentInteractionInstance(sim);
            if (instance == null)
            {
                return false;
            }

            try
            {
                InteractionPriority priority = instance.GetPriority();
                return priority.Level == InteractionPriorityLevel.UserDirected;
            }
            catch
            {
                return true;
            }
        }

        // command-lifecycle autonomy gate poll. For each registered (claimed) Sim, read
        // whether a player command (any UserDirected interaction) is currently in its queue and let
        // the pure gate decide the transition: first command in -> IncrementAutonomyDisabled; last
        // command out -> DecrementAutonomyDisabled. The engine itself preempts the running
        // autonomous action by HigherPriorityNext priority when the UserDirected GoHere is AddNext'd
        // (HandleQueueInteraction) — the gate never cancels interactions, so the orphaned-
        // SocializingPosture bug is not re-triggered. Mirrors PollAutonomyWatchQueues' structure.
        private static void PollCommandLifecycleGates()
        {
            if (sCommandGate.TrackedCount == 0)
            {
                return;
            }

            List<ulong> keys = sCommandGate.TrackedSims();
            for (int i = 0; i < keys.Count; i++)
            {
                ulong simObjectId = keys[i];
                Sim sim = FindSim(simObjectId);
                if (sim == null)
                {
                    // MUST keep an engaged gate tracked through a transient FindSim miss: a Sim that
                    // momentarily fails resolution (off-lot, mid-load) is NOT proof of non-existence
                    // (interactions.md — Bebe Hart class), and dropping it while engaged would leak
                    // the outstanding IncrementAutonomyDisabled. The authoritative removal is the
                    // controller's UNGATE_AUTONOMY on release/leave/disconnect, which decrements
                    // cleanly. If the Sim is genuinely gone the controller will clear it.
                    continue;
                }

                bool determinate;
                bool userDirectedPresent = HasUserDirectedInteraction(sim, out determinate);
                if (!determinate)
                {
                    // The queue could not be read cleanly this tick (engine mutated it mid-scan).
                    // Skip the observation entirely — an indeterminate read must NOT drive a gate
                    // transition (a false "absent" while engaged would spuriously resume autonomy
                    // mid-command). The next pump tick re-reads.
                    continue;
                }

                GateAction action = sCommandGate.Observe(simObjectId, userDirectedPresent);
                ApplyGateAction(sim, action);
            }
        }

        // apply a gate transition to the engine's per-Sim autonomy ref-count. Disable
        // increments unconditionally (the gate's engaged bit, not the engine count, tracks balance).
        // Enable is guarded by IsAnyAutonomyEnabled so a foreign decrement (a reset, or any
        // other system that already restored autonomy) can never drive the shared ref-count negative
        // — the same guard HandleEnableAutonomy's reset path uses.
        private static void ApplyGateAction(Sim sim, GateAction action)
        {
            if (sim == null || sim.Autonomy == null)
            {
                return;
            }

            if (action == GateAction.Disable)
            {
                sim.Autonomy.IncrementAutonomyDisabled();
            }
            else if (action == GateAction.Enable)
            {
                if (!AutonomyRestrictions.IsAnyAutonomyEnabled(sim))
                {
                    sim.Autonomy.DecrementAutonomyDisabled();
                }
            }
        }

        // does this Sim have ANY UserDirected interaction in its queue right now? The gate
        // decision is boolean (a player command is present or it is not), not an integer depth.
        // Iterate InteractionList ONLY: on this engine RunningInteraction is the head of
        // InteractionList, so adding it (or TransitionInteraction) into a count would double-count
        // and the queue would appear non-empty after the command finished — autonomy would never
        // resume. This mirrors the proven UserDirected scan in OnActiveActorQueueChanged. Every
        // accessor is wrapped so a getter throwing mid-simulation cannot kill the pump.
        //
        // determinate=false means the queue could not be read cleanly (the engine mutated it
        // mid-iteration). The caller MUST then skip the gate observation: an indeterminate read
        // returned as a false "absent" would spuriously disengage a gate mid-command.
        private static bool HasUserDirectedInteraction(Sim sim, out bool determinate)
        {
            determinate = true;

            if (sim == null)
            {
                return false;
            }

            InteractionQueue queue = sim.InteractionQueue;
            if (queue == null)
            {
                return false;
            }

            try
            {
                foreach (InteractionInstance inst in queue.InteractionList)
                {
                    if (inst == null)
                    {
                        continue;
                    }

                    try
                    {
                        InteractionPriority priority = inst.GetPriority();
                        if (priority.Level == InteractionPriorityLevel.UserDirected)
                        {
                            return true;
                        }
                    }
                    catch (Exception)
                    {
                        // A single interaction's priority getter threw — skip it, keep scanning.
                    }
                }
            }
            catch (Exception)
            {
                // The engine mutated InteractionList mid-iteration. Report indeterminate so the
                // caller leaves the gate state untouched this tick; the next pump tick re-reads.
                determinate = false;
                return false;
            }

            return false;
        }

        private static void PollSpeedWatchdog()
        {
            if (sRemoteDialogsOpen > 0)
            {
                return; // a remote dialog's pause is not the player's speed choice
            }

            if (sSuppressSpeedCapture)
            {
                return;
            }

            if (sBridgeProbeTicks < sSpeedCaptureCooldownUntilTick)
            {
                return;
            }

            // (No longer skipped while position applies are pending: on clients that queue holds positions of Sims the
            // client doesn't have, so it was never empty and no speed click was ever forwarded, cold-test-077.)
            Sims3.SimIFace.Gameflow.GameSpeed liveSpeed = Sims3.Gameplay.Gameflow.CurrentGameSpeed;
            string liveWire = SpeedEnumToWire(liveSpeed);
            if (liveWire == sCurrentSpeed)
            {
                sSpeedCaptureCandidateWire = string.Empty;
                sSpeedCaptureStablePolls = 0;
                return;
            }

            // Debounce: require two consecutive polls (~500ms) before acting. Filters
            // one-tick Pause glitches from window focus / alt-tab during dev sessions.
            if (liveWire != sSpeedCaptureCandidateWire)
            {
                sSpeedCaptureCandidateWire = liveWire;
                sSpeedCaptureStablePolls = 1;
                return;
            }

            sSpeedCaptureStablePolls++;
            if (sSpeedCaptureStablePolls < 2)
            {
                return;
            }

            sSpeedCaptureCandidateWire = string.Empty;
            sSpeedCaptureStablePolls = 0;

            if (sCurrentRole == "client")
            {
                // While the server fast-forwards (Skip, everyone asleep there), this client's own game may drop Skip:
                // its copies of the Sims aren't asleep. That is not the player's choice; don't send it back (it would
                // end the server's fast-forward). A pause is always the player's.
                if (sCurrentSpeed == "Skip" && liveWire != "Pause")
                {
                    return;
                }

                // Client-role: forward the UI-initiated speed change to the server.
                sSuppressSpeedCapture = true;
                try
                {
                    Sims3.Gameplay.Gameflow.SetGameSpeed(
                        ParseSpeed(sCurrentSpeed),
                        Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
                }
                finally
                {
                    sSuppressSpeedCapture = false;
                }

                SendLine(BridgeCodec.EventSpeedIntentCaptured(liveWire));
                ShowToast("Speed sent to server: " + liveWire);
            }
            else
            {
                // Server-role: the server's own game changed speed: its speed buttons, or the game fast-forwarding while
                // every Sim sleeps. The server is the authority, so this is the new speed for everyone: keep it and tell
                // the controller, which broadcasts it to the clients. (It used to be reverted within a poll.)
                sCurrentSpeed = liveWire;
                sSpeedCaptureCooldownUntilTick = sBridgeProbeTicks + SpeedCaptureCooldownTicks;
                SendLine(BridgeCodec.EventSpeedIntentCaptured(liveWire));
            }
        }

        private static string SpeedEnumToWire(Sims3.SimIFace.Gameflow.GameSpeed speed)
        {
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Pause)
            {
                return "Pause";
            }
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Normal)
            {
                return "Normal";
            }
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Double)
            {
                return "Double";
            }
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Triple)
            {
                return "Triple";
            }
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Skip)
            {
                return "Skip";
            }
            return "Normal";
        }

        private static void EnqueuePendingPositionApply(ulong simObjectId, Vector3 target)
        {
            if (sPendingPositionApplies == null)
            {
                sPendingPositionApplies = new Dictionary<ulong, PendingPositionApply>();
            }

            if (!sPendingPositionApplies.ContainsKey(simObjectId) &&
                sPendingPositionApplies.Count >= PendingPositionApplyMaxEntries)
            {
                return;
            }

            PendingPositionApply pending = new PendingPositionApply();
            pending.Target = target;
            pending.EnqueuedAtBridgeTick = sBridgeProbeTicks;
            sPendingPositionApplies[simObjectId] = pending;
        }

        private static void PollClientPendingPositionApplies()
        {
            if (sCurrentRole != "client" || sPendingPositionApplies == null || sPendingPositionApplies.Count == 0)
            {
                return;
            }

            List<ulong> resolved = new List<ulong>();
            List<ulong> expired = new List<ulong>();

            foreach (KeyValuePair<ulong, PendingPositionApply> entry in sPendingPositionApplies)
            {
                int age = sBridgeProbeTicks - entry.Value.EnqueuedAtBridgeTick;
                if (entry.Value.Guarded)
                {
                    ulong description;
                    sSimAliases.TryGetValue(entry.Key, out description);
                    SimsOnline.Handlers.SnapshotAutonomyBatch.PendingAction action =
                        SimsOnline.Handlers.SnapshotAutonomyBatch.PendingBaseline(age,
                            PresentationSession.Current.BindingCurrent(entry.Key, entry.Value.Generation, entry.Value.Binding),
                            IsAuthorityOwned(entry.Key), entry.Value.Description, description);
                    if (action == SimsOnline.Handlers.SnapshotAutonomyBatch.PendingAction.Discard)
                        expired.Add(entry.Key);
                    else if (action == SimsOnline.Handlers.SnapshotAutonomyBatch.PendingAction.Apply
                        && ApplyGuardedPosition(entry.Key, entry.Value.Target)) resolved.Add(entry.Key);
                    continue;
                }
                if (age > PendingPositionApplyMaxTicks)
                {
                    expired.Add(entry.Key);
                    continue;
                }
                Sim sim = FindSim(entry.Key);
                if (sim != null)
                {
                    sim.SetPosition(entry.Value.Target);
                    resolved.Add(entry.Key);
                }
            }

            for (int i = 0; i < resolved.Count; i++)
            {
                sPendingPositionApplies.Remove(resolved[i]);
            }

            for (int i = 0; i < expired.Count; i++)
            {
                sPendingPositionApplies.Remove(expired[i]);
            }
        }

        private static void PollClientInputInterception()
        {
            if (sCurrentRole != "client")
            {
                return;
            }

            Sim activeActor = Sim.ActiveActor;
            if (sTrackedActiveActor != activeActor)
            {
                if (sTrackedActiveActor != null && sTrackedActiveActor.InteractionQueue != null)
                {
                    sTrackedActiveActor.InteractionQueue.QueueChanged -= new Sims3.Gameplay.ActorSystems.InteractionQueue.QueueChangedCallback(OnActiveActorQueueChanged);
                }

                sTrackedActiveActor = activeActor;

                if (sTrackedActiveActor != null && sTrackedActiveActor.InteractionQueue != null)
                {
                    sTrackedActiveActor.InteractionQueue.QueueChanged += new Sims3.Gameplay.ActorSystems.InteractionQueue.QueueChangedCallback(OnActiveActorQueueChanged);
                    sClientQueueKnownInteractions = new List<InteractionInstance>(sTrackedActiveActor.InteractionQueue.InteractionList);
                }
            }
        }

        private static void OnActiveActorQueueChanged()
        {
            if (sIsProcessingQueueChange || sTrackedActiveActor == null || sTrackedActiveActor.InteractionQueue == null)
            {
                return;
            }

            sIsProcessingQueueChange = true;
            try
            {
                List<InteractionInstance> currentQueue = new List<InteractionInstance>(sTrackedActiveActor.InteractionQueue.InteractionList);
                foreach (InteractionInstance inst in currentQueue)
                {
                    if (inst != null && !sClientQueueKnownInteractions.Contains(inst))
                    {
                        InteractionPriority priority = inst.GetPriority();
                        if (priority.Level == InteractionPriorityLevel.UserDirected)
                        {
                            // UserDirected priority alone does NOT mean "the player clicked
                            // it." The engine pushes many interactions onto a directed Sim's queue at
                            // UserDirected priority (ReactionInteraction via Sim.PlayReaction, plus
                            // ~260 other CreateInstance call sites: BuffExhausted.PassOut,
                            // BeGivenSimoleons, WatchRobotDance, ...). Forwarding any of those as a
                            // captured intent makes the server reject it ("Unsupported interaction
                            // key"), which trips UT-1's wedge assertion. Forward ONLY interactions the
                            // server accepts as player commands -- the exact GoHere allowlist the
                            // server applies at HandleQueueInteraction (:863) / HandleApplyInteraction-
                            // Queue (:2476). This is the same string the forward keys on, so client
                            // and server agree and new reaction-like types fail closed.
                            string interactionKey = inst.InteractionDefinition != null ? inst.InteractionDefinition.GetType().FullName : string.Empty;
                            if (ClientCaptureFilter.ShouldForwardCapturedInteraction(interactionKey))
                            {
                                InterceptClientInteraction(sTrackedActiveActor, inst);
                            }
                            else
                            {
                                // Leave the engine interaction in the queue (do NOT remove it -- it is
                                // the Sim's own reaction/behavior) and emit a benign, log-visible drop
                                // diagnostic. NOT an ERROR line: it must not match logq.WEDGE_PATTERNS.
                                SendLine(BridgeCodec.EventCaptureFilterDropped(sTrackedActiveActor.ObjectId.Value, interactionKey));
                            }
                        }
                    }
                }
                sClientQueueKnownInteractions = currentQueue;
            }
            catch (Exception ex)
            {
                SendLine(BridgeCodec.Error("00000000000000000000000000000000", "QueueChanged hook error: " + ex.Message));
            }
            finally
            {
                sIsProcessingQueueChange = false;
            }
        }

        private static void InterceptClientInteraction(Sim actor, InteractionInstance inst)
        {
            sTrackedActiveActor.InteractionQueue.RemoveInteractionByRef(inst);

            ulong actorId = actor.ObjectId.Value;
            ulong targetId = inst.Target != null ? inst.Target.ObjectId.Value : 0uL;
            string interactionKey = inst.InteractionDefinition != null ? inst.InteractionDefinition.GetType().FullName : string.Empty;

            Vector3 targetPos = inst.Target != null ? inst.Target.Position : Vector3.Zero;
            bool hasPosition = false;

            try
            {
                System.Reflection.FieldInfo hitField = inst.GetType().GetField("Hit");
                if (hitField != null)
                {
                    object hitVal = hitField.GetValue(inst);
                    if (hitVal != null)
                    {
                        System.Reflection.FieldInfo pointField = hitVal.GetType().GetField("mPoint");
                        if (pointField != null)
                        {
                            targetPos = (Vector3)pointField.GetValue(hitVal);
                            hasPosition = true;
                        }
                    }
                }
            }
            catch
            {
                SwallowedErrors.Note();
            }

            string positionFlag = hasPosition ? "1" : "0";
            SendLine(BridgeCodec.EventIntentCaptured(actorId, targetId, interactionKey, positionFlag, Float(targetPos.x), Float(targetPos.y), Float(targetPos.z)));

            string toastKey = interactionKey;
            if (toastKey.Length > 40)
            {
                toastKey = toastKey.Substring(toastKey.Length - 40);
            }
            ShowToast("Sent to server: " + toastKey);
        }

        private static void OnInteractionStarted(Sim sim, float value)
        {
            ulong actorObjectId = sim == null ? 0uL : sim.ObjectId.Value;
            ulong interactionId = CurrentInteractionId(sim);
            if (interactionId == 0uL && sTrackedInteractionIds.ContainsKey(actorObjectId))
            {
                interactionId = sTrackedInteractionIds[actorObjectId];
            }

            SendLine(BridgeCodec.EventInteractionStarted(actorObjectId, interactionId));
        }

        private static void OnInteractionCompleted(Sim sim, float value)
        {
            ulong actorObjectId = sim == null ? 0uL : sim.ObjectId.Value;
            ulong interactionId = 0uL;
            if (sTrackedInteractionIds.ContainsKey(actorObjectId))
            {
                interactionId = sTrackedInteractionIds[actorObjectId];
                sTrackedInteractionIds.Remove(actorObjectId);
            }

            if (interactionId == 0uL)
            {
                interactionId = CurrentInteractionId(sim);
            }

            SendLine(BridgeCodec.EventInteractionCompleted(actorObjectId, interactionId));
        }

        private static void OnInteractionFailed(Sim sim, float value)
        {
            ulong actorObjectId = sim == null ? 0uL : sim.ObjectId.Value;
            ulong interactionId = 0uL;
            if (sTrackedInteractionIds.ContainsKey(actorObjectId))
            {
                interactionId = sTrackedInteractionIds[actorObjectId];
                sTrackedInteractionIds.Remove(actorObjectId);
            }

            if (interactionId == 0uL)
            {
                interactionId = CurrentInteractionId(sim);
            }

            // Diagnostic context: a bare "callback failed" cost a whole debugging loop once.
            // Key/position/speed/role are best-effort reads at failure time.
            string detail = "Interaction callback failed (key=" + CurrentInteractionKey(sim) +
                ", speed=" + sCurrentSpeed + ", role=" + sCurrentRole;
            if (sim != null)
            {
                Vector3 position = sim.Position;
                detail += ", pos=" + Float(position.x) + "/" + Float(position.y) + "/" + Float(position.z);
            }
            detail += ")";
            SendLine(BridgeCodec.EventInteractionFailed(actorObjectId, interactionId, detail));
        }

        private static void SendSessionReadyIfPending()
        {
            if (sPendingLoadCorrelationId == null)
            {
                return;
            }

            // P3.3: entering a new session - clear delta change trackers so prior entity state
            // never contaminates the first snapshot under the new save.
            ClearChangeTrackers();
            if (sLoadTransitionStarted) SacsRecorder.ClearFrozenHistory();

            SendLine(BridgeCodec.SessionReady(sPendingLoadCorrelationId, sCurrentSaveName, SafeWorldFileName(), SafeTick()));
            BridgeMemoryBuffer.NoteControllerActivity();
            sPendingLoadCorrelationId = null;
            sLoadRequestPending = false;
            sLoadTransitionStarted = false;
            sStartupLoadRequested = false;
            sLoadViaMenu = false;
            sDeferredLoadTicks = 0;
        }

        private static void RejectPendingLoad(string reason)
        {
            if (sPendingLoadCorrelationId != null)
            {
                SendLine(BridgeCodec.Error(sPendingLoadCorrelationId, reason));
            }

            sPendingLoadCorrelationId = null;
            sLoadRequestPending = false;
            sLoadTransitionStarted = false;
            sStartupLoadRequested = false;
            sLoadViaMenu = false;
            sDeferredLoadTicks = 0;
        }

        // root cause: these used to write the first line DIRECTLY into the frame slot
        // whenever the queue was empty, with no CanWriteHostLine check. Any spontaneous line
        // (OnInteractionFailed callbacks, autonomy-watch events, input-interception intents)
        // destroyed an unread frame in place — which is exactly how QUEUE_INTERACTION /
        // APPLY_INTERACTION_QUEUE OK responses vanished and wedged the bridge for the full
        // host timeout. Direct write is now allowed only when the slot is actually consumable;
        // otherwise the line queues for DrainOutboundBudgeted (10ms pump cadence while pending).
        private static void SendLine(string line)
        {
            // A reply too big for a control slot became an ERROR with a zero correlation id (WriteHostLine) that no caller
            // matches, so the command timed out after 15 s: the SACS_REPLAY report outgrew 4 KB hex-encoded and
            // fire-near's assert timed out (2026-10-17). A reply line goes through a host bulk slot instead, under its own
            // correlation id; anything else (or no slot free) still meets the error.
            if (line != null && line.Length > ControlLineFastChars && Encoding.UTF8.GetByteCount(line) > BridgeMemoryBuffer.BufferSize - BridgeMemoryBuffer.HeaderSize)
            {
                string correlationId = ReplyCorrelationId(line);
                lock (sSendLock)
                {
                    if (correlationId != null && TrySendBulkReply(correlationId, line))
                    {
                        return;
                    }
                }
            }

            lock (sSendLock)
            {
                // SendLine carries small latency-sensitive control/command/event lines ->
                // PRIORITY lane. Fast-path direct write only when BOTH lanes are empty (else a
                // priority line could be written ahead of an already-queued line out of order, or
                // lose the consumed-slot it expects); otherwise enqueue priority.
                if (sPendingOutboundLines.IsEmpty && BridgeMemoryBuffer.CanWriteHostLine())
                {
                    BridgeMemoryBuffer.WriteHostLine(line);
                }
                else
                {
                    sPendingOutboundLines.EnqueuePriority(line);
                }
            }
        }

        private static void SendLines(string[] lines)
        {
            if (lines == null || lines.Length == 0)
            {
                return;
            }

            lock (sSendLock)
            {
                // SendLines is the only bulk producer (snapshot chunks via
                // SendChunkedSnapshot) -> BULK lane. Chunks stay in order relative to each other
                // (FIFO within the lane). Fast-path the first line only when BOTH lanes are empty.
                int start = 0;
                if (sPendingOutboundLines.IsEmpty && BridgeMemoryBuffer.CanWriteHostLine())
                {
                    BridgeMemoryBuffer.WriteHostLine(lines[0]);
                    start = 1;
                }

                for (int i = start; i < lines.Length; i++)
                {
                    sPendingOutboundLines.EnqueueBulk(lines[i]);
                }
            }
        }

        private static bool FlushQueuedOutboundLine()
        {
            lock (sSendLock)
            {
                // dequeue priority-first (bulk only when priority empty) inside the helper.
                if (!sPendingOutboundLines.HasPending)
                {
                    return false;
                }

                // re-check consumability under the send lock — the drain loop's check
                // happens outside it, and a sim-thread SendLine may have written in between.
                if (!BridgeMemoryBuffer.CanWriteHostLine())
                {
                    return false;
                }

                BridgeMemoryBuffer.WriteHostLine(sPendingOutboundLines.Dequeue());
                return true;
            }
        }

        // legacy lossy write used only while the controller has never stamped a frame
        // consumed (pre- controller). Overwrites whatever is in the slot.
        private static bool FlushQueuedOutboundLineUnchecked()
        {
            lock (sSendLock)
            {
                // priority-first here too, so a stalled-slot fallback still flushes the
                // latency-sensitive line ahead of the bulk backlog.
                if (!sPendingOutboundLines.HasPending)
                {
                    return false;
                }

                BridgeMemoryBuffer.WriteHostLine(sPendingOutboundLines.Dequeue());
                return true;
            }
        }

        private static long SafeTick()
        {
            try
            {
                return Simulator.TicksElapsed();
            }
            catch
            {
                return 0;
            }
        }

        private static string SafeWorldFileName()
        {
            try
            {
                return World.GetWorldFileName();
            }
            catch
            {
                return string.Empty;
            }
        }

        // W2 part B (internal documentation): Story Progression moves, marries, births and
        // kills Sims town-wide on its own alarm; on a client that is pure divergence, the server alone
        // runs it. While in client role and in-world, keep it Disabled; restore it if the role goes back
        // to server. Cheap per tick: one role/in-world check, the engine call only on a transition.
        private static bool sClientStoryProgressionDisabled;

        // A joining client's world is the server's save, and a Sim's exit reasons (Sim.mExitReason) are saved with it.
        // They belong to the interaction the server's Sim was running when the save was taken; the save carries no
        // interaction, and the game clears them when the Sim's next interaction starts (InteractionQueue
        // .ProcessOneInteraction). A copy never starts one: its interactions are the server's. So on a client the
        // saved reasons stay on the copy for the whole session, and an engine action that re-arms its own interrupt mask
        // (the stair's PortalAnimateThroughAction) cancels the copy's walk. Suite 13 stairs-sit (motion 113442): client 1
        // rejoined at 00:20:49 and loaded the world while the server's Jennifer still carried ExitReason.Default from the
        // phone's BrowseTheWebLoop (00:20:00.108); the exit-reason watch logged no add on the copy, and 14 minutes later
        // her walk failed at both staircases. Once per world, in client role, the copies start with none: what the game
        // itself would do at their next interaction. (docs/design/copy-walk-stair-ends.md, "The writer: the save")
        private static bool sLoadedExitReasonsDropped;

        // presentation stream: the server records every animation call from world load on, so
        // the controller can stream them and late joiners get each driver's full path. A world load
        // installs a fresh proxy, so this re-checks every tick (one reflection read).
        // nobody sits at the server's window, and most dialogs pause the whole simulator until a
        // click (ModalDialog.Pause, PauseMode.PauseSimulator: game speed locked to 0, the task asleep). So in
        // server role modal dialogs are off: ModalDialog.Show* returns its default answer at once. This covers
        // the dialogs whose Show checks the flag (SimpleMessage, StringInput, TwoButton, AcceptCancel,
        // ThreeButton: ~74% of gameplay call sites); 60 dialog classes ignore it (ObjectPicker,
        // ObjectListPicker, SimplePurchase, ...), which the UI fork's remote dialogs must cover. A TS3 that
        // becomes a client gets its dialogs back.
        private static bool sDialogsDisabledByUs;

        private static void ApplyServerDialogPolicy()
        {
            try
            {
                // Only once a controller has connected: the mod starts in the "server" role by default, and a game
                // played normally with the mod installed (no controller) must keep its dialogs (Save and Quit, CAS).
                if (sCurrentRole == "server" && sControllerSessions > 0 && !sPlayerMode)
                {
                    if (Sims3.UI.ModalDialog.EnableModalDialogs)
                    {
                        Sims3.UI.ModalDialog.EnableModalDialogs = false;
                        sDialogsDisabledByUs = true;
                    }
                }
                else if (sDialogsDisabledByUs)
                {
                    Sims3.UI.ModalDialog.EnableModalDialogs = true;
                    sDialogsDisabledByUs = false;
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // remote dialogs.
        // Server role: the UI fork's Sims3.UI.SimsOnlineDialogHook (absent on a stock UI) never displays a
        // dialog opened on a Sim's task, and queues a claimed Sim's common dialogs for its player. This pump
        // keeps the hook's Sim sets current (every Sim; the claimed Sims from SET_SIM_SCOPE), sends the queued
        // requests (EVENT|DialogRequest) and hands answers back (DIALOG_ANSWER).
        // Client role: SHOW_DIALOG shows a request with the stock UI on a simulator task and sends the answer
        // (EVENT|DialogAnswer); a "Notification" request is shown as a notification and not answered.
        // DIALOG_AUTOANSWER answers without UI and logs what it would have shown (tests).
        private static ulong[] sScopeSims = new ulong[0];

        // A player's claimed Sim (SET_SIM_SCOPE's sims): MethodSwap's GoHome gate. Lock-free: the array is
        // replaced whole.
        internal static bool IsScopeSim(ulong simId)
        {
            ulong[] sims = sScopeSims;
            for (int i = 0; i < sims.Length; i++)
            {
                if (sims[i] == simId)
                {
                    return true;
                }
            }

            return false;
        }

        // a Sim whose household holds a claimed Sim, the fork's H1 rule (docs/engine/scope-hooks.md), for the
        // GoHome gate: a claimed Sim's housemate is selectable on the server too and goes home only when its player says so.
        internal static bool IsScopeHousehold(Sim sim)
        {
            ulong[] claimed = sScopeSims;
            if (sim == null || claimed.Length == 0)
            {
                return false;
            }

            try
            {
                Household household = sim.Household;
                List<Sim> actors = household == null ? null : household.AllActors;
                if (actors == null || actors.Count == 0)
                {
                    return IsScopeSim(sim.ObjectId.Value);
                }

                ulong[] members = new ulong[actors.Count];
                for (int i = 0; i < actors.Count; i++)
                {
                    members[i] = actors[i] == null ? 0uL : actors[i].ObjectId.Value;
                }

                return SimScopeWire.AnyClaimed(claimed, members);
            }
            catch (Exception)
            {
                return IsScopeSim(sim.ObjectId.Value);
            }
        }

        private static bool sDialogHookResolved;
        private static Type sDialogHookType;
        private static int sDialogHookRefreshTick = -100;
        private static long sDialogRequestsSent;
        private static long sDialogAnswersApplied;
        private static int sRemoteDialogsOpen;
        private static string sDialogAutoAnswer;
        private static readonly List<string> sDialogLog = new List<string>();

        private static Type DialogHook()
        {
            if (!sDialogHookResolved)
            {
                sDialogHookResolved = true;
                try
                {
                    sDialogHookType = typeof(Sims3.UI.ModalDialog).Assembly.GetType("Sims3.UI.SimsOnlineDialogHook");
                }
                catch (Exception)
                {
                    sDialogHookType = null;
                }
            }

            return sDialogHookType;
        }

        // Stings (AudioRecorder, seam-gaps row 4): the claimed Sim a sting belongs to: the Sim itself, or the claimed Sim of
        // its household ('s H1 rule: a housemate's career sting is that player's too); 0 = nobody's.
        private static ulong StingOwnerOf(ulong simId)
        {
            if (IsScopeSim(simId))
            {
                return simId;
            }

            try
            {
                Sim sim = Sims3.Gameplay.Abstracts.GameObject.GetObject<Sim>(new ObjectGuid(simId));
                Household household = sim == null ? null : sim.Household;
                List<Sim> actors = household == null ? null : household.AllActors;
                for (int i = 0; actors != null && i < actors.Count; i++)
                {
                    if (actors[i] != null && IsScopeSim(actors[i].ObjectId.Value))
                    {
                        return actors[i].ObjectId.Value;
                    }
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }

            return 0uL;
        }

        private static int sNextStingId = 1000000000; // apart from the dialog hook's request ids; a sting is never answered
        private static long sStingsSent;
        private static long sStingsPlayed;

        // Server role: send the queued stings to their owners as remote dialogs of kind Sting ('s routing: the
        // session sends a DialogRequest to the player who claims its Sim, and nobody else).
        private static void PumpStings()
        {
            try
            {
                if (sCurrentRole != "server" || AudioRecorder.PendingStings.Count == 0)
                {
                    return;
                }

                CultureInfo c = CultureInfo.InvariantCulture;
                for (int i = 0; i < AudioRecorder.PendingStings.Count; i++)
                {
                    string[] sting = AudioRecorder.PendingStings[i];
                    SendLine(BridgeCodec.EventDialogRequest(new string[] { (sNextStingId++).ToString(c), sting[0], "Sting", sting[1], sting[2] }));
                    sStingsSent++;
                }

                AudioRecorder.PendingStings.Clear();
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // Client role: a sting of this player's Sim (name, the server's Sim it plays on or 0): on this client's copy of the
        // Sim when there is one, else as the server played it (no position).
        private static void PlayRemoteSting(string[] args)
        {
            try
            {
                string name = DialogArg(args, 0);
                ulong onSim;
                ulong.TryParse(DialogArg(args, 1), NumberStyles.None, CultureInfo.InvariantCulture, out onSim);
                ObjectGuid copy = onSim == 0uL ? ObjectGuid.InvalidObjectGuid : ReplayObject(onSim);
                uint handle = copy.IsValid ? Audio.StartObjectSound(copy, name, false) : Audio.StartSound(name);
                if (handle != 0u)
                {
                    sStingsPlayed++;
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static void PumpDialogHook()
        {
            try
            {
                Type hook = DialogHook();
                if (hook == null)
                {
                    return;
                }

                bool server = sCurrentRole == "server" && SafeIsInWorld();
                FieldInfo enabled = hook.GetField("Enabled");
                if ((bool)enabled.GetValue(null) != server)
                {
                    enabled.SetValue(null, server);
                }

                if (!server)
                {
                    return;
                }

                if (sBridgeProbeTicks - sDialogHookRefreshTick >= 8)
                {
                    sDialogHookRefreshTick = sBridgeProbeTicks;
                    Dictionary<ulong, bool> sims = new Dictionary<ulong, bool>();
                    foreach (Sim sim in LotManager.Actors)
                    {
                        if (sim != null)
                        {
                            sims[sim.ObjectId.Value] = true;
                        }
                    }

                    hook.GetField("SimTasks").SetValue(null, sims);
                    Dictionary<ulong, bool> remote = new Dictionary<ulong, bool>();
                    for (int i = 0; i < sScopeSims.Length; i++)
                    {
                        remote[sScopeSims[i]] = true;
                    }

                    hook.GetField("RemoteSims").SetValue(null, remote);
                }

                System.Collections.IList outbox = hook.GetField("Outbox").GetValue(null) as System.Collections.IList;
                if (outbox == null || outbox.Count == 0)
                {
                    return;
                }

                for (int i = 0; i < outbox.Count; i++)
                {
                    string[] entry = outbox[i] as string[];
                    if (entry != null && entry.Length >= 3)
                    {
                        SendLine(BridgeCodec.EventDialogRequest(entry));
                        sDialogRequestsSent++;
                    }
                }

                outbox.Clear();
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // DIALOG_ANSWER|corr|requestId|hexAnswer ("-" = none: the dialog keeps its default). An answer that
        // arrives after the hook timed out stays in Answers unread (rare; bounded by timed-out requests).
        private static void HandleDialogAnswer(BridgeCommand command)
        {
            Type hook = DialogHook();
            if (command.Parts.Length < 4 || sCurrentRole != "server" || hook == null)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "DIALOG_ANSWER needs the server role, the UI fork's dialog hook, a request id and an answer."));
                return;
            }

            int id = int.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            string answer = command.Parts[3] == "-" ? "-" : BridgeCodec.DecodeText(command.Parts[3]);
            System.Collections.IDictionary answers = hook.GetField("Answers").GetValue(null) as System.Collections.IDictionary;
            answers[id] = answer;
            sDialogAnswersApplied++;
            SendLine(BridgeCodec.Ok(command.CorrelationId));
        }

        // SHOW_DIALOG|corr|requestId|sim|hexKind|argCount|hexArg...
        private static void HandleShowDialog(BridgeCommand command)
        {
            if (sCurrentRole != "client" || command.Parts.Length < 6)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "SHOW_DIALOG is client-role only and needs id, sim, kind and arguments."));
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            int id = int.Parse(command.Parts[2], c);
            ulong sim = ulong.Parse(command.Parts[3], c);
            string kind = BridgeCodec.DecodeText(command.Parts[4]);
            int count = int.Parse(command.Parts[5], c);
            string[] args = new string[count];
            for (int i = 0; i < count; i++)
            {
                args[i] = 6 + i < command.Parts.Length ? BridgeCodec.DecodeText(command.Parts[6 + i]) : string.Empty;
            }

            Simulator.AddObject(new OneShotFunctionTask(new Function(new RemoteDialogRunner(id, sim, kind, args).Run)));
            SendLine(BridgeCodec.Ok(command.CorrelationId));
        }

        // DIALOG_AUTOANSWER|corr|off|-|hexAnswer: tests answer remote dialogs without UI. Replies with the log of
        // dialogs shown (kind:args), newest last.
        private static void HandleDialogAutoAnswer(BridgeCommand command)
        {
            if (command.Parts.Length >= 3)
            {
                string value = command.Parts[2];
                sDialogAutoAnswer = value == "off" ? null : value == "-" ? "-" : BridgeCodec.DecodeText(value);
            }

            SendLine(BridgeCodec.AutonomyProbe(command.CorrelationId, "ok", "auto=" + (sDialogAutoAnswer == null ? "off" : sDialogAutoAnswer)
                + ";open=" + sRemoteDialogsOpen.ToString(CultureInfo.InvariantCulture) + ";sent=" + sDialogRequestsSent.ToString(CultureInfo.InvariantCulture)
                + ";answered=" + sDialogAnswersApplied.ToString(CultureInfo.InvariantCulture) + ";log=" + string.Join(" || ", sDialogLog.ToArray()).Replace(';', ',')));
        }

        private sealed class RemoteDialogRunner
        {
            private readonly int mId;
            private readonly ulong mSim;
            private readonly string mKind;
            private readonly string[] mArgs;

            public RemoteDialogRunner(int id, ulong sim, string kind, string[] args)
            {
                mId = id;
                mSim = sim;
                mKind = kind;
                mArgs = args;
            }

            public void Run()
            {
                ShowRemoteDialog(mId, mSim, mKind, mArgs);
            }
        }

        // the server's picker as text (Sims3.UI.SimsOnlineDialogHook.PickerArgs): { title, buttonTrue,
        // buttonFalse, numSelectableRows, headers, tab... }. Rebuilt with text columns; each row's item is its
        // "tab:row", which is the answer. Thumbnails aren't carried yet.
        private const char PickerColumnSeparator = (char)0x1F;
        private const char PickerRowSeparator = (char)0x1E;
        private const char PickerTabSeparator = (char)0x1D;

        private static string ShowRemotePicker(string[] args)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            int numSelectable;
            if (!int.TryParse(DialogArg(args, 3), NumberStyles.Integer, c, out numSelectable) || numSelectable < 1)
            {
                numSelectable = 1;
            }

            List<Sims3.UI.ObjectPicker.HeaderInfo> headers = new List<Sims3.UI.ObjectPicker.HeaderInfo>();
            foreach (string record in DialogArg(args, 4).Split(PickerRowSeparator))
            {
                if (record.Length == 0)
                {
                    continue;
                }

                string[] f = record.Split(PickerColumnSeparator);
                int width;
                if (f.Length < 4 || !int.TryParse(f[2], NumberStyles.Integer, c, out width))
                {
                    continue;
                }

                headers.Add(new Sims3.UI.ObjectPicker.HeaderInfo(f[0], f[1], width, f[3] == "1"));
            }

            List<Sims3.UI.ObjectPicker.TabInfo> tabs = new List<Sims3.UI.ObjectPicker.TabInfo>();
            for (int t = 5; t < args.Length; t++)
            {
                string spec = args[t];
                int split = spec.IndexOf(PickerTabSeparator);
                string tabText = split < 0 ? string.Empty : spec.Substring(0, split);
                string body = split < 0 ? spec : spec.Substring(split + 1);
                List<Sims3.UI.ObjectPicker.RowInfo> rows = new List<Sims3.UI.ObjectPicker.RowInfo>();
                string[] records = body.Split(PickerRowSeparator);
                for (int r = 0; r < records.Length; r++)
                {
                    if (r == records.Length - 1 && records[r].Length == 0)
                    {
                        break; // the trailing separator
                    }

                    List<Sims3.UI.ObjectPicker.ColumnInfo> columns = new List<Sims3.UI.ObjectPicker.ColumnInfo>();
                    string[] cells = records[r].Split(PickerColumnSeparator);
                    for (int k = 0; k < cells.Length; k++)
                    {
                        if (k == cells.Length - 1 && cells[k].Length == 0)
                        {
                            break;
                        }

                        columns.Add(new Sims3.UI.ObjectPicker.TextColumn(cells[k]));
                    }

                    rows.Add(new Sims3.UI.ObjectPicker.RowInfo((t - 5).ToString(c) + ":" + r.ToString(c), columns));
                }

                tabs.Add(new Sims3.UI.ObjectPicker.TabInfo(string.Empty, tabText, rows));
            }

            List<Sims3.UI.ObjectPicker.RowInfo> picked = Sims3.UI.ObjectPickerDialog.Show(DialogArg(args, 0), DialogArg(args, 1), DialogArg(args, 2), tabs, headers, numSelectable);
            if (picked == null || picked.Count == 0)
            {
                return null;
            }

            List<string> answer = new List<string>();
            foreach (Sims3.UI.ObjectPicker.RowInfo row in picked)
            {
                answer.Add(row.Item as string);
            }

            return string.Join(",", answer.ToArray());
        }

        private static string DialogArg(string[] args, int index)
        {
            return index < args.Length ? args[index] : string.Empty;
        }

        private static void ShowRemoteDialog(int id, ulong sim, string kind, string[] args)
        {
            string answer = null;
            if (kind == "Sting")
            {
                if (sDialogLog.Count >= 20)
                {
                    sDialogLog.RemoveAt(0);
                }

                sDialogLog.Add(kind + ":" + string.Join("/", args));
                PlayRemoteSting(args);
                return;
            }

            bool reply = kind != "Message" && kind != "Notification";
            sRemoteDialogsOpen++;
            try
            {
                if (sDialogLog.Count >= 20)
                {
                    sDialogLog.RemoveAt(0);
                }

                sDialogLog.Add(kind + ":" + string.Join("/", args));
                if (sDialogAutoAnswer != null)
                {
                    answer = sDialogAutoAnswer == "-" ? null : sDialogAutoAnswer;
                }
                else if (kind == "TwoButton")
                {
                    answer = Sims3.UI.TwoButtonDialog.Show(DialogArg(args, 0), DialogArg(args, 1), DialogArg(args, 2)) ? "1" : "0";
                }
                else if (kind == "AcceptCancel")
                {
                    answer = Sims3.UI.AcceptCancelDialog.Show(DialogArg(args, 0)) ? "1" : "0";
                }
                else if (kind == "ThreeButton")
                {
                    answer = ((int)Sims3.UI.ThreeButtonDialog.Show(DialogArg(args, 0), DialogArg(args, 1), DialogArg(args, 2), DialogArg(args, 3))).ToString(CultureInfo.InvariantCulture);
                }
                else if (kind == "StringInput")
                {
                    answer = Sims3.UI.StringInputDialog.Show(DialogArg(args, 0), DialogArg(args, 1), DialogArg(args, 2));
                }
                else if (kind == "Message")
                {
                    Sims3.UI.SimpleMessageDialog.Show(DialogArg(args, 0), DialogArg(args, 1));
                }
                else if (kind == "ObjectPicker")
                {
                    answer = ShowRemotePicker(args);
                }
                else if (kind == "Notification")
                {
                    // text, style, object1, object2 (the server's ids: this client's copies for the portraits)
                    CultureInfo c = CultureInfo.InvariantCulture;
                    ulong first;
                    ulong second;
                    uint style;
                    ulong.TryParse(DialogArg(args, 2), NumberStyles.None, c, out first);
                    ulong.TryParse(DialogArg(args, 3), NumberStyles.None, c, out second);
                    if (!uint.TryParse(DialogArg(args, 1), NumberStyles.None, c, out style) || style == 0u)
                    {
                        style = 2u; // kSystemMessage
                    }

                    ObjectGuid object1 = first == 0uL ? ObjectGuid.InvalidObjectGuid : ReplayObject(first);
                    ObjectGuid object2 = second == 0uL ? ObjectGuid.InvalidObjectGuid : ReplayObject(second);
                    Sims3.UI.StyledNotification.Show(new Sims3.UI.StyledNotification.Format(DialogArg(args, 0), object1, object2, (Sims3.UI.StyledNotification.NotificationStyle)style));
                }
            }
            catch (Exception)
            {
                answer = null;
            }
            finally
            {
                sRemoteDialogsOpen--;
            }

            if (reply)
            {
                SendLine(BridgeCodec.EventDialogAnswer(id, sim, answer));
            }
        }

        internal static bool SkipLocalEnvironment
        {
            get { return sCurrentRole == "client" && !SacsRecorder.Replaying; }
        }

        // The route-plan seam (RouteRecorder) on a client as well (2026-11-16, measurement M1 of the sync research): until
        // then only the server installed it, so a client's route searches (its copy walks' and its own game's) went
        // straight to the engine's Route and the plan census (PlanCensus) could not count them. On a client the recorder
        // only times searches: every line it writes is behind IsServerRole / SacsRecorder.RingEnabled / mSent, the Rust
        // plan is off (RustRoutePlan.Enabled is set only by the server's controller), and PublishRoutes is the server's.
        // It is also where stage 1 gates the client's own game searches for Sims it does not own. client.route-seam 0
        // leaves the engine's Route in place (read at each install; a route made before keeps its class).
        private static long sClientRouteSeamInstalls;

        private static void EnsureClientRouteSeam()
        {
            try
            {
                if (sCurrentRole != "client" || RouteRecorder.Installed || Tunables.Get("client.route-seam", 1f) <= 0f || !SafeIsInWorld())
                {
                    return;
                }

                if (RouteRecorder.Install() == "route=on")
                {
                    sClientRouteSeamInstalls++;
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static void EnsureServerSacsRecorder()
        {
            if (kRecordersOff)
            {
                return;
            }

            try
            {
                if (SafeIsInWorld() && (sCurrentRole == "server" || sCurrentRole == "client"))
                {
                    if (!EnvironmentRecorder.Installed)
                    {
                        EnvironmentRecorder.Install();
                    }
                    if (sCurrentRole == "client" && !WorldRecorder.Installed)
                    {
                        WorldRecorder.Install();
                    }
                    if (sCurrentRole == "client")
                    {
                        EnvironmentReplay.HoldLocalLunarService();
                    }
                }

                if (sCurrentRole != "server" || !SafeIsInWorld())
                {
                    return;
                }

                if (!SacsRecorder.Installed)
                {
                    SacsRecorder.Install();
                }

                if (!RouteMotionRecorder.Installed)
                {
                    RouteMotionRecorder.Install();
                }

                if (!SlotsRecorder.Installed)
                {
                    SlotsRecorder.Install();
                }

                if (!VfxRecorder.Installed)
                {
                    VfxRecorder.Install();
                }

                if (!AnimationRecorder.Installed)
                {
                    AnimationRecorder.Install();
                }

                if (!SimulatorRecorder.Installed)
                {
                    SimulatorRecorder.Install();
                }

                if (!WorldRecorder.Installed)
                {
                    WorldRecorder.Install();
                }

                if (!RouteRecorder.Installed)
                {
                    RouteRecorder.Install();
                }

                if (!ObjectsRecorder.Installed)
                {
                    ObjectsRecorder.Install();
                }

                if (!AudioRecorder.Installed)
                {
                    AudioRecorder.Install();
                }

                if (AudioRecorder.StingOwner == null)
                {
                    AudioRecorder.StingOwner = new Converter<ulong, ulong>(StingOwnerOf);
                }

                if (!LookAtRecorder.Installed)
                {
                    LookAtRecorder.Install();
                }

                SacsRecorder.RingEnabled = true;
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static void DropLoadedExitReasons()
        {
            try
            {
                bool inWorld = SafeIsInWorld();
                if (!SavedExitReasons.Due(sCurrentRole == "client", inWorld, sLoadedExitReasonsDropped))
                {
                    if (!inWorld)
                    {
                        sLoadedExitReasonsDropped = false;
                    }

                    return;
                }

                sLoadedExitReasonsDropped = true;
                foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
                {
                    if (sim != null && sim.ExitReason != ExitReason.None)
                    {
                        sim.ClearExitReasons();
                        MethodSwap.SavedExitReasonsDropped++;
                    }
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static void ApplyClientStoryProgressionPolicy()
        {
            try
            {
                bool wantDisabled = sCurrentRole == "client" && SafeIsInWorld();
                if (wantDisabled == sClientStoryProgressionDisabled)
                {
                    return;
                }

                if (wantDisabled)
                {
                    Sims3.Gameplay.StoryProgression.StoryProgressionService.SetMode(Sims3.Gameplay.StoryProgression.StoryProgressionService.Mode.Disabled);
                    sClientStoryProgressionDisabled = true;
                }
                else if (sCurrentRole != "client")
                {
                    Sims3.Gameplay.StoryProgression.StoryProgressionService.SetMode(Sims3.Gameplay.StoryProgression.StoryProgressionService.Mode.Enabled);
                    sClientStoryProgressionDisabled = false;
                }
                else
                {
                    // Left the world as a client: the next world load starts a fresh service.
                    sClientStoryProgressionDisabled = false;
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static bool SafeIsInWorld()
        {
            try
            {
                return GameStates.IsInWorld();
            }
            catch
            {
                return false;
            }
        }
    }
}
