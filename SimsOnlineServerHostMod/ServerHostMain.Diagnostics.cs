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
        // (DIAG_QUEUE): full interaction-queue dump with exit reasons. Read-only,
        // accepted in any role. First customer: "why did this interaction die"
        // becomes observable instead of inferred from a one-line InteractionFailed event.
        private static void HandleDiagQueue(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                throw new InvalidOperationException("DIAG_QUEUE requires a Sim object id.");
            }

            ulong simObjectId = ulong.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            Sim sim = FindSim(simObjectId);
            if (sim == null)
            {
                SendLine(BridgeCodec.DiagQueueReport(command.CorrelationId, "err", "sim=" + simObjectId.ToString(CultureInfo.InvariantCulture) + ";error=not-found"));
                return;
            }

            StringBuilder report = new StringBuilder();
            report.Append("sim=").Append(simObjectId.ToString(CultureInfo.InvariantCulture));
            report.Append(";name=").Append(SafeDiag(delegate { return sim.FullName; }));
            // Sim.mExitReason is the actor-level exit-reason flags ReactionInteractions and
            // cancellations write into (the suspect channel).
            report.Append(";simExitReason=").Append(ReadFieldAsString(sim, "mExitReason"));
            // a SocializingPosture here with nothing running/transitioning is the
            // orphaned-posture freeze signature (see RepairOrphanedSocializingPosture).
            report.Append(";posture=").Append(SafeDiag(delegate { return sim.Posture == null ? "null" : sim.Posture.GetType().Name; }));

            InteractionQueue queue = sim.InteractionQueue;
            if (queue == null)
            {
                report.Append(";queue=null");
            }
            else
            {
                report.Append(";count=").Append(SafeDiag(delegate { return queue.Count.ToString(CultureInfo.InvariantCulture); }));

                InteractionInstance running = null;
                try
                {
                    running = queue.RunningInteraction;
                }
                catch (Exception)
                {
                    // DIAG_QUEUE: an unreadable running interaction reads as none.
                }

                InteractionInstance transition = null;
                try
                {
                    transition = queue.TransitionInteraction;
                }
                catch (Exception)
                {
                    // DIAG_QUEUE: an unreadable transition reads as none.
                }

                if (transition != null)
                {
                    report.Append("\ntransition:");
                    AppendInteractionDetail(report, transition, running);
                }

                int index = 0;
                foreach (InteractionInstance instance in queue.InteractionList)
                {
                    if (index >= 32)
                    {
                        report.Append("\n[truncated at 32]");
                        break;
                    }

                    report.Append("\n[").Append(index.ToString(CultureInfo.InvariantCulture)).Append("]");
                    AppendInteractionDetail(report, instance, running);
                    index++;
                }

                if (index == 0)
                {
                    report.Append("\n(queue empty)");
                }
            }

            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagQueueReport(command.CorrelationId, "ok", report.ToString()));
        }

        private static void AppendInteractionDetail(StringBuilder report, InteractionInstance instance, InteractionInstance running)
        {
            if (instance == null)
            {
                report.Append(" null");
                return;
            }

            report.Append(" type=").Append(SafeDiag(delegate { return instance.GetType().FullName; }));
            report.Append(";def=").Append(SafeDiag(delegate { return instance.InteractionDefinition == null ? "-" : instance.InteractionDefinition.GetType().FullName; }));
            report.Append(";id=").Append(SafeDiag(delegate { return instance.Id.ToString(); }));
            report.Append(";priority=").Append(SafeDiag(delegate { InteractionPriority priority = instance.GetPriority(); return priority.Level.ToString() + "/" + Float(priority.Value); }));
            report.Append(";state=").Append(ReadFieldAsString(instance, "mInteractionState"));
            report.Append(";cancelled=").Append(SafeDiag(delegate { return instance.Cancelled.ToString(); }));
            report.Append(";cancelReason=").Append(SafeDiag(delegate { return instance.CancelledReason.ToString(); }));
            report.Append(";mustRun=").Append(SafeDiag(delegate { return instance.MustRun.ToString(); }));
            report.Append(";autonomous=").Append(SafeDiag(delegate { return instance.Autonomous.ToString(); }));
            report.Append(";target=").Append(SafeDiag(delegate { return instance.Target == null ? "-" : instance.Target.GetType().Name; }));
            if (object.ReferenceEquals(instance, running))
            {
                report.Append(";RUNNING");
            }
        }

        // (DIAG_RESOLVE): try every known Sim/object resolution path and report which
        // succeed — settles the Bebe Hart class of "Sim not found" failures (off-lot Sims
        // unresolvable via ObjectFromId). Read-only, any role.
        private static void HandleDiagResolve(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                throw new InvalidOperationException("DIAG_RESOLVE requires an object id.");
            }

            ulong objectId = ulong.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            StringBuilder report = new StringBuilder();
            report.Append("object=").Append(objectId.ToString(CultureInfo.InvariantCulture));

            Sim lotManagerHit = null;
            int actorsEnumerated = 0;
            try
            {
                foreach (Sim candidate in LotManager.Actors)
                {
                    actorsEnumerated++;
                    if (candidate != null && candidate.ObjectId.Value == objectId)
                    {
                        lotManagerHit = candidate;
                    }
                }

                report.Append(";lotManagerActors=").Append(lotManagerHit != null ? "HIT" : "miss");
                report.Append(";actorsEnumerated=").Append(actorsEnumerated.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                report.Append(";lotManagerActors=!").Append(ex.GetType().Name);
            }

            ObjectGuid guid = new ObjectGuid(objectId);
            Sim proxySim = null;
            try
            {
                proxySim = guid.ObjectFromId<Sim>();
                report.Append(";objectFromIdSim=").Append(proxySim != null ? "HIT" : "miss");
            }
            catch (Exception ex)
            {
                report.Append(";objectFromIdSim=!").Append(ex.GetType().Name);
            }

            try
            {
                Sims3.Gameplay.Abstracts.GameObject proxyObject = guid.ObjectFromId<Sims3.Gameplay.Abstracts.GameObject>();
                report.Append(";objectFromIdGameObject=").Append(proxyObject != null ? "HIT (" + proxyObject.GetType().Name + ")" : "miss");
            }
            catch (Exception ex)
            {
                report.Append(";objectFromIdGameObject=!").Append(ex.GetType().Name);
            }

            Sim resolved = lotManagerHit != null ? lotManagerHit : proxySim;
            if (resolved != null)
            {
                report.Append(";name=").Append(SafeDiag(delegate { return resolved.FullName; }));
                report.Append(";pos=").Append(SafeDiag(delegate { return Vector(resolved.Position); }));
                report.Append(";onLot=").Append(SafeDiag(delegate { return (resolved.LotCurrent != null).ToString(); }));
            }

            SendLine(BridgeCodec.DiagResolveReport(command.CorrelationId, "ok", report.ToString()));
        }

        // (DIAG_WALK): bounded reflection field walk of a live object — the engine's
        // own ScriptError.GetObjectFieldData proves recursive field reflection is supported by
        // this runtime. FIELDS ONLY during recursion (property getters can run arbitrary code
        // mid-simulation); explicit path segments may use a property getter because the
        // operator asked for it by name. Depth/node bounded so the pump tick never stalls.
        private static void HandleDiagWalk(BridgeCommand command)
        {
            if (command.Parts.Length < 5)
            {
                throw new InvalidOperationException("DIAG_WALK requires object id, hex path (empty ok), and depth.");
            }

            ulong objectId = ulong.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            // "-" = walk from the root (REPL-friendly alias for an empty hex path).
            string path = command.Parts[3] == "-" || command.Parts[3].Length == 0
                ? ""
                : BridgeCodec.DecodeText(command.Parts[3]);
            int depth = int.Parse(command.Parts[4], CultureInfo.InvariantCulture);
            if (depth < 1)
            {
                depth = 1;
            }

            if (depth > 6)
            {
                depth = 6;
            }

            int maxNodes = 400;
            if (command.Parts.Length >= 6)
            {
                maxNodes = int.Parse(command.Parts[5], CultureInfo.InvariantCulture);
                if (maxNodes < 1)
                {
                    maxNodes = 1;
                }

                if (maxNodes > 2000)
                {
                    maxNodes = 2000;
                }
            }

            object root = FindSim(objectId);
            if (root == null)
            {
                try
                {
                    root = new ObjectGuid(objectId).ObjectFromId<Sims3.Gameplay.Abstracts.GameObject>();
                }
                catch (Exception)
                {
                    // DIAG_WALK: an id that does not resolve is reported as not-resolvable below.
                }
            }

            if (root == null)
            {
                SendLine(BridgeCodec.DiagWalkReport(command.CorrelationId, "err", "object=" + objectId.ToString(CultureInfo.InvariantCulture) + ";error=not-resolvable"));
                return;
            }

            if (path.Length > 0)
            {
                string[] segments = path.Split('.');
                for (int i = 0; i < segments.Length; i++)
                {
                    object next = GetMemberValue(root, segments[i]);
                    if (next == null)
                    {
                        SendLine(BridgeCodec.DiagWalkReport(command.CorrelationId, "err", "error=path-null-or-missing;segment=" + segments[i]));
                        return;
                    }

                    root = next;
                }
            }

            StringBuilder report = new StringBuilder();
            report.Append("root=").Append(root.GetType().FullName).Append(";path=").Append(path.Length > 0 ? path : "(root)");
            int nodes = 0;
            List<object> visited = new List<object>();
            WalkFields(report, "", root, depth, ref nodes, maxNodes, visited);
            if (nodes >= maxNodes)
            {
                report.Append("\n[truncated at ").Append(maxNodes.ToString(CultureInfo.InvariantCulture)).Append(" nodes]");
            }

            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagWalkReport(command.CorrelationId, "ok", report.ToString()));
        }

        // ---------------------------------------------------------------------------------
        // (T5): scratch-probe hot-injection. Inbound blob reassembly + Assembly.Load.
        // All of this runs on the simulator pump (ProcessCommandLine is driven by
        // BridgeAlarmTick / OneShotFunctionTask on Simulator), so loaded probe code executes
        // on the game thread with no Thread.Start. NO assembly unload in .NET 2 — every load
        // is resident; uploaders MUST stamp a unique assembly name per upload.
        // ---------------------------------------------------------------------------------
        private static string sBlobId;
        private static int sBlobCount;
        private static int sBlobReceived;
        private static StringBuilder sBlobHex;
        private static byte[] sLastBlobBytes;
        private static string sLastBlobId;
        private static readonly RustPrivateNavigation.BlobStore sNavBlobs = new RustPrivateNavigation.BlobStore();

        internal static void NavigationReply(string correlation, string body)
        {
            SendLine(BridgeCodec.AutonomyProbe(correlation, "ok", body));
        }

        // part 2: DIAG_RERUN caches the LAST resolved probe Run() so it can be re-invoked
        // without a fresh Assembly.Load + GetType + GetMethod. The cheap inner step of the
        // observe -> mutate -> re-observe loop; set by LoadAndRun, consumed by HandleDiagRerun.
        private static System.Reflection.MethodInfo sLastRunMethod;

        // cached reflection for internal TS3 methods used by travel-merge.
        private static System.Reflection.MethodInfo sHouseholdMergeTravelDataMethod;
        private static System.Reflection.MethodInfo sBinImportSimMethod;
        private static string sLastRunTypeName;
        private static string sLastRunLabel;
        private static string sLastRunAsmName;

        // T5a: one wire command -> one handler. The dispatch table maps command.Name to
        // a BridgeHandler; it is the seam the hot-reload design ( part 2) swaps to replace
        // the hot-swappable handler set live. Lazily built in ProcessCommandLine (retryable, not
        // readonly/Lazy) so a future null after a swap rebuilds rather than fossilizing.
        private delegate void BridgeHandler(BridgeCommand command);
        private static Dictionary<string, BridgeHandler> sDispatch;

        // Phase 2a inbound: controller writes payload into a ctl bulk slot, then sends
        // BULK_REF|corr|probe-upload|slot|totalLength|crc|hexBlobId on the control ring.
        // Falls back to DIAG_BLOB chunk upload when v11 bulk is unavailable.
        private static void HandleBulkRef(BridgeCommand command)
        {
            if (command.Parts.Length < 6)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "BULK_REF needs kind|slot|totalLength|crc"));
                return;
            }

            string kind = command.Parts[2];
            bool replay = kind == "sacs-replay";
            if (!replay && kind != "probe-upload")
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "unsupported BULK_REF kind: " + kind));
                return;
            }

            int slotIndex;
            int totalLength;
            uint crc32;
            try
            {
                slotIndex = int.Parse(command.Parts[3], CultureInfo.InvariantCulture);
                totalLength = int.Parse(command.Parts[4], CultureInfo.InvariantCulture);
                crc32 = uint.Parse(command.Parts[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            catch
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "BULK_REF parse failed"));
                return;
            }

            string blobId = command.CorrelationId;
            if (!replay && command.Parts.Length >= 7 && command.Parts[6] != null && command.Parts[6].Length > 0)
            {
                try
                {
                    blobId = BridgeCodec.DecodeText(command.Parts[6]);
                }
                catch
                {
                    SendLine(BridgeCodec.Error(command.CorrelationId, "BULK_REF blobId decode failed"));
                    return;
                }
            }

            byte[] payload;
            if (!BridgeBulkBuffer.TryConsumeCtlBulk(slotIndex, totalLength, crc32, replay ? command.CorrelationId : null, out payload))
            {
                SendLine(replay ? BridgeCodec.Error(command.CorrelationId, "SACS replay not started: invalid bulk slot")
                    : BridgeCodec.DiagBlobReport(command.CorrelationId, "err", "ctl bulk read failed slot=" + slotIndex.ToString(CultureInfo.InvariantCulture)));
                return;
            }

            if (replay)
            {
                if (sCurrentRole != "client" || SacsRecorder.Current == null)
                {
                    SendLine(BridgeCodec.Error(command.CorrelationId, "SACS replay requires a client and an active SACS proxy."));
                    return;
                }
                sPendingBulkReplay = new PendingBulkReplay(command.CorrelationId, ReplayBatchGroup.Decode(payload, ReplayBatchGroup.ExtendedMaxBatches));
                return;
            }
            sLastBlobBytes = payload;
            sLastBlobId = blobId;
            long checksum = 0;
            for (int i = 0; i < payload.Length; i++)
            {
                checksum = (checksum + payload[i]) & 0xFFFFFFFF;
            }

            string report = "blobId=" + blobId + ";bytes=" + payload.Length.ToString(CultureInfo.InvariantCulture)
                + ";checksum=" + checksum.ToString(CultureInfo.InvariantCulture) + ";state=complete;transport=bulk";
            SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "ok", report));
        }

        // DIAG_BLOB|corrId|blobId|index|count|hexPayload — inbound chunk reassembly (net-new;
        // outbound SNAPSHOT_CHUNK existed, inbound did not). Each chunk is an independent
        // command with its own corrId and its own reply, so the controller's single-reader
        // correlation is satisfied per frame.
        private static void HandleDiagBlob(BridgeCommand command)
        {
            if (command.Parts.Length < 6)
            {
                SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "err", "DIAG_BLOB needs blobId|index|count|hexPayload"));
                return;
            }

            string blobId = command.Parts[2];
            if (blobId.StartsWith("nav-", StringComparison.Ordinal))
            {
                int navIndex, navCount;
                byte[] complete;
                bool accepted = int.TryParse(command.Parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out navIndex)
                    && int.TryParse(command.Parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out navCount)
                    && sNavBlobs.Add(blobId, navIndex, navCount, command.Parts[5], out complete);
                // Never touch sBlob* or sLastBlob*: a probe upload may be in flight concurrently.
                SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, accepted ? "ok" : "err",
                    accepted ? "navigation chunk accepted" : "navigation chunk refused"));
                return;
            }
            int index = int.Parse(command.Parts[3], CultureInfo.InvariantCulture);
            int count = int.Parse(command.Parts[4], CultureInfo.InvariantCulture);
            string hexPayload = command.Parts[5];

            if (index == 0)
            {
                sBlobId = blobId;
                sBlobCount = count;
                sBlobReceived = 0;
                sBlobHex = new StringBuilder();
            }
            else if (sBlobHex == null || sBlobId != blobId)
            {
                SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "err", "no upload in progress for blobId=" + blobId + " (send index 0 first)"));
                return;
            }
            else if (index != sBlobReceived)
            {
                SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "err", "out-of-order chunk: got index=" + index.ToString(CultureInfo.InvariantCulture) + " expected " + sBlobReceived.ToString(CultureInfo.InvariantCulture)));
                return;
            }

            sBlobHex.Append(hexPayload);
            sBlobReceived++;

            if (sBlobReceived >= sBlobCount)
            {
                try
                {
                    sLastBlobBytes = BridgeCodec.DecodeHexBytes(sBlobHex.ToString());
                    sLastBlobId = blobId;
                    long checksum = 0;
                    for (int i = 0; i < sLastBlobBytes.Length; i++)
                    {
                        checksum = (checksum + sLastBlobBytes[i]) & 0xFFFFFFFF;
                    }
                    string report = "blobId=" + blobId + ";chunks=" + sBlobCount.ToString(CultureInfo.InvariantCulture)
                        + ";bytes=" + sLastBlobBytes.Length.ToString(CultureInfo.InvariantCulture)
                        + ";checksum=" + checksum.ToString(CultureInfo.InvariantCulture) + ";state=complete";
                    sBlobHex = null;
                    SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "ok", report));
                }
                catch (Exception ex)
                {
                    sBlobHex = null;
                    SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "err", "decode failed: " + ex.GetType().Name + ": " + ex.Message));
                }
            }
            else
            {
                SendLine(BridgeCodec.DiagBlobReport(command.CorrelationId, "ok", "blobId=" + blobId + ";received=" + sBlobReceived.ToString(CultureInfo.InvariantCulture) + "/" + sBlobCount.ToString(CultureInfo.InvariantCulture) + ";state=partial"));
            }
        }

        // DIAG_LOADTEST|corrId — phase-1 gate: Assembly.Load(byte[]) the embedded test
        // assembly and invoke its public static string Run(). Green here = the mono boundary
        // is open and phase-2 (uploaded probes) is worth building. Self-contained: needs no
        // prior DIAG_BLOB upload, so it can run the instant the mod boots.
        private static void HandleDiagLoadTest(BridgeCommand command)
        {
            byte[] bytes;
            try
            {
                bytes = BridgeCodec.DecodeHexBytes(EmbeddedLoadTestAssembly.Hex);
            }
            catch (Exception ex)
            {
                SendLine(BridgeCodec.DiagLoadTestReport(command.CorrelationId, "err", "embedded hex decode failed: " + ex.GetType().Name + ": " + ex.Message));
                return;
            }

            string report = LoadAndRun(bytes, "SimsOnline.HotProbe.EmbeddedLoadTest", "embedded");
            string kind = report.StartsWith("!") ? "err" : "ok";
            SendLine(BridgeCodec.DiagLoadTestReport(command.CorrelationId, kind, report));
        }

        // DIAG_RUN|corrId|typeName — phase-2: load the last uploaded blob and invoke
        // typeName.Run() (public static string). The probe convention is intentionally a bare
        // static method, not a shared interface, so probe .cs files need zero extra references.
        private static void HandleDiagRun(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "DIAG_RUN needs a type name"));
                return;
            }

            string typeName = BridgeCodec.DecodeText(command.Parts[2]);
            if (sLastBlobBytes == null)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "no blob uploaded (DIAG_BLOB first)"));
                return;
            }

            string report = LoadAndRun(sLastBlobBytes, typeName, sLastBlobId == null ? "uploaded" : sLastBlobId);
            string kind = report.StartsWith("!") ? "err" : "ok";
            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagRunReport(command.CorrelationId, kind, report));
        }

        // DIAG_RERUN|corrId — part 2: re-invoke the LAST resolved probe Run() with no
        // re-Assembly.Load / GetType / GetMethod. The cheap inner step of the observe -> mutate ->
        // re-observe loop (mutate live state via APPLY_*, then re-read with a single DIAG_RERUN).
        // Errors if no probe has been loaded this session (DIAG_RUN must come first).
        private static void HandleDiagRerun(BridgeCommand command)
        {
            if (sLastRunMethod == null)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "no probe loaded yet (DIAG_RUN first)"));
                return;
            }

            string report = InvokeRun(sLastRunMethod, sLastRunLabel, sLastRunAsmName, sLastRunTypeName);
            string kind = report.StartsWith("!") ? "err" : "ok";
            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagRunReport(command.CorrelationId, kind, report));
        }

        // DIAG_HANDLERTEST|corrId — / T5b FEASIBILITY SPIKE. Loads the last uploaded blob
        // (a SpikeHandlerSet built with engine-only refs, no shell reference) and invokes
        // RunCtx(object), passing a System.Converter<object[],object> wrapping HandlerBridge.Service.
        // Proves the single load-bearing unknown for the whole shell/handler split: does an
        // mscorlib-generic carrier survive Assembly.Load(byte[]) in TS3 mono and cast cleanly inside
        // the separately-loaded handler, with engine types (Sim) round-tripping back boxed.
        // GREEN: "cast=ok;invoke=ok;role=server;findSim=Sim:<name>". RED (cast=FAILED / !RunCtx threw)
        // => carrier does not unify; fall back to a boxed System.Delegate + DynamicInvoke (same
        // no-shared-types family). Reuses the proven DIAG_BLOB upload path (sLastBlobBytes).
        private static void HandleDiagHandlerTest(BridgeCommand command)
        {
            if (sLastBlobBytes == null)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "no blob uploaded (DIAG_BLOB the SpikeHandlerSet first)"));
                return;
            }

            System.Reflection.Assembly assembly;
            try
            {
                assembly = System.Reflection.Assembly.Load(sLastBlobBytes);
            }
            catch (Exception ex)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "!Assembly.Load threw: " + ex.GetType().FullName + ": " + ex.Message));
                return;
            }

            Type type = assembly.GetType("SimsOnline.Handlers.SpikeHandlerSet");
            if (type == null)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "!type not found: SimsOnline.Handlers.SpikeHandlerSet [asm=" + assembly.FullName + "]"));
                return;
            }

            System.Reflection.MethodInfo runCtx = type.GetMethod(
                "RunCtx",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (runCtx == null)
            {
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "!no public static RunCtx(object) on SpikeHandlerSet"));
                return;
            }

            // The carrier: an mscorlib generic delegate over the shell-side service switch. Boxed to
            // object through Invoke; the handler casts it back to Converter<object[],object>.
            System.Converter<object[], object> svc = new System.Converter<object[], object>(HandlerBridge.Service);

            object result;
            try
            {
                result = runCtx.Invoke(null, new object[] { svc });
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "err", "!RunCtx threw: " + inner.GetType().FullName + ": " + inner.Message));
                return;
            }

            string report = result == null ? "null" : result.ToString();
            string kind = report.StartsWith("!") || report.IndexOf("FAILED") >= 0 ? "err" : "ok";
            SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, kind, "asm=" + assembly.FullName + ";runCtx=" + report));
        }

        // / T5b: the cross-boundary service. Realizes "IBridgeContext" as a verb switch
        // reached through a System.Converter<object[],object> carrier rather than a shared interface
        // (interfaces are the unproven cross-assembly-identity trap). Only mscorlib + engine types
        // cross the boundary; BridgeCommand (shell-internal) never does. Phase B-1 surface; T5c ports
        // the full ~30-verb set. HAZARD: stringly-typed — always pass (ulong)id never bare int.
        // T5c: canonical verb names for the carrier. Shell-side only — the handler can't
        // reference this (no shared types across Assembly.Load), so it passes string literals; these
        // constants make the switch self-documenting and are the contract HandlerSet must match. A
        // handler-side typo falls through to the `default` case below with a clear "unknown verb".
        internal static class HandlerVerbs
        {
            public const string GetRole = "GetRole";
            public const string GetSpeed = "GetSpeed";
            public const string FindSim = "FindSim";
            public const string FindHousehold = "FindHousehold";
            public const string EncodeText = "EncodeText";
            public const string DecodeText = "DecodeText";
            public const string EnqueuePendingPositionApply = "EnqueuePendingPositionApply";
            public const string RepairOrphanedSocializingPosture = "RepairOrphanedSocializingPosture";
            public const string RouteHeld = "RouteHeld";
            public const string WriteMotive = "WriteMotive";
            public const string SendOk = "SendOk";
            public const string SendError = "SendError";
            public const string SendReply = "SendReply";
        }

        internal static class HandlerBridge
        {
            // T5c: typed + arity-checked arg extraction. The carrier is stringly-typed, so without
            // this a wrong arg count is an IndexOutOfRange and a wrong type an opaque InvalidCast.
            // Arg<T> turns both into a precise message naming the verb, arg index, expected vs actual
            // type — the failure surfaces through ProcessCommandLine's outer try/catch as a clean
            // error reply instead of a mystery. (C#2 generics: `is T` / `(T)v` unbox boxed value
            // types fine on .NET 2.)
            private static T Arg<T>(object[] a, string verb, int i)
            {
                if (i >= a.Length)
                {
                    throw new ArgumentException("service verb '" + verb + "' missing arg at index " + i.ToString(CultureInfo.InvariantCulture) +
                        " (call had " + a.Length.ToString(CultureInfo.InvariantCulture) + " element(s) incl. verb)");
                }
                object v = a[i];
                if (!(v is T))
                {
                    throw new ArgumentException("service verb '" + verb + "' arg " + i.ToString(CultureInfo.InvariantCulture) +
                        " expected " + typeof(T).Name + ", got " + (v == null ? "null" : v.GetType().Name));
                }
                return (T)v;
            }

            private delegate object VerbHandler(object[] a, string verb);

            // Explicit table instead of `switch (verb)` so .NET 2 csc never emits a
            // <PrivateImplementationDetails> Dictionary<string, int> static field inside TS3 Mono.
            private static readonly Dictionary<string, VerbHandler> sVerbs = BuildVerbs();

            private static Dictionary<string, VerbHandler> BuildVerbs()
            {
                Dictionary<string, VerbHandler> map = new Dictionary<string, VerbHandler>();
                // authority / state (read-only to handler)
                map.Add(HandlerVerbs.GetRole, delegate(object[] a, string verb) { return sCurrentRole; });
                map.Add(HandlerVerbs.GetSpeed, delegate(object[] a, string verb) { return sCurrentSpeed; });
                // resolution (engine types — shared by ref DLL, castable handler-side)
                map.Add(HandlerVerbs.FindSim, delegate(object[] a, string verb) { return FindSim(Arg<ulong>(a, verb, 1)); });
                map.Add(HandlerVerbs.FindHousehold, delegate(object[] a, string verb) { return FindHousehold(Arg<ulong>(a, verb, 1)); });
                // codec free-text (hex wire encoding stays shell-side; BridgeCodec is internal)
                map.Add(HandlerVerbs.EncodeText, delegate(object[] a, string verb) { return BridgeCodec.EncodeText(Arg<string>(a, verb, 1)); });
                map.Add(HandlerVerbs.DecodeText, delegate(object[] a, string verb) { return BridgeCodec.DecodeText(Arg<string>(a, verb, 1)); });
                // deferred state write (handler can't reach the shell's pending-apply queue)
                map.Add(HandlerVerbs.EnqueuePendingPositionApply, delegate(object[] a, string verb)
                {
                    EnqueuePendingPositionApply(Arg<ulong>(a, verb, 1), Arg<Vector3>(a, verb, 2));
                    return null;
                });
                map.Add(HandlerVerbs.RepairOrphanedSocializingPosture, delegate(object[] a, string verb) { return RepairOrphanedSocializingPosture(Arg<Sim>(a, verb, 1)); });
                // a client route walks this Sim; the position mirror leaves it alone
                map.Add(HandlerVerbs.RouteHeld, delegate(object[] a, string verb) { return IsRouteHeld(Arg<ulong>(a, verb, 1), Arg<Vector3>(a, verb, 2)); });
                map.Add(HandlerVerbs.WriteMotive, delegate(object[] a, string verb)
                {
                    MotiveStateMirror.Write(Arg<Motive>(a, verb, 1), Arg<float>(a, verb, 2));
                    return null;
                });
                // replies: built shell-side so the handler never names BridgeCodec (internal)
                map.Add(HandlerVerbs.SendOk, delegate(object[] a, string verb)
                {
                    SendLine(BridgeCodec.Ok(Arg<string>(a, verb, 1)));
                    return null;
                });
                map.Add(HandlerVerbs.SendError, delegate(object[] a, string verb)
                {
                    SendLine(BridgeCodec.Error(Arg<string>(a, verb, 1), Arg<string>(a, verb, 2)));
                    return null;
                });
                map.Add(HandlerVerbs.SendReply, delegate(object[] a, string verb)
                {
                    SendHandlerReply(Arg<string>(a, verb, 1), Arg<string>(a, verb, 2), Arg<string>(a, verb, 3), Arg<string>(a, verb, 4));
                    return null;
                });
                return map;
            }

            public static object Service(object[] a)
            {
                if (a == null || a.Length < 1 || !(a[0] is string))
                {
                    throw new ArgumentException("service call requires a string verb as arg 0");
                }
                string verb = (string)a[0];
                VerbHandler handler;
                if (sVerbs.TryGetValue(verb, out handler))
                {
                    return handler(a, verb);
                }
                throw new NotSupportedException("unknown service verb: " + verb);
            }
        }

        private delegate string ProbeReplyEncoder(string corrId, string kind, string report);

        private static readonly Dictionary<string, ProbeReplyEncoder> sHandlerReplyEncoders = BuildHandlerReplyEncoders();

        private static Dictionary<string, ProbeReplyEncoder> BuildHandlerReplyEncoders()
        {
            Dictionary<string, ProbeReplyEncoder> map = new Dictionary<string, ProbeReplyEncoder>();
            map.Add("SimStatusProbe", BridgeCodec.SimStatusProbe);
            map.Add("SimMotiveProbe", BridgeCodec.SimMotiveProbe);
            map.Add("SimInteractionQueueProbe", BridgeCodec.SimInteractionQueueProbe);
            map.Add("HouseholdCashProbe", BridgeCodec.HouseholdCashProbe);
            map.Add("SimSkillProbe", BridgeCodec.SimSkillProbe);
            map.Add("SimAutonomyProbe", BridgeCodec.SimAutonomyProbe);
            return map;
        }

        // T5b: kind-switched reply builder so the handler never names BridgeCodec (shell-internal).
        // probeKind selects the wire report shape; corrId/kind/report are the usual triplet.
        private static void SendHandlerReply(string probeKind, string corrId, string kind, string report)
        {
            ProbeReplyEncoder encoder;
            if (probeKind != null && sHandlerReplyEncoders.TryGetValue(probeKind, out encoder))
            {
                SendLine(encoder(corrId, kind, report));
                return;
            }
            SendLine(BridgeCodec.Error(corrId, "unknown reply kind: " + probeKind));
        }

        // T5b: the loaded swappable handler set. Resolved by reflection (by NAME — no shared type):
        // HandlerSet.Names() -> string[]; HandlerSet.Dispatch(name, parts, ctx) -> string. Loaded
        // LAZILY on first hot-command use (NOT at boot) so Assembly.Load + any diagnostic frames
        // never run during the CONNECT/HELLO/SESSION_READY handshake.
        private static System.Reflection.MethodInfo sHandlerDispatch;
        private static System.Converter<object[], object> sHandlerSvc;
        private static bool sHandlerLoadAttempted;
        private static string sHandlerLoadError;
        // T5d: how many handler assemblies have been loaded this session (1 = embedded cold-boot,
        // +1 per RELOAD_HANDLERS). .NET 2 has NO unload, so every reload stays resident; warn past a
        // soft threshold so a long hot-reload session knows to restart TS3 before it bloats.
        private static int sHandlerResidentCount;
        private const int kHandlerResidentWarnAt = 20;

        // Core load: Assembly.Load(bytes) -> find the entry type -> resolve Dispatch -> on success,
        // SWAP the cached dispatch + carrier and register any NEW swappable names the set declares.
        // Shared by the lazy embedded cold-boot load (EnsureHandlerLoaded) and the live RELOAD_HANDLERS
        // path. Runs on the pump (single-threaded); command processing is synchronous within
        // BridgeAlarmTick, so reassigning sHandlerDispatch here is atomic w.r.t. dispatch — no other
        // command can be mid-Invoke. Returns true on success; on failure leaves the prior handler (if
        // any) intact and sets `error`. entryTypeName lets a reloaded build override the type name.
        private static bool LoadHandlerAssembly(byte[] bytes, string entryTypeName, out string error)
        {
            error = null;
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.Load(bytes);
                Type type = asm.GetType(entryTypeName);
                if (type == null)
                {
                    error = "type not found " + entryTypeName;
                    return false;
                }

                System.Reflection.MethodInfo dispatchM = type.GetMethod(
                    "Dispatch", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (dispatchM == null)
                {
                    error = "Dispatch() not found on " + entryTypeName;
                    return false;
                }

                // Resolve Names() too (optional) so a reload can ADD swappable commands. A name that
                // collides with a shell-permanent command is skipped (never shadow the shell).
                System.Reflection.MethodInfo namesM = type.GetMethod(
                    "Names", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                // Swap is the last step, after every resolve succeeded — a half-loaded set never
                // becomes live. sHandlerSvc points at the shell's own Service, so it is build-stable;
                // reassign anyway for clarity.
                sHandlerSvc = new System.Converter<object[], object>(HandlerBridge.Service);
                sHandlerDispatch = dispatchM;
                sHandlerResidentCount++;

                if (namesM != null && sDispatch != null)
                {
                    string[] names = (string[])namesM.Invoke(null, null);
                    if (names != null)
                    {
                        for (int i = 0; i < names.Length; i++)
                        {
                            string name = names[i];
                            if (name == null || name.Length == 0)
                            {
                                continue;
                            }
                            BridgeHandler existing;
                            if (sDispatch.TryGetValue(name, out existing) && existing != DispatchToHandler)
                            {
                                continue;   // shell-permanent command — never let a handler shadow it
                            }
                            sDispatch[name] = DispatchToHandler;
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // Lazy-load the embedded handler assembly on the pump, on FIRST hot-command use. Attempted at
        // most once (sHandlerLoadAttempted); a failure is recorded in sHandlerLoadError and reported
        // against the triggering command's corrId — never as an unsolicited frame. Returns true when
        // the handler dispatch is ready. NO sends on the success path (the handler sends its own
        // reply); this keeps the handshake stream clean.
        private static bool EnsureHandlerLoaded()
        {
            if (sHandlerDispatch != null)
            {
                return true;
            }
            if (sHandlerLoadAttempted)
            {
                return false;   // already failed once; sHandlerLoadError holds the reason
            }
            sHandlerLoadAttempted = true;

            byte[] bytes;
            try
            {
                bytes = BridgeCodec.DecodeHexBytes(EmbeddedHandlerAssembly.Hex);
            }
            catch (Exception ex)
            {
                sHandlerLoadError = "embedded hex decode failed: " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }

            string error;
            if (!LoadHandlerAssembly(bytes, EmbeddedHandlerAssembly.EntryTypeName, out error))
            {
                sHandlerLoadError = error;
                return false;
            }
            return true;
        }

        // Shell-side BridgeHandler for every swappable command (registered by name in BuildDispatch).
        // Lazy-loads the handler assembly on first use, then forwards the command into it via the
        // reflection-resolved Dispatch + the Converter carrier. All errors carry the command's corrId.
        private static void DispatchToHandler(BridgeCommand command)
        {
            if (!EnsureHandlerLoaded())
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "handler-load-failed: " + (sHandlerLoadError != null ? sHandlerLoadError : "unknown")));
                return;
            }

            try
            {
                object result = sHandlerDispatch.Invoke(null, new object[] { command.Name, command.Parts, sHandlerSvc });
                // An explicit absolute autonomy write supersedes a snapshot-owned increment.
                // Its scalar handler has already balanced the count on enable.
                if (sCurrentRole == "client" && command.Name == "APPLY_AUTONOMY" && command.Parts.Length == 4)
                {
                    ulong id;
                    if (UInt64.TryParse(command.Parts[2], out id))
                    {
                        RemoveGuardedPosition(id);
                        if (String.Equals(result as string, "ok", StringComparison.Ordinal))
                            sSnapshotGuardIncrements.Remove(id);
                    }
                }
                // The handler sent its own wire reply via the SendReply verb. The returned dispatch
                // breadcrumb ("ok"/"err:...") is informational only; the err reply already went out.
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                SendLine(BridgeCodec.Error(command.CorrelationId, "handler threw: " + inner.GetType().FullName + ": " + inner.Message));
            }
        }

        // RELOAD_HANDLERS|corrId[|hexEntryTypeName] — / T5d, the live hot-swap payoff. Loads
        // the LAST DIAG_BLOB-uploaded bytes as a NEW handler assembly and atomically swaps the cached
        // dispatch, so editing a Handlers/*.cs and reloading changes live behavior with NO TS3 restart.
        // Runs on the pump (synchronous, single-threaded) so the swap can't race an in-flight dispatch.
        // Dev-gated by posture (same as the rest of the DIAG_* / hot surface). NO unload in .NET 2 —
        // each reload is a fresh uniquely-named resident assembly; we warn past a soft count threshold.
        private static void HandleReloadHandlers(BridgeCommand command)
        {
            if (sLastBlobBytes == null)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "RELOAD_HANDLERS: no blob uploaded (DIAG_BLOB the handler DLL first)"));
                return;
            }

            // Optional hex-encoded entry type name (default: the standard HandlerSet). Lets a renamed
            // entry type be reloaded without a shell change.
            string entryTypeName = "SimsOnline.Handlers.HandlerSet";
            if (command.Parts.Length >= 3 && command.Parts[2].Length > 0)
            {
                entryTypeName = BridgeCodec.DecodeText(command.Parts[2]);
            }

            string error;
            if (!LoadHandlerAssembly(sLastBlobBytes, entryTypeName, out error))
            {
                // Prior handler (if any) is left intact — a failed reload does not break live dispatch.
                SendLine(BridgeCodec.Error(command.CorrelationId, "RELOAD_HANDLERS failed: " + error));
                return;
            }

            // Success: clear the one-shot lazy-load latch so EnsureHandlerLoaded reflects the new state,
            // and report the new resident count (+ a soft warning when it climbs).
            sHandlerLoadAttempted = true;
            sHandlerLoadError = null;
            string report = "reloaded ok; entryType=" + entryTypeName + "; bytes=" +
                sLastBlobBytes.Length.ToString(CultureInfo.InvariantCulture) + "; resident=" +
                sHandlerResidentCount.ToString(CultureInfo.InvariantCulture);
            if (sHandlerResidentCount >= kHandlerResidentWarnAt)
            {
                report += "; WARNING: " + sHandlerResidentCount.ToString(CultureInfo.InvariantCulture) +
                    " handler assemblies resident (no .NET2 unload) — restart TS3 to reclaim";
            }
            SendLine(BridgeCodec.DiagRunReport(command.CorrelationId, "ok", report));
        }

        // Shared load+invoke. Returns the probe's Run() output prefixed with assembly info, or
        // a "!"-prefixed diagnostic (the caller maps "!" to err). Everything is try/caught: a
        // probe must never crash the pump silently — but note a hard native crash inside probe
        // code WILL take the TS3 session down (documented, dev-only, acceptable).
        // Probes by content: the same bytes (bridgectl stamps a probe with its source's hash and reuses the build) are
        // loaded once and rerun. Every Assembly.Load stays in the domain for good (.NET 2 cannot unload), and the server's
        // interpreter crashed twice after long runs of probes (2026-10-14/15, AV at TS3W RVA 0xa5101f); DIAG_STATE's
        // probeLoads/probeReuses say whether a crash tracks the count.
        private static readonly Dictionary<string, System.Reflection.Assembly> sProbeAssemblies = new Dictionary<string, System.Reflection.Assembly>();
        private static long sProbeLoads;
        private static long sProbeReuses;

        private static string ProbeKey(byte[] bytes)
        {
            ulong hash = 14695981039346656037UL; // FNV-1a 64
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 1099511628211UL;
            }

            return bytes.Length.ToString(CultureInfo.InvariantCulture) + ":" + hash.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static string LoadAndRun(byte[] bytes, string typeName, string label)
        {
            System.Reflection.Assembly assembly;
            string key = ProbeKey(bytes);
            if (sProbeAssemblies.TryGetValue(key, out assembly))
            {
                sProbeReuses++;
            }
            else
            {
                try
                {
                    assembly = System.Reflection.Assembly.Load(bytes);
                }
                catch (Exception ex)
                {
                    return "!Assembly.Load threw: " + ex.GetType().FullName + ": " + ex.Message;
                }

                sProbeAssemblies[key] = assembly;
                sProbeLoads++;
            }

            string asmName;
            try
            {
                asmName = assembly.FullName;
            }
            catch (Exception ex)
            {
                asmName = "(FullName threw " + ex.GetType().Name + ")";
            }

            Type type;
            try
            {
                type = assembly.GetType(typeName);
            }
            catch (Exception ex)
            {
                return "!GetType(" + typeName + ") threw: " + ex.GetType().Name + ": " + ex.Message + " [asm=" + asmName + "]";
            }
            if (type == null)
            {
                return "!type not found: " + typeName + " [asm=" + asmName + "]";
            }

            System.Reflection.MethodInfo run = type.GetMethod(
                "Run",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (run == null)
            {
                return "!no public static Run() on " + typeName + " [asm=" + asmName + "]";
            }

            // part 2: cache the resolved method so DIAG_RERUN can re-invoke it without
            // re-loading. Set BEFORE invoke so even a throwing probe is re-runnable after a fix
            // to the live state it reads.
            sLastRunMethod = run;
            sLastRunTypeName = typeName;
            sLastRunLabel = label;
            sLastRunAsmName = asmName;

            return InvokeRun(run, label, asmName, typeName);
        }

        // invoke a resolved probe Run() and format the report line. Shared by the
        // initial DIAG_RUN (via LoadAndRun) and DIAG_RERUN. Same try/catch contract: a "!"-prefixed
        // string maps to err; a hard native crash still takes the session down (documented).
        private static string InvokeRun(System.Reflection.MethodInfo run, string label, string asmName, string typeName)
        {
            object result;
            try
            {
                result = run.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                return "!Run() threw: " + inner.GetType().FullName + ": " + inner.Message + " [asm=" + asmName + "]";
            }

            return "loaded=" + label + ";asm=" + asmName + ";type=" + typeName
                + ";run=" + (result == null ? "null" : result.ToString());
        }

        // Path navigation: field first (base-chain), then property getter — the operator named
        // the member explicitly, so a getter call is an informed choice here (NOT in recursion).
        private static object GetMemberValue(object target, string memberName)
        {
            if (target == null)
            {
                return null;
            }

            try
            {
                for (Type type = target.GetType(); type != null; type = type.BaseType)
                {
                    System.Reflection.FieldInfo field = type.GetField(
                        memberName,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (field != null)
                    {
                        return field.GetValue(target);
                    }
                }

                for (Type type = target.GetType(); type != null; type = type.BaseType)
                {
                    System.Reflection.PropertyInfo property = type.GetProperty(
                        memberName,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (property != null && property.CanRead)
                    {
                        return property.GetValue(target, null);
                    }
                }
            }
            catch (Exception)
            {
                // DIAG_WALK: a member that cannot be read walks as null, and the report shows that.
            }

            return null;
        }

        private static bool IsWalkLeaf(object value)
        {
            if (value == null)
            {
                return true;
            }

            Type type = value.GetType();
            return type.IsPrimitive || type.IsEnum || value is string || value is ObjectGuid || value is Vector3 || value is DateTime;
        }

        private static void WalkFields(StringBuilder report, string prefix, object target, int depthLeft, ref int nodes, int maxNodes, List<object> visited)
        {
            if (target == null || depthLeft <= 0 || nodes >= maxNodes)
            {
                return;
            }

            Type targetType = target.GetType();
            if (!targetType.IsValueType)
            {
                for (int i = 0; i < visited.Count; i++)
                {
                    if (object.ReferenceEquals(visited[i], target))
                    {
                        report.Append("\n").Append(prefix).Append(" = [cycle]");
                        return;
                    }
                }

                visited.Add(target);
            }

            for (Type type = targetType; type != null; type = type.BaseType)
            {
                System.Reflection.FieldInfo[] fields = type.GetFields(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (nodes >= maxNodes)
                    {
                        return;
                    }

                    nodes++;
                    System.Reflection.FieldInfo field = fields[i];
                    string label = prefix.Length > 0 ? prefix + "." + field.Name : field.Name;
                    object value;
                    try
                    {
                        value = field.GetValue(target);
                    }
                    catch (Exception ex)
                    {
                        report.Append("\n").Append(label).Append(" = !").Append(ex.GetType().Name);
                        continue;
                    }

                    if (IsWalkLeaf(value))
                    {
                        report.Append("\n").Append(label).Append(" = ").Append(value == null ? "null" : value.ToString());
                    }
                    else
                    {
                        report.Append("\n").Append(label).Append(" : ").Append(value.GetType().Name);
                        if (depthLeft > 1)
                        {
                            WalkFields(report, label, value, depthLeft - 1, ref nodes, maxNodes, visited);
                        }
                    }
                }
            }
        }

        private static void HandleDiagCaptureInteraction(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                throw new InvalidOperationException("DIAG_CAPTURE_INTERACTION requires a Sim object id.");
            }

            ulong simObjectId = ulong.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            Sim sim = FindSim(simObjectId);
            if (sim == null)
            {
                SendLine(BridgeCodec.DiagInteractionBundleReport(command.CorrelationId, "err", "sim=" + simObjectId.ToString(CultureInfo.InvariantCulture) + ";error=not-found"));
                return;
            }

            string queueRole;
            bool transition;
            InteractionInstance interaction = TrySelectDiagInteraction(sim, out queueRole, out transition);

            if (interaction == null)
            {
                SendLine(BridgeCodec.DiagInteractionBundleReport(command.CorrelationId, "err", "sim=" + simObjectId.ToString(CultureInfo.InvariantCulture) + ";error=no-interaction"));
                return;
            }

            string report = CaptureInteractionBundle(sim, simObjectId, interaction, queueRole, transition);
            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagInteractionBundleReport(command.CorrelationId, "ok", report));
        }

        private static void HandleDiagInteractionState(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                throw new InvalidOperationException("DIAG_INTERACTION_STATE requires a Sim object id.");
            }

            ulong simObjectId = ulong.Parse(command.Parts[2], CultureInfo.InvariantCulture);
            string watchedBookId = string.Empty;
            if (command.Parts.Length >= 4 && command.Parts[3] != null && command.Parts[3].Length > 0 && command.Parts[3] != "-")
            {
                watchedBookId = BridgeCodec.DecodeText(command.Parts[3]);
            }

            Sim sim = FindSim(simObjectId);
            if (sim == null)
            {
                SendLine(BridgeCodec.DiagInteractionStateReport(command.CorrelationId, "err", "sim=" + simObjectId.ToString(CultureInfo.InvariantCulture) + ";error=not-found"));
                return;
            }

            string report = BuildDiagInteractionStateReport(sim, simObjectId, watchedBookId);
            SendChunkedSnapshot(command.CorrelationId, BridgeCodec.DiagInteractionStateReport(command.CorrelationId, "ok", report));
        }

        private static InteractionInstance TrySelectDiagInteraction(Sim sim, out string queueRole, out bool transition)
        {
            queueRole = "none";
            transition = false;
            if (sim == null || sim.InteractionQueue == null)
            {
                return null;
            }

            InteractionQueue queue = sim.InteractionQueue;
            InteractionInstance interaction = null;
            try
            {
                interaction = sim.CurrentInteraction;
                if (interaction != null)
                {
                    queueRole = "current";
                }
            }
            catch
            {
                // Diagnostic read: an unreadable slot falls through to the next one.
            }

            if (interaction == null)
            {
                try
                {
                    interaction = queue.RunningInteraction;
                    if (interaction != null)
                    {
                        queueRole = "running";
                    }
                }
                catch
                {
                    // Diagnostic read: an unreadable slot falls through to the next one.
                }
            }

            if (interaction == null)
            {
                try
                {
                    interaction = queue.TransitionInteraction;
                    if (interaction != null)
                    {
                        queueRole = "transition";
                        transition = true;
                    }
                }
                catch
                {
                    // Diagnostic read: an unreadable slot falls through to the next one.
                }
            }

            if (interaction == null)
            {
                try
                {
                    interaction = queue.GetHeadInteraction();
                    if (interaction != null)
                    {
                        queueRole = "head";
                    }
                }
                catch
                {
                    // Diagnostic read: an unreadable head leaves queueRole none, which the report shows.
                }
            }

            return interaction;
        }

        private static string BuildDiagInteractionStateReport(Sim sim, ulong simObjectId, string watchedBookId)
        {
            StringBuilder report = new StringBuilder();
            AppendBundleRaw(report, "sim", simObjectId.ToString(CultureInfo.InvariantCulture));
            AppendBundleText(report, "name", SafeDiag(delegate { return sim.FullName; }));
            AppendBundleRaw(report, "role", sCurrentRole);
            AppendBundleRaw(report, "inWorld", SafeIsInWorld().ToString());
            AppendBundleRaw(report, "tick", SafeTick().ToString(CultureInfo.InvariantCulture));
            AppendBundleText(report, "postureType", SafeDiag(delegate { return sim.Posture == null ? string.Empty : sim.Posture.GetType().FullName; }));
            AppendBundleRaw(report, "postureContainerObjectId", TryGetPostureContainerObjectId(sim));
            AppendBundleRaw(report, "queueCount", SafeDiag(delegate { return sim.InteractionQueue == null ? "null" : sim.InteractionQueue.Count.ToString(CultureInfo.InvariantCulture); }));

            string queueRole;
            bool transition;
            InteractionInstance interaction = TrySelectDiagInteraction(sim, out queueRole, out transition);
            AppendDiagInteractionFields(report, sim, interaction, queueRole, transition);

            Book activeBook = interaction == null ? null : interaction.Target as Book;
            Book watchBook = null;
            if (watchedBookId != null && watchedBookId.Length > 0)
            {
                if (IsBookDataId(activeBook, watchedBookId))
                {
                    watchBook = activeBook;
                }
                else
                {
                    watchBook = TryFindInventoryBookByDataId(sim, watchedBookId);
                }
            }
            else if (activeBook != null)
            {
                watchBook = activeBook;
            }

            AppendBundleRaw(report, "watchBookFound", watchBook == null ? "0" : "1");
            if (watchBook == null)
            {
                AppendBundleRaw(report, "watchBookId", watchedBookId == null ? string.Empty : watchedBookId);
                AppendBundleRaw(report, "watchBookObjectId", string.Empty);
                AppendBundleRaw(report, "watchBookProgressNormalized", string.Empty);
                AppendBundleRaw(report, "watchBookLength", string.Empty);
            }
            else
            {
                AppendBookProgressFields(report, "watchBook", sim, watchBook);
            }

            return report.ToString();
        }

        private static void AppendDiagInteractionFields(StringBuilder report, Sim sim, InteractionInstance interaction, string queueRole, bool transition)
        {
            AppendBundleRaw(report, "activeQueueRole", queueRole);
            AppendBundleRaw(report, "activeIsTransition", transition.ToString());
            if (interaction == null)
            {
                AppendBundleRaw(report, "activeInteractionId", string.Empty);
                AppendBundleText(report, "activeInteractionKey", string.Empty);
                AppendBundleText(report, "activeInteractionType", string.Empty);
                AppendBundleRaw(report, "activeTargetObjectId", string.Empty);
                AppendBundleText(report, "activeTargetType", string.Empty);
                AppendBundleRaw(report, "activeBookId", string.Empty);
                AppendBundleRaw(report, "activeProgressNormalized", string.Empty);
                return;
            }

            AppendBundleRaw(report, "activeInteractionId", SafeDiag(delegate { return interaction.Id.ToString(CultureInfo.InvariantCulture); }));
            AppendBundleText(report, "activeInteractionKey", SafeDiag(delegate { return interaction.InteractionDefinition == null ? string.Empty : interaction.InteractionDefinition.GetType().FullName; }));
            AppendBundleText(report, "activeInteractionType", SafeDiag(delegate { return interaction.GetType().FullName; }));
            AppendBundleRaw(report, "activeTargetObjectId", SafeDiag(delegate { return interaction.Target == null ? string.Empty : interaction.Target.ObjectId.Value.ToString(CultureInfo.InvariantCulture); }));
            AppendBundleText(report, "activeTargetType", SafeDiag(delegate { return interaction.Target == null ? string.Empty : interaction.Target.GetType().FullName; }));

            Book activeBook = interaction.Target as Book;
            if (activeBook == null)
            {
                AppendBundleRaw(report, "activeBookId", string.Empty);
                AppendBundleRaw(report, "activeProgressNormalized", string.Empty);
            }
            else
            {
                AppendBundleRaw(report, "activeBookId", activeBook.Data == null ? string.Empty : activeBook.Data.ID);
                AppendBundleRaw(report, "activeProgressNormalized", TryReadBookProgress(sim, activeBook));
            }
        }

        private static void AppendBookProgressFields(StringBuilder report, string prefix, Sim sim, Book book)
        {
            AppendBundleRaw(report, prefix + "Id", book.Data == null ? string.Empty : book.Data.ID);
            AppendBundleRaw(report, prefix + "ObjectId", SafeDiag(delegate { return book.ObjectId.Value.ToString(CultureInfo.InvariantCulture); }));
            AppendBundleRaw(report, prefix + "ProgressNormalized", TryReadBookProgress(sim, book));
            AppendBundleRaw(report, prefix + "Length", book.Data == null ? string.Empty : book.Data.Length.ToString(CultureInfo.InvariantCulture));
        }

        private static string TryReadBookProgress(Sim sim, Book book)
        {
            if (sim == null || book == null || book.Data == null)
            {
                return string.Empty;
            }

            try
            {
                ReadBookData readData;
                if (sim.ReadBookDataList == null || !sim.ReadBookDataList.TryGetValue(book.Data.ID, out readData) || readData == null)
                {
                    return string.Empty;
                }

                if (book.Data.Length <= 0)
                {
                    return string.Empty;
                }

                float progress = readData.CurrentPage / (float)book.Data.Length;
                if (float.IsNaN(progress) || float.IsInfinity(progress))
                {
                    return string.Empty;
                }

                if (progress < 0f)
                {
                    progress = 0f;
                }
                else if (progress > 1f)
                {
                    progress = 1f;
                }

                return Float(progress);
            }
            catch (Exception ex)
            {
                return "!" + ex.GetType().Name;
            }
        }

        private static Book TryFindInventoryBookByDataId(Sim sim, string bookId)
        {
            if (sim == null || sim.Inventory == null || bookId == null || bookId.Length == 0)
            {
                return null;
            }

            foreach (Book book in Sims3.Gameplay.Queries.GetObjects<Book>())
            {
                if (book == null || book.Data == null || book.Data.ID != bookId)
                {
                    continue;
                }

                try
                {
                    if (sim.Inventory.Contains(book))
                    {
                        return book;
                    }
                }
                catch
                {
                    // Diagnostic read: a book that cannot be checked is skipped.
                }
            }

            return null;
        }

        private static bool IsBookDataId(Book book, string bookId)
        {
            return book != null && book.Data != null && book.Data.ID == bookId;
        }

        private static void ResolveCaptureContextForInstance(Sim sim, InteractionInstance interaction, out string queueRole, out bool transition)
        {
            queueRole = "none";
            transition = false;
            if (sim == null || interaction == null || sim.InteractionQueue == null)
            {
                return;
            }

            InteractionQueue queue = sim.InteractionQueue;
            try
            {
                if (object.ReferenceEquals(interaction, sim.CurrentInteraction))
                {
                    queueRole = "current";
                }
                else if (object.ReferenceEquals(interaction, queue.RunningInteraction))
                {
                    queueRole = "running";
                }
                else if (object.ReferenceEquals(interaction, queue.TransitionInteraction))
                {
                    queueRole = "transition";
                    transition = true;
                }
                else if (object.ReferenceEquals(interaction, queue.GetHeadInteraction()))
                {
                    queueRole = "head";
                }
            }
            catch
            {
                SwallowedErrors.Note();
            }

            if (!transition)
            {
                try
                {
                    transition = object.ReferenceEquals(interaction, queue.TransitionInteraction);
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }
        }

        // emit a full InteractionReplayBundle on the bridge for production mirroring.
        private static void SendInteractionReplayQueuedEvent(Sim sim, ulong simObjectId, InteractionInstance interaction)
        {
            if (interaction == null)
            {
                return;
            }

            string queueRole;
            bool transition;
            ResolveCaptureContextForInstance(sim, interaction, out queueRole, out transition);
            string report = CaptureInteractionBundle(sim, simObjectId, interaction, queueRole, transition);
            SendLine(BridgeCodec.EventInteractionReplayQueued(report));
        }

        private static string CaptureInteractionBundle(Sim sim, ulong simObjectId, InteractionInstance interaction, string queueRole, bool transition)
        {
            StringBuilder report = new StringBuilder();
            string interactionKey = SafeDiag(delegate { return interaction.InteractionDefinition == null ? string.Empty : interaction.InteractionDefinition.GetType().FullName; });
            string instanceType = SafeDiag(delegate { return interaction.GetType().FullName; });
            string targetObjectId = "0";
            string targetObjectType = string.Empty;
            Vector3 targetPosition = Vector3.Zero;
            bool hasTargetPosition = false;

            try
            {
                Vector3 destination = interaction.GetTargetPosition();
                if (IsFiniteInWorldPosition(destination))
                {
                    targetPosition = destination;
                    hasTargetPosition = true;
                }
            }
            catch
            {
                SwallowedErrors.Note();
            }

            try
            {
                if (interaction.Target != null)
                {
                    targetObjectId = interaction.Target.ObjectId.Value.ToString(CultureInfo.InvariantCulture);
                    targetObjectType = interaction.Target.GetType().FullName;
                    if (!hasTargetPosition)
                    {
                        Vector3 targetPos = interaction.Target.Position;
                        if (IsFiniteInWorldPosition(targetPos))
                        {
                            targetPosition = targetPos;
                            hasTargetPosition = true;
                        }
                    }
                }
            }
            catch
            {
                SwallowedErrors.Note();
            }

            string priorityLevel = string.Empty;
            string priorityValue = "0";
            try
            {
                InteractionPriority priority = interaction.GetPriority();
                priorityLevel = priority.Level.ToString();
                priorityValue = Float(priority.Value);
            }
            catch (Exception ex)
            {
                priorityLevel = "!" + ex.GetType().Name;
            }

            AppendBundleRaw(report, "version", "1");
            AppendBundleRaw(report, "actorObjectId", simObjectId.ToString(CultureInfo.InvariantCulture));
            AppendBundleRaw(report, "interactionId", SafeDiag(delegate { return interaction.Id.ToString(CultureInfo.InvariantCulture); }));
            AppendBundleText(report, "interactionKey", interactionKey);
            AppendBundleText(report, "interactionInstanceType", instanceType);
            AppendBundleText(report, "interactionDefinitionType", interactionKey);
            AppendBundleRaw(report, "targetObjectId", targetObjectId);
            AppendBundleText(report, "targetObjectType", targetObjectType);
            AppendBundleRaw(report, "hasTargetPosition", hasTargetPosition ? "1" : "0");
            AppendBundleRaw(report, "x", Float(targetPosition.x));
            AppendBundleRaw(report, "y", Float(targetPosition.y));
            AppendBundleRaw(report, "z", Float(targetPosition.z));
            AppendBundleText(report, "priorityLevel", priorityLevel);
            AppendBundleRaw(report, "priorityValue", priorityValue);
            AppendBundleRaw(report, "isUserDirected", IsInteractionUserDirected(interaction).ToString());
            AppendBundleRaw(report, "isAutonomous", SafeDiag(delegate { return interaction.Autonomous.ToString(); }));
            AppendBundleRaw(report, "isTransitionInteraction", transition.ToString());
            AppendBundleRaw(report, "queueRole", queueRole);
            AppendBundleText(report, "postureType", SafeDiag(delegate { return sim.Posture == null ? string.Empty : sim.Posture.GetType().FullName; }));
            AppendBundleRaw(report, "postureContainerObjectId", TryGetPostureContainerObjectId(sim));
            AppendBundleRaw(report, "hostTick", SafeTick().ToString(CultureInfo.InvariantCulture));
            AppendBundleText(report, "parameters", FormatInteractionParameters(sim, interaction));
            AppendBundleText(report, "policyHint", ResolveCapturePolicyHint(interactionKey, queueRole, transition));
            return report.ToString();
        }

        private static string TryGetPostureContainerObjectId(Sim sim)
        {
            return SafeDiag(delegate { return ReadPostureContainerObjectId(sim); });
        }

        private static string ReadPostureContainerObjectId(Sim sim)
        {
            if (sim == null || sim.Posture == null)
            {
                return string.Empty;
            }

            IGameObject container = sim.Posture.Container;
            if (container == null)
            {
                return string.Empty;
            }

            return container.ObjectId.Value.ToString(CultureInfo.InvariantCulture);
        }

        private static string ReadDefinitionActionKey(InteractionInstance interaction)
        {
            if (interaction == null || interaction.InteractionDefinition == null)
            {
                return string.Empty;
            }

            InteractionDefinition definition = interaction.InteractionDefinition;
            System.Reflection.FieldInfo field = definition.GetType().GetField(
                "ActionKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (field == null)
            {
                return string.Empty;
            }

            object value = field.GetValue(definition);
            return value == null ? string.Empty : value.ToString();
        }

        private static string FormatInteractionParameters(Sim sim, InteractionInstance interaction)
        {
            return SafeDiag(delegate { return BuildInteractionParameters(sim, interaction); });
        }

        private static string BuildInteractionParameters(Sim sim, InteractionInstance interaction)
        {
            if (interaction == null)
            {
                return string.Empty;
            }

            StringBuilder parts = new StringBuilder();
            AppendParameterPair(parts, "pushedAsContinuation", interaction.PushedAsContinuation.ToString());

            InteractionInstanceParameters parameters = interaction.GetInteractionParameters();
            AppendParameterPair(parts, "autonomous", parameters.Autonomous.ToString());
            AppendParameterPair(parts, "userDirected", parameters.UserDirected.ToString());
            AppendParameterPair(parts, "effectivelyAutonomous", parameters.EffectivelyAutonomous.ToString());
            AppendParameterPair(parts, "continuation", parameters.Continuation.ToString());
            AppendParameterPair(parts, "postureTransition", parameters.PostureTransition.ToString());

            string actionKey = ReadDefinitionActionKey(interaction);
            if (actionKey != null && actionKey.Length > 0)
            {
                AppendParameterPair(parts, "actionKey", actionKey);
            }

            try
            {
                GameObjectHit hit = parameters.Hit;
                Vector3 point = hit.mPoint;
                if (IsFiniteInWorldPosition(point))
                {
                    AppendParameterPair(parts, "hitX", Float(point.x));
                    AppendParameterPair(parts, "hitY", Float(point.y));
                    AppendParameterPair(parts, "hitZ", Float(point.z));
                }
            }
            catch
            {
                SwallowedErrors.Note();
            }

            AppendSeatHintParameters(parts, sim, interaction, parameters);
            AppendBookHintParameter(parts, interaction);
            AppendReadBookProgressParameter(parts, sim, interaction);
            return parts.ToString();
        }

        private static void AppendBookHintParameter(StringBuilder parts, InteractionInstance interaction)
        {
            if (interaction == null)
            {
                return;
            }

            Book book = interaction.Target as Book;
            if (book == null || book.Data == null || book.Data.ID == null || book.Data.ID.Length == 0)
            {
                return;
            }

            AppendParameterPair(parts, "bookId", book.Data.ID);
        }

        private static void AppendReadBookProgressParameter(StringBuilder parts, Sim sim, InteractionInstance interaction)
        {
            if (interaction == null || interaction.InteractionDefinition == null)
            {
                return;
            }

            string interactionKey = interaction.InteractionDefinition.GetType().FullName;
            if (!InteractionReplayApplySorter.IsReadBookTerminalHead(interactionKey))
            {
                return;
            }

            Book book = interaction.Target as Book;
            if (book == null || book.Data == null)
            {
                return;
            }

            try
            {
                float progress = ReadBookData.GetBookProgress(sim, book);
                if (float.IsNaN(progress) || float.IsInfinity(progress))
                {
                    return;
                }

                if (progress < 0f)
                {
                    progress = 0f;
                }
                else if (progress > 1f)
                {
                    progress = 1f;
                }

                AppendParameterPair(parts, "progressNormalized", Float(progress));
            }
            catch
            {
                SwallowedErrors.Note();
            }
        }

        private static void AppendSeatHintParameters(StringBuilder parts, Sim sim, InteractionInstance interaction, InteractionInstanceParameters parameters)
        {
            if (interaction == null || interaction.Target == null)
            {
                return;
            }

            GameObject target = interaction.Target as GameObject;
            if (target == null)
            {
                return;
            }

            SitData seat = TryGetCurrentSeatData(sim, target);
            if (seat == null)
            {
                Vector3 point = Vector3.Zero;
                bool hasPoint = false;
                try
                {
                    point = parameters.Hit.mPoint;
                    hasPoint = IsFiniteInWorldPosition(point) && point != Vector3.Zero;
                }
                catch
                {
                    SwallowedErrors.Note();
                }

                if (!hasPoint && sim != null)
                {
                    point = sim.Position;
                    hasPoint = IsFiniteInWorldPosition(point);
                }

                if (hasPoint)
                {
                    seat = FindSeatClosestToPoint(target, point, true);
                }
            }

            if (seat == null)
            {
                return;
            }

            Slot routingSlot = ResolveDefaultRoutingSlotForSeat(seat);
            AppendParameterPair(parts, "seatArea", seat.Area.ToString());
            AppendParameterPair(parts, "seatContainmentSlot", ((int)seat.ContainmentSlot).ToString(CultureInfo.InvariantCulture));
            AppendParameterPair(parts, "seatRoutingSlot", ((int)routingSlot).ToString(CultureInfo.InvariantCulture));
            AppendParameterPair(parts, "seatIkSuffix", seat.IKSuffix);
        }

        private static SitData TryGetCurrentSeatData(Sim sim, GameObject target)
        {
            if (sim == null || sim.Posture == null)
            {
                return null;
            }

            ISeatPosture seatPosture = sim.Posture as ISeatPosture;
            if (seatPosture == null || seatPosture.Seat == null)
            {
                return null;
            }

            if (seatPosture.Seat.Container == target)
            {
                return seatPosture.Seat;
            }

            return null;
        }

        private static SitData[] GetSitDataArray(GameObject target)
        {
            IHasSeatingGroup seatingGroupHost = target as IHasSeatingGroup;
            if (seatingGroupHost != null && seatingGroupHost.SeatingGroup != null)
            {
                return seatingGroupHost.SeatingGroup.SitDataArray;
            }

            if (target.PartComponent == null)
            {
                return new SitData[0];
            }

            List<PartData> parts = target.PartComponent.GetParts();
            List<SitData> seats = new List<SitData>();
            for (int i = 0; i < parts.Count; i++)
            {
                SitData seat = parts[i] as SitData;
                if (seat != null)
                {
                    seats.Add(seat);
                }
            }

            return seats.ToArray();
        }

        private static SitData FindSeatClosestToPoint(GameObject target, Vector3 point, bool requireEmptyContainment)
        {
            SitData[] seats = GetSitDataArray(target);
            SitData best = null;
            float bestDistance = float.MaxValue;
            ObjectGuid objectId = target.ObjectId;

            for (int i = 0; i < seats.Length; i++)
            {
                SitData seat = seats[i];
                if (seat == null || seat.Container != target)
                {
                    continue;
                }

                if (requireEmptyContainment && Slots.GetContainedObject(objectId, (uint)(int)seat.ContainmentSlot) != ObjectGuid.InvalidObjectGuid)
                {
                    continue;
                }

                Vector3 slotPosition = Slots.GetPositionOfSlot(objectId, (uint)(int)seat.ContainmentSlot);
                float dx = slotPosition.x - point.x;
                float dy = slotPosition.y - point.y;
                float dz = slotPosition.z - point.z;
                float distance = (dx * dx) + (dy * dy) + (dz * dz);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = seat;
                }
            }

            return best;
        }

        private static Slot ResolveDefaultRoutingSlotForSeat(SitData seat)
        {
            if (seat == null || seat.RoutingSlot == null || seat.RoutingSlot.Length == 0)
            {
                return (Slot)0;
            }

            return seat.RoutingSlot[0];
        }

        private static void AppendParameterPair(StringBuilder parts, string key, string value)
        {
            if (value == null || value.Length == 0)
            {
                return;
            }

            if (parts.Length > 0)
            {
                parts.Append(",");
            }

            parts.Append(key);
            parts.Append("=");
            parts.Append(value);
        }

        private static bool TryGetInteractionParameterValue(string interactionParameters, string key, out string value)
        {
            value = string.Empty;
            if (interactionParameters == null || interactionParameters.Length == 0 || key == null || key.Length == 0)
            {
                return false;
            }

            int index = 0;
            while (index < interactionParameters.Length)
            {
                int comma = interactionParameters.IndexOf(',', index);
                if (comma < 0)
                {
                    comma = interactionParameters.Length;
                }

                string pair = interactionParameters.Substring(index, comma - index);
                int equals = pair.IndexOf('=');
                if (equals > 0)
                {
                    string pairKey = pair.Substring(0, equals);
                    if (pairKey == key)
                    {
                        value = pair.Substring(equals + 1);
                        return value.Length > 0;
                    }
                }

                index = comma + 1;
            }

            return false;
        }

        private static void TrySeedReadBookProgress(Sim actor, Book book, string interactionParameters)
        {
            if (actor == null || book == null || book.Data == null)
            {
                return;
            }

            string progressText;
            if (!TryGetInteractionParameterValue(interactionParameters, "progressNormalized", out progressText))
            {
                return;
            }

            float progress;
            try
            {
                progress = float.Parse(progressText, CultureInfo.InvariantCulture);
            }
            catch
            {
                return;
            }

            if (float.IsNaN(progress) || float.IsInfinity(progress))
            {
                return;
            }

            if (progress < 0f)
            {
                progress = 0f;
            }
            else if (progress > 1f)
            {
                progress = 1f;
            }

            BookData data = book.Data;
            if (data.Length <= 0)
            {
                return;
            }

            ReadBookData readData;
            if (!actor.ReadBookDataList.TryGetValue(data.ID, out readData))
            {
                readData = new ReadBookData();
                actor.ReadBookDataList.Add(data.ID, readData);
                readData.BookID = data.ID;
            }

            readData.CurrentPage = progress * (float)data.Length;
        }

        private static string ResolveCapturePolicyHint(string interactionKey, string queueRole, bool transition)
        {
            if (TerminalInteractionFilter.IsNeverReplay(interactionKey))
            {
                return "NeverReplay";
            }

            if (transition || queueRole == "transition")
            {
                return "ForceAlign";
            }

            if (RoutingInteractionFilter.IsRoutingInteraction(interactionKey))
            {
                return "ReplayAsRoute";
            }

            if (TerminalInteractionFilter.IsTerminalReplay(interactionKey))
            {
                return "ReplayExact";
            }

            return string.Empty;
        }

        private static void AppendBundleRaw(StringBuilder report, string key, string value)
        {
            if (report.Length > 0)
            {
                report.Append(";");
            }

            report.Append(key);
            report.Append("=");
            report.Append(value == null ? string.Empty : value);
        }

        private static void AppendBundleText(StringBuilder report, string key, string value)
        {
            AppendBundleRaw(report, key, BridgeCodec.EncodeText(value));
        }

        // read-only re-attach diagnostic — what session-relevant state does the mod
        // hold right now? A re-attached controller starts with empty claim/role maps; this
        // report is how it (or the operator) sees what the previous session left behind.
        // Accepted in any role, like PROBE_SIM_STATUS.
        private static void HandleDiagState(BridgeCommand command)
        {
            string watched = "";
            foreach (ulong simObjectId in sAutonomyWatchLastInteractionIds.Keys)
            {
                if (watched.Length > 0)
                {
                    watched += ",";
                }

                watched += simObjectId.ToString(CultureInfo.InvariantCulture);
            }

            // T5a: dispatch = registered command count, so command-table parity with the
            // controller's BridgeLineCodec.KnownCommands can be checked live (both expected 40
            // after added APPLY_POSITIONS to both; added GATE_AUTONOMY/UNGATE_AUTONOMY).
            int dispatchCount = sDispatch == null ? 0 : sDispatch.Count;

            // command-lifecycle gate registry, each Sim tagged with its engage state, so a
            // live session can confirm "claimed but free until directed" and watch the gate
            // engage/disengage across a command. Format: "<simId>:<gated|free>,...".
            string commandGate = "";
            List<ulong> gatedKeys = sCommandGate.TrackedSims();
            for (int gi = 0; gi < gatedKeys.Count; gi++)
            {
                if (commandGate.Length > 0)
                {
                    commandGate += ",";
                }

                ulong gateSim = gatedKeys[gi];
                commandGate += gateSim.ToString(CultureInfo.InvariantCulture) + ":" + (sCommandGate.IsGated(gateSim) ? "gated" : "free");
            }

            // pumpTicks (bridge pump iterations) alongside the sim tick lets the
            // headless probe distinguish "sim clock paused" from "pump dead" per window state.
            string report = "role=" + sCurrentRole
                + ";inWorld=" + SafeIsInWorld().ToString()
                + ";tick=" + SafeTick().ToString(CultureInfo.InvariantCulture)
                + ";autonomyWatch=" + (watched.Length > 0 ? watched : "(none)")
                + ";commandGate=" + (commandGate.Length > 0 ? commandGate : "(none)")
                + ";pendingOutbound=" + sPendingOutboundLines.Count.ToString(CultureInfo.InvariantCulture)
                + ";pumpTicks=" + sBridgeProbeTicks.ToString(CultureInfo.InvariantCulture)
                + ";pumpRestarts=" + sPumpRestarts.ToString(CultureInfo.InvariantCulture) + ";pumpDead=" + sPumpDead
                + ";ringRestarts=" + sRingRestarts.ToString(CultureInfo.InvariantCulture) + ";ringDead=" + sRingDead
                + ";slowSteps=" + sSlowSteps.ToString(CultureInfo.InvariantCulture) + ";slowMax=" + sSlowMax + ";slowLast=" + sSlowLast + ";slowPart=" + sSlowPart
                + ";slowModule=" + sSlowModule
                + ";pumpTickMaxMs=" + sPumpTickMaxMs.ToString(CultureInfo.InvariantCulture)
                + ";tileQueries=" + WorldRecorder.TileQueryReport()
                + ";routePlans=" + PlanCensus.Status()
                + ";leaving=" + sCopyLeaving.DiagReport() // copies the server despawned mid-walk (CopyLeaving)
                + ";ringDrainMaxMs=" + sRingDrainMaxMs.ToString(CultureInfo.InvariantCulture)
                + ";frames=" + LedgerReport()
                + ";budget=" + LineDelay.Budget.Report()
                + ";playout=" + TransformPlayout.Report()
                + ";baselineTxn=" + BaselineTxnReport()
                + ";ringError=" + SimLinkShadow.RingErrors.ToString(CultureInfo.InvariantCulture) + "/" + (SimLinkShadow.RingLastError ?? "-")
                + ";probeLoads=" + sProbeLoads.ToString(CultureInfo.InvariantCulture) + ";probeReuses=" + sProbeReuses.ToString(CultureInfo.InvariantCulture)
                + ";dispatch=" + dispatchCount.ToString(CultureInfo.InvariantCulture)
                + ";commandedSpeed=" + sCurrentSpeed
                + ";observedSpeed=" + SpeedEnumToWire(Sims3.Gameplay.Gameflow.CurrentGameSpeed);
            if (SafeIsInWorld())
            {
                try
                {
                    DateAndTime clockNow = SimClock.CurrentTime();
                    report += ";clockDay=" + SimClock.DayToInt(clockNow.DayOfWeek).ToString(CultureInfo.InvariantCulture)
                        + ";clockHours=" + SimClock.Hours24.ToString(CultureInfo.InvariantCulture)
                        + ";clockMinutes=" + SimClock.Minutes60.ToString(CultureInfo.InvariantCulture)
                        + ";clockTicks=" + SimClock.CurrentTicks.ToString(CultureInfo.InvariantCulture)
                        + ";clockSets=" + sWorldClockSets.ToString(CultureInfo.InvariantCulture) + "/" + sWorldClockSetsSkipped.ToString(CultureInfo.InvariantCulture)
                        + ";clockLastSetMin=" + (sWorldClockLastDeltaTicks / 37.5f).ToString("0.##", CultureInfo.InvariantCulture)
                        + ";hudClockDueMin=" + HudClockDueMinutes().ToString("0.##", CultureInfo.InvariantCulture)
                        + ";inventories=" + InventoryReport()
                        + ";uses=" + UseReport()
                        + ";refusals=" + RefusalReport();
                }
                catch
                {
                    SwallowedErrors.Note();
                }
            }

            // Last, so the fields before it keep their place: errors the mod swallowed since the game started.
            report += ";" + SwallowedErrors.DiagStateField();
            SendLine(BridgeCodec.DiagStateReport(command.CorrelationId, "ok", report));
        }

        // PROBE_SIM_STATUS (and the rest of the APPLY_*/PROBE_* state family) moved to the swappable
        // handler assembly (T5b Phase B): SimsOnlineServerHostMod/Handlers/HandlerSet.cs. Names are
        // registered from sSwappableCommandNames -> DispatchToHandler, which lazy-loads the embedded
        // handler on first use (EnsureHandlerLoaded). Replies are built shell-side through the
        // SendReply("SimStatusProbe", ...) service verb.

        // Dev tooling: controller-driven in-game toast. Accepted in any role.
        private static void HandleNotify(BridgeCommand command)
        {
            if (command.Parts.Length < 3)
            {
                throw new InvalidOperationException("NOTIFY requires a hex-encoded message.");
            }

            string text = BridgeCodec.DecodeText(command.Parts[2]);
            ShowToast(text);
            SendLine(BridgeCodec.Ok(command.CorrelationId));
        }

        // the last notices this game showed, so a scenario can assert what a player saw.
        // NOTICES|corr|sinceSeq (any role) replies AUTONOMY_PROBE ok with "seq=<last>;lost=<n>;count=<k>"
        // and then one "seq|ms|text" line per notice after sinceSeq (ms = Environment.TickCount when
        // shown; the text's line breaks become spaces). lost counts the notices after sinceSeq that the
        // ring no longer holds.
        private const int NoticeRingSize = 32;
        private static readonly List<string> sNoticeRing = new List<string>();
        private static long sNoticeSeq;

        private static void RecordNotice(string text)
        {
            string flat = (text ?? string.Empty).Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            sNoticeSeq++;
            sNoticeRing.Add(sNoticeSeq.ToString(CultureInfo.InvariantCulture) + "|"
                + System.Environment.TickCount.ToString(CultureInfo.InvariantCulture) + "|" + flat);
            if (sNoticeRing.Count > NoticeRingSize)
            {
                sNoticeRing.RemoveAt(0);
            }
        }

        private static void HandleNotices(BridgeCommand command)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            long since = command.Parts.Length > 2 && command.Parts[2].Length > 0 ? long.Parse(command.Parts[2], c) : 0L;
            long first = sNoticeSeq - sNoticeRing.Count + 1;
            long lost = Math.Max(0L, first - since - 1);
            StringBuilder rows = new StringBuilder();
            int count = 0;
            for (int i = 0; i < sNoticeRing.Count; i++)
            {
                if (first + i > since)
                {
                    rows.Append('\n').Append(sNoticeRing[i]);
                    count++;
                }
            }

            SendLine(BridgeCodec.AutonomyProbe(command.CorrelationId, "ok",
                "seq=" + sNoticeSeq.ToString(c) + ";lost=" + lost.ToString(c) + ";count=" + count.ToString(c) + rows.ToString()));
        }

        // Toasts are best-effort UI sugar; they must never break the bridge pump, so every
        // exception is swallowed. NotificationStyle 1 = kGameMessagePositive (decompile uses
        // the numeric cast; the enum member name is not part of our verified surface).
        private static void ShowToast(string text)
        {
            RecordNotice(text);
            try
            {
                Sims3.UI.StyledNotification.Format format = new Sims3.UI.StyledNotification.Format(text, (Sims3.UI.StyledNotification.NotificationStyle)1);
                Sims3.UI.StyledNotification.Show(format);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }
    }
}
