"""Read the loaded presentation module's report and the presentation session's counters without replaying or resetting
either (the session line: PresentationSession.Report, sync rework piece 1; the walk report's
recovery counts and faulted list: CopyRecovery, piece 2; the replay's apply results and open watermark gaps:
ApplyLedger, piece 3; the walk report's reconcile field with its diverged and unbound lists: CopyReconcile, piece 4; the
retired lines, the attachment split, the streamed set and the rebuilds: StreamedSet and CopyRebuild, piece 5; the walk
report's authority field: CopyAuthority, piece 6)."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
from typing import Any
import uuid

ROOT = Path(__file__).resolve().parent.parent
COUNTERS = ("received", "started", "planFailed", "fromPath", "done", "failed", "exceptions", "puppetRoutes")
TEMPLATE = r'''using System;
using System.Reflection;
using System.Text;
namespace SimsOnline.Scratch
{
    public class PresentationStatusProbe
    {
        public static string Run()
        {
            StringBuilder result = new StringBuilder("ok=true\n");
            try
            {
                Type host = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type candidate = assembly.GetType("SimsOnlineServerHost.ServerHostMain");
                    if (candidate == null) continue;
                    if (host != null) throw new InvalidOperationException("multiple loaded hosts");
                    host = candidate;
                }
                if (host == null) throw new InvalidOperationException("loaded host unavailable");
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type modules = host.Assembly.GetType("SimsOnlineServerHost.PresentationModules");
                MethodInfo report = modules == null ? null : modules.GetMethod("Report", flags);
                FieldInfo role = host.GetField("sCurrentRole", flags);
                if (report == null || report.ReturnType != typeof(string) || report.GetParameters().Length != 0 || role == null)
                    throw new InvalidOperationException("loaded presentation report unavailable");
                result.Append("module|-|").Append(host.Assembly.ManifestModule.ModuleVersionId);
                result.Append("\nrole|-|").Append(role.GetValue(null));
                result.Append("\nobservedTicks|-|").Append(DateTime.UtcNow.Ticks);
                string text = report.Invoke(null, null) as string;
                if (text == null || text.Length > 131072) throw new InvalidOperationException("invalid presentation report");
                result.Append("\nreportHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(text)).Replace("-", ""));
                MethodInfo session = host.GetMethod("PresentationSessionReport", flags);
                if (session != null && session.ReturnType == typeof(string) && session.GetParameters().Length == 0)
                {
                    string sessionText = session.Invoke(null, null) as string;
                    if (sessionText != null && sessionText.Length > 0 && sessionText.Length <= 16384)
                        result.Append("\npresentationSessionHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(sessionText)).Replace("-", ""));
                }
                // ApplyLedger.Report(nowMs) (sync rework piece 3): absent on a shell from before it, not an error.
                FieldInfo ledgerField = host.GetField("sApplyLedger", flags);
                MethodInfo ledgerNow = host.GetMethod("RecoveryNowMs", flags);
                object ledger = ledgerField == null ? null : ledgerField.GetValue(null);
                MethodInfo ledgerReport = ledger == null ? null : ledger.GetType().GetMethod("Report",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[] { typeof(long) }, null);
                if (ledgerReport != null && ledgerReport.ReturnType == typeof(string) && ledgerNow != null
                    && ledgerNow.ReturnType == typeof(long) && ledgerNow.GetParameters().Length == 0)
                {
                    string applyText = ledgerReport.Invoke(ledger, new object[] { ledgerNow.Invoke(null, null) }) as string;
                    if (applyText != null && applyText.Length > 0 && applyText.Length <= 16384)
                        result.Append("\napplyResultsHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(applyText)).Replace("-", ""));
                }
                result.Append("\ncompletedTicks|-|").Append(DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                Exception cause = ex.InnerException ?? ex;
                // The frame that threw: the census's NullReferenceException named no place in four reset failures
                // (three-park-meet x3, park-menu-parity 20261206-011727), so leak B's parked-or-discarded never got read.
                string frame = cause.StackTrace ?? "";
                int cut = frame.IndexOf('\n');
                frame = (cut >= 0 ? frame.Substring(0, cut) : frame).Trim().Replace('|', '/').Replace('\r', ' ');
                result.Append("\nstatusError|-|").Append(cause.GetType().Name).Append(':').Append(cause.Message)
                    .Append(" @ ").Append(frame.Length > 0 ? frame : "-");
            }
            return result.ToString();
        }
    }
}
'''

STACK_READ = r'''                FieldInfo callbackField = modules.GetField("sReport", flags);
                Delegate callback = callbackField == null ? null : callbackField.GetValue(null) as Delegate;
                if (callback == null || callback.Method.DeclaringType == null)
                    throw new InvalidOperationException("active presentation callback unavailable");
                Assembly active = callback.Method.DeclaringType.Assembly;
                Type walks = active.GetType("SimsOnline.Presentation.Walks");
                FieldInfo stackField = walks == null ? null : walks.GetField("sRoutesLastStack", flags);
                string stack = stackField == null ? null : stackField.GetValue(null) as string;
                if (stack == null || stack.Length > 131072)
                    throw new InvalidOperationException("active route stack unavailable");
                result.Append("\nactiveModule|-|").Append(active.GetName().Name);
                result.Append("\nactiveModuleMvid|-|").Append(active.ManifestModule.ModuleVersionId);
                result.Append("\nrouteStackHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(stack)).Replace("-", ""));
'''

TASK_READ = r'''                SimsOnline.Presentation.RouteTaskDetail[] tasks = SimsOnline.Presentation.RouteTaskCensus.DetailsLoaded();
                StringBuilder taskRows = new StringBuilder();
                for (int i = 0; i < tasks.Length; i++)
                {
                    if (i > 0) taskRows.Append('\n');
                    taskRows.Append(tasks[i].Describe());
                    if (taskRows.Length > 131072) throw new InvalidOperationException("retained route detail text exceeds bound");
                }
                result.Append("\nrouteTaskCount|-|").Append(tasks.Length);
                result.Append("\nrouteTasksHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(taskRows.ToString())).Replace("-", ""));
'''

TASK_STACK_READ = r'''                if (tasks.Length > 16) throw new InvalidOperationException("scheduler task stack count exceeds bound");
                Type scheduler = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type candidate = assembly.GetType("ScriptCore.Simulator");
                    if (candidate == null) continue;
                    if (scheduler != null) throw new InvalidOperationException("multiple native task registries");
                    scheduler = candidate;
                }
                MethodInfo lookup = scheduler == null ? null : scheduler.GetMethod("Simulator_GetTaskImpl",
                    BindingFlags.Static | BindingFlags.NonPublic, null, new Type[] { typeof(ulong), typeof(bool) }, null);
                if (lookup == null || lookup.ReturnType != typeof(Sims3.SimIFace.ITask))
                    throw new InvalidOperationException("native pre-initialization task reader unavailable");
                StringBuilder runtimeRows = new StringBuilder();
                for (int i = 0; i < tasks.Length; i++)
                {
                    Sims3.SimIFace.ITask retained = tasks[i].TaskReference as Sims3.SimIFace.ITask;
                    if (retained == null || retained.ObjectId.Value != tasks[i].TaskId)
                        throw new InvalidOperationException("retained task registry identity mismatch");
                    Sims3.SimIFace.ObjectGuid taskId = new Sims3.SimIFace.ObjectGuid(tasks[i].TaskId);
                    Sims3.SimIFace.ITask native = Sims3.SimIFace.Simulator.GetTask(taskId);
                    object preInit = lookup.Invoke(null, new object[] { tasks[i].TaskId, true });
                    string taskStack = Sims3.SimIFace.Simulator.GetObjectStackTrace(taskId);
                    if (taskStack == null) throw new InvalidOperationException("native task stack unavailable");
                    byte[] stackBytes = Encoding.UTF8.GetBytes(taskStack);
                    if (stackBytes.Length > 65536) throw new InvalidOperationException("native task stack text exceeds bound");
                    if (i > 0) runtimeRows.Append('\n');
                    System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
                    runtimeRows.Append(tasks[i].TaskId.ToString(c)).Append('|').Append(tasks[i].Owner.ToString(c)).Append('|')
                        .Append(tasks[i].ModuleMvid).Append('|').Append(native == null ? "0" : "1").Append('|')
                        .Append(object.ReferenceEquals(native, retained) ? "1" : "0").Append('|').Append(preInit == null ? "0" : "1").Append('|')
                        .Append(object.ReferenceEquals(preInit, retained) ? "1" : "0").Append('|')
                        .Append(BitConverter.ToString(stackBytes).Replace("-", ""));
                    if (runtimeRows.Length > 262144) throw new InvalidOperationException("native task runtime detail text exceeds bound");
                }
                result.Append("\nrouteTaskRuntimeHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(runtimeRows.ToString())).Replace("-", ""));
'''


TASK_PORTAL_READ = r'''                FieldInfo reportCallback = modules.GetField("sReport", flags);
                Delegate activeCallback = reportCallback == null ? null : reportCallback.GetValue(null) as Delegate;
                Type activeModule = activeCallback == null ? null : activeCallback.Method.DeclaringType;
                Type attachments = activeModule == null ? null : activeModule.Assembly.GetType("SimsOnline.Presentation.Attachments");
                FieldInfo orderField = attachments == null ? null : attachments.GetField("Order", flags);
                object activeOrder = orderField == null ? null : orderField.GetValue(null);
                if (activeOrder != null)
                {
                    string owners = SimsOnline.Presentation.RouteTaskCensus.DescribeOrder(activeOrder, tasks);
                    result.Append("\nrouteOrderModule|-|").Append(attachments.Assembly.ManifestModule.ModuleVersionId);
                    result.Append("\nrouteOrderHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(owners)).Replace("-", ""));
                }
                Hashtable routeOwners = new Hashtable();
                for (int i = 0; i < tasks.Length; i++) routeOwners[tasks[i].Owner] = true;
                int portalObjects = 0;
                int portalComponentsMissing = 0;
                int portalRows = 0;
                int portalEntriesScanned = 0;
                StringBuilder portalText = new StringBuilder();
                Sims3.Gameplay.Core.Stairs[] stairObjects = tasks.Length == 0 ? new Sims3.Gameplay.Core.Stairs[0]
                    : Sims3.Gameplay.Queries.GetObjects<Sims3.Gameplay.Core.Stairs>();
                if (stairObjects == null || stairObjects.Length > 1024) throw new InvalidOperationException("stair object scan exceeds bound");
                foreach (Sims3.Gameplay.Core.Stairs stairs in stairObjects)
                {
                    portalObjects++;
                    if (stairs == null) throw new InvalidOperationException("missing stair object");
                    object component = stairs.PortalComponent;
                    if (component == null) { portalComponentsMissing++; continue; }
                    FieldInfo sleepersField = null;
                    for (Type type = component.GetType(); type != null && sleepersField == null; type = type.BaseType)
                        sleepersField = type.GetField("mSleepingTasks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (sleepersField == null) throw new InvalidOperationException("stair waiter registry unavailable");
                    IDictionary sleepers = sleepersField.GetValue(component) as IDictionary;
                    if (sleepers == null || sleepers.Count > 1024) throw new InvalidOperationException("invalid stair waiter registry");
                    int scanned = 0;
                    foreach (DictionaryEntry sleeper in sleepers)
                    {
                        if (++scanned > 1024 || ++portalEntriesScanned > 4096 || !(sleeper.Key is Sims3.SimIFace.ObjectGuid))
                            throw new InvalidOperationException("invalid stair waiter owner");
                        ulong owner = ((Sims3.SimIFace.ObjectGuid)sleeper.Key).Value;
                        if (!routeOwners.Contains(owner)) continue;
                        if (sleeper.Value == null) throw new InvalidOperationException("missing stair waiter entry");
                        Type entryType = sleeper.Value.GetType();
                        const BindingFlags entryFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                        FieldInfo taskField = entryType.GetField("mTask", entryFlags);
                        FieldInfo sleepingField = entryType.GetField("mbSleeping", entryFlags);
                        FieldInfo resultField = entryType.GetField("mbResult", entryFlags);
                        if (taskField == null || taskField.FieldType != typeof(Sims3.SimIFace.ObjectGuid)
                            || sleepingField == null || sleepingField.FieldType != typeof(bool)
                            || resultField == null || resultField.FieldType != typeof(bool))
                            throw new InvalidOperationException("stair waiter fields unavailable");
                        ulong task = ((Sims3.SimIFace.ObjectGuid)taskField.GetValue(sleeper.Value)).Value;
                        if (task == 0uL || stairs.ObjectId.Value == 0uL || ++portalRows > 128)
                            throw new InvalidOperationException("invalid stair waiter identity or count");
                        if (portalText.Length > 0) portalText.Append('\n');
                        System.Globalization.CultureInfo culture = System.Globalization.CultureInfo.InvariantCulture;
                        portalText.Append(stairs.ObjectId.Value.ToString(culture)).Append('|').Append(owner.ToString(culture)).Append('|')
                            .Append(task.ToString(culture)).Append('|').Append((bool)sleepingField.GetValue(sleeper.Value) ? "1" : "0").Append('|')
                            .Append((bool)resultField.GetValue(sleeper.Value) ? "1" : "0");
                        if (portalText.Length > 32768) throw new InvalidOperationException("stair waiter text exceeds bound");
                    }
                    if (scanned != sleepers.Count) throw new InvalidOperationException("stair waiter registry changed during read");
                }
                result.Append("\nroutePortalObjects|-|").Append(portalObjects);
                result.Append("\nroutePortalComponentsMissing|-|").Append(portalComponentsMissing);
                result.Append("\nroutePortalWaitersHex|-|").Append(BitConverter.ToString(Encoding.UTF8.GetBytes(portalText.ToString())).Replace("-", ""));
'''


def source(route_stack: bool = False, *, route_tasks: bool = False, route_task_stacks: bool = False,
           route_task_portals: bool = False) -> str:
    route_task_stacks = route_task_stacks or route_task_portals
    route_tasks = route_tasks or route_task_stacks
    if not route_stack and not route_tasks:
        return TEMPLATE
    anchor = r'                result.Append("\ncompletedTicks|-|")'
    if TEMPLATE.count(anchor) != 1:
        raise ValueError("presentation status completion anchor changed")
    extra = ((STACK_READ if route_stack else "") + (TASK_READ if route_tasks else "")
             + (TASK_STACK_READ if route_task_stacks else "") + (TASK_PORTAL_READ if route_task_portals else ""))
    rendered = TEMPLATE.replace(anchor, extra + anchor, 1)
    if route_tasks:
        helper = ROOT / "SimsOnlineServerHostMod/Presentation/RouteTaskCensus.cs"
        body = "\n".join(line for line in helper.read_text(encoding="utf-8-sig").splitlines() if not line.startswith("using "))
        rendered = "using System.Collections;\n" + rendered + "\n" + body + "\n"
    return rendered


def prepare(route_stack: bool = False, *, route_tasks: bool = False, route_task_stacks: bool = False,
            route_task_portals: bool = False) -> Path:
    if __package__:
        from . import probe_source
    else:
        import probe_source  # pyright: ignore[reportImplicitRelativeImport]
    return probe_source.write(ROOT / ".omo/run/act/PresentationStatusProbe.cs", source(
        route_stack, route_tasks=route_tasks, route_task_stacks=route_task_stacks, route_task_portals=route_task_portals))


def parse(fields: dict[Any, Any], *, route_stack: bool = False, route_tasks: bool = False, route_task_stacks: bool = False,
          route_task_portals: bool = False) -> dict[str, Any]:
    route_task_stacks = route_task_stacks or route_task_portals
    route_tasks = route_tasks or route_task_stacks
    tasks: list[dict[str, Any]] = []
    runtime: list[dict[str, Any]] = []
    def one(name):
        rows = fields.get(("-", name), [])
        if len(rows) != 1 or not isinstance(rows[0], str):
            raise ValueError(f"expected one native {name} row")
        return rows[0]

    failed = [str(value) for (_, field), values in fields.items() if field in ("error", "statusError") for value in values]
    if failed or any(field in ("error", "statusError") for _, field in fields):
        # The reason too (the census names its step and the frame that threw), not only that it failed.
        raise ValueError(("native presentation status failed: " + "; ".join(failed))[:400] if failed
                         else "native presentation status failed")
    if one("role") != "client":
        raise ValueError("presentation endpoint is not a client")
    host_module = str(uuid.UUID(one("module")))
    ticks = [one(key) for key in ("observedTicks", "completedTicks")]
    if any(not re.fullmatch(r"[1-9][0-9]{0,18}", value) or int(value) > (1 << 63) - 1 for value in ticks) \
            or int(ticks[1]) < int(ticks[0]):
        raise ValueError("invalid native observation interval")
    def decoded(name):
        hexed = one(name)
        if not hexed or len(hexed) > 262144 or len(hexed) % 2 or not re.fullmatch(r"[0-9a-fA-F]+", hexed):
            raise ValueError("invalid native " + name)
        return bytes.fromhex(hexed).decode("utf-8")

    text = decoded("reportHex")
    header = re.match(r"module=([A-Za-z0-9_.-]+)/loads:([0-9]+)/kinds:([0-9]+)/lastError:", text)
    if header is None or header[1] == "-" or "report-error:" in text:
        raise ValueError("loaded presentation module report unavailable")
    sections = text.split(";routes=")
    if len(sections) != 2:
        raise ValueError("expected one native routes section")
    route_section = sections[1].split(";", 1)[0]
    routes = {}
    for key in COUNTERS:
        values = re.findall(r"(?:^|,)" + key + r":([0-9]+)(?=,|$)", route_section)
        if len(values) != 1 or int(values[0]) > (1 << 63) - 1:
            raise ValueError(f"expected one native route counter {key}")
        routes[key] = int(values[0])
    errors = route_section.split(",lastError:")
    if len(errors) != 2:
        raise ValueError("expected one native route lastError")
    result = {"hostModule": host_module, "role": "client", "observedTicks": ticks[0], "completedTicks": ticks[1],
              "module": header[1], "loads": int(header[2]), "kinds": int(header[3]),
              "routes": routes, "lastError": errors[1], "report": text}
    # A shell from before PresentationSession has no session report: the field is then absent, not an error.
    if ("-", "presentationSessionHex") in fields:
        result["presentationSession"] = session_fields(decoded("presentationSessionHex"))
    # A module from before CopyRecovery has no recovery field: it is then absent, not an error.
    recovery = recovery_fields(text)
    if recovery is not None:
        result["recovery"] = recovery
    # A module from before CopyReconcile has no reconcile field: absent, not an error. Malformed: kept as an error, so
    # the rest of the status still reads.
    try:
        reconcile = reconcile_fields(text)
        if reconcile is not None:
            result["reconcile"] = reconcile
    except ValueError as error:
        result["reconcileError"] = str(error)
    # Piece 5: streamed= (StreamedSet) and rebuilds= (CopyRebuild); piece 6: authority= (CopyAuthority), when the
    # report carries them; malformed: an error.
    for key, read in (("streamed", streamed_fields), ("rebuilds", rebuilds_fields), ("authority", authority_fields)):
        try:
            value = read(text)
            if value is not None:
                result[key] = value
        except ValueError as error:
            result[key + "Error"] = str(error)
    # A shell from before ApplyLedger has no apply results: absent, not an error. Malformed: kept as an error, so the
    # rest of the status still reads.
    if ("-", "applyResultsHex") in fields:
        try:
            result["applyResults"] = apply_results_fields(decoded("applyResultsHex"))
        except ValueError as error:
            result["applyResultsError"] = str(error)
    if route_stack:
        if one("activeModule") != header[1]:
            raise ValueError("route stack module differs from the reported active module")
        result["activeModuleMvid"] = str(uuid.UUID(one("activeModuleMvid")))
        result["routeStack"] = decoded("routeStackHex")
    if route_tasks:
        count = one("routeTaskCount")
        if not re.fullmatch(r"0|[1-9][0-9]{0,6}", count) or int(count) > 1000000:
            raise ValueError("invalid native route task count")
        result["routeTaskCount"] = int(count)
        rows = one("routeTasksHex")
        if len(rows) > 262144 or len(rows) % 2 or not re.fullmatch(r"[0-9a-fA-F]*", rows):
            raise ValueError("invalid native route task details")
        text = bytes.fromhex(rows).decode("utf-8")
        tasks = []
        for row in text.splitlines():
            parts = row.split("|")
            if len(parts) != 10 or not re.fullmatch(r"[1-9][0-9]{0,19}", parts[0]) or int(parts[0]) > (1 << 64) - 1 \
                    or not re.fullmatch(r"-1|0|[1-9][0-9]{0,9}", parts[1]) or int(parts[1]) > (1 << 31) - 1 \
                    or not re.fullmatch(r"[A-Za-z0-9_.-]{1,256}", parts[2]) \
                    or any(part not in ("0", "1") for part in parts[4:5] + parts[6:]):
                raise ValueError("invalid retained route task row")
            known = parts[4] == "1"
            if (known and (not re.fullmatch(r"0|[1-9][0-9]{0,9}", parts[5]) or int(parts[5]) > (1 << 31) - 1)) \
                    or (not known and (parts[5] != "-1" or parts[6:] != ["0"] * 4)):
                raise ValueError("invalid retained route entry state")
            tasks.append({"owner": int(parts[0]), "generation": None if parts[1] == "-1" else int(parts[1]), "module": parts[2],
                          "moduleMvid": str(uuid.UUID(parts[3])), "entryKnown": known, "entryGeneration": int(parts[5]),
                          "running": parts[6] == "1", "pending": parts[7] == "1", "stopRequested": parts[8] == "1", "current": parts[9] == "1"})
        if len(tasks) != int(count) or len(tasks) > 1024:
            raise ValueError("native route task details differ from count")
        result["routeTasks"] = tasks
    if route_task_stacks:
        encoded = one("routeTaskRuntimeHex")
        if len(encoded) > 524288 or len(encoded) % 2 or not re.fullmatch(r"[0-9a-fA-F]*", encoded):
            raise ValueError("invalid native task runtime details")
        runtime = []
        for index, row in enumerate(bytes.fromhex(encoded).decode("utf-8").splitlines()):
            parts = row.split("|")
            if index >= len(tasks) or len(parts) != 8 \
                    or not re.fullmatch(r"[1-9][0-9]{0,19}", parts[0]) or int(parts[0]) > (1 << 64) - 1 \
                    or parts[1] != str(tasks[index]["owner"]) or str(uuid.UUID(parts[2])) != tasks[index]["moduleMvid"] \
                    or any(part not in ("0", "1") for part in parts[3:7]) \
                    or (parts[4] == "1" and parts[3] != "1") or (parts[6] == "1" and parts[5] != "1") \
                    or len(parts[7]) > 131072 or len(parts[7]) % 2 or not re.fullmatch(r"[0-9a-fA-F]*", parts[7]):
                raise ValueError("invalid native task runtime row")
            runtime.append({"taskId": int(parts[0]), "owner": int(parts[1]), "moduleMvid": str(uuid.UUID(parts[2])),
                            "nativePresent": parts[3] == "1", "nativeSame": parts[4] == "1",
                            "preInitPresent": parts[5] == "1", "preInitSame": parts[6] == "1",
                            "stack": bytes.fromhex(parts[7]).decode("utf-8")})
        if len(runtime) != len(tasks) or len(runtime) > 16:
            raise ValueError("native scheduler task details differ from retained callbacks")
        result["routeTaskRuntime"] = runtime
    if route_task_portals:
        if ("-", "routeOrderHex") in fields or ("-", "routeOrderModule") in fields:
            result["routeOrderModule"] = str(uuid.UUID(one("routeOrderModule")))
            encoded = one("routeOrderHex")
            if len(encoded) > 65536 or len(encoded) % 2 or not re.fullmatch(r"[0-9a-fA-F]*", encoded):
                raise ValueError("invalid route order details")
            runs = route_order_rows(bytes.fromhex(encoded).decode("utf-8"))
            observed = {row["taskId"]: (row["owner"], row["moduleMvid"]) for row in runtime}
            if any(run["retainedTaskId"] and observed.get(run["retainedTaskId"]) !=
                   (run["owner"], result["routeOrderModule"]) for run in runs):
                raise ValueError("route token differs from the observed task")
            result["routeOrder"] = runs
        counts = [one(name) for name in ("routePortalObjects", "routePortalComponentsMissing")]
        if any(not re.fullmatch(r"0|[1-9][0-9]{0,3}", value) or int(value) > 1024 for value in counts) \
                or int(counts[1]) > int(counts[0]):
            raise ValueError("invalid stair object coverage")
        encoded = one("routePortalWaitersHex")
        if len(encoded) > 65536 or len(encoded) % 2 or not re.fullmatch(r"[0-9a-fA-F]*", encoded):
            raise ValueError("invalid stair waiter details")
        owners = {task["owner"] for task in tasks}
        tracked = {(row["owner"], row["taskId"]) for row in runtime}
        waiters, keys = [], set()
        for row in bytes.fromhex(encoded).decode("utf-8").splitlines():
            parts = row.split("|")
            if len(parts) != 5 or any(not re.fullmatch(r"[1-9][0-9]{0,19}", value)
                                      or int(value) > (1 << 64) - 1 for value in parts[:3]) \
                    or int(parts[1]) not in owners or any(value not in ("0", "1") for value in parts[3:]):
                raise ValueError("invalid stair waiter row")
            portal, owner, task_id = map(int, parts[:3])
            if (portal, owner) in keys or len(waiters) >= 128:
                raise ValueError("duplicate or excessive stair waiter rows")
            keys.add((portal, owner))
            waiters.append({"portalId": portal, "owner": owner, "taskId": task_id,
                            "sleeping": parts[3] == "1", "result": parts[4] == "1",
                            "trackedTask": (owner, task_id) in tracked})
        if len({waiter["portalId"] for waiter in waiters}) > int(counts[0]) - int(counts[1]):
            raise ValueError("stair waiter rows exceed observed components")
        result["routePortalWaiters"] = waiters
        result["routePortalObjects"] = int(counts[0])
        result["routePortalComponentsMissing"] = int(counts[1])
    return result


SESSION = re.compile(r"session:([0-9]{1,10}),resets:([0-9]{1,19})/last:(.*?),resetDropped:(-|[^,]*),stale:(-|[^,]*)"
                     r",rebinds:([0-9]{1,19})(?:/[A-Za-z]+:[0-9]{1,19})*,retiredNative:([0-9]{1,19})(?:,dropErrors:([0-9]{1,19}))?")


def session_fields(text: str) -> dict[str, Any]:
    """The presentation session report (PresentationSession.Report: session:<gen>,resets:<n>/last:<reason>,
    resetDropped:<owner>=n/...,stale:<owner>=n/...,rebinds:n,retiredNative:n,dropErrors:n) as numbers by owner."""
    m = SESSION.fullmatch(text or "")
    if m is None:
        raise ValueError("invalid presentation session report")

    def owners(part):
        counts = {}
        for item in ([] if part == "-" else part.split("/")):
            name, _, n = item.rpartition("=")
            if not name or not re.fullmatch(r"[0-9]{1,19}", n):
                raise ValueError("invalid presentation session owner count")
            counts[name] = counts.get(name, 0) + int(n)
        return counts

    return {"session": int(m[1]), "resets": int(m[2]), "lastReset": m[3], "resetDropped": owners(m[4]),
            "stale": owners(m[5]), "rebinds": int(m[6]), "retiredNative": int(m[7]),
            "dropErrors": int(m[8]) if m[8] is not None else 0}


def session_from_replay_report(text: str) -> dict[str, Any] | None:
    """The presentationSession= field of a replay report (SACS_REPLAY's answer), or None when it has none."""
    m = re.search(r"(?:^|;)presentationSession=([^;]*)", text or "")
    return session_fields(m[1]) if m else None


def session_line(session: dict[str, Any] | None) -> str:
    """One short line: owners that counted nothing are left out ("-" when none did)."""
    if session is None:
        return "presentationSession: none (a shell from before PresentationSession)"

    def counts(by_owner):
        shown = [f"{name}={n}" for name, n in by_owner.items() if n]
        return "/".join(shown) if shown else "-"

    return (f"presentationSession: session {session['session']} (resets {session['resets']}, last {session['lastReset']})"
            f" resetDropped {counts(session['resetDropped'])} stale {counts(session['stale'])}"
            f" rebinds {session['rebinds']} retiredNative {session['retiredNative']}"
            + (f" dropErrors {session['dropErrors']}" if session["dropErrors"] else ""))


# CopyRecovery.Counts() and FaultedList() (SimsOnlineServerHostMod/CopyRecovery.cs), as the walk report carries them
# next to ,wedged: and ,stuck: (sync rework piece 2). The field may be written key=value or key:value.
RECOVERY_KEYS = ("running", "stopRequested", "stuck", "faulted", "confirmed", "rebaselines", "collapsed")
RECOVERY = re.compile(r"(?<![^,;\s])recovery[=:](" + "/".join(key + r":[0-9]{1,19}" for key in RECOVERY_KEYS)
                      + r")(?=[,;\s]|$)")
FAULTED_FIELD = re.compile(r"(?<![^,;\s])faulted[=:]([^,;\s]*)")
# The task field is the oldest live run's task id, or fence-<id> for a copy held by an attachment fence with no walk run
# (CopyRecovery.NoteFence: <id> is the fence's first slot line's wire id, "?" when unreadable).
FAULTED_ENTRY = re.compile(r"([0-9]{1,20})@(stopRequested|stuck|faulted):(-?[0-9]{1,19}):([0-9]{1,20}|fence-(?:[0-9]{1,20}|\?))"
                           r"(?::([01?]))?:([0-9]{1,19})")


def recovery_fields(text: str) -> dict[str, Any] | None:
    """The walk report's recovery counts and faulted list, from a module report, a replay report (its presentation=
    field) or the walk report alone; None when the module predates CopyRecovery. Malformed or ambiguous: ValueError."""
    counts = RECOVERY.findall(text or "")
    lists = FAULTED_FIELD.findall(text or "")
    if not counts and not lists:
        return None
    if len(counts) != 1 or len(lists) != 1:
        raise ValueError("expected one recovery field and one faulted list")
    recovery = {}
    for item in counts[0].split("/"):
        key, _, value = item.partition(":")
        recovery[key] = int(value)
    faulted, sims = [], set()
    for entry in ([] if lists[0] == "-" else lists[0].split("+")):
        m = FAULTED_ENTRY.fullmatch(entry)
        fence = m[4][len("fence-"):] if m is not None and m[4].startswith("fence-") else None
        task = 0 if m is None or fence is not None else int(m[4])
        if m is None or int(m[1]) > (1 << 64) - 1 or task > (1 << 64) - 1 or m[1] in sims:
            raise ValueError("invalid faulted entry " + entry[:80])
        sims.add(m[1])
        item = {"sim": int(m[1]), "state": m[2], "ageMs": int(m[3]), "task": task, "stairWaiter": m[5], "held": int(m[6])}
        if fence is not None:
            item["fence"] = fence
        faulted.append(item)
    for state in ("stopRequested", "stuck", "faulted"):
        if sum(1 for entry in faulted if entry["state"] == state) != recovery[state]:
            raise ValueError("faulted list differs from the recovery counts")
    return {"counts": recovery, "faulted": faulted}


def recovery_lines(recovery: dict[str, Any] | None, runtime: list[Any] | None = None) -> list[str]:
    """The recovery line, then one line per copy that was asked to stop and has not recovered. With runtime (the
    --route-task-stacks rows), each such copy's task stack follows, matched by task id."""
    if recovery is None:
        return ["recovery: none (a module from before CopyRecovery)"]
    lines = ["recovery: " + " ".join(f"{key} {recovery['counts'][key]}" for key in RECOVERY_KEYS)]
    if not recovery["faulted"]:
        lines.append("faulted: none")
    by_task = {row["taskId"]: row for row in runtime or []}
    for entry in recovery["faulted"]:
        stair = {"1": " stairWaiter yes", "0": " stairWaiter no", "?": " stairWaiter unknown"}.get(entry["stairWaiter"], "")
        cause = f"fence {entry['fence']} (no walk run)" if "fence" in entry else f"task {entry['task']}"
        lines.append(f"faulted: sim {entry['sim']} {entry['state']} for {entry['ageMs']} ms, {cause}{stair},"
                     f" held {entry['held']}")
        if runtime is None or "fence" in entry:
            continue
        row = by_task.get(entry["task"])
        if entry["task"] == 0:
            lines.append("  no live run recorded for this copy")
        elif row is None:
            lines.append(f"  task {entry['task']}: not among the retained callbacks read (not evidence that it returned)")
        else:
            lines.append(f"  task {entry['task']} stack (native {'same' if row['nativeSame'] else 'differs' if row['nativePresent'] else 'missing'}):")
            lines.extend("    " + line for line in (row["stack"].splitlines() or ["<empty>"]))
    return lines


# ApplyLedger.Report (SimsOnlineServerHostMod/ApplyResults.cs, sync rework piece 3), the replay report's
# applyResults= field: applied:n/deferred:n/rejected:n/faulted:n/legacy:claims+refusals/late:n/clamped:n/
# deferredBy:<why>:n+.../rejectedBy:.../faultedBy:.../gaps:n/tracked:n/gapMaxMs:n/gapWorst:<channel>#<id>@<result>/
# resetDropped:n. Reasons are cleaned of / + : and the report's other separators, so "/" splits the fields.
# Piece 5 (part 1) adds retired:<why>:n+... (the Rejected lines that retired their gap:
# a gap is open only while received > max(applied, retired)) and, with part 3, appliedBy:parent:n for a parented Pz whose
# parent and slot match the server's. Both are optional, so a ledger from before piece 5 still reads.
APPLY_OUTCOMES = ("applied", "deferred", "rejected", "faulted")
APPLY_NUMBERS = APPLY_OUTCOMES + ("late", "clamped", "gaps", "tracked", "gapMaxMs", "resetDropped")
APPLY_BY = ("deferredBy", "rejectedBy", "faultedBy", "retired", "appliedBy")
# Piece 5 part 3: the attachment deferral names its cause. "attachment" stays the total of all four causes (the design's
# "deferredBy keeps a total for attachment and adds the split"); the pending-fence share is what the split leaves.
ATTACHMENT_SPLIT = ("attachment-fault", "attachment-run", "parented")
APPLY_REQUIRED = APPLY_OUTCOMES + ("gaps", "tracked", "gapMaxMs", "gapWorst")
APPLY_WORST = re.compile(r"([A-Za-z0-9_.-]+)#([0-9]{1,20})@(?:(Applied)|(Deferred|Rejected|Faulted):([^/:+\s]*))")
APPLY_FIELD = re.compile(r"(?:^|[;\s])applyResults=([^;\s]*)")


def apply_results_fields(text: str) -> dict[str, Any]:
    """The ApplyLedger report as numbers: counts by outcome and by reason, the watermark gaps and the worst one. Keys a
    later build adds are ignored; a missing core key or a malformed value is a ValueError."""
    if not text or len(text) > 16384:
        raise ValueError("empty or oversized apply results")
    raw = {}
    for item in text.split("/"):
        key, sep, value = item.partition(":")
        if not sep or not key or key in raw:
            raise ValueError("invalid apply results item " + item[:80])
        raw[key] = value
    missing = [key for key in APPLY_REQUIRED if key not in raw]
    if missing:
        raise ValueError("apply results without " + ",".join(missing))
    result = {}
    for key in APPLY_NUMBERS:
        if key in raw:
            if not re.fullmatch(r"[0-9]{1,19}", raw[key]):
                raise ValueError(f"invalid apply results count {key}")
            result[key] = int(raw[key])
    if "legacy" in raw:
        m = re.fullmatch(r"([0-9]{1,19})\+([0-9]{1,19})", raw["legacy"])
        if m is None:
            raise ValueError("invalid apply results legacy count")
        result["legacyClaims"], result["legacyRefusals"] = int(m[1]), int(m[2])
    for key in APPLY_BY:
        by = {}
        for entry in ([] if raw.get(key, "-") == "-" else raw[key].split("+")):
            why, _, n = entry.rpartition(":")
            if not why or not re.fullmatch(r"[0-9]{1,19}", n):
                raise ValueError(f"invalid apply results {key} entry {entry[:80]}")
            by[why] = by.get(why, 0) + int(n)
        result[key] = by
    result["retiring"] = "retired" in raw  # a ledger from piece 5 on: Rejected lines no longer keep a gap open
    worst = raw["gapWorst"]
    if worst == "-":
        result["worst"] = None
    else:
        m = APPLY_WORST.fullmatch(worst)
        if m is None:
            raise ValueError("invalid apply results gapWorst " + worst[:80])
        result["worst"] = {"channel": m[1], "entity": int(m[2]), "outcome": m[3] or m[4], "why": m[5] or "-",
                           "ageMs": result["gapMaxMs"]}
    if (result["gaps"] == 0) != (result["worst"] is None) or result["gaps"] > result["tracked"]:
        raise ValueError("apply results gaps differ from the worst gap or the tracked count")
    return result


def attachment_split(deferred_by: dict[str, int]) -> dict[str, Any] | None:
    """The attachment deferrals by cause (piece 5 part 3): fence (the total less the split), fault, run, parented and the
    total. None when nothing deferred as attachment; "inconsistent" set when the split exceeds the total."""
    whole = deferred_by.get("attachment", 0)
    parts = {why: deferred_by.get(why, 0) for why in ATTACHMENT_SPLIT}
    if not whole and not any(parts.values()):
        return None
    rest = whole - sum(parts.values())
    return {"total": whole, "fence": max(rest, 0), "fault": parts["attachment-fault"], "run": parts["attachment-run"],
            "parented": parts["parented"], "inconsistent": rest < 0}


def attachment_line(apply: dict[str, Any]) -> str | None:
    """'attachments: total n = fence n + fault n + run n + parented n' (None when nothing deferred as attachment)."""
    if not apply["retiring"] and not any(why in apply["deferredBy"] for why in ATTACHMENT_SPLIT):
        return None  # a ledger from before piece 5: attachment is every cause, unsplit
    split = attachment_split(apply["deferredBy"])
    if split is None:
        return None
    if split["inconsistent"]:
        return (f"attachments: split exceeds the total (attachment {split['total']}, fault {split['fault']}, run"
                f" {split['run']}, parented {split['parented']}): the ledger does not keep attachment as the total")
    line = (f"attachments: total {split['total']} = fence {split['fence']} + fault {split['fault']} + run {split['run']}"
            f" + parented {split['parented']}")
    if apply["appliedBy"].get("parent"):
        line += f"; applied by parent {apply['appliedBy']['parent']}"
    return line


def apply_results_from_replay_report(text: str) -> dict[str, Any] | None:
    """The applyResults= field of a replay report (SACS_REPLAY's answer); None from a shell before ApplyLedger."""
    found = APPLY_FIELD.findall(text or "")
    if not found:
        return None
    if len(found) != 1:
        raise ValueError("expected one applyResults field")
    return apply_results_fields(found[0])


def apply_gap_text(apply: dict[str, Any]) -> str:
    """'<open> open of <tracked> tracked[, worst <channel>#<id> <age> ms <outcome>:<why>]': the entities whose received
    watermark is ahead of their applied one, and the oldest of them with the dependency it waits on."""
    text = f"{apply['gaps']} open of {apply['tracked']} tracked"
    worst = apply["worst"]
    if worst is not None:
        text += (f", worst {worst['channel']}#{worst['entity']} {worst['ageMs']} ms {worst['outcome']}"
                 + ("" if worst["outcome"] == "Applied" else f":{worst['why']}"))
    return text


def apply_results_lines(apply: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """Two lines: the totals by result (Deferred by its dependency, Rejected and Faulted by reason), then the received
    vs applied watermark gaps and the worst open one. '-' for a shell before ApplyLedger."""
    if error is not None:
        return [f"applyResults: unreadable ({error})"]
    if apply is None:
        return ["applyResults: -", "applyGaps: -"]

    def by(counts):
        return " (" + ", ".join(f"{why} {n}" for why, n in sorted(counts.items())) + ")" if counts else ""

    line = (f"applyResults: applied {apply['applied']}{by(apply['appliedBy'])}, deferred {apply['deferred']}"
            f"{by(apply['deferredBy'])}, rejected {apply['rejected']}{by(apply['rejectedBy'])}, faulted {apply['faulted']}"
            f"{by(apply['faultedBy'])}")
    if apply["retiring"]:
        line += f", retired {sum(apply['retired'].values())}{by(apply['retired'])}"
    extras = []
    if "legacyClaims" in apply:
        extras.append(f"legacy {apply['legacyClaims']}+{apply['legacyRefusals']}")
    extras += [f"{key} {apply[key]}" for key in ("late", "clamped", "resetDropped") if key in apply]
    if extras:
        line += "; " + " ".join(extras)
    gaps = "applyGaps: " + apply_gap_text(apply)
    worst = apply["worst"]
    if apply["retiring"] and worst is not None and worst["outcome"] == "Rejected":
        gaps += " (a Rejected gap on a retiring ledger: a defect, piece 5)"
    attachments = attachment_line(apply)
    return [line, gaps] + ([attachments] if attachments else [])


def apply_results_report_lines(text: str) -> list[str]:
    """apply_results_lines for a saved replay report; never raises."""
    try:
        return apply_results_lines(apply_results_from_replay_report(text))
    except ValueError as error:
        return apply_results_lines(None, str(error))


# CopyReconcile.Report (SimsOnlineServerHostMod/CopyReconcile.cs, sync rework piece 4 "Report"), in
# the walk report: reconcile=<counts>;reconcileDiverged=<list>;reconcileUnbound=<list>;reconcileFence=<list>;
# reconcileRebuild=<list>, none with , | or = inside. The counts:
#   checked:n/copies:n/hitches:n/starved:n/explained:<why>:n+.../mismatch:<field>:n+.../counted:<field>:n+...
#   /repaired:reapply:n+resync:n+rebaseline:n+fence:n/diverged:n/faultedNative:n/fenceStuck:n/fenceUnbound:n
#   /unboundIds:n/unboundPersistent:n/moves:unexplained:n+portal:n/snaps:n/worst:<sim>@<field>:<value>:<ageMs>
# A tally entry's count is its last ':' token (a counted gap is gap:<why>:n). The lists, "+"-joined, "-" when empty:
#   diverged  sim@field:value:ageMs:rung        unbound  id:lines:ageMs (the worst 5)
#   fence     sim@fence-<id>:ageMs:serverParent:copyParent:held[:unbound]
#   rebuild   sim@faulted:ageMs:held:rebuild    (piece 4: a Faulted copy, never repaired here)
#             sim@<phase>:ageMs:held:oldAlive   (piece 5: the rebuild's phase, or the reason a copy waits: budget,
#                                                cooldown, old-alive; oldAlive is the old instances still alive)
# A field may be written key=value or key:value, as the recovery field is. Inside reconcile= the items are split by
# "/", so its own diverged: count is never read as a list.
RECONCILE_NUMBERS = ("checked", "copies", "hitches", "starved", "diverged", "faultedNative", "fenceStuck", "unboundIds",
                     "snaps")
RECONCILE_OPTIONAL = ("fenceUnbound", "unboundPersistent")
RECONCILE_BY = ("explained", "mismatch", "counted", "repaired", "moves")
RECONCILE_FIELD = re.compile(r"(?<![^,;\s])reconcile[=:]([^,;\s]*)")
RECONCILE_LISTS = {name: re.compile(r"(?<![^,;\s])reconcile" + name.capitalize() + r"[=:]([^,;\s]*)")
                   for name in ("diverged", "unbound", "fence", "rebuild")}
RECONCILE_ENTRIES = {
    "worst": re.compile(r"([0-9]{1,20})@([A-Za-z][A-Za-z0-9_.-]*):([^:+]*):([0-9]{1,19})"),
    "diverged": re.compile(r"([0-9]{1,20})@([A-Za-z][A-Za-z0-9_.-]*):([^:+]*):([0-9]{1,19}):([A-Za-z0-9_.-]+)"),
    "unbound": re.compile(r"([0-9]{1,20}):([0-9]{1,19}):([0-9]{1,19})"),
    "fence": re.compile(r"([0-9]{1,20})@fence-([^:+]*):([0-9]{1,19}):([0-9]{1,20}):([0-9]{1,20}):([0-9]{1,19})(:unbound)?"),
    "rebuild": re.compile(r"([0-9]{1,20})@([A-Za-z][A-Za-z0-9_.-]*):([0-9]{1,19}):([0-9]{1,19}):(rebuild|[0-9]{1,19})"),
}
# The piece each handed-on cause belongs to (CopyReconcile.PieceOf; the design's "What piece 4 fixes, and what it hands
# on").
RECONCILE_PIECE = {"hitches": 7, "starved": 7, "unexplained": 6, "portal": 6, "snaps": 6, "faultedNative": 5,
                   "fenceStuck": 5, "fenceUnbound": 5, "unboundPersistent": 5}


def reconcile_fields(text: str) -> dict[str, Any] | None:
    """CopyReconcile's report as numbers and lists, from a module report, a replay report or the walk report alone;
    None from a module before CopyReconcile. Keys a later build adds are ignored; malformed or ambiguous: ValueError."""
    found = RECONCILE_FIELD.findall(text or "")
    if not found:
        return None
    if len(found) != 1:
        raise ValueError("expected one reconcile field")
    raw: dict[str, str] = {}
    for item in found[0].split("/"):
        key, sep, value = item.partition(":")
        if not sep or not key or key in raw:
            raise ValueError("invalid reconcile item " + item[:80])
        raw[key] = value
    missing = [key for key in RECONCILE_NUMBERS + RECONCILE_BY + ("worst",) if key not in raw]
    if missing:
        raise ValueError("reconcile without " + ",".join(missing))
    result: dict[str, Any] = {}
    for key in RECONCILE_NUMBERS + RECONCILE_OPTIONAL:
        if key in raw:
            if not re.fullmatch(r"[0-9]{1,19}", raw[key]):
                raise ValueError(f"invalid reconcile count {key}")
            result[key] = int(raw[key])
    for key in RECONCILE_BY:
        by: dict[str, int] = {}
        for entry in ([] if raw[key] == "-" else raw[key].split("+")):
            name, _, n = entry.rpartition(":")
            if not name or not re.fullmatch(r"[0-9]{1,19}", n):
                raise ValueError(f"invalid reconcile {key} entry {entry[:80]}")
            by[name] = by.get(name, 0) + int(n)
        result[key] = by
    if raw["worst"] == "-":
        result["worst"] = None
    else:
        m = RECONCILE_ENTRIES["worst"].fullmatch(raw["worst"])
        if m is None:
            raise ValueError("invalid reconcile worst " + raw["worst"][:80])
        result["worst"] = {"sim": int(m[1]), "field": m[2], "value": m[3], "ageMs": int(m[4])}

    lists: dict[str, list[Any]] = {}
    for name, pattern in RECONCILE_LISTS.items():
        seen = pattern.findall(text or "")
        if len(seen) > 1:
            raise ValueError(f"expected one reconcile{name.capitalize()} list")
        entries = []
        for entry in ([] if not seen or seen[0] == "-" else seen[0].split("+")):
            m = RECONCILE_ENTRIES[name].fullmatch(entry)
            if m is None:
                raise ValueError(f"invalid reconcile {name} entry {entry[:80]}")
            entries.append(m)
        lists[name] = entries
    result["divergedList"] = [{"sim": int(m[1]), "field": m[2], "value": m[3], "ageMs": int(m[4]), "rung": m[5]}
                              for m in lists["diverged"]]
    result["unboundList"] = [{"id": int(m[1]), "lines": int(m[2]), "ageMs": int(m[3])} for m in lists["unbound"]]
    result["fenceList"] = [{"sim": int(m[1]), "fence": m[2], "ageMs": int(m[3]), "serverParent": int(m[4]),
                            "copyParent": int(m[5]), "held": int(m[6]), "unbound": bool(m[7])} for m in lists["fence"]]
    result["rebuildList"] = [{"sim": int(m[1]), "phase": m[2], "ageMs": int(m[3]), "held": int(m[4]),
                              "oldAlive": None if m[5] == "rebuild" else int(m[5])} for m in lists["rebuild"]]
    if len(result["divergedList"]) > result["diverged"]:
        raise ValueError("reconcileDiverged lists more than the diverged count")
    if len(result["unboundList"]) > result["unboundIds"]:
        raise ValueError("reconcileUnbound lists more than the unbound ids")
    if len(result["fenceList"]) > result["fenceStuck"]:
        raise ValueError("reconcileFence lists more than the fenceStuck count")
    if sum(1 for entry in result["rebuildList"] if entry["phase"] == "faulted") > result["faultedNative"]:
        raise ValueError("reconcileRebuild lists more than the faultedNative count")
    return result


def reconcile_lines(reconcile: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """The reconcile line (what was checked, what excused it, what counted, what was repaired, and the piece each
    handed-on cause belongs to), then one line per diverged field, the worst unbound ids, each stuck fence and each
    copy that needs a rebuild."""
    if error is not None:
        return [f"reconcile: unreadable ({error})"]
    if reconcile is None:
        return ["reconcile: none (a module from before CopyReconcile)"]

    def by(counts: dict[str, int]) -> str:
        return ", ".join(f"{name} {n}" for name, n in counts.items()) if counts else "-"  # the report's order

    def count(key: str, n: int | None = None) -> str:
        n = reconcile.get(key, 0) if n is None else n
        return f"{key} {n}" + (f" (piece {RECONCILE_PIECE[key]})" if n and key in RECONCILE_PIECE else "")

    moves = reconcile["moves"]
    line = (f"reconcile: checked {reconcile['checked']} over {reconcile['copies']} copies;"
            f" {count('hitches')}, {count('starved')}; explained {by(reconcile['explained'])};"
            f" mismatch {by(reconcile['mismatch'])}; counted {by(reconcile['counted'])};"
            f" repaired {by(reconcile['repaired'])}; diverged {reconcile['diverged']}, {count('faultedNative')},"
            f" {count('fenceStuck')}")
    if "fenceUnbound" in reconcile:
        line += f", {count('fenceUnbound')}"
    line += f", unboundIds {reconcile['unboundIds']}"
    if "unboundPersistent" in reconcile:
        line += f", {count('unboundPersistent')}"
    line += (f"; moves {count('unexplained', moves.get('unexplained', 0))} {count('portal', moves.get('portal', 0))};"
             f" {count('snaps')}")
    worst = reconcile["worst"]
    if worst is not None:
        line += f"; worst sim {worst['sim']} {worst['field']} {worst['value']} for {worst['ageMs']} ms"
    lines = [line]
    if not reconcile["divergedList"]:
        lines.append("diverged: none")
    for entry in reconcile["divergedList"]:
        lines.append(f"diverged: sim {entry['sim']} {entry['field']} {entry['value']} for {entry['ageMs']} ms"
                     f" after rung {entry['rung']}")
    if not reconcile["unboundList"]:
        lines.append("unbound: none")
    for entry in reconcile["unboundList"]:
        lines.append(f"unbound: id {entry['id']} sent {entry['lines']} lines, the first {entry['ageMs']} ms ago, no copy"
                     " (piece 5)")
    for entry in reconcile["fenceList"]:
        lines.append(f"fence: sim {entry['sim']} behind fence {entry['fence']} for {entry['ageMs']} ms, server parent"
                     f" {entry['serverParent']}, copy parent {entry['copyParent']}, held {entry['held']}"
                     + (", server parent unbound (piece 5)" if entry["unbound"] else ""))
    for entry in reconcile["rebuildList"]:
        if entry["oldAlive"] is None:
            lines.append(f"rebuild: sim {entry['sim']} faulted for {entry['ageMs']} ms, held {entry['held']}: needs rebuild"
                         " (piece 5)")
        else:
            lines.append(f"rebuild: sim {entry['sim']} {entry['phase']} for {entry['ageMs']} ms, held {entry['held']},"
                         f" old instances alive {entry['oldAlive']}")
    return lines


def tally(value: str, what: str) -> int | dict[str, int]:
    """A report value: a count, or "-" / <name>:n+... as a dict in the report's order."""
    if re.fullmatch(r"[0-9]{1,19}", value):
        return int(value)
    by: dict[str, int] = {}
    for entry in ([] if value == "-" else value.split("+")):
        name, _, n = entry.rpartition(":")
        if not name or not re.fullmatch(r"[0-9]{1,19}", n):
            raise ValueError(f"invalid {what} entry {entry[:80]}")
        by[name] = by.get(name, 0) + int(n)
    return by


def tally_total(value: int | dict[str, int]) -> int:
    return value if isinstance(value, int) else sum(value.values())


def slash_items(body: str, what: str) -> dict[str, str]:
    """A report field body split into key:value items by "/"; a duplicate or empty key is a ValueError."""
    raw: dict[str, str] = {}
    for item in body.split("/"):
        key, sep, value = item.partition(":")
        if not sep or not key or key in raw:
            raise ValueError(f"invalid {what} item {item[:80]}")
        raw[key] = value
    return raw


def one_field(pattern: re.Pattern[str], text: str, what: str) -> str | None:
    found = pattern.findall(text or "")
    if not found:
        return None
    if len(found) != 1:
        raise ValueError(f"expected one {what} field")
    return found[0]


# CopyRebuild's totals (sync rework piece 5 part 2 "Report"):
# rebuilds=made:n/failed:<phase>:n+.../dropped:n/oldAlive:n/budget:n. A value is a count, "-" or a "+"-joined
# <name>:n tally; keys a later build adds are read the same way and printed after the five.
REBUILDS_FIELD = re.compile(r"(?<![^,;\s])rebuilds[=:]([^,;\s]*)")
REBUILDS_REQUIRED = ("made", "failed", "dropped", "oldAlive", "budget")


def rebuilds_fields(text: str) -> dict[str, Any] | None:
    """The rebuilds= field (CopyRebuild) as counts and tallies; None from a build before piece 5."""
    body = one_field(REBUILDS_FIELD, text, "rebuilds")
    if body is None:
        return None
    result: dict[str, Any] = {key: tally(value, "rebuilds " + key)
                              for key, value in slash_items(body, "rebuilds").items()}
    missing = [key for key in REBUILDS_REQUIRED if key not in result]
    if missing:
        raise ValueError("rebuilds without " + ",".join(missing))
    return result


def rebuilds_lines(rebuilds: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """'rebuilds: made n, failed n (make 1), dropped n, old instances alive n, refused for budget n'."""
    if error is not None:
        return [f"rebuilds: unreadable ({error})"]
    if rebuilds is None:
        return ["rebuilds: - (a build from before CopyRebuild)"]

    def shown(key: str, label: str) -> str:
        value = rebuilds[key]
        detail = "" if isinstance(value, int) or not value else " (" + ", ".join(f"{k} {n}" for k, n in value.items()) + ")"
        return f"{label} {tally_total(value)}{detail}"

    parts = [shown("made", "made"), shown("failed", "failed"), shown("dropped", "dropped"),
             shown("oldAlive", "old instances alive"), shown("budget", "refused for budget")]
    parts += [shown(key, key) for key in rebuilds if key not in REBUILDS_REQUIRED]
    return ["rebuilds: " + ", ".join(parts)]


# StreamedSet.Report (SimsOnlineServerHostMod/StreamedSet.cs, piece 5 part 1), the streamed= field:
# ids:n/bound:n/awaiting:n/absent:n/lost:n/absentBy:<kind>:n+.../lostBy:<kind>:n+.../expired:n/capped:n/rebounds:n/
# resetDropped:n/worst:<id>:<class>:<lines>:<ageMs>[:b<binding>]+... The counts through lost are now, the rest totals;
# worst lists the unbound ids with the most lines (ageMs since the first; a lost id adds its last binding generation).
STREAMED_FIELD = re.compile(r"(?<![^,;\s])streamed[=:]([^,;\s]*)")
STREAMED_NOW = ("ids", "bound", "awaiting", "absent", "lost")
STREAMED_BY = ("absentBy", "lostBy")
STREAMED_WORST = re.compile(r"([0-9]{1,20}):(awaiting|absent|lost):([0-9]{1,19}):([0-9]{1,19})(?::b(-?[0-9]{1,10}))?")


def streamed_fields(text: str) -> dict[str, Any] | None:
    """The streamed= field as counts, tallies by kind and the worst list; None from a build before StreamedSet."""
    body = one_field(STREAMED_FIELD, text, "streamed")
    if body is None:
        return None
    raw = slash_items(body, "streamed")
    missing = [key for key in STREAMED_NOW + STREAMED_BY + ("worst",) if key not in raw]
    if missing:
        raise ValueError("streamed without " + ",".join(missing))
    result: dict[str, Any] = {}
    for key, value in raw.items():
        if key == "worst":
            continue
        parsed = tally(value, "streamed " + key)
        if (key in STREAMED_BY and isinstance(parsed, int)) or (key in STREAMED_NOW and not isinstance(parsed, int)):
            raise ValueError(f"invalid streamed {key}")
        result[key] = parsed
    if result["ids"] != sum(result[key] for key in STREAMED_NOW[1:]):
        raise ValueError("streamed ids differ from bound+awaiting+absent+lost")
    worst = []
    for entry in ([] if raw["worst"] == "-" else raw["worst"].split("+")):
        m = STREAMED_WORST.fullmatch(entry)
        if m is None or (m[2] == "lost") != (m[5] is not None):
            raise ValueError("invalid streamed worst entry " + entry[:80])
        worst.append({"id": int(m[1]), "class": m[2], "lines": int(m[3]), "ageMs": int(m[4]),
                      "binding": None if m[5] is None else int(m[5])})
    result["worst"] = worst
    return result


def streamed_lines(streamed: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """The streamed line (ids by class now, absent and lost lines by kind, the totals), then one line per worst id."""
    if error is not None:
        return [f"streamed: unreadable ({error})"]
    if streamed is None:
        return ["streamed: - (a build from before StreamedSet)"]

    def by(counts: dict[str, int]) -> str:
        return " (" + ", ".join(f"{kind} {n}" for kind, n in counts.items()) + ")" if counts else ""

    line = (f"streamed: {streamed['ids']} ids: bound {streamed['bound']}, awaiting {streamed['awaiting']},"
            f" absent {streamed['absent']}{by(streamed['absentBy'])}, lost {streamed['lost']}{by(streamed['lostBy'])}")
    extras = [f"{key} {tally_total(streamed[key])}" for key in streamed
              if key not in STREAMED_NOW + STREAMED_BY + ("worst",)]
    if extras:
        line += "; " + " ".join(extras)
    lines = [line]
    for entry in streamed["worst"]:
        lines.append(f"streamed: id {entry['id']} {entry['class']}, {entry['lines']} lines, the first {entry['ageMs']} ms ago"
                     + (f", last bound in binding {entry['binding']}" if entry["binding"] is not None else ""))
    return lines


def piece5_report_lines(text: str) -> list[str]:
    """streamed_lines and rebuilds_lines for a saved report; never raises."""
    lines: list[str] = []
    for read, show in ((streamed_fields, streamed_lines), (rebuilds_fields, rebuilds_lines)):
        try:
            lines += show(read(text))
        except ValueError as error:
            lines += show(None, str(error))
    return lines


# CopyAuthority.Report (sync rework piece 6 part 3), the walk report's authority= field:
# arm:0|1/walks:n/laid:n+typed:n+straight:n/rails:n/fallback:<kind>:n+.../searches:n/replans:n/ownReactions:n/tails:n/
# portalSteps:n/snaps:<context>:n+.../worst:<sim>@<kind>:<m>. A fallback kind may hold ':' (typed:stairs,
# no-path:legs:many): a tally entry's count is after its last ':'. Only arm is required, so an arm-off or early build's
# shorter report reads; keys a later build adds are read as counts or tallies and printed last.
AUTHORITY_FIELD = re.compile(r"(?<![^,;\s])authority[=:]([^,;\s]*)")
AUTHORITY_PLANS = ("laid", "typed", "straight")
AUTHORITY_KNOWN = ("arm", "walks", "laid", "rails", "fallback", "searches", "replans", "ownReactions", "tails",
                   "portalSteps", "snaps", "worst")
AUTHORITY_WORST = re.compile(r"([^@+]{1,64})@([^:+]{1,48}):([0-9]{1,6}(?:\.[0-9]{1,3})?)")
AUTHORITY_LAID_PCT = 80  # the arm's diagnostic bar: laid plus typed above 80% of walks (piece 6 "Live acceptance")


def authority_fields(text: str) -> dict[str, Any] | None:
    """The authority= field (CopyAuthority) as counts and tallies; None from a build before piece 6."""
    body = one_field(AUTHORITY_FIELD, text, "authority")
    if body is None:
        return None
    result: dict[str, Any] = {}
    for item in body.split("/"):
        key = item.partition(":")[0]
        if key == "laid":  # the plan tally sits at the top level: laid:n+typed:n+straight:n
            plans = tally(item, "authority plans")
            if not isinstance(plans, dict) or "laid" not in plans or any(k not in AUTHORITY_PLANS for k in plans):
                raise ValueError("invalid authority plans " + item[:80])
            result.update({"plans": plans})
            continue
        raw = slash_items(item, "authority")
        if key in result:
            raise ValueError("duplicate authority item " + key)
        value = raw[key]
        if key == "arm":
            if value not in ("0", "1"):
                raise ValueError("invalid authority arm " + value[:20])
            result["arm"] = value == "1"
        elif key == "worst":
            worst = []
            for entry in ([] if value == "-" else value.split("+")):
                m = AUTHORITY_WORST.fullmatch(entry)
                if m is None:
                    raise ValueError("invalid authority worst entry " + entry[:80])
                worst.append({"sim": m[1], "kind": m[2], "m": float(m[3])})
            result["worst"] = worst
        else:
            parsed = tally(value, "authority " + key)
            if key in ("fallback", "snaps") and isinstance(parsed, int):
                raise ValueError(f"invalid authority {key}")
            if key in ("walks", "rails", "searches", "replans", "ownReactions", "tails", "portalSteps") \
                    and not isinstance(parsed, int):
                raise ValueError(f"invalid authority {key}")
            result[key] = parsed
    if "arm" not in result:
        raise ValueError("authority without arm")
    return result


def authority_lines(authority: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """'authority: arm on, 40 walks: laid 20, typed 10, straight 2 (laid+typed 75%, the bar 80%); rails 3; fallbacks 5
    (...); searches 0, ...; snaps 6 (walk-end 4, rails 2); worst Pablo@rails 12.09 m', and a note when the arm searched."""
    if error is not None:
        return [f"authority: unreadable ({error})"]
    if authority is None:
        return ["authority: - (a build from before CopyAuthority)"]

    def by(counts: dict[str, int]) -> str:
        return " (" + ", ".join(f"{kind} {n}" for kind, n in counts.items()) + ")" if counts else ""

    arm = authority["arm"]
    parts = ["arm " + ("on" if arm else "off")]
    walks = authority.get("walks")
    plans = authority.get("plans")
    if walks is not None:
        text = f"{walks} walks"
        if plans is not None:
            text += ": " + ", ".join(f"{kind} {n}" for kind, n in plans.items())
            if walks:
                share = round(100 * (plans.get("laid", 0) + plans.get("typed", 0)) / walks)
                text += f" (laid+typed {share}%" + (f", the bar {AUTHORITY_LAID_PCT}%)" if arm else ")")
        parts.append(text)
    elif plans is not None:
        parts.append(", ".join(f"{kind} {n}" for kind, n in plans.items()))
    rest = []
    if "rails" in authority:
        rest.append(f"rails {authority['rails']}")
    if "fallback" in authority:
        rest.append(f"fallbacks {tally_total(authority['fallback'])}{by(authority['fallback'])}")
    counts = [f"{label} {authority[key]}" for key, label in (
        ("searches", "searches"), ("replans", "replans"), ("ownReactions", "own reactions"), ("tails", "tails"),
        ("portalSteps", "portal steps")) if key in authority]
    if counts:
        rest.append(", ".join(counts))
    if "snaps" in authority:
        rest.append(f"snaps {tally_total(authority['snaps'])}{by(authority['snaps'])}")
    extras = [f"{key} {tally_total(authority[key])}" for key in authority
              if key not in AUTHORITY_KNOWN + ("plans",)]
    if extras:
        rest.append(" ".join(extras))
    if authority.get("worst"):
        rest.append("worst " + ", ".join(f"{w['sim']}@{w['kind']} {w['m']:.2f} m" for w in authority["worst"]))
    lines = ["authority: " + ", ".join(parts) + ("; " + "; ".join(rest) if rest else "")]
    if arm and authority.get("searches", 0):
        lines.append(f"authority: the arm made {authority['searches']} searches (each slot walk keeps one counted"
                     " search; any other is the arm's defect)")
    return lines


def authority_report_lines(text: str) -> list[str]:
    """authority_lines for a saved module, walk or replay report; never raises."""
    try:
        return authority_lines(authority_fields(text))
    except ValueError as error:
        return authority_lines(None, str(error))


def reconcile_report_lines(text: str) -> list[str]:
    """reconcile_lines for a saved module, walk or replay report; never raises."""
    try:
        return reconcile_lines(reconcile_fields(text))
    except ValueError as error:
        return reconcile_lines(None, str(error))


def walk_report_input(text: str) -> tuple[str, list[Any] | None]:
    """A saved walk report: a JSON receipt from --out (its status.report and any routeTaskRuntime) or report text."""
    try:
        saved = json.loads(text)
    except ValueError:
        return text, None
    status = saved.get("status") if isinstance(saved, dict) else None
    if not isinstance(status, dict) or not isinstance(status.get("report"), str):
        raise ValueError("JSON without status.report")
    return status["report"], status.get("routeTaskRuntime")


def route_order_rows(text: str) -> list[dict[str, Any]]:
    runs = []
    for line in text.splitlines():
        parts = line.split("|")
        if len(runs) >= 128 or len(parts) != 9 or any(bit not in ("0", "1") for bit in parts[5:]):
            raise ValueError("invalid route order row")
        ids = []
        for index, value in enumerate(parts[:5]):
            if value == "-" and index in (2, 4):
                ids.append(None)
            elif re.fullmatch(r"0|[1-9][0-9]{0,19}", value) and int(value) < (1 << (31 if index == 1 else 64)):
                ids.append(int(value))
            else:
                raise ValueError("invalid route order identifier")
        if not ids[0]:
            raise ValueError("invalid route order owner")
        runs.append(dict(zip(("owner", "generation", "registeredTaskId", "retainedTaskId", "serverRouteHandle",
                              "nativeWork", "cancelled", "stopSent", "finished"),
                             [*ids, *(value == "1" for value in parts[5:])])))
    return runs


def capture(endpoint: str, probe: Path, timeout: float = 120, *, route_stack: bool = False,
            route_tasks: bool = False, route_task_stacks: bool = False, route_task_portals: bool = False) -> dict[str, Any]:
    if __package__:
        from . import sim_compare
    else:
        import sim_compare  # pyright: ignore[reportImplicitRelativeImport]
    result: dict[str, Any] = {"endpoint": endpoint, "probe": str(probe),
              "probeSha256": hashlib.sha256(probe.read_bytes()).hexdigest(), "verdict": "INCOMPLETE"}
    result["raw"] = []
    try:
        fields = sim_compare.run_side(endpoint, probe, timeout)
        result["raw"] = [{"target": target, "field": field, "values": values} for (target, field), values in fields.items()]
        result["status"] = parse(fields, route_stack=route_stack, route_tasks=route_tasks,
                                 route_task_stacks=route_task_stacks, route_task_portals=route_task_portals)
        result["verdict"] = "COMPLETE"
    except (OSError, UnicodeError, ValueError, TypeError, AttributeError, subprocess.TimeoutExpired) as error:
        result["error"] = str(error)
    return result


def replay_apply(endpoint: str, timeout: int = 30) -> dict[str, Any]:
    """The applyResults= field of the client's SACS_REPLAY 00 answer (bridgectl.py, read-only, independent of the
    native probe): {"applyResults": dict or None (a shell before the ledger)} or {"error": why}."""
    import subprocess
    import sys
    try:
        proc = subprocess.run([sys.executable, str(ROOT / "scripts/bridgectl.py"), "--timeout", str(timeout),
                               "--endpoint", endpoint, "SACS_REPLAY", "00"],
                              cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace",
                              timeout=timeout + 20)
    except (OSError, subprocess.TimeoutExpired) as error:
        return {"error": f"SACS_REPLAY 00: {type(error).__name__}"}
    text = (proc.stdout or "") + (proc.stderr or "")
    if proc.returncode != 0 or "accepted=True" not in text:
        return {"error": f"SACS_REPLAY 00 exit {proc.returncode}: {text.strip()[:120]}"}
    try:
        answer: dict[str, Any] = {"applyResults": apply_results_from_replay_report(text)}
    except ValueError as error:
        return {"error": str(error)}
    for key, read in (("streamed", streamed_fields), ("rebuilds", rebuilds_fields)):
        try:
            value = read(text)
            if value is not None:
                answer[key] = value
        except ValueError as error:
            answer[key + "Error"] = str(error)
    return answer


# ---- piece 7 (sync rework: work budgets by measured game-thread time). Lane B's block: the frames=, budget=,
# playout= and baselineTxn= fields of a saved DIAG_STATE answer (sync rework piece 7). Kept apart
# from the other pieces' readers so parallel edits merge cleanly.
#
# frames=     FrameLedger.Report: n:<frames>/hist:<lt50>.<lt100>.<lt250>.<lt500>.<ge500>/own:<class>:<ms>+...
#             /ownMax:<class>:<ms>+.../worst:<ms>:<own>:<rest>:<ticks>:<topclass>+.../kindUs:<kind>:<us>+...
# budget=     WorkBudget.Report: on:<0|1>/ms:<allowance>/ran:<due>.<announce>.<baseline>/waited:.../forced:...
#             /overMax:<ms>
# playout=    TransformPlayout.Report: key:value items split by "/" (hold_ms, stalled, stallCaught, resumed, direct,
#             catchups, limited, limit_jumps, the arrival-against-stamp gaps, then LineDelay's line_delay_ms and
#             late_max_ms); a key the line delay repeats keeps its first value
# baselineTxn= BaselineTxnStore.Report: waiting:n/applied:n/deferred:n/rejected:n/faulted:n/steps:n/dropped:n
#             /oldest:<outcome>
# Each is one field with no ";", "|", "," or "=" inside. Keys a later build adds are kept and printed after the known.
P7_NUMBER = r"-?[0-9]{1,19}(?:\.[0-9]{1,6})?"
P7_FIELDS = {name: re.compile(r"(?<![^,;\s])" + name + r"=([^,;\s]*)")
             for name in ("frames", "budget", "playout", "baselineTxn")}
FRAMES_HIST = ("under 50 ms", "50-100", "100-250", "250-500", "over 500")
FRAMES_WORST = re.compile(r"(" + P7_NUMBER + r"):(" + P7_NUMBER + r"):(" + P7_NUMBER + r"):([0-9]{1,9}):([^:+]+)")
BUDGET_CLASSES = ("due", "announce", "baseline")
# What part 2 and the measurement series read first (sync-rework piece 7 "Live acceptance"), then the rest as sent.
PLAYOUT_FIRST = ("stalled", "stallCaught", "resumed", "direct", "catchups", "limited", "limit_jumps", "dry")
PLAYOUT_CONTEXT = ("hold_ms", "lag_ms", "line_delay_ms", "late_max_ms")
BASELINE_COUNTS = ("waiting", "applied", "deferred", "rejected", "faulted", "steps", "dropped")
# The decision rule (piece 7 part 0): the mod's own work is at least half of a client frame of 150 ms or more.
FRAME_NOTE_MS = 150.0
OWN_SHARE = 0.5


def p7_number(value: str, what: str) -> float:
    if not re.fullmatch(P7_NUMBER, value):
        raise ValueError(f"invalid {what} {value[:40]}")
    number = float(value)
    return int(number) if number.is_integer() and "." not in value else number


def p7_items(body: str, what: str, *, first_wins: bool = False) -> dict[str, str]:
    """key:value items split by "/"; a repeated key is a ValueError unless first_wins (the playout's nested report)."""
    raw: dict[str, str] = {}
    for item in body.split("/"):
        key, sep, value = item.partition(":")
        if not sep or not key:
            raise ValueError(f"invalid {what} item {item[:80]}")
        if key in raw:
            if first_wins:
                continue
            raise ValueError(f"repeated {what} item {key}")
        raw[key] = value
    return raw


def p7_by(value: str, what: str) -> dict[str, float]:
    """"-" or <name>:<number>+... in the report's order; a name may hold ":" (the number is its last token)."""
    out: dict[str, float] = {}
    for entry in ([] if value in ("", "-") else value.split("+")):
        name, _, n = entry.rpartition(":")
        if not name:
            raise ValueError(f"invalid {what} entry {entry[:80]}")
        out[name] = out.get(name, 0) + p7_number(n, what)
    return out


def frames_fields(text: str) -> dict[str, Any] | None:
    """FrameLedger's frames= field; None from a build before piece 7."""
    body = one_field(P7_FIELDS["frames"], text, "frames")
    if body is None:
        return None
    raw = p7_items(body, "frames")
    if "n" not in raw:
        raise ValueError("frames without n")
    result: dict[str, Any] = {"n": int(p7_number(raw["n"], "frames n"))}
    hist = raw.get("hist")
    if hist is not None:
        parts = hist.split(".")
        if len(parts) != len(FRAMES_HIST) or not all(re.fullmatch(r"[0-9]{1,19}", p) for p in parts):
            raise ValueError("invalid frames hist " + hist[:80])
        result["hist"] = [int(p) for p in parts]
    for key in ("own", "ownMax", "kindUs"):
        result[key] = p7_by(raw.get(key, "-"), "frames " + key)
    worst = []
    for entry in ([] if raw.get("worst", "-") == "-" else raw["worst"].split("+")):
        m = FRAMES_WORST.fullmatch(entry)
        if m is None:
            raise ValueError("invalid frames worst entry " + entry[:80])
        worst.append({"ms": p7_number(m[1], "worst"), "own": p7_number(m[2], "worst"), "rest": p7_number(m[3], "worst"),
                      "ticks": int(m[4]), "top": m[5]})
    result["worst"] = worst
    result["extra"] = {k: v for k, v in raw.items() if k not in ("n", "hist", "own", "ownMax", "kindUs", "worst")}
    return result


def own_heavy(frame: dict[str, Any]) -> bool:
    """The decision rule's test for one frame: the mod's own work is at least half of it."""
    return frame["ms"] > 0 and frame["own"] >= OWN_SHARE * frame["ms"]


def budget_fields(text: str) -> dict[str, Any] | None:
    """WorkBudget's budget= field; None from a build before piece 7."""
    body = one_field(P7_FIELDS["budget"], text, "budget")
    if body is None:
        return None
    raw = p7_items(body, "budget")
    if "on" not in raw:
        raise ValueError("budget without on")
    result: dict[str, Any] = {"on": raw["on"] == "1"}
    if "ms" in raw:
        result["ms"] = p7_number(raw["ms"], "budget ms")
    for key in ("ran", "waited", "forced"):
        if key in raw:
            parts = raw[key].split(".")
            if len(parts) != len(BUDGET_CLASSES) or not all(re.fullmatch(r"[0-9]{1,19}", p) for p in parts):
                raise ValueError(f"invalid budget {key} {raw[key][:80]}")
            result[key] = dict(zip(BUDGET_CLASSES, (int(p) for p in parts)))
    if "overMax" in raw:
        result["overMax"] = p7_number(raw["overMax"], "budget overMax")
    result["extra"] = {k: v for k, v in raw.items() if k not in ("on", "ms", "ran", "waited", "forced", "overMax")}
    return result


def playout_fields(text: str) -> dict[str, Any] | None:
    """TransformPlayout's playout= field as numbers where they are numbers; None when the answer has none."""
    body = one_field(P7_FIELDS["playout"], text, "playout")
    if body is None:
        return None
    raw = p7_items(body, "playout", first_wins=True)
    return {k: (p7_number(v, "playout " + k) if re.fullmatch(P7_NUMBER, v) else v) for k, v in raw.items()}


def baseline_fields(text: str) -> dict[str, Any] | None:
    """BaselineTxnStore's baselineTxn= field; None from a build before piece 7."""
    body = one_field(P7_FIELDS["baselineTxn"], text, "baselineTxn")
    if body is None:
        return None
    raw = p7_items(body, "baselineTxn")
    if "waiting" not in raw:
        raise ValueError("baselineTxn without waiting")
    return {k: (int(v) if re.fullmatch(r"[0-9]{1,19}", v) else v) for k, v in raw.items()}


def p7_ms(value: float) -> str:
    return f"{value:.0f}" if isinstance(value, int) or abs(value) >= 10 else f"{value:.1f}"


def frames_lines(frames: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """The frames line (count, histogram, own work by class), the decision rule's share over the worst frames of
    150 ms or more, and one line per worst frame."""
    if error is not None:
        return [f"frames: unreadable ({error})"]
    if frames is None:
        return ["frames: - (a build from before FrameLedger)"]
    line = f"frames: {frames['n']} updates"
    if "hist" in frames:
        line += "; " + ", ".join(f"{label} {n}" for label, n in zip(FRAMES_HIST, frames["hist"]))
    own = frames["own"]
    line += "; own " + (", ".join(f"{k} {p7_ms(v)} ms" for k, v in own.items()) if own else "-")
    if frames["ownMax"]:
        line += "; most in one update " + ", ".join(f"{k} {p7_ms(v)} ms" for k, v in frames["ownMax"].items())
    if frames["kindUs"]:
        line += "; per line " + ", ".join(f"{k} {p7_ms(v)} us" for k, v in frames["kindUs"].items())
    for k, v in frames["extra"].items():
        line += f"; {k} {v}"
    lines = [line]
    long_frames = [f for f in frames["worst"] if f["ms"] >= FRAME_NOTE_MS]
    if long_frames:
        heavy = sum(1 for f in long_frames if own_heavy(f))
        lines.append(f"frames: own work at least half in {heavy} of {len(long_frames)} kept frames of"
                     f" {FRAME_NOTE_MS:.0f} ms or more (piece 7 rule: most of them switches parts 1 and 3 on)")
    for f in frames["worst"]:
        lines.append(f"frame: {p7_ms(f['ms'])} ms, own {p7_ms(f['own'])} (top {f['top']}), rest {p7_ms(f['rest'])},"
                     f" ticks {f['ticks']}" + ("  <- own at least half" if own_heavy(f) else ""))
    return lines


def budget_lines(budget: dict[str, Any] | None, error: str | None = None) -> list[str]:
    if error is not None:
        return [f"budget: unreadable ({error})"]
    if budget is None:
        return ["budget: - (a build from before WorkBudget)"]
    line = "budget: " + ("on" if budget["on"] else "off")
    if "ms" in budget:
        line += f", {p7_ms(budget['ms'])} ms an update"
    for key in ("ran", "waited", "forced"):
        if key in budget:
            line += f"; {key} " + ", ".join(f"{name} {n}" for name, n in budget[key].items())
    if "overMax" in budget:
        line += f"; over the allowance at most {p7_ms(budget['overMax'])} ms"
    for k, v in budget["extra"].items():
        line += f"; {k} {v}"
    return [line]


def playout_lines(playout: dict[str, Any] | None, error: str | None = None) -> list[str]:
    """The playout's restart and catch-up counters first (stalled against stallCaught), then the arrival-against-stamp
    gaps and any other key it sends, then the hold, lag and line delay context."""
    if error is not None:
        return [f"playout: unreadable ({error})"]
    if playout is None:
        return ["playout: - (no playout field)"]
    first = [f"{k} {playout[k]}" for k in PLAYOUT_FIRST if k in playout]
    arrival = [f"{k} {playout[k]}" for k in playout
               if k not in PLAYOUT_FIRST + PLAYOUT_CONTEXT and re.search(r"^arrival|[Ss]tamp|Gap", k)]
    context = [f"{k} {playout[k]}" for k in PLAYOUT_CONTEXT if k in playout]
    line = "playout: " + (", ".join(first) if first else "-")
    if arrival:
        line += "; arrival against stamp: " + ", ".join(arrival)
    if context:
        line += "; " + ", ".join(context)
    return [line]


def baseline_lines(baseline: dict[str, Any] | None, error: str | None = None) -> list[str]:
    if error is not None:
        return [f"baselineTxn: unreadable ({error})"]
    if baseline is None:
        return ["baselineTxn: - (a build from before BaselineTxn)"]
    parts = [f"{k} {baseline[k]}" for k in BASELINE_COUNTS if k in baseline]
    parts += [f"{k} {v}" for k, v in baseline.items() if k not in BASELINE_COUNTS]
    return ["baselineTxn: " + ", ".join(parts)]


def piece7_report_lines(text: str) -> list[str]:
    """frames, budget, playout and baselineTxn lines for a saved DIAG_STATE answer (or any report holding the fields);
    each section stands alone and never raises."""
    lines: list[str] = []
    for read, show in ((frames_fields, frames_lines), (budget_fields, budget_lines), (playout_fields, playout_lines),
                       (baseline_fields, baseline_lines)):
        try:
            lines += show(read(text))
        except ValueError as error:
            lines += show(None, str(error))
    return lines
# ---- end of piece 7's block


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--endpoint", default="127.0.0.1:34030")
    parser.add_argument("--out", type=Path, help="new JSON receipt, including the raw native report")
    parser.add_argument("--render-only", action="store_true", help="write probe source without contacting a game")
    parser.add_argument("--route-stack", action="store_true", help="also read the existing last route stack from the active callback assembly")
    parser.add_argument("--route-tasks", action="store_true", help="also count retained route-runner tasks across all loaded module generations")
    parser.add_argument("--route-task-stacks", action="store_true", help="also read native task lookup identities and current scheduler stacks for retained route callbacks")
    parser.add_argument("--route-task-portals", action="store_true", help="also read live stair waiter registries for retained task owners; implies --route-task-stacks")
    parser.add_argument("--from-replay-report", type=Path, metavar="FILE",
                        help="print the presentationSession, recovery, applyResults, reconcile, streamed, rebuilds and authority lines of a saved replay report (SACS_REPLAY's answer); contacts nothing")
    parser.add_argument("--from-walk-report", type=Path, metavar="FILE",
                        help="print the recovery line, the faulted list, the reconcile lines and the streamed, rebuilds and authority lines of a saved module or walk report, or of a --out receipt"
                             " (with --route-task-stacks, each faulted task's stack from the receipt); contacts nothing")
    # piece 7 (lane B): a saved DIAG_STATE answer's frames, budget, playout and baselineTxn fields.
    parser.add_argument("--from-diag", type=Path, metavar="FILE",
                        help="print the frames, budget, playout and baselineTxn lines of a saved DIAG_STATE answer; contacts nothing")
    args = parser.parse_args(argv)
    if args.from_diag is not None:
        try:
            print("\n".join(piece7_report_lines(args.from_diag.read_text(encoding="utf-8-sig"))))
        except (OSError, UnicodeError) as error:
            print(f"frames: unreadable ({error})")
            return 2
        return 0
    stacks = args.route_task_stacks or args.route_task_portals
    if args.from_replay_report is not None:
        try:
            text = args.from_replay_report.read_text(encoding="utf-8-sig")
        except (OSError, UnicodeError) as error:
            print(f"presentationSession: unreadable ({error})")
            return 2
        # Each section stands alone: one that can't be read doesn't hide the others.
        code = 0
        try:
            print(session_line(session_from_replay_report(text)))
        except ValueError as error:
            print(f"presentationSession: unreadable ({error})")
            code = 2
        try:
            print("\n".join(recovery_lines(recovery_fields(text))))
        except ValueError as error:
            print(f"recovery: unreadable ({error})")
            code = 2
        print("\n".join(apply_results_report_lines(text)))
        print("\n".join(reconcile_report_lines(text)))
        print("\n".join(piece5_report_lines(text)))
        print("\n".join(authority_report_lines(text)))
        return code
    if args.from_walk_report is not None:
        try:
            text, runtime = walk_report_input(args.from_walk_report.read_text(encoding="utf-8-sig"))
            print("\n".join(recovery_lines(recovery_fields(text), (runtime or []) if stacks else None)))
        except (OSError, UnicodeError, ValueError, KeyError, TypeError) as error:
            print(f"recovery: unreadable ({error})")
            return 2
        print("\n".join(reconcile_report_lines(text)))
        print("\n".join(piece5_report_lines(text)))
        print("\n".join(authority_report_lines(text)))
        return 0
    if not args.render_only and args.out is None:
        parser.error("--out is required for native observations")
    # Refuse an existing destination before issuing any native diagnostic request.
    if args.out is not None and args.out.exists():
        parser.error("--out already exists")
    if args.out is not None and not args.out.parent.is_dir():
        parser.error("--out parent directory does not exist")
    options = {"route_tasks": args.route_tasks or args.route_task_stacks or args.route_task_portals}
    if args.route_task_stacks or args.route_task_portals:
        options["route_task_stacks"] = True
    if args.route_task_portals:
        options["route_task_portals"] = True
    probe = prepare(args.route_stack, **options)
    if args.render_only:
        print(probe)
        return 0
    result = capture(args.endpoint, probe, route_stack=args.route_stack, **options)
    # The apply summary comes from the bridge's own SACS_REPLAY 00 answer, so it prints whatever the probe's verdict.
    replay = replay_apply(args.endpoint)
    result["applyResultsReplay"] = replay
    with args.out.open("x", encoding="utf-8") as stream:
        json.dump(result, stream, indent=2)
    status = result.get("status", {})
    print(json.dumps({"verdict": result["verdict"], "module": status.get("module"), "routes": status.get("routes"),
                      "lastError": status.get("lastError"), "error": result.get("error"), "evidence": str(args.out)}))
    if status:
        print(session_line(status.get("presentationSession")))
        print("\n".join(recovery_lines(status.get("recovery"), status.get("routeTaskRuntime") if stacks else None)))
        print("\n".join(reconcile_lines(status.get("reconcile"), status.get("reconcileError"))))
    if "error" in replay and status.get("applyResults") is not None:
        print("\n".join(apply_results_lines(status["applyResults"])))  # the bridge read failed; the probe's copy
    else:
        print("\n".join(apply_results_lines(replay.get("applyResults"), replay.get("error"))))
    # The streamed set and the rebuilds: the module report's copy first, else the replay report's.
    for key, show in (("streamed", streamed_lines), ("rebuilds", rebuilds_lines)):
        if key in status or key + "Error" in status:
            print("\n".join(show(status.get(key), status.get(key + "Error"))))
        else:
            print("\n".join(show(replay.get(key), replay.get(key + "Error"))))
    if status:
        print("\n".join(authority_lines(status.get("authority"), status.get("authorityError"))))
    return 0 if result["verdict"] == "COMPLETE" else 2


if __name__ == "__main__":
    raise SystemExit(main())
