// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 via build-server-host-mod.ps1 (non-recursive
//      *.cs glob over this directory — keep this file in the mod ROOT, never a subfolder).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">
//      so the capture-filter, household-isolation, and world-service tests exercise this exact
//      decision logic.
// Therefore: NO var, NO LINQ, NO lambdas, NO async, NO C#3+ syntax, NO engine types — only
// plain System types + static/value helpers. A C#3+ construct accidentally added here
// compiles green in the test project but silently breaks the csc-2.0 mod build.
//
// NOTE: deliberately NO `#nullable` directive — that pragma is C# 8 and csc 2.0 rejects it
// (CS1024). The methods tolerate null strings/lists cleanly.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    /// <summary>
    /// the PURE capture-forward decision core for the client input interceptor
    /// (<c>OnActiveActorQueueChanged</c> in the mod shell). Free of engine types so it is
    /// unit-testable in DedicatedServer.Tests.
    ///
    /// THE BUG: the interceptor used to forward EVERY newly-queued interaction whose priority is
    /// <c>UserDirected</c> as a player intent, on the false premise "UserDirected on the active
    /// actor == the player clicked it." But the engine pushes many interactions onto a directed
    /// Sim's queue at UserDirected priority that the player never clicked — confirmed in the
    /// decompiled source: <c>ReactionInteraction</c> (Sim.PlayReaction caps reaction priority at
    /// UserDirected via GetReactionPriority and queues it with InteractionQueue.AddNext, Sim.cs
    /// 62873/63xxx), plus ~260 other engine call sites that CreateInstance at UserDirected
    /// (BuffExhausted.PassOut, BeGivenSimoleons, WatchRobotDance, Tutoring, VisitCommunityLot, ...).
    /// Any of those forwarded as a fake player click is rejected by the server's GoHere-only
    /// allowlist with "Unsupported interaction key: ..." (e.g. ReactionInteraction+Definition),
    /// which trips UT-1's wedge assertion and fails the run.
    ///
    /// THE FIX (allowlist, fail-closed): forward ONLY interactions whose definition type matches
    /// the server's supported player-command set. Today that set is Terrain.GoHere. This predicate
    /// is the EXACT same string test the server applies before accepting a QUEUE_INTERACTION /
    /// APPLY_INTERACTION_QUEUE command (ServerHostMain.cs HandleQueueInteraction :863 and
    /// HandleApplyInteractionQueue :2476), so client and server agree on "forwardable" and new
    /// reaction-like types fail closed instead of leaking as fake clicks.
    /// </summary>
    public static class ClientCaptureFilter
    {
        /// <summary>
        /// True iff a UserDirected interaction whose definition full-name is
        /// <paramref name="interactionKey"/> is a real player command the server will accept, and
        /// therefore should be forwarded as a captured intent. The interactionKey is the value the
        /// mod sends on the wire: <c>InteractionInstance.InteractionDefinition.GetType().FullName</c>.
        ///
        /// This is the same predicate the server uses to gate QUEUE_INTERACTION /
        /// APPLY_INTERACTION_QUEUE: the key must be the friendly form "Terrain.GoHere" OR contain
        /// the reflected nested-type form "Terrain+GoHere" (e.g.
        /// "Sims3.Gameplay.Core.Terrain+GoHere"). A null/empty key is never forwardable.
        /// </summary>
        public static bool ShouldForwardCapturedInteraction(string interactionKey)
        {
            if (interactionKey == null)
            {
                return false;
            }

            // Mirror the server allowlist EXACTLY (ServerHostMain.cs:863 / :2476):
            //   interactionKey == "Terrain.GoHere" || interactionKey.Contains("Terrain+GoHere")
            // Keep this in sync with those two sites: when the supported player-command set grows,
            // widen this predicate AND the server's checks together.
            return interactionKey == "Terrain.GoHere" || interactionKey.Contains("Terrain+GoHere");
        }
    }

    /// <summary>
    /// pure client household-isolation gate (no engine types, dual-compiled into
    /// DedicatedServer.Tests). Closes the two client bypass paths when a player joins on a
    /// non-active household (e.g., player 2 on Iliana Langerak while Martinez is active on server):
    ///   (a) Loaded-save interactions (e.g. BedSleep) restored from a save without passing
    ///       InteractionQueue.InsertInteraction.
    ///   (b) Engine/situation/idle pushes (e.g. Terrain.RouteAway via PerformIdleLogic or
    ///       PushAsContinuation) pushed onto active or non-active household puppet Sims.
    /// </summary>
    public static class ClientHouseholdIsolationGate
    {
        public const int FlagNone = 0;
        public const int FlagAutonomous = 1;
        public const int FlagContinuation = 8;
        public const int FlagSituation = 16;
        public const int FlagReaction = 32;
        public const int FlagUserDirected = 64;

        /// <summary>True for cosmetic standing idle animations allowed locally on puppets.</summary>
        public static bool IsCosmeticIdle(string interactionKey)
        {
            if (interactionKey == null || interactionKey.Length == 0)
            {
                return false;
            }

            return interactionKey.StartsWith("Sims3.Gameplay.Actors.Sim+CustomIdle+", StringComparison.Ordinal)
                || interactionKey == "Sims3.Gameplay.Actors.Sim+CustomIdle";
        }

        /// <summary>
        /// True when <paramref name="interactionKey"/> is a saved sleep interaction (BedSleep / Sleep / Nap)
        /// that must never run client-locally from a loaded save on a presenter/puppet client.
        /// </summary>
        public static bool IsLoadedSaveSleepInteraction(string interactionKey)
        {
            if (interactionKey == null || interactionKey.Length == 0)
            {
                return false;
            }

            return interactionKey == "BedSleep"
                || interactionKey.StartsWith("Sims3.Gameplay.Objects.Beds.BedSleep", StringComparison.Ordinal)
                || interactionKey.StartsWith("Sims3.Gameplay.Objects.Beds.BedNap", StringComparison.Ordinal)
                || interactionKey.Contains(".BedSleep+");
        }

        /// <summary>
        /// True when <paramref name="interactionKey"/> is Terrain.RouteAway (idle/portal/situation push
        /// that has no fixed server-replayed destination and must never run locally on a client).
        /// </summary>
        public static bool IsSituationOrIdleRouteAway(string interactionKey)
        {
            if (interactionKey == null || interactionKey.Length == 0)
            {
                return false;
            }

            return interactionKey == "Terrain.RouteAway"
                || interactionKey == "RouteAway"
                || interactionKey.StartsWith("Sims3.Gameplay.Core.Terrain+RouteAway", StringComparison.Ordinal)
                || interactionKey.Contains("Terrain+RouteAway");
        }

        /// <summary>
        /// True for any interaction known to bypass normal server-authority replay on client sessions
        /// (BedSleep, RouteAway, ReactionInteraction).
        /// </summary>
        public static bool IsClientBypassInteraction(string interactionKey)
        {
            if (interactionKey == null || interactionKey.Length == 0)
            {
                return false;
            }

            if (IsLoadedSaveSleepInteraction(interactionKey) || IsSituationOrIdleRouteAway(interactionKey))
            {
                return true;
            }

            return interactionKey.StartsWith("Sims3.Gameplay.ActorSystems.ReactionInteraction+", StringComparison.Ordinal);
        }

        /// <summary>
        /// Pure decision for InteractionQueue insertion on a client session.
        /// Never depends on Sims3 active-household plumbing: every household on a presenter client
        /// obeys the same isolation rules.
        /// </summary>
        public static bool AllowClientInsert(
            bool isClientRole,
            bool enforceOrPresenter,
            bool isOwnedNative,
            bool isServerApply,
            bool isServerGroupContinuation,
            int interactionFlags,
            ulong simHouseholdId,
            ulong activeHouseholdId,
            string interactionKey)
        {
            if (!isClientRole || !enforceOrPresenter)
            {
                return true;
            }

            if (isServerApply)
            {
                return true;
            }

            if (IsSituationOrIdleRouteAway(interactionKey))
            {
                return false;
            }

            bool isAutonomousOrSituation = (interactionFlags & (FlagAutonomous | FlagSituation | FlagReaction)) != 0;
            bool isUserDirected = (interactionFlags & FlagUserDirected) != 0;

            if (IsLoadedSaveSleepInteraction(interactionKey))
            {
                // On a presenter/puppet client, BedSleep is never allowed unless a native-mode Sim in the
                // client's active household receives an explicit non-autonomous user-directed pick.
                if (!isOwnedNative || isAutonomousOrSituation || !isUserDirected || simHouseholdId != activeHouseholdId)
                {
                    return false;
                }
            }

            if (isServerGroupContinuation)
            {
                // Local autonomous/situation/reaction continuations must never inherit server group authority.
                if (isAutonomousOrSituation)
                {
                    return false;
                }

                if (!isOwnedNative)
                {
                    return !IsClientBypassInteraction(interactionKey);
                }
            }

            if (isOwnedNative)
            {
                return true;
            }

            return IsCosmeticIdle(interactionKey);
        }

        /// <summary>
        /// Pure decision for purging an already-queued or running interaction on a client session
        /// (covers loaded-save interactions like BedSleep that bypassed InsertInteraction, and pre-gate
        /// RouteAway / situation pushes on active or non-active household Sims).
        /// Never purges server-applied interactions.
        /// </summary>
        public static bool ShouldPurgeQueueInteraction(
            bool isClientRole,
            bool presenterOn,
            bool isOwnedNative,
            bool isServerApplied,
            bool fromLoadedSave,
            int interactionFlags,
            ulong simHouseholdId,
            ulong activeHouseholdId,
            string interactionKey)
        {
            if (!isClientRole || !presenterOn)
            {
                return false;
            }

            if (isServerApplied)
            {
                return false;
            }

            if (IsSituationOrIdleRouteAway(interactionKey))
            {
                return true;
            }

            if (fromLoadedSave)
            {
                if (!isOwnedNative || IsLoadedSaveSleepInteraction(interactionKey))
                {
                    return true;
                }

                // A non-active household Sim carrying a saved interaction when another household joins
                // must never resume that saved task locally.
                if (simHouseholdId != activeHouseholdId)
                {
                    return true;
                }
            }

            if (!isOwnedNative)
            {
                return !IsCosmeticIdle(interactionKey);
            }

            bool isAutonomousOrSituation = (interactionFlags & (FlagAutonomous | FlagSituation | FlagReaction)) != 0;
            return isAutonomousOrSituation && IsClientBypassInteraction(interactionKey);
        }
    }

    /// <summary>
    /// pure client world-service suppression policy (no engine types, dual-compiled into
    /// DedicatedServer.Tests). Client copies must not run autonomous world services (NewspaperDelivery,
    /// MailCarrier, Maid, Burglar, Firefighter, GrimReaper, etc.) or create client-only service objects.
    /// </summary>
    public static class ClientWorldServicePolicy
    {
        private static readonly string[] KnownServiceLeafNames = new string[]
        {
            "NewspaperDelivery",
            "MailCarrier",
            "Maid",
            "Repairman",
            "Repoman",
            "Burglar",
            "Firefighter",
            "GrimReaper",
            "Police",
            "Babysitter",
            "BartenderService",
            "Butler",
            "Dancer",
            "DJ",
            "FakeMetaAutonomy",
            "Magician",
            "PerformanceArtist",
            "Singer",
            "SocialWorkerAdoption",
            "SocialWorkerChildProtection",
            "SocialWorkerPetAdoption",
            "SocialWorkerPetPutUp",
            "PetAdoption",
            "Papergirl",
            "PizzaDelivery",
            "ResortMaintenance",
            "ResortMaintenanceLow",
            "ResortMaintenanceHigh",
            "ScienceGeek",
            "TimeTraveler",
            "UniversityMascot",
        };

        private static string ExtractLeafTypeName(string typeName)
        {
            if (typeName == null || typeName.Length == 0)
            {
                return string.Empty;
            }

            string clean = typeName;
            int comma = clean.IndexOf(',');
            if (comma >= 0)
            {
                clean = clean.Substring(0, comma);
            }

            clean = clean.Trim();
            int dot = clean.LastIndexOf('.');
            int plus = clean.LastIndexOf('+');
            int sep = dot > plus ? dot : plus;
            return sep >= 0 ? clean.Substring(sep + 1) : clean;
        }

        /// <summary>
        /// True when <paramref name="serviceTypeName"/> is a Sims 3 world service that spawns NPCs or
        /// lot objects (NewspaperDelivery first, plus all Sims3.Gameplay.Services.* subclasses).
        /// </summary>
        public static bool IsSuppressibleWorldService(string serviceTypeName)
        {
            if (serviceTypeName == null || serviceTypeName.Length == 0)
            {
                return false;
            }

            string trimmed = serviceTypeName;
            int comma = trimmed.IndexOf(',');
            if (comma >= 0)
            {
                trimmed = trimmed.Substring(0, comma);
            }

            trimmed = trimmed.Trim();
            if (trimmed.Length == 0
                || trimmed == "Sims3.Gameplay.Services.Services"
                || trimmed == "Sims3.Gameplay.Services.Service"
                || trimmed == "Services"
                || trimmed == "Service")
            {
                return false;
            }

            if (trimmed.StartsWith("Sims3.Gameplay.Services.", StringComparison.Ordinal))
            {
                return true;
            }

            string leaf = ExtractLeafTypeName(trimmed);
            for (int i = 0; i < KnownServiceLeafNames.Length; i++)
            {
                if (trimmed == KnownServiceLeafNames[i] || leaf == KnownServiceLeafNames[i])
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when a client-role session in presenter mode should suppress <paramref name="serviceTypeName"/>.
        /// Server sessions always return false.
        /// </summary>
        public static bool ShouldSuppressWorldService(bool isClientRole, bool presenterOn, string serviceTypeName)
        {
            return isClientRole && presenterOn && IsSuppressibleWorldService(serviceTypeName);
        }

        /// <summary>
        /// True when a local object creation of <paramref name="objectTypeName"/> is allowed on a client.
        /// Server-applied objects always pass; client world-service spawns (e.g. Newspaper) are blocked.
        /// </summary>
        public static bool ShouldAllowLocalObjectSpawn(
            bool isClientRole,
            bool isServerApply,
            bool fromWorldService,
            string objectTypeName)
        {
            if (!isClientRole || isServerApply)
            {
                return true;
            }

            if (fromWorldService)
            {
                return false;
            }

            if (ExtractLeafTypeName(objectTypeName) == "Newspaper")
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>One object line parsed from ObjectListProbe output (obj=Type|wire|local|x,z|runtime|hidden|name).</summary>
    public sealed class WorldObjectRecord
    {
        public string TypeName = "";
        public ulong WireId;
        public ulong LocalId;
        public float X;
        public float Z;
        public bool Runtime;
        public uint HiddenFlags;
        public string Name = "-";
    }

    /// <summary>One server-id lookup row from ObjectListProbe output (id=serverId|Type|local|hidden|inWorld).</summary>
    public sealed class ClientIdMapping
    {
        public ulong ServerId;
        public string TypeName = "-";
        public ulong LocalId;
        public uint HiddenFlags;
        public bool InWorld;
    }

    /// <summary>Offline comparison result matching scripts/object_diff.py semantics.</summary>
    public sealed class WorldObjectDiffResult
    {
        public readonly List<WorldObjectRecord> ClientOnly = new List<WorldObjectRecord>();
        public readonly List<WorldObjectRecord> MissingOnClient = new List<WorldObjectRecord>();
        public readonly List<WorldObjectRecord> HiddenOnClient = new List<WorldObjectRecord>();

        public bool IsClean
        {
            get { return ClientOnly.Count == 0 && MissingOnClient.Count == 0 && HiddenOnClient.Count == 0; }
        }

        public string FormatSummary()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder sb = new StringBuilder();
            sb.Append("clean=").Append(IsClean ? "true" : "false")
                .Append(";clientOnly=").Append(ClientOnly.Count.ToString(c))
                .Append(";missing=").Append(MissingOnClient.Count.ToString(c))
                .Append(";hidden=").Append(HiddenOnClient.Count.ToString(c));
            for (int i = 0; i < ClientOnly.Count; i++)
            {
                WorldObjectRecord r = ClientOnly[i];
                sb.Append("\nclient only: ").Append(r.TypeName).Append(' ')
                    .Append(r.WireId.ToString(c)).Append(" at ")
                    .Append(r.X.ToString("0.0", c)).Append(',').Append(r.Z.ToString("0.0", c))
                    .Append(r.Runtime ? " runtime" : " saved");
            }
            for (int i = 0; i < MissingOnClient.Count; i++)
            {
                WorldObjectRecord r = MissingOnClient[i];
                sb.Append("\nno client copy: ").Append(r.TypeName).Append(' ')
                    .Append(r.WireId.ToString(c));
            }
            for (int i = 0; i < HiddenOnClient.Count; i++)
            {
                WorldObjectRecord r = HiddenOnClient[i];
                sb.Append("\nhidden on client: ").Append(r.TypeName).Append(' ')
                    .Append(r.WireId.ToString(c));
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Offline world-object diff helper matching scripts/object_diff.py's probe format and
    /// diff semantics so world-service regressions (e.g. duplicate client Newspaper) are tested offline.
    /// </summary>
    public static class ClientWorldObjectDiff
    {
        public static bool ParseProbeOutput(
            string probeText,
            out List<WorldObjectRecord> objects,
            out List<ClientIdMapping> idMappings)
        {
            objects = new List<WorldObjectRecord>();
            idMappings = new List<ClientIdMapping>();
            if (probeText == null || probeText.Length == 0)
            {
                return false;
            }

            string[] lines = probeText.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            bool hasOk = false;
            CultureInfo c = CultureInfo.InvariantCulture;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.IndexOf("ok=true", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("ok = true", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hasOk = true;
                }

                if (line.StartsWith("obj=", StringComparison.Ordinal))
                {
                    string[] parts = line.Substring(4).Split('|');
                    if (parts.Length < 6)
                    {
                        continue;
                    }

                    ulong wireId;
                    ulong localId;
                    uint hidden;
                    if (!ulong.TryParse(parts[1], NumberStyles.None, c, out wireId)
                        || !ulong.TryParse(parts[2], NumberStyles.None, c, out localId)
                        || !uint.TryParse(parts[5], NumberStyles.None, c, out hidden))
                    {
                        continue;
                    }

                    float x = 0f;
                    float z = 0f;
                    string[] coords = parts[3].Split(',');
                    if (coords.Length >= 2)
                    {
                        float.TryParse(coords[0], NumberStyles.Float, c, out x);
                        float.TryParse(coords[1], NumberStyles.Float, c, out z);
                    }

                    WorldObjectRecord rec = new WorldObjectRecord();
                    rec.TypeName = parts[0];
                    rec.WireId = wireId;
                    rec.LocalId = localId;
                    rec.X = x;
                    rec.Z = z;
                    rec.Runtime = parts[4] == "1";
                    rec.HiddenFlags = hidden;
                    rec.Name = parts.Length > 6 ? parts[6] : "-";
                    objects.Add(rec);
                }
                else if (line.StartsWith("id=", StringComparison.Ordinal))
                {
                    string[] parts = line.Substring(3).Split('|');
                    if (parts.Length < 5)
                    {
                        continue;
                    }

                    ulong serverId;
                    ulong localId;
                    uint hidden;
                    if (!ulong.TryParse(parts[0], NumberStyles.None, c, out serverId)
                        || !ulong.TryParse(parts[2], NumberStyles.None, c, out localId)
                        || !uint.TryParse(parts[3], NumberStyles.None, c, out hidden))
                    {
                        continue;
                    }

                    ClientIdMapping map = new ClientIdMapping();
                    map.ServerId = serverId;
                    map.TypeName = parts[1];
                    map.LocalId = localId;
                    map.HiddenFlags = hidden;
                    map.InWorld = parts[4] == "1";
                    idMappings.Add(map);
                }
            }

            return hasOk;
        }

        public static WorldObjectDiffResult Compare(
            IList<WorldObjectRecord> serverObjects,
            IList<WorldObjectRecord> clientObjects,
            IList<ClientIdMapping> clientMappings,
            string typeFilter)
        {
            WorldObjectDiffResult result = new WorldObjectDiffResult();
            Dictionary<ulong, WorldObjectRecord> serverById = new Dictionary<ulong, WorldObjectRecord>();
            if (serverObjects != null)
            {
                for (int i = 0; i < serverObjects.Count; i++)
                {
                    WorldObjectRecord r = serverObjects[i];
                    if (r != null && MatchesTypeFilter(r.TypeName, typeFilter))
                    {
                        serverById[r.WireId] = r;
                    }
                }
            }

            Dictionary<ulong, WorldObjectRecord> clientById = new Dictionary<ulong, WorldObjectRecord>();
            if (clientObjects != null)
            {
                for (int i = 0; i < clientObjects.Count; i++)
                {
                    WorldObjectRecord r = clientObjects[i];
                    if (r == null || !MatchesTypeFilter(r.TypeName, typeFilter))
                    {
                        continue;
                    }

                    clientById[r.WireId] = r;
                    if (!serverById.ContainsKey(r.WireId))
                    {
                        result.ClientOnly.Add(r);
                    }
                }
            }

            Dictionary<ulong, ClientIdMapping> mapById = new Dictionary<ulong, ClientIdMapping>();
            if (clientMappings != null)
            {
                for (int i = 0; i < clientMappings.Count; i++)
                {
                    ClientIdMapping m = clientMappings[i];
                    if (m != null)
                    {
                        mapById[m.ServerId] = m;
                    }
                }
            }

            foreach (KeyValuePair<ulong, WorldObjectRecord> entry in serverById)
            {
                WorldObjectRecord srv = entry.Value;
                WorldObjectRecord cli;
                if (clientById.TryGetValue(srv.WireId, out cli))
                {
                    if (srv.HiddenFlags == 0u && cli.HiddenFlags != 0u)
                    {
                        result.HiddenOnClient.Add(srv);
                    }
                    continue;
                }

                ClientIdMapping mapped;
                if (mapById.TryGetValue(srv.WireId, out mapped) && mapped.LocalId != 0uL && mapped.InWorld && mapped.TypeName != "-")
                {
                    if (srv.HiddenFlags == 0u && mapped.HiddenFlags != 0u)
                    {
                        result.HiddenOnClient.Add(srv);
                    }
                    continue;
                }

                result.MissingOnClient.Add(srv);
            }

            return result;
        }

        private static bool MatchesTypeFilter(string typeName, string typeFilter)
        {
            if (typeFilter == null || typeFilter.Length == 0)
            {
                return true;
            }

            if (typeName == null || typeName.Length == 0)
            {
                return false;
            }

            string[] wanted = typeFilter.Split(',');
            for (int i = 0; i < wanted.Length; i++)
            {
                if (string.Compare(wanted[i].Trim(), typeName, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
