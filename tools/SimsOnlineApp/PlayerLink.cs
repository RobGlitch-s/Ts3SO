using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SimsOnlineApp;

/// <summary>
/// One player of the per-player-lot model (PLANO-ONLINE-TS3.md), first version ("longe" level):
///  - opens the player's own game through a local controller in idle mode (no periodic world snapshot);
///  - the player picks a Sim and takes its whole family (autonomy off);
///  - every second, sends the family's positions and actions to the bridge;
///  - the family's "go here" commands are relayed; the other players' Sims (puppets, autonomy off) walk the same
///    way in this game, and their position is corrected when it drifts.
/// </summary>
public sealed class PlayerLink : IDisposable
{
    const double TeleportMeters = 12;   // farther than this: correct by teleport
    const double WalkMeters = 2.5;      // farther than this (and idle): walk to the reported position
    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    sealed class SimPos
    {
        public ulong Desc;
        public ulong LocalId;
        public double X, Y, Z;
        public string Running = "";
        public ulong Lot;
        public bool Present;
        public ulong InteractionId;
        public bool HasTarget;
        public double Tx, Ty, Tz;
        public ulong TargetId;          // object or Sim the action is on (0 = the ground)
        public bool User;               // the player picked it (not autonomy)
        public string PickType = "", PickName = "", PickPath = ""; // hex, as the mod sends them
        public string Social = "";      // hex action key when the action is a social
        public string TargetType = "";  // hex type of the object the action is on (to find its twin in another game)
        public int TargetQ = -1;        // a dish's quality
        public string TgX = "", TgY = "", TgZ = "";  // where that object is
        public int SocialEffect = -1;   // a running social: the effect its game picked (accept/reject, animation)
    }

    readonly Dictionary<ulong, ulong> _lastSentInteraction = new(); // own family: last interaction id relayed
    SimEntry? _pendingClaim;
    bool _ready;
    public bool Ready => _ready;

    sealed class Puppet
    {
        public ulong Desc;
        public int Owner;
        public SimPos? Remote;          // what its owner reported
        public bool AutonomyOff;
        public DateTime LastCommand = DateTime.MinValue;
        public (string Msg, DateTime Until)? RetryAct;      // an action whose object did not exist here: replayed once the object was made
        public DateTime DivergeSince = DateTime.MinValue;  // owner and copy have been doing different things since…
        public bool DivergeLogged;
        public ulong GreetedLot;       // the lot it was last let into in this game
        public bool GreetedOnLot;       // that greeting happened with the copy already on the lot
        public DateTime LastGreet = DateTime.MinValue;
        public ulong InvitedLot;                            // the lot where a resident here already invited it in
        public DateTime LastInviteTry = DateTime.MinValue;
        public DateTime InvitedAt = DateTime.MinValue;
        public DateTime RemoteBusyAt = DateTime.UtcNow;      // last time its owner reported it doing something
        public DateTime LastFinishCook = DateTime.MinValue;
        public DateTime LastFollowTrace = DateTime.MinValue;
        public DateTime HeldUntil = DateTime.MinValue;   // the owner eats its plate; the copy still has to hold its own
        public DateTime HeldTry = DateTime.MinValue;
        public (string Line, DateTime Until)? PendingSeat;  // the owner is sitting down to eat (plain "sit" = part of it)
        public string? OwnerTable;                          // where the owner eats: table…
        public string OwnerChair = "0";                     // …and chair (0 = not known yet)
        public DateTime OwnerTableAt = DateTime.MinValue;
        public bool SeatDone;
        public (string Dish, DateTime Until)? PendingEat;   // the copy's plate, waiting for the owner's table
        public (string Msg, DateTime Until)? PendingCleanup; // the owner cleared its plate; the copy does once it ate
        public string? MyDish;                              // the copy's own plate (served by the app)
        public DateTime? WashWanted;                        // the owner cleared/washed its plate at that time
        public bool WashAsked;
        public (string Type, int Quality, string X, string Y, string Z, DateTime Until)? PendingDish; // owner's dish quality, for the copy's own dish      // when a resident here was told to invite it (animation running)
        public double MarkX, MarkZ;                         // where the copy was when it last made progress
        public DateTime MarkAt = DateTime.MinValue;
    }

    const ulong NoLot = ulong.MaxValue; // the world, not a lot
    DateTime _lastClockSet = DateTime.MinValue;

    string _relayAddress;
    readonly string _name;
    readonly bool _sandboxed;
    readonly string _ts3;
    readonly CancellationTokenSource _cts = new();

    TcpClient? _relay;
    StreamWriter? _relayWriter;
    Controller? _agent;
    AdminClient? _admin;
    int _publicPort;
    string _statePath = "";
    string _speed = "Normal";
    DateTime _lastSpeedAssert = DateTime.MinValue;

    readonly HashSet<ulong> _family = new();                 // description ids of this player's family
    // The Sims THIS player controls. Alone in a family: all of it. A family shared by several players: each one
    // controls the Sim they picked, and the rest of the family is controlled by the first of them (lowest number).
    readonly HashSet<ulong> _mine = new();
    ulong _myChosen;
    ulong _autonomyOff;   // the one Sim of mine whose autonomy is off: the one the player has selected
    readonly Dictionary<int, (ulong Chosen, List<ulong> Sims)> _claimSims = new();
    readonly Dictionary<ulong, SimPos> _local = new();       // last MP_STATUS, by description id
    readonly Dictionary<ulong, ulong> _descByLocalId = new();
    readonly Dictionary<ulong, Puppet> _puppets = new();     // other players' Sims, by description id
    readonly Dictionary<int, string> _playerNames = new();

    public int PlayerId { get; private set; }
    public string Save { get; private set; } = "";
    public List<SimEntry> Sims { get; private set; } = new();
    public string LogPath => _agent?.LogPath ?? "";

    public event Action<string>? Log;
    public event Action<string, bool>? Status;               // text, ok (green) / in progress
    public event Action<List<string>>? Players;
    public event Action? SimsReady;
    public event Action<string>? Ended;

    public PlayerLink(string relayAddress, string name, bool sandboxed, string ts3)
    {
        _relayAddress = relayAddress;
        _name = name;
        _sandboxed = sandboxed;
        _ts3 = ts3;
        Log += t => Trace(t);
        Status += (t, _) => Trace("status: " + t);
    }

    // ---------------------------------------------------------------- start

    public async Task StartAsync()
    {
        Say("Conectando à ponte " + _relayAddress + " ...", false);
        (string host, int port) = SimsList.SplitEndpoint(_relayAddress);
        _relay = new TcpClient { NoDelay = true };
        using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try { await _relay.ConnectAsync(host, port, t.Token); }
            catch
            {
                throw new InvalidOperationException($"A ponte {_relayAddress} não respondeu. Confira se o servidor está ligado, o Radmin conectado e o firewall liberado.");
            }
        }
        NetworkStream stream = _relay.GetStream();
        _relayWriter = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        var reader = new StreamReader(stream, Encoding.UTF8);
        SendRelay(new JsonObject { ["t"] = "hello", ["name"] = _name });
        string? first;
        using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            first = await reader.ReadLineAsync(t.Token);
        var welcome = first == null ? null : JsonNode.Parse(first) as JsonObject;
        if (welcome?["t"]?.GetValue<string>() != "welcome") throw new InvalidOperationException("A ponte não respondeu como esperado.");
        PlayerId = welcome["player"]!.GetValue<int>();
        Save = welcome["save"]!.GetValue<string>();
        _speed = welcome["speed"]?.GetValue<string>() ?? "Normal";
        _leaderId = welcome["leader"]?.GetValue<int>() ?? PlayerId;
        Log?.Invoke($"Você é o jogador {PlayerId}. Save da sessão: {Save}.");
        if (welcome["families"] is JsonArray families && families.Count > 0)
        {
            // Another player already read this save: pick the family now, it is taken when the game is ready.
            Sims = ParseFamilies(families);
            Say("Escolha a sua família já; o app assume ela quando o jogo carregar.", false);
            SimsReady?.Invoke();
        }
        // The session save comes from the bridge: same files, same hashes, for every player.
        _savesDir = _sandboxed ? Sandbox.SavesDir : Game.SavesDir;
        Directory.CreateDirectory(_savesDir);
        if (welcome["manifest"] is JsonArray manifest && manifest.Count > 0)
            await EnsureSaveAsync(reader, manifest);
        else if (!Directory.Exists(Path.Combine(_savesDir, Save)))
            throw new InvalidOperationException($"A ponte não mandou o save \"{Save}\" e ele não está na sua pasta Saves.");

        _ = Task.Run(() => RelayLoopAsync(reader));
        string savesDir = _savesDir;

        // The local controller, idle: it opens this player's game and keeps the bridge, nothing periodic.
        _publicPort = AdminClient.FreePort();
        int adminPort = AdminClient.FreePort();
        _admin = new AdminClient(adminPort);
        _statePath = Path.Combine(AppPaths.DataDir, $"player-{PlayerId}-{(_sandboxed ? "caixa" : "pc")}.state.json");
        try { File.Delete(_statePath); } catch { }
        var args = new List<string>
        {
            "--ts3", _ts3, "--save", Save, "--listen", "127.0.0.1:" + _publicPort,
            "--bridgectl-listen", "127.0.0.1:" + adminPort, "--host-timeout-seconds", "900", "--state-file", _statePath,
        };
        if (_sandboxed) args.AddRange(new[] { "--ts3-sandboxie-box", Sandbox.BoxName, "--ts3-sandboxie-start", Sandbox.StartExe });
        var env = new Dictionary<string, string?>
        {
            ["SIMSONLINE_NO_FORK_OK"] = "1",
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1", // event lines with '.' decimals
            ["SIMSONLINE_ROUTE_STREAM"] = null,
            ["SIMSONLINE_PRESENTATION_STREAM"] = null,
            ["SIMSONLINE_CHECKPOINT_SAVE"] = null,
            ["SIMSONLINE_SERVER_SAVES_DIR"] = savesDir, // where this player's copy of the session save is
            ["SIMSONLINE_TS3_ARGS"] = "-SimWhileMinimized:true", // keeps simulating minimized or out of focus
        };
        Trace($"controlador local: público 127.0.0.1:{_publicPort}, admin 127.0.0.1:{adminPort}, caixa={_sandboxed}");
        _agent = new Controller(AppPaths.ServerExe, args, env, $"jogador{PlayerId}");
        _agent.Line += OnAgentLine;
        _agent.Exited += code => { if (!_cts.IsCancellationRequested) Ended?.Invoke($"O jogo/controlador fechou (código {code})."); };
        Say("Abrindo o seu The Sims 3 e carregando o save (alguns minutos) ...", false);

        // Wait for the game in the world.
        DateTime deadline = DateTime.UtcNow.AddMinutes(15);
        while (true)
        {
            if (_cts.IsCancellationRequested) return;
            if (!_agent.Running) throw new InvalidOperationException("O controlador do jogo parou antes de ficar pronto. Veja o log.");
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("O jogo demorou demais para carregar.");
            if (ReadPhase() == "ready") break;
            await Task.Delay(2000, _cts.Token);
        }

        await _admin.SendAsync("MP_PLAYER 1");
        await _admin.SendAsync("MP_CAS_ALLOW 1"); // CAS online: the outfits of my Sims travel to the other games
        await _admin.SendAsync("MP_BUILD_ALLOW 1"); // build/buy online: every player has their own live/buy/build mode; the changes travel
        await _admin.SendAsync("SET_GAME_SPEED " + _speed);
        await _admin.SendAsync("NOTIFY " + AdminClient.Hex("Sims3Online: conectado como jogador " + PlayerId));

        Say("Lendo os Sims do mundo ...", false);
        Sims = await SimsList.FetchAsync("127.0.0.1:" + _publicPort, PlayerId, _cts.Token);
        SendRelay(new JsonObject { ["t"] = "families", ["list"] = FamiliesJson(Sims) });
        _ready = true;
        Trace($"jogo pronto: {Sims.Count} Sims lidos");
        _ = Task.Run(SpeedLoopAsync);
        _ = Task.Run(ClockLoopAsync);
        _ = Task.Run(WriteActionCatalogAsync);
        SimsReady?.Invoke();
        if (_pendingClaim != null)
        {
            SimEntry chosen = Sims.FirstOrDefault(s => s.DescId == _pendingClaim.DescId) ?? _pendingClaim;
            _pendingClaim = null;
            await ClaimAsync(chosen);
        }
        else
        {
            Say("Escolha o seu Sim e clique em \"Assumir família\".", true);
        }
    }

    string _savesDir = "";
    readonly List<string> _heldLines = new();

    /// <summary>
    /// Checks this player's copy of the session save against the bridge's list (size + SHA-256 per file); when it is
    /// missing or different, downloads it from the bridge before the game opens. The old copy is kept as .anterior.
    /// </summary>
    async Task EnsureSaveAsync(StreamReader reader, JsonArray manifest)
    {
        string target = Path.Combine(_savesDir, Save);
        if (SaveFiles.Matches(target, manifest))
        {
            Trace("save da sessão: a cópia deste PC já é igual à da ponte");
            Log?.Invoke("Save da sessão: a sua cópia já está igual à da ponte.");
            return;
        }
        long total = manifest.Sum(n => n!["s"]!.GetValue<long>());
        Say($"Baixando o save da sessão ({total / 1048576.0:F1} MB) ...", false);
        string staging = target + ".baixando";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        SendRelay(new JsonObject { ["t"] = "getsave" });
        long received = 0;
        int lastPercent = -1;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            while (true)
            {
                string? line = await reader.ReadLineAsync(timeout.Token);
                if (line == null) throw new InvalidOperationException("A ponte fechou a conexão durante o envio do save.");
                if (JsonNode.Parse(line) is not JsonObject msg) continue;
                string type = msg["t"]?.GetValue<string>() ?? "";
                if (type == "saveend") break;
                if (type != "savechunk")
                {
                    _heldLines.Add(line); // players, claims… arriving meanwhile: handled once the download is over
                    continue;
                }
                byte[] data = Convert.FromBase64String(msg["d"]!.GetValue<string>());
                using (var fs = new FileStream(Path.Combine(staging, Path.GetFileName(msg["n"]!.GetValue<string>())), FileMode.OpenOrCreate, FileAccess.Write))
                {
                    fs.Position = msg["o"]!.GetValue<long>();
                    fs.Write(data);
                }
                received += data.Length;
                int percent = total == 0 ? 100 : (int)(received * 100 / total);
                if (percent / 10 != lastPercent / 10)
                {
                    lastPercent = percent;
                    Say($"Baixando o save da sessão: {percent}% ...", false);
                }
            }
        }
        if (!SaveFiles.Matches(staging, manifest))
            throw new InvalidOperationException("O save baixado não confere com o da ponte (arquivo corrompido na transferência). Tente entrar de novo.");
        SaveFiles.Replace(staging, target);
        Trace($"save da sessão baixado e conferido: {manifest.Count} arquivos, {total} bytes");
        Log?.Invoke("✔ Save da sessão baixado e conferido.");
    }

    /// <summary>
    /// The bridge asks this game (the reference) to save the session: the other players' Sims are first put where
    /// their own games have them, then the game saves and the save goes back to the bridge.
    /// </summary>
    /// <summary>
    /// For a session save in another player's game: this family's needs and moods (PROBE_SIM_STATE) and job, funds
    /// and skills (PROBE_SIM_DETAILS), as the mod reports them (entries joined by ';', at most 8 Sims per probe).
    /// </summary>
    async Task SendFamilyStateAsync()
    {
        List<ulong> ids;
        lock (_local) lock (_family)
            ids = _mine.Where(d => _local.TryGetValue(d, out SimPos? p) && p.Present).Select(d => _local[d].LocalId).ToList();
        var state = new List<string>();
        var details = new List<string>();
        foreach (ulong[] batch in ids.Chunk(8))
        {
            string list = string.Join(",", batch);
            (bool ok1, string s) = await _admin!.SendAsync("PROBE_SIM_STATE " + list);
            if (ok1 && s.Length > 0 && s != "-") state.AddRange(s.Split(';', StringSplitOptions.RemoveEmptyEntries));
            (bool ok2, string d) = await _admin!.SendAsync("PROBE_SIM_DETAILS " + list);
            if (ok2 && d.Length > 0 && d != "-") details.AddRange(d.Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        var st = new JsonArray();
        foreach (string e in state) st.Add(e);
        var dt = new JsonArray();
        foreach (string e in details) dt.Add(e);
        SendRelay(new JsonObject { ["t"] = "famstate", ["state"] = st, ["details"] = dt });
        Trace($"estado da família enviado para o salvamento: {state.Count} necessidades/humores, {details.Count} detalhes");
    }

    async Task SaveSessionAsync(JsonArray? states)
    {
        try
        {
            Say("Salvando a sessão ...", false);
            // The other players' families as their own games have them, onto this game's copies before the save.
            int applied = 0, failed = 0;
            foreach (JsonNode? fam in states ?? new JsonArray())
            {
                foreach (JsonNode? e in fam!["state"]!.AsArray())
                {
                    (bool okS, string whyS) = await _admin!.SendAsync("APPLY_SIM_STATE " + e!.GetValue<string>());
                    if (okS) applied++; else { failed++; Trace("aplicar necessidades/humores: FALHOU " + whyS); }
                }
                foreach (JsonNode? e in fam["details"]!.AsArray())
                {
                    (bool okD, string whyD) = await _admin!.SendAsync("APPLY_SIM_DETAILS " + e!.GetValue<string>());
                    if (okD) applied++; else { failed++; Trace("aplicar emprego/dinheiro/habilidades: FALHOU " + whyD); }
                }
            }
            if (applied + failed > 0) Trace($"estado das outras famílias aplicado antes de salvar: {applied} ok, {failed} falharam");
            List<Puppet> puppets;
            lock (_puppets) puppets = _puppets.Values.Where(p => p.Remote != null).ToList();
            foreach (Puppet pup in puppets)
            {
                SimPos? local;
                lock (_local) _local.TryGetValue(pup.Desc, out local);
                if (local == null || !local.Present) continue;
                await _admin!.SendAsync(string.Format(C, "MP_SET_POSITION {0} {1} {2} {3}", local.LocalId, pup.Remote!.X, pup.Remote.Y, pup.Remote.Z));
            }
            (bool ok, string why) = await _admin!.SendAsync("SAVE_GAME " + AdminClient.Hex(Save), 180);
            if (!ok) throw new InvalidOperationException("o jogo não salvou: " + why);

            string dir = Path.Combine(_savesDir, Save);
            JsonArray manifest = SaveFiles.Manifest(dir);
            SendRelay(new JsonObject { ["t"] = "upstart", ["dir"] = dir, ["manifest"] = manifest.DeepClone() });
            byte[] buffer = new byte[SaveFiles.ChunkBytes];
            foreach (JsonNode? f in manifest)
            {
                string name = f!["n"]!.GetValue<string>();
                using FileStream s = new(Path.Combine(dir, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long offset = 0;
                do
                {
                    int read = await s.ReadAsync(buffer);
                    SendRelay(new JsonObject { ["t"] = "upchunk", ["n"] = name, ["o"] = offset, ["d"] = Convert.ToBase64String(buffer, 0, read) });
                    offset += read;
                } while (offset < s.Length);
            }
            SendRelay(new JsonObject { ["t"] = "upend" });
            Trace($"sessão salva no jogo e enviada à ponte ({manifest.Count} arquivos)");
            Say("✔ Sessão salva e enviada à ponte.", true);
        }
        catch (Exception e)
        {
            Trace("falha ao salvar a sessão: " + e.Message);
            SendRelay(new JsonObject { ["t"] = "upfail", ["why"] = e.Message });
            Say("Falha ao salvar a sessão: " + e.Message, false);
        }
    }

    /// <summary>Before the game is ready: remember the choice, take it once the game is in the world.</summary>
    public void ClaimWhenReady(SimEntry chosen)
    {
        _pendingClaim = chosen;
        Say($"O app vai assumir a família de {chosen.Name} quando o jogo carregar.", false);
    }

    static JsonArray FamiliesJson(List<SimEntry> sims)
    {
        var list = new JsonArray();
        foreach (SimEntry s in sims.Where(s => s.HouseholdId != 0 && s.DescId != 0))
            list.Add(new JsonObject { ["id"] = s.Id, ["n"] = s.Name, ["h"] = s.HouseholdId.ToString(C), ["d"] = s.DescId.ToString(C) });
        return list;
    }

    static List<SimEntry> ParseFamilies(JsonArray list) =>
        list.Select(n => new SimEntry(n!["id"]!.GetValue<string>(), n["n"]!.GetValue<string>(), null,
            ulong.Parse(n["h"]!.GetValue<string>(), C), ulong.Parse(n["d"]!.GetValue<string>(), C))).ToList();

    string ReadPhase()
    {
        try
        {
            using var fs = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(fs);
            return doc.RootElement.GetProperty("phase").GetString() ?? "";
        }
        catch { return ""; }
    }

    // ---------------------------------------------------------------- family

    public ulong MyHousehold { get; private set; }
    bool _syncStarted;

    /// <summary>Households other players control: household → player name (for the family list).</summary>
    public Dictionary<ulong, string> ClaimedByOthers
    {
        get { lock (_claims) return _claims.Values.Where(c => c.Household != 0).GroupBy(c => c.Household).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(c => c.Name))); }
    }

    readonly Dictionary<int, (ulong Household, string Name)> _claims = new();

    public async Task ClaimAsync(SimEntry chosen)
    {
        List<SimEntry> family = Sims.Where(s => s.HouseholdId == chosen.HouseholdId && s.HouseholdId != 0 && s.DescId != 0).ToList();
        if (family.Count == 0) family = new List<SimEntry> { chosen };

        // Switching family during the session: the old one goes back to being an ordinary family of the town.
        if (MyHousehold != 0 && MyHousehold != chosen.HouseholdId)
        {
            foreach (SimEntry old in Sims.Where(s => s.HouseholdId == MyHousehold))
                await _admin!.SendAsync($"ENABLE_AUTONOMY {old.Id} reset");
            Log?.Invoke("A família anterior voltou a ter autonomia.");
        }
        MyHousehold = chosen.HouseholdId;
        lock (_family)
        {
            _family.Clear();
            foreach (SimEntry s in family) _family.Add(s.DescId);
        }
        lock (_local) _lastSentInteraction.Clear();
        _myChosen = chosen.DescId;
        await RecomputeOwnershipAsync();
        string familyName = FamilyName(family);
        var ids = new JsonArray();
        foreach (SimEntry s in family) ids.Add(s.DescId.ToString(C));
        SendRelay(new JsonObject { ["t"] = "claim", ["household"] = chosen.HouseholdId.ToString(C), ["family"] = familyName,
                                   ["sims"] = ids, ["sim"] = chosen.DescId.ToString(C) });

        // Selecting a Sim of another household makes the game switch its active household to that family
        // (PlumbBob.ForceSelectActor → the game's own active-household change).
        (bool selected, string why) = await _admin!.SendAsync("SET_ACTIVE_SIM " + chosen.Id);
        Log?.Invoke(selected ? $"No jogo, {chosen.Name} agora é o Sim selecionado (família {familyName})."
                             : "Não consegui selecionar o Sim no jogo: " + why);

        // Only the Sim the player controls has no autonomy; the rest of the family lives on its own (and what they
        // do is sent to the other games like the player's own picks).
        foreach (SimEntry s in family)
        {
            bool mine;
            lock (_family) mine = _mine.Contains(s.DescId);
            if (s.DescId == chosen.DescId) await _admin!.SendAsync($"DISABLE_AUTONOMY {s.Id} 0");
            else if (mine) await _admin!.SendAsync($"ENABLE_AUTONOMY {s.Id} reset");
        }
        _autonomyOff = chosen.DescId;
        Log?.Invoke($"Família {familyName}: {chosen.Name} sem autonomia (você controla); os outros da família com autonomia.");
        Say($"✔ Jogando com a família {familyName}. Os Sims dos outros jogadores aparecem andando no seu mundo.", true);
        SimsReady?.Invoke(); // the list marks "(sua família)"
        if (!_syncStarted)
        {
            _syncStarted = true;
            _ = Task.Run(SyncLoopAsync);
            _ = Task.Run(FastLoopAsync);
        }
    }

    /// <summary>
    /// Who controls each Sim, from every player's pick. A player controls the Sim they picked; the rest of a family
    /// is controlled by the first player (lowest number) in it. Everything another player controls is a copy here
    /// (a puppet that repeats what that player does); what I control, I play and send.
    /// </summary>
    async Task RecomputeOwnershipAsync()
    {
        var owner = new Dictionary<ulong, int>();
        var players = new List<(int Id, ulong Chosen, List<ulong> Sims)>();
        List<ulong> myFamily;
        lock (_family) myFamily = _family.ToList();
        if (myFamily.Count > 0) players.Add((PlayerId, _myChosen, myFamily));
        lock (_claimSims) foreach (var kv in _claimSims) players.Add((kv.Key, kv.Value.Chosen, kv.Value.Sims));
        players.Sort((a, b) => a.Id.CompareTo(b.Id));
        foreach (var p in players)            // the rest of each family: its first player
            foreach (ulong d in p.Sims)
                if (!owner.ContainsKey(d)) owner[d] = p.Id;
        foreach (var p in players)            // each player's own pick wins
            if (p.Chosen != 0) owner[p.Chosen] = p.Id;

        var newlyMine = new List<ulong>();
        var released = new List<Puppet>();
        lock (_family) lock (_puppets)
        {
            var oldMine = new HashSet<ulong>(_mine);
            _mine.Clear();
            foreach (ulong d in myFamily)
                if (!owner.TryGetValue(d, out int o) || o == PlayerId) _mine.Add(d);
            foreach (ulong d in _mine)
            {
                if (!oldMine.Contains(d)) newlyMine.Add(d);
                _puppets.Remove(d);
            }
            // Copies of Sims whose player left or changed family, and that nobody plays now.
            foreach (Puppet pup in _puppets.Values.ToList())
                if (!owner.TryGetValue(pup.Desc, out int o) || o == PlayerId)
                {
                    _puppets.Remove(pup.Desc);
                    if (!_mine.Contains(pup.Desc)) released.Add(pup);
                }
            foreach (var kv in owner)
            {
                if (kv.Value == PlayerId) continue;
                if (_puppets.TryGetValue(kv.Key, out Puppet? pup)) { pup.Owner = kv.Value; continue; }
                _puppets[kv.Key] = new Puppet { Desc = kv.Key, Owner = kv.Value };
            }
        }
        await RestoreAutonomyAsync(released);
        // The copies here never let their cooking burn or catch fire (see MP_NOFIRE in the mod).
        if (_admin != null)
        {
            string copies;
            lock (_puppets) copies = string.Join(",", _puppets.Keys);
            await _admin.SendAsync("MP_NOFIRE " + (copies.Length > 0 ? copies : "-"));
        }
        if (newlyMine.Count > 0 && _syncStarted)
        {
            Trace($"Sims que eu controlo agora: {string.Join(", ", newlyMine)}");
            // Taken over from a player who left: they live on their own here (autonomy on), unless selected.
            foreach (ulong d in newlyMine.Where(d => d != _autonomyOff))
            {
                string? id = Sims.FirstOrDefault(s => s.DescId == d)?.Id;
                if (id != null) await _admin!.SendAsync($"ENABLE_AUTONOMY {id} reset");
            }
        }
    }

    static string FamilyName(List<SimEntry> family)
    {
        string first = family[0].Name;
        int space = first.LastIndexOf(' ');
        return space > 0 ? first[(space + 1)..] : first;
    }

    // ---------------------------------------------------------------- loops

    // ---- the life of my Sims' actions: the mod follows each one in the queue (MP_LIFE) and says whether it ended by
    // itself or the player cancelled it; a cancelled one is cancelled at once on the copies (no more waiting to see
    // that the owner "stopped").
    int _lifeSeq;

    async Task SyncLifeAsync()
    {
        (bool ok, string report) = await _admin!.SendAsync($"MP_LIFE {_lifeSeq}");
        if (!ok) return;
        string[] parts = report.Split(';');
        if (!int.TryParse(parts[0], out int last)) return;
        bool first = _lifeSeq == 0;
        _lifeSeq = Math.Max(_lifeSeq, last);
        if (first) return;   // what happened before this app looked is old news
        var cancelled = new JsonArray();
        foreach (string entry in parts.Skip(1))
        {
            string[] f = entry.Split(':');
            // A teleport of my Sim (the testingcheatsenabled "Teleport Me Here", a genie, a teleporter) ended: its final
            // position goes out at once (the game runs Terrain.TeleportMeHere, which is no walk on the other games).
            if (f.Length >= 6 && f[2] == "E" && f[5] == "0" && IsTeleport(f[4]) && ulong.TryParse(f[1], out ulong tpDesc))
            {
                bool tpMine;
                lock (_family) tpMine = _mine.Contains(tpDesc);
                if (tpMine) await SendTeleportAsync(tpDesc, "interação " + ShortName(f[4]));
                continue;
            }
            // The central record of my Sims' interactions (queued / started / ended, what it was on, how long it ran):
            // one line each in the trace, to read what happened when two games disagree.
            if (f.Length >= 8 && ulong.TryParse(f[1], out ulong rec))
            {
                bool recMine; lock (_family) recMine = _mine.Contains(rec);
                if (recMine)
                    Trace($"[interação] {rec} {(f[2] == "Q" ? "na fila" : f[2] == "S" ? "começou" : f[5] == "1" ? "CANCELADA" : "terminou")}: {ShortName(f[4])} em {f[6]}{(f[2] == "E" ? $" ({f[7]} ms)" : "")}");
            }
            if (f.Length < 6 || f[2] != "E" || f[5] != "1") continue;
            if (!ulong.TryParse(f[1], out ulong d)) continue;
            bool mine;
            lock (_family) mine = _mine.Contains(d);
            if (!mine) continue;
            cancelled.Add(new JsonObject { ["d"] = f[1], ["type"] = f[4] });
            Trace($"cancelei {ShortName(f[4])} de {d} → avisar os outros jogos");
        }
        if (cancelled.Count > 0) SendRelay(new JsonObject { ["t"] = "life", ["cancel"] = cancelled });
    }

    // ---- lot reconcile (incremental): instead of re-importing the whole lot (what build/buy mode does, and why it
    // "fixes" plates and trays), the owner of a Sim sends what is around it while it acts, and the other games move or
    // create the missing objects (MP_LOT_NEAR → relay "recon" → MP_RECONCILE). Sent after each new action of the Sim
    // (when the props have appeared), when another game asked ("reconreq": its copy found no equal object), and only
    // when what is around the Sim changed since the last time.
    readonly List<(ulong Desc, DateTime Due)> _reconDue = new();
    readonly Dictionary<ulong, string> _reconLast = new();
    int _reconSent, _reconApplied, _reconFailed;

    void ScheduleRecon(ulong d, params double[] afterSeconds)
    {
        lock (_reconDue)
            foreach (double s in afterSeconds) _reconDue.Add((d, DateTime.UtcNow.AddSeconds(s)));
    }

    async Task SyncReconcileAsync()
    {
        List<ulong> due = new();
        lock (_reconDue)
        {
            DateTime now = DateTime.UtcNow;
            foreach (var item in _reconDue) if (item.Due <= now) due.Add(item.Desc);
            _reconDue.RemoveAll(x => x.Due <= now);
        }
        foreach (ulong d in due.Distinct())
        {
            if (_lotBusy) continue;
            bool mine; lock (_family) mine = _mine.Contains(d);
            if (!mine) continue;
            (bool ok, string rep) = await _admin!.SendAsync($"MP_LOT_NEAR {d} 5");
            int bar = rep.IndexOf('|');
            if (!ok || bar < 0) continue;
            // The game lists the objects in no fixed order: sorted, so the same surroundings give the same text.
            string[] entries = rep[(bar + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries);
            if (entries.Length == 0) continue;
            Array.Sort(entries, StringComparer.Ordinal);
            string body = string.Join(";", entries);
            lock (_reconLast)
            {
                if (_reconLast.TryGetValue(d, out string? last) && last == body) continue;   // nothing changed around it
                _reconLast[d] = body;
            }
            var arr = new JsonArray();
            foreach (string e in entries) arr.Add(e);
            SendRelay(new JsonObject { ["t"] = "recon", ["d"] = d.ToString(C), ["entries"] = arr });
            _reconSent++;
            Trace($"conciliar lote: {arr.Count} objetos perto de {d} → enviar aos outros jogos");
        }
    }

    // Every action class of the game (expansions included) into logs\acoes-catalogo.txt, once per start: what exists,
    // so what the copies replay by themselves and what they do not can be checked against the [interação] lines.
    async Task WriteActionCatalogAsync()
    {
        try
        {
            var all = new List<string>();
            int offset = 0;
            for (int page = 0; page < 200; page++)
            {
                (bool ok, string rep) = await _admin!.SendAsync($"MP_ACTION_CATALOG {offset}");
                int bar = rep.IndexOf('|');
                if (!ok || bar < 0) break;
                all.AddRange(rep[(bar + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries));
                int ni = rep.IndexOf("next=", StringComparison.Ordinal);
                if (ni < 0 || !int.TryParse(rep[(ni + 5)..bar], out int next) || next <= offset) break;
                offset = next;
                if (rep.Contains($"total={offset};")) break;
            }
            var sb = new System.Text.StringBuilder();
            foreach (string n in all)
            {
                string kind = IsResponse(n) ? "reação/resposta" : IsRouting(n) ? "rota" : IsVehicleRide(n) ? "veículo" : IsMeal(n) ? "refeição" : "ação";
                sb.Append(kind).Append('\t').Append(n).Append('\n');
            }
            File.WriteAllText(Path.Combine(AppPaths.LogsDir, "acoes-catalogo.txt"), sb.ToString());
            Trace($"catálogo de ações: {all.Count} tipos gravados em acoes-catalogo.txt");
        }
        catch (Exception e) { Trace("catálogo de ações: " + e.Message); }
    }

    // Services (police, maid, pizza ...): a worker that arrives on a household lot here is told to the other games, which
    // make the same request to their own service so a copy of the worker comes too.
    long _svcSeq = -1;

    async Task SyncServicesAsync()
    {
        (bool ok, string rep) = await _admin!.SendAsync($"MP_SVC_JOURNAL {Math.Max(_svcSeq, 0)}");
        int bar = rep.IndexOf('|');
        if (!ok || bar < 0 || !rep.StartsWith("seq=")) return;
        long seq = long.TryParse(rep[4..rep.IndexOf('|')], out long sv) ? sv : 0;
        bool first = _svcSeq < 0;
        _svcSeq = seq;
        if (first) return;   // what was there before this game was connected is not news
        foreach (string e in rep[(bar + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = e.Split(',');
            if (f.Length < 3) continue;
            SendRelay(new JsonObject { ["t"] = "svc", ["type"] = f[1], ["lot"] = f[2] });
            Trace($"serviço {f[1]} chegou ao lote {f[2]} aqui → avisar os outros jogos");
        }
    }

    async Task ApplyServiceAsync(JsonObject msg)
    {
        string type = msg["type"]?.GetValue<string>() ?? "", lot = msg["lot"]?.GetValue<string>() ?? "";
        if (type.Length == 0 || lot.Length == 0 || _lotBusy) return;
        (bool ok, string rep) = await _admin!.SendAsync($"MP_SERVICE_REQUEST {type} {lot}");
        Trace($"serviço {type} no lote {lot} (de outro jogo) → {(ok ? rep : "FALHOU " + rep)}");
    }

    // Inventory of my Sims, live: MP_INV_GET each second; when it changed, the other games match their copy (MP_INV_SET).
    readonly Dictionary<ulong, string> _invLast = new();

    async Task SyncInventoryAsync()
    {
        List<ulong> mineIds;
        lock (_family) mineIds = _mine.ToList();
        foreach (ulong d in mineIds)
        {
            (bool ok, string rep) = await _admin!.SendAsync($"MP_INV_GET {d}");
            int bar = rep.IndexOf('|');
            if (!ok || bar < 0 || rep.StartsWith("n=-1")) continue;
            string body = rep[(bar + 1)..];
            if (_invLast.TryGetValue(d, out string? last) && last == body) continue;
            bool first = !_invLast.ContainsKey(d);
            _invLast[d] = body;
            if (first && body.Length == 0) continue;   // nothing to say about an empty inventory at the start
            SendRelay(new JsonObject { ["t"] = "inv", ["d"] = d.ToString(C), ["g"] = body });
            Trace($"inventário de {d} mudou → avisar os outros jogos ({rep[..bar]})");
        }
    }

    async Task ApplyInventoryAsync(JsonObject msg)
    {
        if (_lotBusy || !ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong d)) return;
        string g = msg["g"]?.GetValue<string>() ?? "";
        (bool ok, string rep) = await _admin!.SendAsync($"MP_INV_SET {d} {g}");
        Trace($"inventário de {d} (de outro jogo) → {(ok ? rep : "FALHOU " + rep)}");
    }

    async Task ApplyReconcileAsync(JsonObject msg)
    {
        if (_lotBusy || msg["entries"] is not JsonArray arr) return;
        // A copy that is cooking or eating here is left alone: the objects it uses (tray, processor, plate) are its own
        // and moving them stops the preparation. The owner sends them again later.
        bool cooking;
        lock (_local) cooking = _local.Values.Any(p => p.Present && _puppets.ContainsKey(p.Desc) &&
            (p.Running.Contains("Prepare") || p.Running.Contains("Cook") || p.Running.Contains("FoodTray") || p.Running.Contains("Eat") || p.Running.Contains("Serve")));
        if (cooking) { lock (_reconLast) _reconLast.Remove(ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong od) ? od : 0); return; }
        int moved = 0, cloned = 0, already = 0, skipped = 0, failed = 0;
        foreach (JsonNode? n in arr)
        {
            string e = n?.GetValue<string>() ?? "";
            if (e.Length == 0) continue;
            (bool ok, string rep) = await _admin!.SendAsync("MP_RECONCILE " + e);
            if (!ok) failed++;
            else if (rep.Contains("done=moved")) moved++;
            else if (rep.Contains("done=cloned")) cloned++;
            else if (rep.Contains("done=already")) already++;
            else if (rep.Contains("done=skipped")) skipped++;
            else failed++;
        }
        _reconApplied += moved + cloned; _reconFailed += failed;
        if ((moved + cloned) > 0 && ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong rd2))
        {
            Puppet? rp; lock (_puppets) _puppets.TryGetValue(rd2, out rp);
            if (rp?.RetryAct is { } retry)
            {
                rp.RetryAct = null;
                if (DateTime.UtcNow <= retry.Until && JsonNode.Parse(retry.Msg) is JsonObject act)
                {
                    Trace($"conciliar lote: o objeto que faltava agora existe → repetir a ação de {rd2}");
                    await HandleRelayAsync(act);
                }
            }
        }
        if (moved + cloned + failed > 0)
            Trace($"conciliar lote (de {msg["d"]}): {moved} movidos, {cloned} criados, {already} já iguais, {skipped} ignorados, {failed} falharam");
    }

    // ---- teleport (testingcheatsenabled "Teleport Me Here", genie, teleporter). In the game it is the interaction
    // Terrain.TeleportMeHere: Run() calls Terrain.Teleport(actor, destination…), which moves the Sim in one step, not a route.
    // The other games used to get a "go" with the clicked point and WALKED the copy there (or left it where it was when
    // the point was near), then the position stream corrected it late. Now the owner says "tp" with the final position and
    // the copy is moved there at once; a jump of more than TeleportJumpMeters between two readings counts as one too.
    const double TeleportJumpMeters = 20;
    readonly Dictionary<ulong, DateTime> _tpSentAt = new();
    readonly Dictionary<ulong, (double X, double Z)> _prevOwnPos = new();

    static bool IsTeleport(string interaction) =>
        interaction.Contains("TeleportMeHere") || interaction.Contains("TeleporterTeleportMe") || interaction.Contains("WaitBeforeTeleport");

    async Task SendTeleportAsync(ulong d, string why)
    {
        (bool ok, string rep) = await _admin!.SendAsync($"MP_STATUS {d}");
        string[] f = rep.Split(':');
        if (!ok || f.Length < 7 ||
            !double.TryParse(f[2], System.Globalization.NumberStyles.Float, C, out double x) ||
            !double.TryParse(f[3], System.Globalization.NumberStyles.Float, C, out double y) ||
            !double.TryParse(f[4], System.Globalization.NumberStyles.Float, C, out double z)) { Trace($"teleporte de {d}: não consegui ler a posição ({rep})"); return; }
        lock (_local) if (_local.TryGetValue(d, out SimPos? p)) { p.X = x; p.Y = y; p.Z = z; }
        SendTeleport(d, x, y, z, f[6], why);
    }

    void SendTeleport(ulong d, double x, double y, double z, string lot, string why)
    {
        lock (_tpSentAt)
        {
            if (_tpSentAt.TryGetValue(d, out DateTime at) && (DateTime.UtcNow - at).TotalSeconds < 2) return;   // already told
            _tpSentAt[d] = DateTime.UtcNow;
        }
        Trace(string.Format(C, "teleporte de {0} ({1}) → {2:F1},{3:F1},{4:F1}: avisar os outros jogos", d, why, x, y, z));
        SendRelay(new JsonObject { ["t"] = "tp", ["d"] = d.ToString(C), ["x"] = x, ["y"] = y, ["z"] = z, ["lot"] = lot });
    }

    async Task ApplyTeleportAsync(JsonObject msg)
    {
        if (!ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong d)) return;
        Puppet? pup;
        lock (_puppets) _puppets.TryGetValue(d, out pup);
        SimPos? local;
        lock (_local) _local.TryGetValue(d, out local);
        if (pup == null || local == null || !local.Present) { Trace($"teleporte de {d} ignorado: não é Sim de outro jogador no mundo deste jogo"); return; }
        double x = msg["x"]!.GetValue<double>(), y = msg["y"]!.GetValue<double>(), z = msg["z"]!.GetValue<double>();
        // What the copy was walking to (a replayed "go") is dropped first, so nothing pulls it back.
        await _admin!.SendAsync($"MP_CLEAR {local.LocalId}");
        (bool ok, string why) = await _admin.SendAsync(string.Format(C, "MP_SET_POSITION {0} {1} {2} {3}", local.LocalId, x, y, z));
        if (pup.Remote != null) { pup.Remote.X = x; pup.Remote.Y = y; pup.Remote.Z = z; }
        pup.LastCommand = DateTime.UtcNow;
        pup.RemoteBusyAt = DateTime.UtcNow;
        pup.MarkAt = DateTime.UtcNow; pup.MarkX = x; pup.MarkZ = z;
        Trace(string.Format(C, "teleporte de {0} → copiar em {1:F1},{2:F1},{3:F1}: {4}", d, x, y, z, ok ? "ok" : "FALHOU " + why));
    }

    // ---------------------------------------------------------------- Needs online (live)
    //
    // The owner of a Sim is the authority for its needs (hunger, energy, bladder, social, hygiene, fun) and its moodlets.
    // Before this, they travelled only when a session was saved: in the other games the copy ran down by itself while
    // the real Sim was fed, and only hunger had a floor against starving. Now the owner's game sends them by event (a
    // need moved by a few points, a moodlet came or went) and as a heartbeat every few seconds; the copies only apply.
    //
    // Every message has a per-Sim sequence number: an old value can never overwrite a newer one, and the heartbeat
    // brings a game that was late or disconnected back in line within seconds.

    const double NeedsChangePoints = 2.0;                  // motives run from -100 to +100
    static readonly TimeSpan NeedsHeartbeat = TimeSpan.FromSeconds(5);
    static readonly TimeSpan NeedsCheckEvery = TimeSpan.FromSeconds(1);

    readonly Dictionary<ulong, (double[] Motives, string Buffs, DateTime At)> _needsSent = new();   // my Sims: what the others have
    readonly Dictionary<ulong, long> _needsSeqOut = new();                                          // my Sims: next sequence number
    readonly Dictionary<ulong, (int From, long Seq)> _needsSeqIn = new();                           // copies: newest message applied
    readonly Dictionary<ulong, (int From, long Seq, string Motives, string Buffs)> _needsInbox = new();
    DateTime _lastNeedsCheck = DateTime.MinValue;
    int _needsSentCount, _needsAppliedCount, _needsStaleCount, _needsFailedCount;

    static bool TryParseNeedsEntry(string entry, out string motivesCsv, out string buffs)
    {
        // PROBE_SIM_STATE entry: <simId>:<m0>,<m1>,<m2>,<m3>,<m4>,<m5>:<buffs>
        string[] f = entry.Split(':');
        motivesCsv = f.Length >= 2 ? f[1] : "";
        buffs = f.Length >= 3 ? f[2] : "-";
        return f.Length >= 3 && motivesCsv.Split(',').Length == 6;
    }

    async Task SyncNeedsAsync()
    {
        // 1. needs of copies that arrived: apply the newest, the same moment they come in
        List<KeyValuePair<ulong, (int From, long Seq, string Motives, string Buffs)>> arrived;
        lock (_needsInbox) { arrived = _needsInbox.ToList(); _needsInbox.Clear(); }
        foreach (var item in arrived)
        {
            SimPos? local;
            lock (_local) _local.TryGetValue(item.Key, out local);
            if (local == null || !local.Present) continue;       // the copy is not in this world yet: the heartbeat will bring it again
            string entry = $"{local.LocalId}:{item.Value.Motives}:{item.Value.Buffs}";
            (bool ok, string rep) = await _admin!.SendAsync("APPLY_SIM_STATE " + entry);
            if (ok) { _needsAppliedCount++; _needsSeqIn[item.Key] = (item.Value.From, item.Value.Seq); }
            else { _needsFailedCount++; Trace($"necessidades de {item.Key}: FALHOU ao aplicar (seq {item.Value.Seq}): {rep}"); }
        }

        // 2. my own Sims: send what changed, and a heartbeat for the rest
        if (DateTime.UtcNow - _lastNeedsCheck < NeedsCheckEvery) return;
        _lastNeedsCheck = DateTime.UtcNow;
        List<(ulong Desc, ulong Id)> mine;
        lock (_local) lock (_family)
            mine = _mine.Where(d => _local.TryGetValue(d, out SimPos? p) && p.Present).Select(d => (d, _local[d].LocalId)).ToList();
        foreach (var batch in mine.Chunk(8))
        {
            (bool ok, string rep) = await _admin!.SendAsync("PROBE_SIM_STATE " + string.Join(",", batch.Select(b => b.Id)));
            if (!ok || rep.Length == 0 || rep == "-") continue;
            foreach (string entry in rep.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split(':');
                if (!ulong.TryParse(f[0], out ulong localId)) continue;
                if (!_descByLocalId.TryGetValue(localId, out ulong desc)) continue;
                if (!TryParseNeedsEntry(entry, out string motivesCsv, out string buffs)) continue;
                double[] now = motivesCsv.Split(',').Select(v => double.Parse(v, C)).ToArray();
                bool send;
                if (!_needsSent.TryGetValue(desc, out var last)) send = true;
                else
                {
                    send = DateTime.UtcNow - last.At >= NeedsHeartbeat || last.Buffs != buffs;
                    for (int i = 0; i < now.Length && !send; i++) send = Math.Abs(now[i] - last.Motives[i]) >= NeedsChangePoints;
                }
                if (!send) continue;
                long seq = _needsSeqOut.GetValueOrDefault(desc) + 1;
                _needsSeqOut[desc] = seq;
                _needsSent[desc] = (now, buffs, DateTime.UtcNow);
                SendRelay(new JsonObject { ["t"] = "needs", ["d"] = desc.ToString(C), ["seq"] = seq, ["m"] = motivesCsv, ["b"] = buffs });
                if (++_needsSentCount % 20 == 1)
                    Trace($"necessidades de {desc} → enviadas (seq {seq}): fome {now[0]:F0} energia {now[1]:F0} bexiga {now[2]:F0} social {now[3]:F0} higiene {now[4]:F0} diversão {now[5]:F0}");
            }
        }
    }

    void ReceiveNeeds(JsonObject msg)
    {
        if (!ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong d) || msg["seq"] == null) return;
        int from = msg["from"]?.GetValue<int>() ?? 0;
        long seq = msg["seq"]!.GetValue<long>();
        bool copy; lock (_puppets) copy = _puppets.ContainsKey(d);
        if (!copy) return;                                       // never overwrite a Sim this player controls
        // The same owner's older message never replaces a newer one. A different owner (the Sim changed hands) restarts the count.
        if (_needsSeqIn.TryGetValue(d, out var seen) && seen.From == from && seq <= seen.Seq) { _needsStaleCount++; return; }
        lock (_needsInbox)
        {
            if (_needsInbox.TryGetValue(d, out var waiting) && waiting.From == from && waiting.Seq >= seq) { _needsStaleCount++; return; }
            _needsInbox[d] = (from, seq, msg["m"]?.GetValue<string>() ?? "", msg["b"]?.GetValue<string>() ?? "-");
        }
    }

    // ---------------------------------------------------------------- skills, weather, random events (live)
    // Skills and career: the owner sends "career:level:branch:skills" of each of its Sims when it changes (and as a slow
    // heartbeat); the copies apply it with the same per-Sim sequence rule as the needs. Funds are not part of this
    // (they travel as differences, see SyncFundsAsync): the entry carries funds = -1, which the mod skips.
    // Weather and season: ONE game leads (the lowest player id); it reports MP_WEATHER and the others force the same.
    // Burglar: a family played by two players would be robbed in both games; only the lowest id keeps the chance on.

    static readonly TimeSpan SkillsCheckEvery = TimeSpan.FromSeconds(3);
    static readonly TimeSpan SkillsHeartbeat = TimeSpan.FromSeconds(30);
    static readonly TimeSpan WeatherCheckEvery = TimeSpan.FromSeconds(4);
    static readonly TimeSpan WeatherHeartbeat = TimeSpan.FromSeconds(30);

    readonly Dictionary<ulong, (string Data, DateTime At)> _skillsSent = new();
    readonly Dictionary<ulong, long> _skillsSeqOut = new();
    readonly Dictionary<ulong, (int From, long Seq)> _skillsSeqIn = new();
    readonly Dictionary<ulong, (int From, long Seq, string Data)> _skillsInbox = new();
    DateTime _lastSkillsCheck = DateTime.MinValue, _lastWeatherCheck = DateTime.MinValue;
    string _weatherSent = "";
    DateTime _weatherSentAt = DateTime.MinValue;
    long _weatherSeqOut;
    long _weatherSeqIn;
    (int From, long Seq, string Data)? _weatherInbox;
    int _skillsSentCount, _skillsAppliedCount, _weatherSentCount, _weatherAppliedCount;
    int _leaderId;
    int _burglarWanted = -1;               // last MP_BURGLAR value sent to the game (-1 = never)
    DateTime _lastBurglarCheck = DateTime.MinValue;

    async Task SyncWorldAsync()
    {
        await SyncSkillsAsync();
        await SyncWeatherAsync();
        await SyncBurglarAsync();
    }

    async Task SyncSkillsAsync()
    {
        List<KeyValuePair<ulong, (int From, long Seq, string Data)>> arrived;
        lock (_skillsInbox) { arrived = _skillsInbox.ToList(); _skillsInbox.Clear(); }
        foreach (var item in arrived)
        {
            SimPos? local;
            lock (_local) _local.TryGetValue(item.Key, out local);
            if (local == null || !local.Present) continue;
            string entry = $"{local.LocalId}:{item.Value.Data.Replace('|', ':').Replace("~", ":-1:")}";
            (bool ok, string rep) = await _admin!.SendAsync("APPLY_SIM_DETAILS " + entry);
            if (ok) { _skillsAppliedCount++; _skillsSeqIn[item.Key] = (item.Value.From, item.Value.Seq); }
            else Trace($"habilidades de {item.Key}: FALHOU ao aplicar (seq {item.Value.Seq}): {rep}");
        }

        if (DateTime.UtcNow - _lastSkillsCheck < SkillsCheckEvery) return;
        _lastSkillsCheck = DateTime.UtcNow;
        List<ulong> mine;
        lock (_local) lock (_family)
            mine = _mine.Where(d => _local.TryGetValue(d, out SimPos? p) && p.Present).Select(d => _local[d].LocalId).ToList();
        foreach (ulong[] batch in mine.Chunk(8))
        {
            (bool ok, string rep) = await _admin!.SendAsync("PROBE_SIM_DETAILS " + string.Join(",", batch));
            if (!ok || rep.Length == 0 || rep == "-") continue;
            foreach (string entry in rep.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                // id:career:level:branch:funds:skills  ->  "career|level|branch~skills" (without id and funds)
                string[] f = entry.Split(':');
                if (f.Length < 6 || !ulong.TryParse(f[0], out ulong localId)) continue;
                if (!_descByLocalId.TryGetValue(localId, out ulong desc)) continue;
                string data = $"{f[1]}:{f[2]}:{f[3]}~{f[5]}".Replace(':', '|');
                bool send = !_skillsSent.TryGetValue(desc, out var last) || last.Data != data || DateTime.UtcNow - last.At >= SkillsHeartbeat;
                if (!send) continue;
                long seq = _skillsSeqOut.GetValueOrDefault(desc) + 1;
                _skillsSeqOut[desc] = seq;
                bool changed = last.Data != data;
                _skillsSent[desc] = (data, DateTime.UtcNow);
                SendRelay(new JsonObject { ["t"] = "skills", ["d"] = desc.ToString(C), ["seq"] = seq, ["v"] = data });
                if (changed) Trace($"habilidades/carreira de {desc} → enviadas (seq {seq}): {data}");
                _skillsSentCount++;
            }
        }
    }

    void ReceiveSkills(JsonObject msg)
    {
        if (!ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong d) || msg["seq"] == null) return;
        int from = msg["from"]?.GetValue<int>() ?? 0;
        long seq = msg["seq"]!.GetValue<long>();
        bool copy; lock (_puppets) copy = _puppets.ContainsKey(d);
        if (!copy) return;
        if (_skillsSeqIn.TryGetValue(d, out var seen) && seen.From == from && seq <= seen.Seq) return;
        lock (_skillsInbox)
        {
            if (_skillsInbox.TryGetValue(d, out var waiting) && waiting.From == from && waiting.Seq >= seq) return;
            _skillsInbox[d] = (from, seq, msg["v"]?.GetValue<string>() ?? "");
        }
    }

    static string WeatherCommandArgs(string report)
    {
        // report: ok=1;season=N;weather=N;intensity=N;temp=T
        string? Get(string key) => report.Split(';').Select(x => x.Split('=')).Where(x => x.Length == 2 && x[0] == key).Select(x => x[1]).FirstOrDefault();
        string? se = Get("season"), we = Get("weather"), it = Get("intensity"), te = Get("temp");
        if (se == null || we == null || it == null || te == null) return "";
        return $"{se} {we} {it} {te} 6";
    }

    async Task SyncWeatherAsync()
    {
        // follower: apply the leader's weather (only the newest)
        (int From, long Seq, string Data)? waiting;
        lock (_skillsInbox) { waiting = _weatherInbox; _weatherInbox = null; }
        if (waiting != null && PlayerId != _leaderId)
        {
            string args = WeatherCommandArgs(waiting.Value.Data);
            if (args.Length > 0)
            {
                (bool ok, string rep) = await _admin!.SendAsync("MP_WEATHER_SET " + args);
                if (ok) { _weatherSeqIn = waiting.Value.Seq; _weatherAppliedCount++; if (rep.Length > 0 && rep != "done=0") Trace($"clima: aplicado o do líder ({waiting.Value.Data}) → {rep}"); }
                else Trace("clima: FALHOU ao aplicar: " + rep);
            }
        }

        if (DateTime.UtcNow - _lastWeatherCheck < WeatherCheckEvery) return;
        _lastWeatherCheck = DateTime.UtcNow;
        if (PlayerId != _leaderId || _leaderId == 0) return;       // only the leader reports
        (bool okW, string w) = await _admin!.SendAsync("MP_WEATHER");
        if (!okW || !w.Contains("ok=1")) return;
        // The temperature drifts every few seconds: only season, weather and intensity count as a change.
        string KeyOf(string x) => string.Join(";", x.Split(';').Where(t => !t.StartsWith("temp=")));
        bool changed = KeyOf(w) != KeyOf(_weatherSent);
        if (!changed && DateTime.UtcNow - _weatherSentAt < WeatherHeartbeat) return;
        _weatherSent = w; _weatherSentAt = DateTime.UtcNow;
        SendRelay(new JsonObject { ["t"] = "weather", ["seq"] = ++_weatherSeqOut, ["v"] = w });
        _weatherSentCount++;
        if (changed) Trace($"clima (líder) → enviado: {w}");
    }

    void ReceiveWeather(JsonObject msg)
    {
        int from = msg["from"]?.GetValue<int>() ?? 0;
        if (from != _leaderId || PlayerId == _leaderId) return;     // only the leader's weather counts
        lock (_skillsInbox) _weatherInbox = (from, msg["seq"]?.GetValue<long>() ?? 0, msg["v"]?.GetValue<string>() ?? "");
    }

    async Task SyncBurglarAsync()
    {
        if (DateTime.UtcNow - _lastBurglarCheck < TimeSpan.FromSeconds(5)) return;
        _lastBurglarCheck = DateTime.UtcNow;
        // I roll burglaries unless a player with a lower id also plays a Sim of my family.
        bool on = true;
        List<ulong> myFamily; lock (_family) myFamily = _family.ToList();
        lock (_claimSims)
            foreach (var kv in _claimSims)
                if (kv.Key < PlayerId && kv.Value.Sims.Any(myFamily.Contains)) { on = false; break; }
        int want = on ? 1 : 0;
        if (want == _burglarWanted) return;
        (bool ok, string rep) = await _admin!.SendAsync("MP_BURGLAR " + want);
        if (ok) { _burglarWanted = want; Trace($"ladrão: {(on ? "este jogo sorteia assaltos da família" : "outro jogador já sorteia os assaltos desta família")} ({rep})"); }
    }

    // ---------------------------------------------------------------- dragging objects (live mode)
    // The mod journals every object the player drops with the hand tool (old place, new place, catalog key). The app
    // sends each drop; the other games move the object of the same type at the old place, or clone it if they have none.
    long _dragSeen;
    DateTime _lastDragCheck = DateTime.MinValue;
    int _dragSentCount, _dragAppliedCount, _dragClonedCount, _dragFailedCount;

    async Task SyncDragsAsync()
    {
        if (DateTime.UtcNow - _lastDragCheck < TimeSpan.FromMilliseconds(300)) return;
        _lastDragCheck = DateTime.UtcNow;
        (bool ok, string rep) = await _admin!.SendAsync("MP_DRAGS " + _dragSeen.ToString(C));
        if (!ok) return;
        int bar = rep.IndexOf('|');
        if (bar < 0 || !rep.StartsWith("seq=") || !long.TryParse(rep[4..bar], out long top)) return;
        foreach (string item in rep[(bar + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int comma = item.IndexOf(',');
            if (comma < 0 || !long.TryParse(item[..comma], out long seq) || seq <= _dragSeen) continue;
            _dragSeen = seq;
            string entry = PackDragDesign(item[(comma + 1)..], out int designBytes);
            SendRelay(new JsonObject { ["t"] = "drag", ["e"] = entry });
            _dragSentCount++;
            string kind = entry.Split(',').ElementAtOrDefault(4) switch { "0" => "novo", "1" => "movido", "2" => "apagado", "3" => "recolorido", _ => "?" };
            Trace($"objeto arrastado aqui (nº {seq}, {kind}{(designBytes > 0 ? $", com cores: {designBytes} bytes" : "")}) → enviado aos outros jogos");
        }
        _dragSeen = Math.Max(_dragSeen, top);
    }

    // The colours and patterns of an object (its "design preset", XML) ride in field 22 of a drag entry. They are several KB
    // of hex: compressed between the apps ("z" + base64 of gzip), and put into the game in pieces that fit a bridge frame
    // (MP_DRAG_STAGE, then "@" in the entry).
    static string PackDragDesign(string entry, out int designBytes)
    {
        designBytes = 0;
        string[] f = entry.Split(',');
        if (f.Length < 23 || f[22].Length < 2 || f[22] == "-" || f[22][0] == 'z') return entry;
        try
        {
            designBytes = f[22].Length / 2;
            f[22] = "z" + PackRecipe(f[22]);
        }
        catch { f[22] = "-"; designBytes = 0; }
        return string.Join(",", f);
    }

    async Task ApplyDragAsync(JsonObject msg)
    {
        string entry = msg["e"]?.GetValue<string>() ?? "";
        if (entry.Length == 0) return;
        string[] f = entry.Split(',');
        if (f.Length >= 23 && f[22].Length > 1 && f[22][0] == 'z')
        {
            string hex;
            try { hex = UnpackRecipe(f[22][1..]); } catch { hex = ""; }
            bool staged = hex.Length > 0;
            if (staged) (staged, _) = await _admin!.SendAsync("MP_DRAG_STAGE clear");
            for (int o = 0; staged && o < hex.Length; o += OutfitPiece)
                (staged, _) = await _admin!.SendAsync($"MP_DRAG_STAGE {hex.Substring(o, Math.Min(OutfitPiece, hex.Length - o))}");
            f[22] = staged ? "@" : "-";
            entry = string.Join(",", f);
        }
        (bool ok, string rep) = await _admin!.SendAsync("MP_DRAG_APPLY " + entry);
        if (!ok) { _dragFailedCount++; Trace("objeto arrastado por outro jogador: FALHOU ao aplicar: " + rep); return; }
        if (rep.Contains("cloned")) _dragClonedCount++; else if (rep.Contains("moved")) _dragAppliedCount++;
        Trace($"objeto arrastado por outro jogador → {rep}");
    }

    // What the game's save keeps of a Sim's clothes is only a list of KEYS of outfit resources that the game built while
    // the Sim was made (a baby from Genetics.MakeBaby: SimBuilder → cached SimOutfit). In another game those keys point to
    // nothing: the imported baby has no model (not drawn, empty portrait). The outfits travel as recipes like a CAS change.
    readonly HashSet<ulong> _importedNeedsOutfit = new();

    async Task SendOutfitsOfAsync(ulong d)
    {
        (bool sOk, string st) = await _admin!.SendAsync($"MP_STATUS {d}");
        string[] sf = st.Split(':');
        if (!sOk || sf.Length < 2 || !ulong.TryParse(sf[1], out ulong localId) || localId == 0) { Trace($"roupa do novo Sim {d}: não achei o Sim aqui ({st})"); return; }
        (bool gOk, string sig) = await _admin.SendAsync("MP_OUTFIT_SIG " + localId);
        if (!gOk) return;
        Dictionary<uint, string> cats = ParseOutfitSig(sig);
        _outfitSigs[d] = cats;
        foreach (uint cat in cats.Keys.OrderBy(k => k == 2 ? 0 : 1))   // Everyday first: it draws the Sim
        {
            (bool ok, string got) = await _admin.SendAsync($"MP_OUTFIT_GET {localId} {cat}");
            if (!ok) continue;
            var arr = new JsonArray();
            foreach (string r in got.Split(';').Skip(1)) if (r != "-") arr.Add(PackRecipe(r));
            if (arr.Count == 0) continue;
            SendRelay(new JsonObject { ["t"] = "outfit", ["d"] = d.ToString(C), ["cat"] = (int)cat, ["recipes"] = arr });
            Trace($"roupa do novo Sim {d}: categoria {cat} ({arr.Count} peças) → mandar aos outros jogos");
        }
        string wearing = ParseWearing(sig);
        string[] cw = wearing.Split(':');
        if (cw.Length == 2 && uint.TryParse(cw[0], out uint wc) && int.TryParse(cw[1], out int wi))
            SendRelay(new JsonObject { ["t"] = "wear", ["d"] = d.ToString(C), ["cat"] = (int)wc, ["idx"] = wi });
        if (wearing.Length > 0) _wearSigs[d] = wearing;
    }

    async Task ApplyCancelAsync(JsonArray cancelled)
    {
        foreach (JsonNode? n in cancelled)
        {
            if (n == null || !ulong.TryParse(n["d"]?.GetValue<string>(), out ulong d)) continue;
            string type = n["type"]?.GetValue<string>() ?? "";
            Puppet? pup;
            lock (_puppets) _puppets.TryGetValue(d, out pup);
            SimPos? local;
            lock (_local) _local.TryGetValue(d, out local);
            if (pup == null || local == null || !local.Present || local.Running != type) continue;
            (bool ok, string why) = await _admin!.SendAsync($"MP_CLEAR {local.LocalId}");
            pup.LastCommand = DateTime.UtcNow;
            Trace($"corrigir {d}: o dono cancelou {ShortName(type)} → a cópia cancela agora: {(ok ? why : "FALHOU " + why)}");
        }
    }

    async Task FastLoopAsync()
    {
        int round = 0;
        while (!_cts.IsCancellationRequested)
        {
            if (_lotBusy) { try { await Task.Delay(1000, _cts.Token); } catch { return; } continue; }
            try { await RefreshLocalAsync(); } catch (Exception e) { Trace("erro ao ler os Sims: " + e); }
            try { SendOwnStatus(); } catch (Exception e) { Trace("erro ao enviar a família: " + e); }
            try { await SyncLifeAsync(); } catch (Exception e) { Trace("erro ao ler o fim das ações: " + e); }
            try { await SyncNeedsAsync(); } catch (Exception e) { Trace("erro ao sincronizar as necessidades: " + e); }
            try { await SyncDragsAsync(); } catch (Exception e) { Trace("erro ao ler objetos arrastados: " + e); }
            try { await SyncWorldAsync(); } catch (Exception e) { Trace("erro ao sincronizar habilidades/clima/ladrão: " + e); }
            try { await CorrectPuppetsAsync(); } catch (Exception e) { Trace("erro ao corrigir os outros Sims: " + e); }
            try { await SyncReconcileAsync(); } catch (Exception e) { Trace("erro ao conciliar o lote: " + e); }
            if (++round % 4 == 0)
                try { await FollowSelectionAsync(); } catch (Exception e) { Trace("erro ao ler o Sim selecionado: " + e); }
            try { await Task.Delay(60, _cts.Token); } catch { return; }   // was 200: less wait between rounds
        }
    }

    async Task SyncLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            // Each step on its own: one failing step must not stop the others (it used to skip the speed).
            if (_lotBusy) { try { await Task.Delay(1000, _cts.Token); } catch { return; } continue; } // a lot is being imported/exported
            // The part that makes the other games react (read my Sims, send what they do, move the copies) runs in its
            // own fast loop (FastLoopAsync); this slower one holds the rest, so a round of ten admin calls no longer
            // sits between my click and the other game seeing it.
            try { await SyncServicesAsync(); } catch (Exception e) { Trace("erro ao sincronizar serviços: " + e); }
            try { await SyncInventoryAsync(); } catch (Exception e) { Trace("erro ao sincronizar o inventário: " + e); }
            try { await SyncDevicesAsync(); } catch (Exception e) { Trace("erro ao ler os aparelhos: " + e); }
            try { await SyncFiresAsync(); } catch (Exception e) { Trace("erro ao ler o fogo: " + e); }
            try { await SyncRelationshipsAsync(); } catch (Exception e) { Trace("erro ao ler relacionamentos: " + e); }
            try { await SyncOutfitsAsync(); } catch (Exception e) { Trace("erro ao sincronizar as roupas: " + e); }
            try { await SyncBuildAsync(); } catch (Exception e) { Trace("erro ao acompanhar compra/construção: " + e); }
            try { await SyncFundsAsync(); } catch (Exception e) { Trace("erro ao sincronizar o dinheiro: " + e); }
            try { await SyncPregnancyAsync(); } catch (Exception e) { Trace("erro ao sincronizar a gravidez: " + e); }
            try { await SyncNewbornsAsync(); } catch (Exception e) { Trace("erro ao sincronizar o recém-nascido: " + e); }
            try { await Task.Delay(500, _cts.Token); } catch { return; }   // was 1000
        }
    }

    async Task RefreshLocalAsync()
    {
        List<ulong> ids;
        lock (_family) ids = _family.ToList();
        lock (_puppets) ids.AddRange(_puppets.Keys);
        if (ids.Count == 0) return;
        (bool ok, string report) = await _admin!.SendAsync("MP_STATUS " + string.Join(",", ids.Distinct().Take(16)));
        if (!ok) return;
        lock (_local)
        {
            foreach (string entry in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split(':');
                if (!ulong.TryParse(f[0], out ulong desc)) continue;
                var pos = new SimPos { Desc = desc };
                if (f.Length >= 7 && f[1] != "-")
                {
                    pos.Present = true;
                    pos.LocalId = ulong.Parse(f[1], C);
                    pos.X = double.Parse(f[2], C);
                    pos.Y = double.Parse(f[3], C);
                    pos.Z = double.Parse(f[4], C);
                    pos.Running = f[5];
                    pos.Lot = ulong.Parse(f[6], C);
                    if (f.Length >= 11)
                    {
                        pos.InteractionId = ulong.Parse(f[7], C);
                        pos.HasTarget = f[8].Length > 0 && f[10].Length > 0;
                        if (pos.HasTarget)
                        {
                            pos.Tx = double.Parse(f[8], C);
                            pos.Ty = double.Parse(f[9], C);
                            pos.Tz = double.Parse(f[10], C);
                        }
                    }
                    if (f.Length >= 16)
                    {
                        pos.TargetId = ulong.Parse(f[11], C);
                        pos.User = f[12] == "1";
                        pos.PickType = f[13];
                        pos.PickName = f[14];
                        pos.PickPath = f[15];
                        if (f.Length >= 17) pos.Social = f[16];
                        if (f.Length >= 22)
                        {
                            pos.TargetType = f[17];
                            pos.TargetQ = int.TryParse(f[18], NumberStyles.Integer, C, out int q) ? q : -1;
                            pos.TgX = f[19]; pos.TgY = f[20]; pos.TgZ = f[21];
                        }
                        if (f.Length >= 23) pos.SocialEffect = int.TryParse(f[22], NumberStyles.Integer, C, out int fx) ? fx : -1;
                    }
                    _descByLocalId[pos.LocalId] = desc;
                }
                _local[desc] = pos;
            }
        }
    }

    void SendOwnStatus()
    {
        var sims = new JsonArray();
        lock (_local)
        {
            lock (_family)
            {
                foreach (ulong d in _mine)
                {
                    if (!_local.TryGetValue(d, out SimPos? p) || !p.Present) continue;
                    // A new action of the player's Sim with a destination (walk somewhere, go to an object or to
                    // another Sim): the other games send their copy of this Sim there.
                    bool isNew = p.InteractionId != 0 &&
                        (!_lastSentInteraction.TryGetValue(d, out ulong last) || last != p.InteractionId);
                    // Also what a Sim of mine does on its own (the family members with autonomy): their copies in
                    // the other games do the same.
                    // A conversation is sent once it has really started: then its game has picked how it goes
                    // (accepted or not, which animation) and the other games play that same one.
                    bool socialNotStarted = p.Social.Length > 0 && p.SocialEffect < 0;
                    if (isNew && p.TargetId != 0) ScheduleRecon(d, 1.2, 4, 9);   // props appear a moment after the action starts
                    if (isNew && p.TargetId != 0 && !IsResponse(p.Running) && !socialNotStarted)
                    {
                        // A pick on an object or another Sim (a conversation, use the fridge…): the other games
                        // replay the same menu entry with their copy of this Sim.
                        _lastSentInteraction[d] = p.InteractionId;
                        Trace(string.Format(C, "minha ação: {0} escolheu {1} em {2}", d, p.Running, p.TargetId));
                        // A conversation of my Sim: its result (liking, kind of relationship, mood of the talk) is
                        // read here a few times while it plays out and copied by the other games.
                        if (p.Social.Length > 0 || p.Running.Contains("Social"))
                            lock (_relDue)
                                foreach (int sec in new[] { 4, 10, 20, 40, 60, 90 })
                                    _relDue.Add((d, p.TargetId, DateTime.UtcNow.AddSeconds(sec)));
                        SendRelay(new JsonObject
                        {
                            ["t"] = "act", ["d"] = d.ToString(C), ["target"] = ToCanon(p.TargetId.ToString(C)),
                            ["type"] = p.PickType, ["name"] = p.PickName, ["path"] = p.PickPath, ["run"] = p.Running,
                            ["social"] = p.Social, ["effect"] = p.SocialEffect,
                            ["ttype"] = p.TargetType, ["tq"] = p.TargetQ, ["tgx"] = p.TgX, ["tgy"] = p.TgY, ["tgz"] = p.TgZ,
                            ["has"] = p.HasTarget, ["x"] = p.Tx, ["y"] = p.Ty, ["z"] = p.Tz,
                        });
                    }
                    else if (isNew && p.HasTarget && !socialNotStarted)
                    {
                        _lastSentInteraction[d] = p.InteractionId;
                        Trace(string.Format(C, "minha ação: {0} faz {1} → {2:F1},{3:F1}", d, p.Running, p.Tx, p.Tz));
                        SendRelay(new JsonObject
                        {
                            ["t"] = "go", ["d"] = d.ToString(C), ["x"] = p.Tx, ["y"] = p.Ty, ["z"] = p.Tz, ["act"] = p.Running,
                        });
                    }
                    // A jump no walk or car can make between two readings is a teleport that no interaction showed.
                    if (_prevOwnPos.TryGetValue(d, out var prev) && !IsVehicleRide(p.Running) &&
                        Math.Sqrt(Math.Pow(p.X - prev.X, 2) + Math.Pow(p.Z - prev.Z, 2)) > TeleportJumpMeters)
                        SendTeleport(d, p.X, p.Y, p.Z, p.Lot.ToString(C), "salto de posição");
                    _prevOwnPos[d] = (p.X, p.Z);
                    sims.Add(new JsonObject
                    {
                        ["d"] = d.ToString(C), ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z, ["run"] = p.Running, ["lot"] = p.Lot.ToString(C),
                    });
                }
            }
        }
        if (sims.Count > 0) SendRelay(new JsonObject { ["t"] = "status", ["sims"] = sims });
    }

    async Task CorrectPuppetsAsync()
    {
        List<Puppet> puppets;
        lock (_puppets) puppets = _puppets.Values.ToList();
        if ((DateTime.UtcNow - _lastSummary).TotalSeconds >= 10)
        {
            _lastSummary = DateTime.UtcNow;
            int present, myPresent;
            lock (_local)
            {
                present = puppets.Count(p => _local.TryGetValue(p.Desc, out SimPos? l) && l.Present);
                lock (_family) myPresent = _mine.Count(d => _local.TryGetValue(d, out SimPos? l) && l.Present);
            }
            int family;
            lock (_family) family = _mine.Count;
            Trace($"resumo: Sims que eu controlo {myPresent}/{family} no mundo; Sims de outros jogadores: {puppets.Count} " +
                  $"(no meu mundo: {present}, com posição recebida: {puppets.Count(p => p.Remote != null)}); velocidade {_speed}");
        }
        foreach (Puppet pup in puppets)
        {
            SimPos? local;
            lock (_local) _local.TryGetValue(pup.Desc, out local);
            if (local == null || !local.Present || pup.Remote == null) continue;

            // Divergence log: the owner's Sim and its copy do different actions for 8 s (not walking, not a reaction):
            // written once per episode, with both names, to find where the replay failed.
            {
                string ro = pup.Remote.Running, lo = local.Running;
                bool differs = ShortName(ro) != ShortName(lo) && !IsRouting(ro) && !IsRouting(lo) && !IsResponse(ro) && !IsResponse(lo);
                if (!differs) { pup.DivergeSince = DateTime.MinValue; pup.DivergeLogged = false; }
                else
                {
                    if (pup.DivergeSince == DateTime.MinValue) pup.DivergeSince = DateTime.UtcNow;
                    if (!pup.DivergeLogged && (DateTime.UtcNow - pup.DivergeSince).TotalSeconds >= 8)
                    {
                        pup.DivergeLogged = true;
                        Trace($"[divergência] {pup.Desc}: o dono faz \"{ShortName(ro)}\" e a cópia \"{(lo.Length == 0 ? "nada" : ShortName(lo))}\" há 8 s");
                    }
                }
            }

            // In its owner's game this Sim is on that lot (let in there): let it in here too, or the house keeps it
            // outside as an uninvited visitor.
            // Greet again once this game's copy is ON the lot: the rooms it may enter are worked out from there.
            // And again every 10 s while it is on that lot: each new visit the game starts for the copy (the
            // VisitSituation: ring, wait at the door for a resident) would otherwise keep it outside.
            bool onSameLot = local.Lot == pup.Remote.Lot;
            if (pup.Remote.Lot != 0 && pup.Remote.Lot != NoLot &&
                (pup.Remote.Lot != pup.GreetedLot || (!pup.GreetedOnLot && onSameLot) ||
                 (onSameLot && (DateTime.UtcNow - pup.LastGreet).TotalSeconds >= 10)))
            {
                // At this player's own home the mod waits for the resident's invitation (MP_HOST_INVITE below):
                // the greeting is forced only once that invitation was tried.
                // When a resident is walking over to do "Invite In", give that animation 30 s before forcing it.
                string force = pup.InvitedLot == pup.Remote.Lot &&
                               (DateTime.UtcNow - pup.InvitedAt).TotalSeconds >= 30 ? "1" : "0";
                (bool ok, string why) = await _admin!.SendAsync($"MP_GREET {local.LocalId} {pup.Remote.Lot} {force}");
                Trace($"receber {pup.Desc} no lote {pup.Remote.Lot}: {(ok ? why : "FALHOU " + why)}");
                if (ok)
                {
                    pup.GreetedLot = pup.Remote.Lot;
                    pup.GreetedOnLot = onSameLot;
                    pup.LastGreet = DateTime.UtcNow;
                }
            }

            // Visiting this player's home: a resident here invites it in by itself ("Invite In"), as an NPC host
            // would; the game waits for the player's click otherwise and the visitor never gets in.
            if (onSameLot && local.Lot != 0 && local.Lot != NoLot && pup.InvitedLot != local.Lot &&
                (DateTime.UtcNow - pup.LastInviteTry).TotalSeconds >= 10)
            {
                pup.LastInviteTry = DateTime.UtcNow;
                (bool ok, string why) = await _admin!.SendAsync($"MP_HOST_INVITE {local.LocalId} {local.Lot}");
                // Tried once (invited, or the game refused both socials): from now on the visitor is let in anyway.
                if (ok)
                {
                    pup.InvitedLot = local.Lot;
                    pup.InvitedAt = why.Contains("invited=1") ? DateTime.UtcNow : DateTime.MinValue;
                }
                if (!why.Contains("not-this-players-home")) Trace($"convidar {pup.Desc} para entrar no lote {local.Lot}: {(ok ? why : "FALHOU " + why)}");
            }

            // The owner's food is ready (it serves, sits down to eat or eats) while the copy here still cooks:
            // finish the copy's food now, so it serves and eats too instead of standing at the stove (and burning it).
            if (IsEating(pup.Remote.Running) && IsCooking(local.Running) && (DateTime.UtcNow - pup.LastFinishCook).TotalSeconds >= 8)
            {
                pup.LastFinishCook = DateTime.UtcNow;
                (bool fOk, string fWhy) = await _admin!.SendAsync($"MP_FINISHCOOK {local.LocalId}");
                Trace($"corrigir {pup.Desc}: a comida do dono ficou pronta, terminar a da cópia já → {(fOk ? fWhy : "FALHOU " + fWhy)}");
            }

            if (pup.HeldUntil != DateTime.MinValue)
            {
                if (DateTime.UtcNow > pup.HeldUntil) pup.HeldUntil = DateTime.MinValue;
                else if ((DateTime.UtcNow - pup.HeldTry).TotalSeconds >= 1.5)
                {
                    pup.HeldTry = DateTime.UtcNow;
                    (bool hOk, string hWhy) = await _admin!.SendAsync($"MP_EAT_HELD {local.LocalId}");
                    if (hOk && hWhy.Contains("eat=1"))
                    {
                        pup.HeldUntil = DateTime.MinValue;
                        Trace($"corrigir {pup.Desc}: a cópia pegou o prato → comer o que tem na mão: {hWhy}");
                    }
                }
            }

            if (pup.PendingSeat is { } seat && DateTime.UtcNow > seat.Until) pup.PendingSeat = null;
            if (pup.PendingEat != null && pup.OwnerTable != null && (DateTime.UtcNow - pup.OwnerTableAt).TotalSeconds >= 10)
                await ServeCopyPlateAsync(pup, local, pup.Desc);   // the chair never came: the place nearest the owner
            if (pup.PendingEat is { } waitEat && DateTime.UtcNow > waitEat.Until)
            {
                // The owner never sat at a table (eats standing, outside…): the copy just eats its plate.
                pup.PendingEat = null;
                (bool eOk, string eWhy) = await _admin!.SendAsync(string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 - - - -",
                    local.LocalId, AdminClient.Hex("Sims3.Gameplay.Objects.CookingObjects.Eat+Definition"), waitEat.Dish));
                Trace($"corrigir {pup.Desc}: o dono não sentou numa mesa → a cópia come o prato dela: {(eOk ? "ok" : "FALHOU " + eWhy)}");
            }
            // The copy holds its plate: sit it at the owner's table and chair (its own game would pick another
            // table: inside / outside). Tried every second while it carries the plate.
            if (pup.OwnerTable != null && !pup.SeatDone && (DateTime.UtcNow - pup.OwnerTableAt).TotalSeconds < 60 &&
                (local.Running.Contains("CookingObjects.Eat") || local.Running.Contains("ForEating")))
            {
                (bool sOk, string sWhy) = await _admin!.SendAsync(string.Format(C, "MP_SEATEAT {0} {1} {2} {3} {4}",
                    local.LocalId, pup.OwnerTable, pup.OwnerChair, pup.Remote.X, pup.Remote.Z));
                if (sOk && sWhy.Contains("seated=1"))
                {
                    pup.SeatDone = true;
                    Trace($"corrigir {pup.Desc}: comer na mesma mesa/cadeira do dono → {sWhy}");
                }
                else if (!sWhy.Contains("no-food-in-hand"))
                    Trace($"corrigir {pup.Desc}: sentar na mesa do dono → {(sOk ? sWhy : "FALHOU " + sWhy)}");
            }

            if (pup.PendingDish is { } dish)
            {
                if (DateTime.UtcNow > dish.Until) pup.PendingDish = null;
                else
                {
                    (bool found, string match) = await _admin!.SendAsync(string.Format(C, "MP_MATCH {0} {1} {2} {3} {4}",
                        local.LocalId, dish.Type, dish.X, dish.Y, dish.Z));
                    string twin = found && match.StartsWith("id=") ? match[3..] : "0";
                    if (twin != "0")
                    {
                        (bool qOk, string qWhy) = await _admin!.SendAsync($"MP_QUALITY {twin} {dish.Quality}");
                        Trace($"corrigir {pup.Desc}: o prato da cópia ficou pronto, qualidade igual à do dono ({dish.Quality}) → {(qOk ? qWhy : "FALHOU " + qWhy)}");
                        if (qOk && qWhy.Contains("set=1")) pup.PendingDish = null;
                    }
                }
            }

            if (!pup.AutonomyOff)
            {
                // The owner controls it: no free will here, and stop what it was doing on its own.
                (bool ok, _) = await _admin!.SendAsync($"DISABLE_AUTONOMY {local.LocalId} 1");
                pup.AutonomyOff = ok;
            }

            double dist = Math.Sqrt(Math.Pow(local.X - pup.Remote.X, 2) + Math.Pow(local.Z - pup.Remote.Z, 2));
            // The owner is riding in a car: the copy has no route to follow (the ride has no destination point), so it
            // glides along the owner's reported position in small steps, every cycle, instead of waiting until it is
            // 12 m behind and jumping there in one teleport.
            if (IsVehicleRide(pup.Remote.Running))
            {
                if (dist > 1.5)
                {
                    // Half of the way each cycle (all of it when far): a car report that jumps 80 m becomes a glide.
                    double k = dist > 150 ? 1.0 : 0.6;
                    (bool fOk, string fWhy) = await _admin!.SendAsync(string.Format(C, "MP_SET_POSITION {0} {1} {2} {3}",
                        local.LocalId, local.X + (pup.Remote.X - local.X) * k, local.Y + (pup.Remote.Y - local.Y) * k,
                        local.Z + (pup.Remote.Z - local.Z) * k));
                    if (!fOk && (DateTime.UtcNow - pup.LastFollowTrace).TotalSeconds >= 5)
                    {
                        pup.LastFollowTrace = DateTime.UtcNow;
                        Trace($"corrigir {pup.Desc}: seguir o carro do dono: FALHOU {fWhy}");
                    }
                }
                pup.MarkAt = DateTime.UtcNow;
                pup.MarkX = local.X;
                pup.MarkZ = local.Z;
                continue;
            }
            if ((DateTime.UtcNow - pup.LastCommand).TotalSeconds < 3) continue;

            // Its owner's Sim stopped (the player cancelled it) and stands idle there, while the copy here still
            // goes on with an action that never ends by itself: stop the copy too.
            if (pup.WashWanted is { } washAt && pup.MyDish != null)
            {
                double since = (DateTime.UtcNow - washAt).TotalSeconds;
                if (!pup.WashAsked && !IsEatingNow(local.Running) && pup.PendingEat == null &&
                    !local.Running.Contains("CleanUp") && !local.Running.Contains("WashDishes"))
                {
                    (bool cOk, string cWhy) = await _admin!.SendAsync(string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 - - - -",
                        local.LocalId, AdminClient.Hex("Sims3.Gameplay.Objects.CookingObjects.ServingContainer+ServingContainer_CleanUp+Definition"), pup.MyDish));
                    if (cOk || cWhy.Contains("not found")) pup.WashAsked = true;
                    Trace($"corrigir {pup.Desc}: a cópia terminou de comer → tirar e lavar o prato dela: {(cOk ? "ok" : "FALHOU " + cWhy)}");
                }
                // Safety net: 90 s after its owner washed up, a plate of the copy still in this game is deleted
                // (it no longer exists in the owner's game).
                if (since >= 90 && !IsEatingNow(local.Running) && !local.Running.Contains("CleanUp") && !local.Running.Contains("WashDishes"))
                {
                    (bool dOk, string dWhy) = await _admin!.SendAsync($"MP_DROPDISH {pup.MyDish}");
                    Trace($"corrigir {pup.Desc}: conferir se o prato da cópia ainda existe → {(dOk ? dWhy : "FALHOU " + dWhy)}");
                    if (!dOk || dWhy.Contains("exists=0") || dWhy.Contains("deleted=1") || dWhy.Contains("not-a-plate") || since > 300)
                    {
                        pup.WashWanted = null; pup.WashAsked = false; pup.MyDish = null;
                    }
                }
            }

            if (pup.PendingCleanup is { } cleanup)
            {
                if (DateTime.UtcNow > cleanup.Until) pup.PendingCleanup = null;
                else if (!IsEatingNow(local.Running) && pup.PendingEat == null)
                {
                    pup.PendingCleanup = null;
                    Trace($"corrigir {pup.Desc}: a cópia terminou de comer → tirar o prato dela agora");
                    if (JsonNode.Parse(cleanup.Msg) is JsonObject again) await HandleRelayAsync(again);
                    continue;
                }
            }

            // A meal is never cut short or moved: the copy finishes eating where it is.
            if (IsMeal(local.Running) || local.Running.Contains("EatHeldFood")) continue;

            if (pup.Remote.Running.Length == 0 && (DateTime.UtcNow - pup.RemoteBusyAt).TotalSeconds >= 5 &&
                local.Running.Length > 0 && !IsRouting(local.Running) && !IsResponse(local.Running))
            {
                (bool cleared, string whyC) = await _admin!.SendAsync($"MP_CLEAR {local.LocalId}");
                Trace($"corrigir {pup.Desc}: o dono parou, a cópia larga {ShortName(local.Running)} → {(cleared ? whyC : "FALHOU " + whyC)}");
                pup.LastCommand = DateTime.UtcNow;
                pup.RemoteBusyAt = DateTime.UtcNow;
                continue;
            }
            bool walking = IsRouting(local.Running);
            // Stuck: away from the real Sim and not moving for 12 s (a door this game will not route it through,
            // a visit waiting to be let in…). The real Sim is there in its owner's game: put the copy there.
            // Busy in place (the "Invite In" greeting at the door, a chat) is not stuck: in its owner's game the real
            // Sim may already be inside (there the host invited at once), but this copy must finish the greeting and
            // then walks in by itself (the invite pushes GoInsideLotAndSocialize). Teleporting it cut that short.
            bool inviting = (DateTime.UtcNow - pup.InvitedAt).TotalSeconds < 30;
            bool busyInPlace = local.Running.Length > 0 && !walking;
            if (inviting && dist <= TeleportMeters * 5) continue;
            if (Math.Abs(local.X - pup.MarkX) + Math.Abs(local.Z - pup.MarkZ) > 0.5 || dist <= WalkMeters || busyInPlace)
            {
                pup.MarkX = local.X;
                pup.MarkZ = local.Z;
                pup.MarkAt = DateTime.UtcNow;
            }
            bool stuck = dist > WalkMeters && pup.MarkAt != DateTime.MinValue && (DateTime.UtcNow - pup.MarkAt).TotalSeconds >= 12;
            // On its way: leave it walking unless it is hopelessly far; standing far away: put it there.
            if (stuck || dist > (walking ? TeleportMeters * 5 : TeleportMeters))
            {
                (bool ok, string why) = await _admin!.SendAsync(string.Format(C, "MP_SET_POSITION {0} {1} {2} {3}", local.LocalId, pup.Remote.X, pup.Remote.Y, pup.Remote.Z));
                Trace(string.Format(C, "corrigir {0}: a {1:F0} m{2}, teleporte: {3}", pup.Desc, dist, stuck ? " (preso)" : "", ok ? "ok" : "FALHOU " + why));
                pup.MarkAt = DateTime.UtcNow;
                pup.LastCommand = DateTime.UtcNow;
            }
            else if (dist > WalkMeters && local.Running.Length == 0)
            {
                // Only an idle copy is walked over: one busy in a conversation or with an object stays where it is
                // (walking it would queue behind that action and pile up).
                (bool ok, string why) = await QueueGoHereAsync(local.LocalId, pup.Remote.X, pup.Remote.Y, pup.Remote.Z);
                Trace(string.Format(C, "corrigir {0}: a {1:F0} m, andar: {2}", pup.Desc, dist, ok ? "ok" : "FALHOU " + why));
                pup.LastCommand = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// The player switched to another Sim of the family: that one loses its autonomy (the player controls it) and the
    /// one before gets it back.
    /// </summary>
    async Task FollowSelectionAsync()
    {
        (bool ok, string rep) = await _admin!.SendAsync("MP_SELECTED");
        if (!ok || !rep.StartsWith("desc=") || !ulong.TryParse(rep[5..], out ulong selected) || selected == 0) return;
        bool mine;
        lock (_family) mine = _mine.Contains(selected);
        if (!mine || selected == _autonomyOff) return;   // a copy of another player's Sim is never switched here
        string? newId = Sims.FirstOrDefault(s => s.DescId == selected)?.Id;
        string? oldId = Sims.FirstOrDefault(s => s.DescId == _autonomyOff)?.Id;
        if (newId == null) return;
        await _admin!.SendAsync($"DISABLE_AUTONOMY {newId} 0");
        bool oldMine;
        lock (_family) oldMine = _mine.Contains(_autonomyOff);
        if (oldId != null && oldMine) await _admin!.SendAsync($"ENABLE_AUTONOMY {oldId} reset");
        Trace($"selecionado agora: {selected} (sem autonomia); {_autonomyOff} volta a ter autonomia");
        Log?.Invoke($"Você agora controla {Sims.FirstOrDefault(s => s.DescId == selected)?.Name}; o anterior voltou a ter autonomia.");
        _autonomyOff = selected;
    }

    // ---- relationships: the game of the player whose Sim started a conversation decides how it went; its
    // relationship values are sent and the other games copy them (MP_REL / MP_SETREL in the mod).
    readonly List<(ulong Desc, ulong Target, DateTime Due)> _relDue = new();
    readonly Dictionary<string, string> _relSent = new();
    readonly Dictionary<string, (string Report, DateTime Until)> _relLock = new(); // values another game decided
    DateTime _lastRelLockCheck = DateTime.MinValue;

    static string PairKey(string a, string b) => string.CompareOrdinal(a, b) < 0 ? a + ":" + b : b + ":" + a;

    // ---- pregnancy: the game of the player whose Sim is pregnant is the only one where the baby is born. Every
    // 8 s it tells the others the state of its pregnant (or just no longer pregnant) Sims; each other game mirrors
    // it on its copy (belly, nausea) with MP_PREGAPPLY, and never lets the copy give birth.
    DateTime _lastPregSend = DateTime.MinValue;
    readonly Dictionary<ulong, string> _pregSeen = new();

    async Task SyncPregnancyAsync()
    {
        if ((DateTime.UtcNow - _lastPregSend).TotalSeconds < 8) return;
        _lastPregSend = DateTime.UtcNow;
        List<ulong> mine;
        lock (_family) mine = _mine.Where(d => _local.TryGetValue(d, out SimPos? p) && p.Present).ToList();
        if (mine.Count == 0) return;
        var entries = new JsonArray();
        for (int i = 0; i < mine.Count; i += 16)
        {
            (bool ok, string report) = await _admin!.SendAsync("MP_PREGNANCY " + string.Join(",", mine.Skip(i).Take(16)));
            if (!ok) continue;
            foreach (string entry in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split(':');
                if (f.Length < 5 || !ulong.TryParse(f[0], out ulong d)) continue;
                bool pregnant = f[1] == "1";
                // Only what is pregnant, plus one "not pregnant any more" for a Sim that was.
                bool was = _pregSeen.TryGetValue(d, out string? prev) && prev != "-1";
                if (!pregnant && !was) continue;
                string hours = pregnant ? f[2] : "-1";
                if (pregnant && !was) Trace($"gravidez de {d}: {f[2]} h até o parto → mandar aos outros jogos");
                if (!pregnant && was) { _lastBirthMother = d; Trace($"gravidez de {d} acabou → avisar os outros jogos"); }
                _pregSeen[d] = hours;
                entries.Add(new JsonObject { ["d"] = d.ToString(C), ["h"] = hours, ["dad"] = f[3], ["v"] = f[4] });
            }
        }
        if (entries.Count > 0) SendRelay(new JsonObject { ["t"] = "preg", ["sims"] = entries });
    }

    // ---- newborns: a Sim that joins my household here (the baby of a pregnancy that ended in my game) is sent to the
    // other games 25 s later (time for the mother's player to name it); they import it into the mother's household.
    // A rename after that goes as a "babyname".
    DateTime _lastHouseholdCheck = DateTime.MinValue;
    bool _householdBaselined;
    ulong _lastBirthMother;
    readonly Dictionary<ulong, (string First, string Last)> _householdKnown = new();
    readonly Dictionary<ulong, DateTime> _newcomerSeen = new();
    readonly HashSet<ulong> _newcomerSent = new();

    async Task SyncNewbornsAsync()
    {
        if ((DateTime.UtcNow - _lastHouseholdCheck).TotalSeconds < 6) return;
        _lastHouseholdCheck = DateTime.UtcNow;
        (bool ok, string report) = await _admin!.SendAsync("MP_HOUSEHOLD");
        if (!ok || report == "-") return;
        foreach (string entry in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = entry.Split(':');
            if (f.Length < 4 || !ulong.TryParse(f[0], out ulong d)) continue;
            if (!_householdKnown.TryGetValue(d, out var known))
            {
                _householdKnown[d] = (f[1], f[2]);
                if (_householdBaselined) _newcomerSeen[d] = DateTime.UtcNow;
            }
            else if ((known.First != f[1] || known.Last != f[2]) && _newcomerSent.Contains(d))
            {
                _householdKnown[d] = (f[1], f[2]);
                Trace($"{d} ganhou nome → avisar os outros jogos");
                SendRelay(new JsonObject { ["t"] = "babyname", ["d"] = d.ToString(C), ["first"] = f[1], ["last"] = f[2] });
            }
        }
        _householdBaselined = true;
        foreach (var kv in _newcomerSeen.Where(k => (DateTime.UtcNow - k.Value).TotalSeconds >= 25).ToList())
        {
            _newcomerSeen.Remove(kv.Key);
            await SendNewcomerAsync(kv.Key);
        }
    }

    async Task SendNewcomerAsync(ulong d)
    {
        (bool ok, string info) = await _admin!.SendAsync($"MP_SIMEXPORT {d}");
        if (!ok || !info.StartsWith("total="))
        {
            Trace($"novo Sim {d}: exportar FALHOU → {info}");
            return;
        }
        var kv = info.Split(';').Select(p => p.Split('=')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        int total = int.Parse(kv["total"], C);
        var all = new MemoryStream();
        for (int off = 0; off < total; off += 900)
        {
            (bool pOk, string piece) = await _admin!.SendAsync($"MP_SIMPULL {d} {off} 900");
            if (!pOk || piece == "none" || piece == "-") { Trace($"novo Sim {d}: ler o pedaço {off} FALHOU → {piece}"); return; }
            byte[] raw = Convert.FromHexString(piece);
            all.Write(raw, 0, raw.Length);
        }
        ulong mom = _lastBirthMother;
        if (mom == 0) lock (_family) mom = _mine.FirstOrDefault();
        _newcomerSent.Add(d);
        lock (_family) _family.Add(d);   // one of mine now: its position is sent like the others'
        Trace($"novo Sim {d} ({total} bytes, mãe {mom}) → mandar aos outros jogos");
        SendRelay(new JsonObject
        {
            ["t"] = "baby", ["d"] = d.ToString(C), ["mom"] = mom.ToString(C), ["total"] = total,
            ["props"] = int.Parse(kv["props"], C), ["keys"] = int.Parse(kv["keys"], C), ["objects"] = int.Parse(kv["objects"], C),
            ["crc"] = kv["crc"], ["data"] = Convert.ToBase64String(all.ToArray()),
        });
        await SendOutfitsOfAsync(d);
    }

    async Task ApplyNewcomerAsync(JsonObject msg)
    {
        if (_admin == null || !ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong d)) return;
        string mom = msg["mom"]?.GetValue<string>() ?? "0";
        byte[] bytes = Convert.FromBase64String(msg["data"]!.GetValue<string>());
        for (int off = 0; off < bytes.Length; off += 900)
        {
            int len = Math.Min(900, bytes.Length - off);
            (bool ok, string why) = await _admin.SendAsync($"MP_SIMPUSH {d} {off} {Convert.ToHexString(bytes, off, len)}");
            if (!ok) { Trace($"novo Sim {d}: receber o pedaço {off} FALHOU → {why}"); return; }
        }
        (bool iOk, string answer) = await _admin.SendAsync(string.Format(C, "MP_SIMIMPORT {0} {1} {2} {3} {4} {5} {6}",
            d, mom, msg["total"]!.GetValue<int>(), msg["props"]!.GetValue<int>(), msg["keys"]!.GetValue<int>(), msg["objects"]!.GetValue<int>(), msg["crc"]!.GetValue<string>()));
        Trace($"novo Sim {d} (de outro jogo, mãe {mom}): {(iOk ? answer : "FALHOU " + answer)}");
        Log?.Invoke("Chegou um novo Sim de outro jogador: " + (iOk ? answer : "falhou"));
        if (!iOk || !(answer.StartsWith("imported") || answer.StartsWith("existed"))) return;
        _householdKnown[d] = ("-", "-");   // it joined my household list here: not a newcomer to send back
        lock (_importedNeedsOutfit) _importedNeedsOutfit.Add(d);   // its clothes arrive as recipes (SendOutfitsOfAsync)
        _newcomerSeen.Remove(d);
        // It belongs to the player who sent it: here it is a copy like its mother (position, no free will).
        int sender = msg["from"]?.GetValue<int>() ?? 0;
        lock (_claimSims)
            if (_claimSims.TryGetValue(sender, out var cs) && !cs.Sims.Contains(d)) cs.Sims.Add(d);
        await RecomputeOwnershipAsync();
        // In the world, where its mother is (the copy of her here).
        SimPos? momPos = null;
        if (ulong.TryParse(mom, out ulong momId)) lock (_local) _local.TryGetValue(momId, out momPos);
        if (momPos is { Present: true })
        {
            (bool sOk, string sWhy) = await _admin.SendAsync(string.Format(C, "MP_SIMSPAWN {0} {1} {2} {3}", d, momPos.X, momPos.Y, momPos.Z));
            Trace($"novo Sim {d}: pôr no mundo junto da mãe → {(sOk ? sWhy : "FALHOU " + sWhy)}");
        }
        else Trace($"novo Sim {d}: a mãe não está no mundo aqui, o bebê fica só na família");
    }

    async Task ApplyPregnancyAsync(JsonArray sims)
    {
        if (_admin == null) return;
        foreach (JsonNode? n in sims)
        {
            if (n == null || !ulong.TryParse(n["d"]?.GetValue<string>(), out ulong d)) continue;
            bool copy;
            lock (_puppets) copy = _puppets.ContainsKey(d);
            if (!copy) continue;
            string h = n["h"]?.GetValue<string>() ?? "-1", dad = n["dad"]?.GetValue<string>() ?? "0", v = n["v"]?.GetValue<string>() ?? "0";
            (bool ok, string answer) = await _admin.SendAsync($"MP_PREGAPPLY {d} {h} {dad} {v}");
            if (!ok || !answer.StartsWith("same") && !answer.StartsWith("adjusted"))
                Trace($"gravidez de {d} (cópia): {h} h → {(ok ? answer : "FALHOU " + answer)}");
        }
    }

    async Task SyncRelationshipsAsync()
    {
        // Values that came from the game of the player who started the talk stay put for 90 s: this game's copy
        // of the same talk would otherwise add its own (different) result on top a moment later.
        if ((DateTime.UtcNow - _lastRelLockCheck).TotalSeconds >= 3)
        {
            _lastRelLockCheck = DateTime.UtcNow;
            List<(string Key, string Report)> locked;
            lock (_relLock)
            {
                foreach (string k in _relLock.Where(kv => kv.Value.Until < DateTime.UtcNow).Select(kv => kv.Key).ToList()) _relLock.Remove(k);
                locked = _relLock.Select(kv => (kv.Key, kv.Value.Report)).ToList();
            }
            foreach (var (_, wanted) in locked)
            {
                string[] w = wanted.Split(';');
                (bool okR, string here) = await _admin!.SendAsync($"MP_REL {w[0]} {w[1]}");
                if (!okR || here == "none") continue;
                string[] h = here.Split(';');
                bool same = h.Length >= 8 && Math.Abs(double.Parse(h[2], C) - double.Parse(w[2], C)) < 0.5 && h[3] == w[3] && h[5] == w[5];
                if (same) continue;
                (bool okS, string why) = await _admin!.SendAsync("MP_SETREL " + string.Join(" ", w.Take(8)));
                Trace($"relacionamento {w[0]} ↔ {w[1]} mudou aqui pela cópia da conversa → voltar ao valor de quem conversou: {(okS ? why : "FALHOU " + why)}");
            }
        }

        List<(ulong Desc, ulong Target, DateTime Due)> due;
        lock (_relDue)
        {
            due = _relDue.Where(r => r.Due <= DateTime.UtcNow).ToList();
            _relDue.RemoveAll(r => r.Due <= DateTime.UtcNow);
        }
        foreach (var (desc, target, _) in due.Distinct())
        {
            (bool ok, string report) = await _admin!.SendAsync($"MP_REL {desc} {target}");
            if (!ok || report == "none" || report.Split(';').Length < 8) continue;
            string key = desc + ":" + target;
            if (_relSent.TryGetValue(key, out string? last) && last == report) continue;  // nothing changed
            string[] pr = report.Split(';');
            bool lockedHere;
            lock (_relLock) lockedHere = _relLock.ContainsKey(PairKey(pr[0], pr[1]));
            if (lockedHere) continue;   // another game decided this pair a moment ago: no tug of war
            _relSent[key] = report;
            string[] f = report.Split(';');
            Trace(string.Format(C, "relacionamento {0} ↔ {1}: amizade {2:F1}, tipo {3}, clima {4} → mandar aos outros jogos",
                f[0], f[1], double.Parse(f[2], C), f[3], f[5]));
            SendRelay(new JsonObject { ["t"] = "rel", ["data"] = report });
        }
    }

    // ---- fire: the game of the player whose Sim cooks is the one where a fire really starts (the copies' cooking
    // never burns, see MP_NOFIRE); it is started at the same spot in the other games, and put out there too.
    readonly List<(double X, double Y, double Z)> _myFires = new();      // fires seen here that started here
    readonly List<(double X, double Z, DateTime At)> _remoteFires = new(); // fires started here for another game
    DateTime _lastFireCheck = DateTime.MinValue;

    async Task SyncFiresAsync()
    {
        if ((DateTime.UtcNow - _lastFireCheck).TotalSeconds < 2) return;
        _lastFireCheck = DateTime.UtcNow;
        (bool ok, string report) = await _admin!.SendAsync("MP_FIRES");
        if (!ok) return;
        var now = new List<(double X, double Y, double Z)>();
        foreach (string e in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = e.Split(',');
            if (f.Length >= 3) now.Add((double.Parse(f[0], C), double.Parse(f[1], C), double.Parse(f[2], C)));
        }
        bool NearRemote(double x, double z)
        {
            lock (_remoteFires) return _remoteFires.Any(r => Math.Pow(r.X - x, 2) + Math.Pow(r.Z - z, 2) <= 25);
        }
        // New fires that started in this game (not one sent by another game, nor spreading from one).
        var fresh = now.Where(n => !_myFires.Any(m => Math.Pow(m.X - n.X, 2) + Math.Pow(m.Z - n.Z, 2) < 1) && !NearRemote(n.X, n.Z)).ToList();
        foreach (var n in fresh)
        {
            Trace(string.Format(C, "fogo aqui em {0:F1},{1:F1} → avisar os outros jogos", n.X, n.Z));
            SendRelay(new JsonObject { ["t"] = "fire", ["x"] = n.X, ["y"] = n.Y, ["z"] = n.Z });
        }
        // Fires of this game that went out (put out here): put out in the others too.
        var gone = _myFires.Where(m => !now.Any(n => Math.Pow(m.X - n.X, 2) + Math.Pow(m.Z - n.Z, 2) < 1)).ToList();
        if (gone.Count > 0)
        {
            string spots = string.Join(";", gone.Select(g => string.Format(C, "{0:F2},{1:F2}", g.X, g.Z)));
            Trace($"fogo apagado aqui ({gone.Count}) → apagar nos outros jogos");
            SendRelay(new JsonObject { ["t"] = "fireout", ["spots"] = spots });
        }
        _myFires.Clear();
        _myFires.AddRange(now.Where(n => !NearRemote(n.X, n.Z)));
        lock (_remoteFires) _remoteFires.RemoveAll(r => (DateTime.UtcNow - r.At).TotalMinutes > 30);
    }

    readonly Dictionary<string, string> _devices = new(); // TVs/stereos of my home: last known "on,channel" 
    readonly Dictionary<string, DateTime> _deviceQuietUntil = new(); // just switched by another game: no echo
    bool _devicesRead;

    /// <summary>
    /// TVs and stereos of this player's home: turning one on or off is instant (no queue, so no "act"); its state is
    /// compared every second and a change is sent, so the other games switch the same device.
    /// </summary>
    async Task SyncDevicesAsync()
    {
        (bool ok, string report) = await _admin!.SendAsync("MP_DEVICES");
        if (!ok) return;
        var changed = new List<(string Id, bool On, string Channel)>();
        lock (_devices)
        {
            foreach (string entry in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split(',');
                if (f.Length < 2) continue;
                bool on = f[1] == "1";
                string state = f[1] + "," + (f.Length > 2 ? f[2] : "");
                bool quiet = _deviceQuietUntil.TryGetValue(f[0], out DateTime until) && DateTime.UtcNow < until;
                if (_devices.TryGetValue(f[0], out string? was) && was != state && _devicesRead && !quiet)
                    changed.Add((f[0], on, f.Length > 2 ? f[2] : ""));
                _devices[f[0]] = state;
            }
            _devicesRead = true;
        }
        foreach (var c in changed)
        {
            Trace($"aparelho {c.Id} {(c.On ? "ligado" : "desligado")} aqui → avisar os outros jogos");
            SendRelay(new JsonObject { ["t"] = "device", ["id"] = ToCanon(c.Id), ["on"] = c.On, ["ch"] = c.Channel });
        }
    }

    /// <summary>The answering side of a social (the game pushes it on the other Sim by itself in every game).</summary>
    static bool IsResponse(string interaction) =>
        interaction.Contains("InteractionB") || interaction.Contains("+Reaction") || interaction.Contains("ReactionInteraction");

    static bool IsVehicleRide(string interaction) =>
        interaction.Contains("Vehicles.") || interaction.Contains("GoHereWith") || interaction.Contains("MeetUpAtPoint") ||
        interaction.Contains("Carpool") || interaction.Contains("GetInCar") || interaction.Contains("GoHome") ||
        interaction.Contains("GoToWork") || interaction.Contains("Taxi") || interaction.Contains("DriveTo");

    static bool IsRouting(string interaction) =>
        interaction.Contains("GoHere") || interaction.Contains("GoHome") || interaction.Contains("GoToLot") ||
        interaction.Contains("Visit") || interaction.Contains("Route");

    Task<(bool Ok, string Text)> QueueGoHereAsync(ulong localId, double x, double y, double z) =>
        _admin!.SendAsync(string.Format(C, "QUEUE_INTERACTION {0} {1} 0 1 {2} {3} {4}", localId, AdminClient.Hex("Terrain.GoHere"), x, y, z));

    // ---------------------------------------------------------------- clock

    const int MinutesPerWeek = 7 * 24 * 60;

    async Task<int?> ReadClockAsync()
    {
        if (_admin == null || !_ready) return null;
        (bool ok, string text) = await _admin.SendAsync("MP_CLOCK");
        return ok && int.TryParse(text, out int m) ? m : null;
    }

    /// <summary>Every 5 s this game's clock goes to the bridge; the bridge passes on only the reference player's.</summary>
    async Task ClockLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                int? m = await ReadClockAsync();
                if (m != null) SendRelay(new JsonObject { ["t"] = "clock", ["m"] = m.Value });
            }
            catch (Exception e) { Trace("erro no relógio: " + e.Message); }
            try { await Task.Delay(10000, _cts.Token); } catch { return; }
        }
    }

    /// <summary>The reference player's clock: when this game is off by more than 10 game minutes, set it (rarely).</summary>
    async Task FollowClockAsync(int reference, int from)
    {
        int? mine = await ReadClockAsync();
        if (mine == null) return;
        int diff = ((mine.Value - reference) % MinutesPerWeek + MinutesPerWeek) % MinutesPerWeek;
        if (diff > MinutesPerWeek / 2) diff -= MinutesPerWeek;
        if (Math.Abs(diff) < 3 || (DateTime.UtcNow - _lastClockSet).TotalSeconds < 8) return;
        _lastClockSet = DateTime.UtcNow;
        int target = reference % MinutesPerWeek;
        (bool ok, string why) = await _admin!.SendAsync($"SET_WORLD_TIME {target / 1440} {target % 1440 / 60} {target % 60}");
        Trace($"relógio: {diff:+#;-#} min em relação à ponte → ajustado para {target / 1440}d {target % 1440 / 60:00}:{target % 60:00}: {(ok ? "ok" : "FALHOU " + why)}");
        if (ok && Math.Abs(diff) >= 10) Log?.Invoke($"Relógio do seu jogo ajustado para o da sessão (diferença de {Math.Abs(diff)} min).");
    }

    /// <summary>The session speed, kept in this game from the moment it is ready (independent of the Sims sync).</summary>
    async Task SpeedLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if ((DateTime.UtcNow - _lastSpeedAssert).TotalSeconds >= 10) await ApplySpeedAsync();
            }
            catch (Exception e) { Trace("erro na velocidade: " + e.Message); }
            try { await Task.Delay(500, _cts.Token); } catch { return; }
        }
    }

    async Task ApplySpeedAsync()
    {
        if (_admin == null || !_ready) return;
        _lastSpeedAssert = DateTime.UtcNow;
        (bool ok, string why) = await _admin.SendAsync("SET_GAME_SPEED " + _speed);
        // The time lock keeps the game at this speed through dialogs, menus and modes (or paused, if the host paused).
        if (_speed != _lastAppliedSpeed) await _admin.SendAsync("MP_TIMELOCK " + _speed);
        if (!ok || _speed != _lastAppliedSpeed) Trace($"velocidade {_speed} no jogo: {(ok ? "ok" : "FALHOU " + why)}");
        if (ok) _lastAppliedSpeed = _speed;
    }

    string _lastAppliedSpeed = "";
    DateTime _lastSummary = DateTime.MinValue;

    // ---------------------------------------------------------------- diagnostics file

    StreamWriter? _trace;

    /// <summary>Diagnostics only in the player's log file (logs\app-…), not in the window.</summary>
    void Trace(string text)
    {
        try
        {
            if (_trace == null)
            {
                string safe = string.Concat(_name.Where(char.IsLetterOrDigit));
                _trace = new StreamWriter(Path.Combine(AppPaths.LogsDir, $"app-{safe}{(_sandboxed ? "-caixa" : "")}-{DateTime.Now:yyyyMMdd-HHmmss}.log"), false, new UTF8Encoding(false)) { AutoFlush = true };
            }
            lock (_trace) _trace.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {text}");
        }
        catch { }
    }

    // ---------------------------------------------------------------- this game's events

    static readonly Regex SpeedIntent = new(@"SpeedIntentCaptured \{ Speed = (\w+) \}", RegexOptions.Compiled);

    // The player's own actions are read by the 1 s MP_STATUS poll (SendOwnStatus). From this game's log only the
    // speed matters: a player who picks speed 2 or 3 asks the bridge to change it for everyone; pause is undone
    // (in a session the time always runs).
    void OnAgentLine(string line)
    {
        Match m = SpeedIntent.Match(line);
        if (!m.Success || !_ready) return;
        string wanted = m.Groups[1].Value switch
        {
            "Normal" => "Normal",
            "Speed2" or "Double" => "Double",
            "Speed3" or "Triple" => "Triple",
            "Ultra" or "Skip" => "Skip",
            _ => "",
        };
        if (wanted.Length == 0) { _lastSpeedAssert = DateTime.MinValue; return; } // pause: put the session speed back
        if (wanted != _speed) SendRelay(new JsonObject { ["t"] = "speedreq", ["value"] = wanted });
    }

    // ---------------------------------------------------------------- the bridge's messages

    async Task RelayLoopAsync(StreamReader reader)
    {
        foreach (string held in _heldLines)
        {
            try { if (JsonNode.Parse(held) is JsonObject msg) await HandleRelayAsync(msg); }
            catch (Exception e) { Trace("aviso: " + e.Message); }
        }
        _heldLines.Clear();
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(_cts.Token);
                if (line == null) break;
                if (JsonNode.Parse(line) is not JsonObject msg) continue;
                try { await HandleRelayAsync(msg); }
                catch (Exception e) { Log?.Invoke("aviso: " + e.Message); }
            }
        }
        catch { }
        if (_cts.IsCancellationRequested) return;
        bool recovered = false;
        try { recovered = await FailoverAsync(); } catch (Exception e) { Trace("troca de anfitrião: erro " + e); }
        if (!recovered && !_cts.IsCancellationRequested) Ended?.Invoke("A conexão com a ponte caiu.");
    }

    // ---------------------------------------------------------------- bridge failover (host migration)
    // The bridge tells every player who else is connected (their addresses) and which player runs the bridge. If the
    // bridge's machine goes away, the remaining player with the LOWEST number starts a bridge on the same port and the
    // others reconnect to it with their old numbers: the session goes on. Each game already holds the whole world, so
    // nothing needs to be copied. Needs the same firewall rule on the successor's PC as on the host's (see the guide).
    readonly Dictionary<int, string> _peerIps = new();
    int _hostId;
    RelayServer? _promoted;

    async Task<bool> FailoverAsync()
    {
        int port = SimsList.SplitEndpoint(_relayAddress).Item2;
        Dictionary<int, string> peers; int host;
        lock (_peerIps) { peers = new Dictionary<int, string>(_peerIps); host = _hostId; }
        if (host == 0 || host == PlayerId) return false;        // unknown host, or I am the host: nothing to take over
        peers.Remove(host);
        if (!peers.ContainsKey(PlayerId)) peers[PlayerId] = "127.0.0.1";
        int successor = peers.Keys.Min();
        Say($"A ponte caiu. O jogador {successor} assume a ponte ...", false);
        Trace($"troca de anfitrião: ponte caiu; sucessor = jogador {successor} ({peers[successor]}:{port})");
        string target;
        if (successor == PlayerId)
        {
            try
            {
                _promoted = new RelayServer("0.0.0.0", port, Save);
                _promoted.Log += t => Trace("[ponte assumida] " + t);
            }
            catch (Exception e) { Trace("troca de anfitrião: não consegui abrir a ponte: " + e.Message); return false; }
            target = "127.0.0.1";
        }
        else target = peers[successor];

        DateTime until = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < until && !_cts.IsCancellationRequested)
        {
            try
            {
                var tcp = new TcpClient { NoDelay = true };
                using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(4))) await tcp.ConnectAsync(target, port, t.Token);
                NetworkStream stream = tcp.GetStream();
                var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                var reader = new StreamReader(stream, Encoding.UTF8);
                writer.WriteLine(new JsonObject { ["t"] = "hello", ["name"] = _name, ["resume"] = PlayerId }.ToJsonString());
                string? first;
                using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(8))) first = await reader.ReadLineAsync(t.Token);
                if (first == null || JsonNode.Parse(first) is not JsonObject w || w["t"]?.GetValue<string>() != "welcome" || w["player"]?.GetValue<int>() != PlayerId)
                {
                    Trace("troca de anfitrião: a nova ponte não devolveu o meu número; tento de novo");
                    tcp.Dispose();
                    await Task.Delay(2000, _cts.Token);
                    continue;
                }
                try { _relay?.Dispose(); } catch { }
                _relay = tcp;
                _relayWriter = writer;
                _relayAddress = $"{target}:{port}";
                if (_lastClaim != null) SendRelay((JsonObject)_lastClaim.DeepClone());
                Say($"Reconectado: a ponte agora é do jogador {successor}.", true);
                Trace($"troca de anfitrião: reconectado em {target}:{port} como jogador {PlayerId}");
                _ = Task.Run(() => RelayLoopAsync(reader));
                return true;
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return false; }
            catch (Exception e)
            {
                Trace("troca de anfitrião: ainda sem resposta (" + e.GetType().Name + "); tento de novo");
                try { await Task.Delay(2000, _cts.Token); } catch { return false; }
            }
        }
        Trace("troca de anfitrião: não consegui reconectar em 45 s");
        return false;
    }

    async Task HandleRelayAsync(JsonObject msg)
    {
        string type = msg["t"]?.GetValue<string>() ?? "";
        int from = msg["from"]?.GetValue<int>() ?? 0;
        switch (type)
        {
            case "players":
                _leaderId = msg["leader"]?.GetValue<int>() ?? _leaderId;
                lock (_peerIps)
                {
                    _hostId = msg["host"]?.GetValue<int>() ?? _hostId;
                    if (msg["peers"] is JsonArray pl)
                    {
                        _peerIps.Clear();
                        foreach (JsonNode? n in pl) if (n != null) _peerIps[n["id"]!.GetValue<int>()] = n["ip"]?.GetValue<string>() ?? "";
                    }
                }
                Players?.Invoke(msg["list"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
                break;
            case "speed":
                _speed = msg["value"]!.GetValue<string>();
                Log?.Invoke("Velocidade da sessão: " + _speed);
                await ApplySpeedAsync(); // right away, not at the next keep-alive
                break;
            case "clock":
                await FollowClockAsync(msg["m"]!.GetValue<int>(), from);
                break;
            case "dosave":
                await SaveSessionAsync(msg["states"] as JsonArray);
                break;
            case "statereq":
                await SendFamilyStateAsync();
                break;
            case "lotstart":
                _lotIn = (msg["lot"]!.GetValue<string>(), msg["name"]!.GetValue<string>(), new MemoryStream(), msg["objects"]?.GetValue<string>() ?? "", msg["ver"]?.GetValue<int>() ?? 0);
                break;
            case "life":
                if (msg["cancel"] is JsonArray lifeCancel) await ApplyCancelAsync(lifeCancel);
                break;
            case "tp":
                await ApplyTeleportAsync(msg);
                break;
            case "recon":
                await ApplyReconcileAsync(msg);
                break;
            case "inv":
                await ApplyInventoryAsync(msg);
                break;
            case "svc":
                await ApplyServiceAsync(msg);
                break;
            case "reconreq":
                if (ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong rd))
                {
                    bool rMine; lock (_family) rMine = _mine.Contains(rd);
                    if (rMine) { lock (_reconLast) _reconLast.Remove(rd); ScheduleRecon(rd, 0, 1.5); }
                }
                break;
            case "drag":
                await ApplyDragAsync(msg);
                break;
            case "skills":
                ReceiveSkills(msg);
                break;
            case "weather":
                ReceiveWeather(msg);
                break;
            case "needs":
                ReceiveNeeds(msg);
                break;
            case "baby":
                await ApplyNewcomerAsync(msg);
                break;
            case "babyname":
                if (_admin != null && ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong bd))
                    await _admin.SendAsync($"MP_SIMRENAME {bd} {msg["first"]?.GetValue<string>() ?? "-"} {msg["last"]?.GetValue<string>() ?? "-"}");
                break;
            case "preg":
                if (msg["sims"] is JsonArray pregSims) await ApplyPregnancyAsync(pregSims);
                break;
            case "funds":
                if (msg["hh"] != null && msg["delta"] != null) await ApplyFundsAsync(msg["hh"]!.GetValue<string>(), msg["delta"]!.GetValue<int>());
                break;
            case "lotok":
                _lotAck?.TrySetResult((true, msg["ver"]?.GetValue<int>() ?? 0));
                break;
            case "lotreject":
                _lotAck?.TrySetResult((false, msg["ver"]?.GetValue<int>() ?? 0));
                break;
            case "lotchunk":
                if (_lotIn.Data != null) { byte[] part = Convert.FromBase64String(msg["d"]!.GetValue<string>()); _lotIn.Data.Write(part, 0, part.Length); }
                break;
            case "lotend":
                if (_lotIn.Data != null)
                {
                    // Importing replaces the whole lot: never while this player is in build/buy mode. It waits for live mode.
                    if (_inBuildMode) { lock (_lotPending) _lotPending[_lotIn.Lot] = _lotIn; _lotIn = default; Log?.Invoke("Outro jogador mudou a casa: o lote novo entra quando você sair do modo de construção."); }
                    else { var incoming = _lotIn; _lotIn = default; _ = ImportLotAsync(incoming); }
                }
                break;
            case "wear":
            {
                if (ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong wd) && msg["cat"] != null && msg["idx"] != null)
                    lock (_wearInbox) _wearInbox[wd] = ((uint)msg["cat"]!.GetValue<int>(), msg["idx"]!.GetValue<int>());
                break;
            }
            case "outfit":
            {
                if (ulong.TryParse(msg["d"]?.GetValue<string>(), out ulong od) && msg["cat"] != null && msg["recipes"] is JsonArray recipes)
                {
                    uint cat = (uint)msg["cat"]!.GetValue<int>();
                    var list = recipes.Select(n => n!.GetValue<string>()).ToList();
                    lock (_outfitInbox) _outfitInbox[(od, cat)] = list; // applied by SyncOutfitsAsync when the copy is in the world
                }
                break;
            }
            case "leaveok":
                _leaveWait?.TrySetResult((msg["ok"]?.GetValue<bool>() ?? false, msg["why"]?.GetValue<string>() ?? ""));
                break;
            case "families":
                if (!_ready && Sims.Count == 0 && msg["list"] is JsonArray families && families.Count > 0)
                {
                    Sims = ParseFamilies(families);
                    Say("Escolha a sua família já; o app assume ela quando o jogo carregar.", false);
                    SimsReady?.Invoke();
                }
                break;
            case "claim":
            {
                string who = msg["name"]?.GetValue<string>() ?? ("jogador " + from);
                _playerNames[from] = who;
                ulong household = ulong.TryParse(msg["household"]?.GetValue<string>(), out ulong h) ? h : 0;
                lock (_claims) _claims[from] = (household, who);
                var claimSims = new List<ulong>();
                foreach (JsonNode? n in msg["sims"]!.AsArray()) claimSims.Add(ulong.Parse(n!.GetValue<string>(), C));
                ulong claimChosen = ulong.TryParse(msg["sim"]?.GetValue<string>(), out ulong cs) ? cs : 0;
                lock (_claimSims) _claimSims[from] = (claimChosen, claimSims);
                await RecomputeOwnershipAsync();
                Log?.Invoke($"{who} está jogando com a família {msg["family"]}.");
                if (_admin != null) await _admin.SendAsync("NOTIFY " + AdminClient.Hex($"{who} está jogando com a família {msg["family"]}"));
                SimsReady?.Invoke(); // the list marks "(jogando: …)"
                break;
            }
            case "status":
                foreach (JsonNode? n in msg["sims"]!.AsArray())
                {
                    ulong d = ulong.Parse(n!["d"]!.GetValue<string>(), C);
                    lock (_puppets)
                    {
                        if (!_puppets.TryGetValue(d, out Puppet? pup)) continue;
                        string remoteRun = n["run"]?.GetValue<string>() ?? "";
                        if (remoteRun.Length > 0) pup.RemoteBusyAt = DateTime.UtcNow;
                        pup.Remote = new SimPos
                        {
                            Desc = d, X = n["x"]!.GetValue<double>(), Y = n["y"]!.GetValue<double>(), Z = n["z"]!.GetValue<double>(),
                            Running = n["run"]?.GetValue<string>() ?? "", Present = true,
                            Lot = ulong.TryParse(n["lot"]?.GetValue<string>(), out ulong lot) ? lot : 0,
                        };
                    }
                }
                break;
            case "go":
            {
                ulong d = ulong.Parse(msg["d"]!.GetValue<string>(), C);
                Puppet? pup;
                lock (_puppets) _puppets.TryGetValue(d, out pup);
                SimPos? local;
                lock (_local) _local.TryGetValue(d, out local);
                string act = msg["act"]?.GetValue<string>() ?? "";
                if (IsTeleport(act))
                {
                    Trace($"go {d} ({ShortName(act)}) ignorado: é teleporte, a posição final chega em \"tp\"");
                    break;
                }
                if (pup == null || local == null || !local.Present)
                {
                    Trace($"go {d} ({act}) ignorado: {(pup == null ? "não é Sim de outro jogador aqui" : "o Sim não está no mundo deste jogo")}");
                    break;
                }
                // The copy is already doing something there (lying in the bed the owner is relaxing in…) or is
                // already at the spot: walking would only make it get up.
                double gx = msg["x"]!.GetValue<double>(), gz = msg["z"]!.GetValue<double>();
                // A car ride (LeaderGoHereWith…) has no point of the world as its destination: the target arrives as 0,0.
                // Walking the copy there sent it across the map and the position correction then teleported it back.
                // The copy stays where it is; it follows the owner's reported position like any other copy.
                if ((Math.Abs(gx) < 0.01 && Math.Abs(gz) < 0.01) || IsVehicleRide(act))
                {
                    Trace(string.Format(C, "go {0} ({1}) ignorado: viagem de carro ou destino sem posição", d, ShortName(act)));
                    pup.LastCommand = DateTime.UtcNow;
                    break;
                }

                double toGo = Math.Sqrt(Math.Pow(local.X - gx, 2) + Math.Pow(local.Z - gz, 2));
                if ((local.Running.Length > 0 && !IsRouting(local.Running)) || toGo <= WalkMeters)
                {
                    Trace(string.Format(C, "go {0} ({1}) ignorado: a cópia {2}", d, ShortName(act),
                        toGo <= WalkMeters ? "já está lá" : "está ocupada com " + ShortName(local.Running)));
                    pup.LastCommand = DateTime.UtcNow;
                    break;
                }
                (bool ok, string why) = await QueueGoHereAsync(local.LocalId, msg["x"]!.GetValue<double>(), msg["y"]!.GetValue<double>(), msg["z"]!.GetValue<double>());
                Trace(string.Format(C, "go {0} ({1}) → andar até {2:F1},{3:F1}: {4}", d, act, msg["x"]!.GetValue<double>(), msg["z"]!.GetValue<double>(), ok ? "ok" : "FALHOU " + why));
                pup.LastCommand = DateTime.UtcNow;
                break;
            }
            case "rel":
            {
                string[] f = msg["data"]!.GetValue<string>().Split(';');
                if (f.Length < 8) break;
                lock (_relLock) _relLock[PairKey(f[0], f[1])] = (msg["data"]!.GetValue<string>(), DateTime.UtcNow.AddSeconds(90));
                (bool ok, string why) = await _admin!.SendAsync("MP_SETREL " + string.Join(" ", f.Take(8)));
                Trace($"relacionamento {f[0]} ↔ {f[1]} veio do jogo de quem conversou → copiar: {(ok ? why : "FALHOU " + why)}");
                break;
            }
            case "fire":
            {
                double fx = msg["x"]!.GetValue<double>(), fy = msg["y"]!.GetValue<double>(), fz = msg["z"]!.GetValue<double>();
                lock (_remoteFires) _remoteFires.Add((fx, fz, DateTime.UtcNow));
                (bool ok, string why) = await _admin!.SendAsync(string.Format(C, "MP_FIREAT {0} {1} {2}", fx, fy, fz));
                Trace(string.Format(C, "fogo no jogo de outro jogador em {0:F1},{1:F1} → começar aqui também: {2}", fx, fz, ok ? why : "FALHOU " + why));
                break;
            }
            case "fireout":
            {
                string spots = msg["spots"]!.GetValue<string>();
                (bool ok, string why) = await _admin!.SendAsync("MP_FIREOUT " + spots);
                Trace($"fogo apagado no jogo de outro jogador → apagar aqui: {(ok ? why : "FALHOU " + why)}");
                break;
            }
            case "device":
            {
                string id = FromCanon(msg["id"]!.GetValue<string>());
                bool on = msg["on"]!.GetValue<bool>();
                string ch = msg["ch"]?.GetValue<string>() ?? "";
                lock (_devices)
                {
                    _devices[id] = (on ? "1" : "0") + "," + ch;  // known now: not an own change to send back
                    _deviceQuietUntil[id] = DateTime.UtcNow.AddSeconds(5); // the switch may take a moment here
                }
                (bool ok, string why) = await _admin!.SendAsync($"MP_DEVICE {id} {(on ? 1 : 0)} {(ch.Length > 0 ? ch : "-")}");
                Trace($"aparelho {id} {(on ? "ligado" : "desligado")} no jogo de outro jogador → {(ok ? why : "FALHOU " + why)}");
                break;
            }
            case "act":
            {
                ulong d = ulong.Parse(msg["d"]!.GetValue<string>(), C);
                string run = msg["run"]?.GetValue<string>() ?? "";
                string tgt = FromCanon(msg["target"]?.GetValue<string>() ?? "0"); // the builder's object ids -> this game's
                Puppet? pup;
                lock (_puppets) _puppets.TryGetValue(d, out pup);
                SimPos? local;
                lock (_local) _local.TryGetValue(d, out local);
                if (pup == null || local == null || !local.Present)
                {
                    // Nothing here is read or synced until this app has taken a family (the loops start at the claim).
                    Trace($"act {d} ({run}) ignorado: {(pup == null ? "não é Sim de outro jogador aqui" : !_syncStarted ? "este app ainda não assumiu uma família (clique em Assumir família)" : "o Sim não está no mundo deste jogo")}");
                    break;
                }
                // A social: started straight from its action key (this game's menu for a Sim of another household
                // lists only a few socials). Anything else: the same menu entry, picked by this game's copy of the
                // Sim (QUEUE_INTERACTION's long form: actor type target hasPos x y z name path hit picked; "-" = empty).
                // "Plan Outfit" / "Change Appearance" open CAS: that runs only in the owner's game; the new outfits come
                // as "outfit" messages when the owner leaves CAS.
                if (IsCasInteraction(run)) { Trace($"act {d} ({run}) ignorado: o CAS roda só no jogo do dono"); break; }
                string social = msg["social"]?.GetValue<string>() ?? "";
                // Getting up (stand, out of bed, out of the bath…): no menu entry to repeat, and the copy's own game
                // makes it get up by itself before its next action. Often it is just the first step of that next
                // action (off the sofa to go to bed), so nothing is done here; a real stop is caught when the
                // owner's Sim stays idle (see CorrectPuppetsAsync).
                if (social.Length == 0 && IsGetUp(run))
                {
                    Trace($"act {d}: {ShortName(run)} (levantar) → nada a fazer");
                    break;
                }
                // A new order replaces what the copy is doing: queued behind an action that never ends by itself
                // (watching TV, relaxing in bed…) it would never run. Not when it already does this very thing.
                // Washing up at the sink: the copy's own "clear the plate" takes it there and washes; a separate
                // order would only make it drop the plate on the way.
                // The owner cleared its plate / washes up: the copy clears ITS plate (the one served to it), once it
                // has eaten; that takes it to the sink and washes. A separate "wash" order is never repeated (it
                // only made the copy drop the plate on the way).
                if (social.Length == 0 && (run.Contains("WashDishes") || run.Contains("CleanUp")))
                {
                    if (pup.MyDish != null && pup.WashWanted == null)
                    {
                        pup.WashWanted = DateTime.UtcNow;
                        Trace($"act {d}: o dono tirou/lavou o prato → a cópia tira e lava o dela ({pup.MyDish}) quando terminar de comer");
                    }
                    else Trace($"act {d}: {ShortName(run)} → nada a fazer (prato da cópia desconhecido ou já pedido)");
                    break;
                }
                // Where the owner eats: the table (SitHereForEating) and then the chair it sits on. The copy is
                // made to eat there too (MP_SEATEAT, see CorrectPuppetsAsync), not where its own game would pick.
                if (social.Length == 0 && run.Contains("SitHereForEating"))
                {
                    pup.OwnerTable = tgt;
                    pup.OwnerChair = "0";
                    pup.OwnerTableAt = DateTime.UtcNow;
                    pup.SeatDone = false;
                    pup.PendingSeat = ("", DateTime.UtcNow.AddSeconds(45));  // plain "sit" now belongs to this meal
                    Trace($"act {d}: o dono vai comer na mesa {pup.OwnerTable} (servir o prato da cópia quando ele sentar)");
                    break;
                }
                if (social.Length == 0 && pup.OwnerTable != null && (DateTime.UtcNow - pup.OwnerTableAt).TotalSeconds < 60 &&
                    (run.Contains(".Sit+") || run.Contains("SitTransition")))
                {
                    pup.OwnerChair = tgt;
                    Trace($"act {d}: o dono sentou na cadeira {pup.OwnerChair}");
                    await ServeCopyPlateAsync(pup, local, d);
                    break;
                }
                // In the middle of a meal (carrying the plate to the table, sitting down to eat, eating) a plain
                // "sit"/"walk" of the owner is a step of that meal: the copy's own game does it, with the plate.
                if (social.Length == 0 && IsStep(run) && (IsMeal(local.Running) || pup.PendingSeat != null))
                {
                    Trace($"act {d}: {ShortName(run)} faz parte da refeição da cópia → nada a fazer");
                    pup.LastCommand = DateTime.UtcNow;
                    break;
                }
                // Sitting, standing up and walking are steps of the next action (Watch TV sits down first): kept.
                // And a step never makes the copy drop what it does.
                if (local.Running.Length > 0 && local.Running != run && !IsResponse(local.Running) && !IsStep(run) &&
                    !local.Running.Contains("EatHeldFood") && !local.Running.Contains("ForEating") &&
                    !IsStep(local.Running) && !(IsMeal(local.Running) && IsMeal(run)))
                {
                    (bool cleared, string whyC) = await _admin!.SendAsync($"MP_CLEAR {local.LocalId} {tgt}");
                    Trace($"act {d}: largar {ShortName(local.Running)} antes → {(cleared ? whyC : "FALHOU " + whyC)}");
                }
                string line = social.Length > 0
                    ? string.Format(C, "MP_SOCIAL {0} {1} {2} {3}", local.LocalId, tgt, social, msg["effect"]?.GetValue<int>() ?? -1)
                    : string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 {3} {4} - -",
                        local.LocalId, Dash(msg["type"]?.GetValue<string>()), tgt,
                        Dash(msg["name"]?.GetValue<string>()), Dash(msg["path"]?.GetValue<string>()));
                (bool ok, string why) = await _admin!.SendAsync(line);
                Trace($"act {d}: {run} em {tgt} → {(ok ? "ok" : "FALHOU " + why)}");
                // The owner eats its plate ("EatHeldFood") but this copy does not offer that on the target (it holds
                // another plate, or none): eat what it holds; failing that, pick the plate up and eat it ("Eat").
                if (!ok && social.Length == 0 && run.Contains("EatHeldFood") && why.Contains("No matching interaction") &&
                    pup != null && IsEatingNow(local.Running))
                {
                    // The copy is still walking to / picking up its plate (slower than the owner, who already eats):
                    // keep trying to make it eat what it holds as soon as it holds it.
                    pup.HeldUntil = DateTime.UtcNow.AddSeconds(25);
                    Trace($"act {d}: a cópia ainda está pegando o prato → comer assim que estiver na mão");
                }
                else if (!ok && social.Length == 0 && run.Contains("EatHeldFood") && why.Contains("No matching interaction") &&
                    !IsEatingNow(local.Running))
                {
                    (bool hOk0, string hWhy0) = await _admin!.SendAsync($"MP_EAT_HELD {local.LocalId}");
                    Trace($"act {d}: a cópia não tem esse prato → comer o que tem na mão: {(hOk0 ? hWhy0 : "FALHOU " + hWhy0)}");
                    if (hOk0 && hWhy0.Contains("eat=1")) ok = true;
                    else
                    {
                        string dishId = pup != null && pup.MyDish != null ? pup.MyDish : tgt;
                        (bool eOk0, string eWhy0) = await _admin!.SendAsync(string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 - - - -",
                            local.LocalId, AdminClient.Hex("Sims3.Gameplay.Objects.CookingObjects.Eat+Definition"), dishId));
                        Trace($"act {d}: pegar e comer o prato {dishId}: {(eOk0 ? "ok" : "FALHOU " + eWhy0)}");
                        if (eOk0) ok = true;
                    }
                }
                // An object made during play in the owner's game (the dish, the cutting board…) has another id here:
                // use this game's object of the same type at that spot (the copy's own dish), with the same quality.
                string ttype = msg["ttype"]?.GetValue<string>() ?? "";
                if (!ok && why.Contains("not found") && social.Length == 0 && ttype.Length > 0 &&
                    (msg["tgx"]?.GetValue<string>() ?? "").Length > 0)
                {
                    (bool found, string match) = await _admin!.SendAsync(string.Format(C, "MP_MATCH {0} {1} {2} {3} {4}",
                        local.LocalId, ttype, msg["tgx"]!.GetValue<string>(), msg["tgy"]!.GetValue<string>(), msg["tgz"]!.GetValue<string>()));
                    string twin = found && match.StartsWith("id=") ? match[3..] : "0";
                    if (twin != "0")
                    {
                        int tq = msg["tq"]?.GetValue<int>() ?? -1;
                        if (tq >= 0)
                        {
                            (bool qOk, string qWhy) = await _admin!.SendAsync($"MP_QUALITY {twin} {tq}");
                            Trace($"act {d}: qualidade do prato igual à do dono ({tq}) → {(qOk ? qWhy : "FALHOU " + qWhy)}");
                        }
                        // The owner picked up its plate: the copy waits to learn which table the owner sits at, then
                        // its own plate is served there and it eats there (MP_PLACEEAT) - no carrying it around.
                        if (run.Contains("CookingObjects.Eat+"))
                        {
                            pup.PendingEat = (twin, DateTime.UtcNow.AddSeconds(25));
                            pup.MyDish = twin;
                            Trace($"act {d}: o dono pegou o prato; a cópia espera saber a mesa dele (prato dela {twin})");
                            pup.LastCommand = DateTime.UtcNow;
                            break;
                        }
                        string line2 = string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 {3} {4} - -",
                            local.LocalId, Dash(msg["type"]?.GetValue<string>()), twin,
                            Dash(msg["name"]?.GetValue<string>()), Dash(msg["path"]?.GetValue<string>()));
                        (ok, why) = await _admin!.SendAsync(line2);
                        Trace($"act {d}: {ShortName(run)} no objeto equivalente daqui {twin} → {(ok ? "ok" : "FALHOU " + why)}");
                        // The copy sits holding its own plate: eat THAT one (the "equivalent" object is not what it holds).
                        if (!ok && run.Contains("EatHeldFood"))
                        {
                            (bool hOk, string hWhy) = await _admin!.SendAsync($"MP_EAT_HELD {local.LocalId}");
                            Trace($"act {d}: a cópia come o prato que tem na mão → {(hOk ? hWhy : "FALHOU " + hWhy)}");
                            if (hOk && hWhy.Contains("eat=1")) ok = true;
                        }
                        // The owner eats from its plate; the copy has not picked its own up (it is still on the
                        // counter): "Eat" on the copy's plate, so it takes it, sits down and eats too.
                        if (!ok && (run.Contains("EatHeldFood") || run.Contains("ForEating")) && !local.Running.Contains("Eat") &&
                            pup.PendingEat == null && !pup.SeatDone)
                        {
                            string eat = string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 - - - -",
                                local.LocalId, AdminClient.Hex("Sims3.Gameplay.Objects.CookingObjects.Eat+Definition"), twin);
                            (bool eOk, string eWhy) = await _admin!.SendAsync(eat);
                            Trace($"act {d}: a cópia não pegou o prato dela → Comer o prato {twin}: {(eOk ? "ok" : "FALHOU " + eWhy)}");
                            if (eOk) { ok = true; pup.PendingSeat = null; }
                        }
                    }
                    else
                    {
                        Trace($"act {d}: nenhum objeto equivalente aqui ainda (a cópia segue com o dela)");
                        if (run.Contains("EatHeldFood"))
                        {
                            (bool hOk2, string hWhy2) = await _admin!.SendAsync($"MP_EAT_HELD {local.LocalId}");
                            Trace($"act {d}: a cópia come o prato que tem na mão → {(hOk2 ? hWhy2 : "FALHOU " + hWhy2)}");
                        }
                        // Ask the owner's game for what is around its Sim now: the missing plate/tray/object is sent and made here.
                        SendRelay(new JsonObject { ["t"] = "reconreq", ["d"] = d.ToString(C) });
                        // …and do this action again as soon as that object (a pot, a bowl, a plate) exists here.
                        if (pup != null && !msg.ContainsKey("retried"))
                        {
                            var again = (JsonObject)msg.DeepClone();
                            again["retried"] = true;
                            pup.RetryAct = (again.ToJsonString(), DateTime.UtcNow.AddSeconds(10));
                        }
                        int tq = msg["tq"]?.GetValue<int>() ?? -1;
                        if (tq >= 0)
                        {
                            // The copy is still cooking: when its own dish is out, give it the owner's quality.
                            pup.PendingDish = (ttype, tq, msg["tgx"]!.GetValue<string>(), msg["tgy"]!.GetValue<string>(),
                                msg["tgz"]!.GetValue<string>(), DateTime.UtcNow.AddMinutes(2));
                        }
                    }
                }
                // Fallback when the same pick cannot be made here: walk to where it happens. Not when the copy is
                // already doing it (the queue refuses a duplicate) nor when it is already on the lot it is visiting:
                // a lot's "where" is a spot out front, and walking there pulled visitors out of the house.
                bool alreadyThere = local.Lot.ToString(C) == tgt;
                // Nor for an object this game does not have (made during play in the owner's game: its copy's own
                // game makes its own and carries on).
                // "Sit here to eat" refused while the copy still picks up its plate: try again for a few seconds,
                // so it sits on the same chair as its owner (otherwise its own game picks another one).
                if (!ok && why.Contains("refused") && run.Contains("ForEating"))
                {
                    pup.PendingSeat = (line, DateTime.UtcNow.AddSeconds(45));
                    Trace($"act {d}: cadeira para comer recusada por enquanto, tentar de novo");
                }
                bool nearIt = msg["has"]?.GetValue<bool>() == true &&
                    Math.Sqrt(Math.Pow(local.X - msg["x"]!.GetValue<double>(), 2) + Math.Pow(local.Z - msg["z"]!.GetValue<double>(), 2)) <= WalkMeters * 2;
                if (!ok && msg["has"]?.GetValue<bool>() == true && !alreadyThere && !why.Contains("refused") &&
                    !why.Contains("not found") && !nearIt && !IsMeal(run))
                {
                    // Could not pick the same entry here: at least go where the action happens.
                    (bool walked, string why2) = await QueueGoHereAsync(local.LocalId, msg["x"]!.GetValue<double>(), msg["y"]!.GetValue<double>(), msg["z"]!.GetValue<double>());
                    Trace($"act {d}: no lugar, andar até o alvo → {(walked ? "ok" : "FALHOU " + why2)}");
                }
                pup.LastCommand = DateTime.UtcNow;
                break;
            }
            case "leave":
                lock (_claims) _claims.Remove(from);
                lock (_claimSims) _claimSims.Remove(from);
                await RecomputeOwnershipAsync();   // a shared family's Sims of that player come back to me
                SimsReady?.Invoke();
                string name = _playerNames.TryGetValue(from, out string? nm) ? nm : "jogador " + from;
                Log?.Invoke($"{name} saiu.");
                if (_admin != null) await _admin.SendAsync("NOTIFY " + AdminClient.Hex($"{name} saiu da sessão"));
                break;
        }
    }

    static string Dash(string? hex) => string.IsNullOrEmpty(hex) ? "-" : hex;

    /// <summary>
    /// Cooking and eating: one chain the copy's own game carries on by itself (fridge → cut → pot → stove → plate →
    /// sit → eat). A later step of the owner never makes the copy drop the step it is in.
    /// </summary>
    static bool IsMeal(string type) =>
        type.Contains(".CookingObjects.") || type.Contains(".Appliances.Fridge") || type.Contains("ForEating") ||
        type.Contains("EatHeldFood") || type.Contains("CarrySystem+PutDown") || type.Contains("WashDishes");

    /// <summary>
    /// The owner sat down to eat: the copy's plate is served in front of that very chair (or, without the chair,
    /// the place nearest the owner) and the copy eats it: it walks straight there, as for food already on a table.
    /// </summary>
    async Task ServeCopyPlateAsync(Puppet pup, SimPos local, ulong d)
    {
        if (pup.PendingEat is not { } pe || pup.OwnerTable == null) return;
        pup.PendingEat = null;
        (bool pOk, string pWhy) = await _admin!.SendAsync(string.Format(C, "MP_PLACEEAT {0} {1} {2} {3} {4}",
            pe.Dish, pup.OwnerTable, pup.OwnerChair, pup.Remote?.X ?? 0, pup.Remote?.Z ?? 0));
        (bool eOk, string eWhy) = await _admin!.SendAsync(string.Format(C, "QUEUE_INTERACTION {0} {1} {2} 0 0 0 0 - - - -",
            local.LocalId, AdminClient.Hex("Sims3.Gameplay.Objects.CookingObjects.Eat+Definition"), pe.Dish));
        pup.SeatDone = pOk && pWhy.Contains("placed=1");
        Trace($"act {d}: prato da cópia servido em frente à cadeira {pup.OwnerChair} do dono ({(pOk ? pWhy : "FALHOU " + pWhy)}) → Comer: {(eOk ? "ok" : "FALHOU " + eWhy)}");
    }

    static bool IsEatingNow(string type) =>
        type.Contains("CookingObjects.Eat") || type.Contains("EatHeldFood") || type.Contains("ForEating");

    static bool IsCooking(string type) =>
        type.Contains("_CookOnStove") || type.Contains("_CookInOven") || type.Contains("_Prepare") || type.Contains("Fridge_Have");

    static bool IsEating(string type) =>
        type.Contains("ForEating") || type.Contains("EatHeldFood") || type.Contains("CookingObjects.Eat") ||
        type.Contains("Serve") || type.Contains("CarrySystem+PutDown") || type.Contains("PutOnPlate");

    /// <summary>A step of another action, never an action of its own: sit down, stand up, walk.</summary>
    static bool IsStep(string type) =>
        type.Contains(".Sit+") || type.Contains(".Stand+") || type.Contains("SitAndWait") || IsRouting(type);

    static string ShortName(string type) => type.Length == 0 ? "nada" : type.Substring(type.LastIndexOf('.') + 1);

    /// <summary>Leaving a posture (stand up, get out of bed/bath/the water…): the game picks it, no menu has it.</summary>
    static bool IsGetUp(string type) =>
        type.Contains(".Stand+") || type.Contains("+Stand+") || type.Contains("GetOutOf") || type.Contains("GetUp") ||
        type.Contains("ExitBath") || type.Contains("GetOut+") || type.Contains("Exit+Definition") ||
        // the game's own moves, never a menu pick: being pushed aside, stepping out of the way, sit transitions
        type.Contains("BePushed") || type.Contains("RouteAway") || type.Contains("SitTransition");

    List<Puppet> ReleasePuppetsOf(int owner)
    {
        lock (_puppets)
        {
            List<Puppet> gone = _puppets.Values.Where(p => p.Owner == owner).ToList();
            foreach (Puppet p in gone) _puppets.Remove(p.Desc);
            return gone;
        }
    }

    /// <summary>Sims nobody plays any more: back to an ordinary family of the town in this game.</summary>
    async Task RestoreAutonomyAsync(IEnumerable<Puppet> released)
    {
        if (_admin == null) return;
        foreach (Puppet p in released.Where(p => p.AutonomyOff))
        {
            SimPos? local;
            lock (_local) _local.TryGetValue(p.Desc, out local);
            if (local != null && local.Present) await _admin.SendAsync($"ENABLE_AUTONOMY {local.LocalId} reset");
        }
    }

    // ---------------------------------------------------------------- Family funds
    //
    // The money of a family is kept equal by sending DIFFERENCES: what this game spent or earned is sent; what the other
    // games spent or earned is applied here. Two players of one family adding up their own differences end up equal.

    readonly Dictionary<string, int> _fundsSeen = new();      // household -> funds as this game last knew them
    readonly SemaphoreSlim _fundsGate = new(1, 1);
    DateTime _lastFundsCheck = DateTime.MinValue;

    async Task SyncFundsAsync()
    {
        if (MyHousehold == 0 || (DateTime.UtcNow - _lastFundsCheck).TotalSeconds < 2) return;
        _lastFundsCheck = DateTime.UtcNow;
        string hh = MyHousehold.ToString(C);
        await _fundsGate.WaitAsync();
        try
        {
            (bool ok, string rep) = await _admin!.SendAsync("MP_FUNDS " + hh);
            if (!ok || !int.TryParse(ParseFields(rep).GetValueOrDefault("funds"), out int now)) return;
            if (!_fundsSeen.TryGetValue(hh, out int before)) { _fundsSeen[hh] = now; return; }
            if (now == before) return;
            _fundsSeen[hh] = now;
            SendRelay(new JsonObject { ["t"] = "funds", ["hh"] = hh, ["delta"] = now - before });
            Log?.Invoke($"Dinheiro da família mudou ({now - before:+#;-#}): enviado aos outros jogos.");
        }
        finally { _fundsGate.Release(); }
    }

    async Task ApplyFundsAsync(string hh, int delta)
    {
        await _fundsGate.WaitAsync();
        try
        {
            (bool ok, string rep) = await _admin!.SendAsync($"MP_FUNDS_ADD {hh} {delta}");
            if (!ok) { Trace($"dinheiro: não achei a família {hh} neste jogo ({rep})"); return; }
            if (_fundsSeen.TryGetValue(hh, out int seen)) _fundsSeen[hh] = seen + delta; // not my own change: do not send it back
            Log?.Invoke($"Dinheiro de uma família mudou em outro jogo ({delta:+#;-#}): aplicado aqui.");
        }
        finally { _fundsGate.Release(); }
    }

    // ---------------------------------------------------------------- Build/buy online
    //
    // Every player has their own live, buy and build mode. When a player leaves build or buy mode with changes the
    // game exports the lot (walls, floors, objects, styles) and the other games import it: the game moves the Sims off the
    // lot and rebuilds it, which also gives every object a new id in each game, so the two lists of objects are paired by
    // type and position and the ids in "act" and "device" messages are translated.

    int _lotOps;                                   // lot exports/imports in progress
    bool _lotBusy => Volatile.Read(ref _lotOps) > 0;
    readonly SemaphoreSlim _lotGate = new(1, 1);   // one export or import at a time
    readonly Dictionary<string, int> _lotVersion = new();   // the version of each lot this game shows
    TaskCompletionSource<(bool Ok, int Ver)>? _lotAck;
    volatile bool _inBuildMode;
    int _lastBuildSessions = -1;
    (string Lot, string Name, MemoryStream? Data, string Objects, int Ver) _lotIn;
    readonly Dictionary<string, (string Lot, string Name, MemoryStream? Data, string Objects, int Ver)> _lotPending = new();
    readonly Dictionary<string, string> _toCanon = new(), _fromCanon = new();
    readonly Dictionary<string, List<(string Local, string Canon)>> _lotMaps = new();

    string LibraryDir => Path.Combine(Path.GetDirectoryName(_savesDir)!, "Library");

    string ToCanon(string id) { lock (_toCanon) return _toCanon.TryGetValue(id, out string? c) ? c : id; }
    string FromCanon(string id) { lock (_toCanon) return _fromCanon.TryGetValue(id, out string? l) ? l : id; }

    static Dictionary<string, string> ParseFields(string report)
    {
        var d = new Dictionary<string, string>();
        foreach (string kv in report.Split(';'))
        {
            int eq = kv.IndexOf('=');
            if (eq > 0) d[kv.Substring(0, eq)] = kv.Substring(eq + 1);
        }
        return d;
    }

    async Task SyncBuildAsync()
    {
        (bool ok, string rep) = await _admin!.SendAsync("MP_BUILD_STATE");
        if (!ok) return;
        Dictionary<string, string> f = ParseFields(rep);
        if (!f.TryGetValue("sessions", out string? sess) || !int.TryParse(sess, out int sessions)) return;
        _inBuildMode = f.GetValueOrDefault("building") == "1";
        if (_lastBuildSessions < 0) _lastBuildSessions = sessions;
        if (sessions != _lastBuildSessions)
        {
            _lastBuildSessions = sessions;
            bool changed = f.GetValueOrDefault("changed") == "1";
            ulong lot = ulong.TryParse(f.GetValueOrDefault("lot"), out ulong l) ? l : 0;
            if (changed && lot != 0)
            {
                lock (_lotPending) _lotPending.Remove(lot.ToString(C)); // my version is the newest: it replaces any older one
                await ExportAndSendLotAsync(lot);
            }
        }
        if (_inBuildMode) return;
        List<(string Lot, string Name, MemoryStream? Data, string Objects, int Ver)> waiting;
        lock (_lotPending) { waiting = _lotPending.Values.ToList(); _lotPending.Clear(); }
        foreach (var pkg in waiting) await ImportLotAsync(pkg);
    }

    async Task ExportAndSendLotAsync(ulong lot)
    {
        Interlocked.Increment(ref _lotOps);
        await _lotGate.WaitAsync();
        string path = "";
        try
        {
            Log?.Invoke("Você terminou de construir/comprar: exportando o lote para os outros jogos ...");
            (bool ok, string rep) = await _admin!.SendAsync($"MP_LOT_EXPORT {lot}", 90);
            string name = ok ? ParseFields(rep).GetValueOrDefault("name", "") : "";
            if (name.Length == 0 || name == "-") { Log?.Invoke("AVISO: o jogo não exportou o lote: " + rep); return; }
            path = Path.Combine(LibraryDir, name);
            for (int i = 0; i < 40 && !File.Exists(path); i++) await Task.Delay(250);
            await Task.Delay(500);
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { bytes = new byte[fs.Length]; fs.ReadExactly(bytes); }
            (bool okObjects, string objects) = await _admin.SendAsync($"MP_LOT_OBJECTS {lot}", 30);
            string lotKey = lot.ToString(C);
            int baseVersion; lock (_lotVersion) baseVersion = _lotVersion.GetValueOrDefault(lotKey);
            _lotAck = new TaskCompletionSource<(bool, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
            SendRelay(new JsonObject { ["t"] = "lotstart", ["lot"] = lotKey, ["name"] = name, ["size"] = bytes.Length, ["base"] = baseVersion, ["objects"] = okObjects ? objects : "" });
            Task done = await Task.WhenAny(_lotAck.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            if (done != _lotAck.Task) { Log?.Invoke("AVISO: a ponte não respondeu ao envio do lote."); return; }
            (bool accepted, int version) = _lotAck.Task.Result;
            if (!accepted)
            {
                Log?.Invoke("Outro jogador mudou a casa ao mesmo tempo e chegou primeiro: a sua mudança foi descartada e a casa dele será aplicada.");
                await _admin.SendAsync("NOTIFY " + AdminClient.Hex("Outro jogador mudou a casa ao mesmo tempo: a sua mudança foi descartada."));
                return;
            }
            lock (_lotVersion) _lotVersion[lotKey] = version;
            ClearLotMap(lotKey); // my ids are the canonical ones for this lot from now on
            for (int o = 0; o < bytes.Length; o += 192 * 1024)
                SendRelay(new JsonObject { ["t"] = "lotchunk", ["lot"] = lotKey, ["o"] = o, ["d"] = Convert.ToBase64String(bytes, o, Math.Min(192 * 1024, bytes.Length - o)) });
            SendRelay(new JsonObject { ["t"] = "lotend", ["lot"] = lotKey });
            Log?.Invoke($"Lote enviado (versão {version}, {bytes.Length / 1024} KB).");
        }
        catch (Exception e) { Log?.Invoke("AVISO: erro ao exportar o lote: " + e.Message); }
        finally
        {
            if (path.Length > 0) try { File.Delete(path); } catch { }
            _lotGate.Release();
            Interlocked.Decrement(ref _lotOps);
        }
    }

    async Task ImportLotAsync((string Lot, string Name, MemoryStream? Data, string Objects, int Ver) pkg)
    {
        Interlocked.Increment(ref _lotOps);
        await _lotGate.WaitAsync();
        string path = "";
        try
        {
            int have; lock (_lotVersion) have = _lotVersion.GetValueOrDefault(pkg.Lot);
            if (pkg.Ver != 0 && pkg.Ver <= have) { Log?.Invoke($"Lote já está na versão {have}: pacote {pkg.Ver} ignorado."); return; }
            Log?.Invoke("Outro jogador mudou a casa: importando o lote (o jogo congela uns segundos) ...");
            Directory.CreateDirectory(LibraryDir);
            path = Path.Combine(LibraryDir, pkg.Name);
            await File.WriteAllBytesAsync(path, pkg.Data!.ToArray());
            (bool ok, string rep) = await _admin!.SendAsync($"MP_LOT_IMPORT {pkg.Lot} {AdminClient.Hex(pkg.Name)}", 150);
            if (!ok) { Log?.Invoke("AVISO: o jogo não importou o lote: " + rep); return; }
            lock (_lotVersion) _lotVersion[pkg.Lot] = pkg.Ver;
            (bool okMine, string mine) = await _admin.SendAsync($"MP_LOT_OBJECTS {pkg.Lot}", 30);
            if (okMine) BuildLotMap(pkg.Lot, pkg.Objects, mine);
            Log?.Invoke("✔ Lote importado: " + rep);
        }
        catch (Exception e) { Log?.Invoke("AVISO: erro ao importar o lote: " + e.Message); }
        finally
        {
            if (path.Length > 0) try { File.Delete(path); } catch { }
            _lotGate.Release();
            Interlocked.Decrement(ref _lotOps);
        }
    }

    void ClearLotMap(string lot)
    {
        lock (_toCanon)
        {
            if (!_lotMaps.Remove(lot, out List<(string Local, string Canon)>? old)) return;
            foreach (var (local, canon) in old) { _toCanon.Remove(local); _fromCanon.Remove(canon); }
        }
    }

    // Pairs the builder's objects with this game's by type and position (to 0.01).
    void BuildLotMap(string lot, string theirs, string mine)
    {
        static string Key(string[] f) => $"{f[1]}|{f[2]}|{f[3]}|{f[4]}";
        var mineByKey = new Dictionary<string, Queue<string>>();
        foreach (string e in mine.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = e.Split(',');
            if (f.Length < 5) continue;
            if (!mineByKey.TryGetValue(Key(f), out Queue<string>? q)) mineByKey[Key(f)] = q = new Queue<string>();
            q.Enqueue(f[0]);
        }
        var pairs = new List<(string Local, string Canon)>();
        int theirCount = 0;
        foreach (string e in theirs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = e.Split(',');
            if (f.Length < 5) continue;
            theirCount++;
            if (mineByKey.TryGetValue(Key(f), out Queue<string>? q) && q.Count > 0) pairs.Add((q.Dequeue(), f[0]));
        }
        ClearLotMap(lot);
        lock (_toCanon)
        {
            foreach (var (local, canon) in pairs) { _toCanon[local] = canon; _fromCanon[canon] = local; }
            _lotMaps[lot] = pairs;
        }
        Log?.Invoke($"Mapa de objetos do lote: {pairs.Count} de {theirCount} objetos casados por tipo e posição.");
    }

    // ---------------------------------------------------------------- CAS online: outfits
    //
    // CAS (dresser "Plan Outfit", mirror "Change Appearance") runs only in the owner's game. When it closes, the
    // Sim's outfit keys change: this notices it (a look at the keys of my Sims every 3 s), asks the mod for that
    // category's outfits as recipes and sends them; the other games rebuild them (MP_OUTFIT_SET).

    readonly Dictionary<ulong, Dictionary<uint, string>> _outfitSigs = new();   // my Sims' outfit keys, per category
    readonly Dictionary<(ulong Desc, uint Cat), List<string>> _outfitInbox = new();
    DateTime _lastOutfitCheck = DateTime.MinValue;

    static bool IsCasInteraction(string type) =>
        type.Contains("+PlanOutfit") || type.Contains("+CreateAnOutfit") || type.Contains("+ChangeAppearance");

    // A recipe is ~100 KB of hex (the colour/pattern preset of each part): gzip + base64 for the bridge, and the mod
    // takes it back as hex in pieces that fit one of its 4080-byte frames.
    static string PackRecipe(string hex)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
            gz.Write(Convert.FromHexString(hex));
        return Convert.ToBase64String(ms.ToArray());
    }

    static string UnpackRecipe(string base64)
    {
        using var input = new MemoryStream(Convert.FromBase64String(base64));
        using var gz = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return Convert.ToHexString(output.ToArray());
    }

    const int OutfitPiece = 3000;

    readonly Dictionary<ulong, string> _wearSigs = new();                       // what my Sims wear now ("cat:index")
    readonly Dictionary<ulong, (uint Cat, int Index)> _wearInbox = new();       // outfits to put on the copies

    static string ParseWearing(string report)
    {
        foreach (string e in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (e.StartsWith("cur=")) return e.Substring(4);
        return "";
    }

    static Dictionary<uint, string> ParseOutfitSig(string report)
    {
        var d = new Dictionary<uint, string>();
        foreach (string e in report.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = e.IndexOf('=');
            if (eq > 0 && uint.TryParse(e.AsSpan(0, eq), out uint cat)) d[cat] = e.Substring(eq + 1);
        }
        return d;
    }

    async Task SyncOutfitsAsync()
    {
        // 1. outfits that arrived for the copies of other players' Sims
        List<((ulong Desc, uint Cat) Key, List<string> Recipes)> inbox;
        // Everyday (2) first: it is what draws the Sim and its portrait; each category takes seconds to stage.
        lock (_outfitInbox) inbox = _outfitInbox.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key.Cat == 2 ? 0 : 1).ToList();
        foreach (var item in inbox)
        {
            SimPos? local;
            lock (_local) _local.TryGetValue(item.Key.Desc, out local);
            if (local == null || !local.Present) continue; // not in this game's world yet: try again later
            bool ok = true; string report = "";
            if (item.Recipes.Count > 0)
            {
                await _admin!.SendAsync("MP_OUTFIT_STAGE clear");
                for (int i = 0; i < item.Recipes.Count && ok; i++)
                {
                    string hex = UnpackRecipe(item.Recipes[i]);
                    for (int o = 0; o < hex.Length && ok; o += OutfitPiece)
                        (ok, report) = await _admin!.SendAsync($"MP_OUTFIT_STAGE {i} {hex.Substring(o, Math.Min(OutfitPiece, hex.Length - o))}");
                }
            }
            if (ok) (ok, report) = await _admin!.SendAsync($"MP_OUTFIT_SET {local.LocalId} {item.Key.Cat} {(item.Recipes.Count == 0 ? "-" : "@" + item.Recipes.Count)}");
            lock (_outfitInbox)
                if (_outfitInbox.TryGetValue(item.Key, out List<string>? cur) && ReferenceEquals(cur, item.Recipes)) _outfitInbox.Remove(item.Key);
            Log?.Invoke(ok ? $"Roupa nova de um Sim de outro jogador aplicada ({item.Recipes.Count} peças de guarda-roupa)."
                           : $"AVISO: não consegui aplicar a roupa nova de um Sim: {report}");
            bool imported;
            lock (_importedNeedsOutfit) imported = _importedNeedsOutfit.Contains(item.Key.Desc);
            if (ok && imported)
            {
                (bool fOk, string fWhy) = await _admin!.SendAsync($"MP_SIMFIX {item.Key.Desc}");
                Trace($"novo Sim {item.Key.Desc}: roupa aplicada ({report}) → mostrar: {(fOk ? fWhy : "FALHOU " + fWhy)}");
            }
        }

        // 1b. what the owner wears now
        List<(ulong Desc, (uint Cat, int Index) Wear)> wears;
        lock (_wearInbox) wears = _wearInbox.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var w in wears)
        {
            bool outfitsPending;
            lock (_outfitInbox) outfitsPending = _outfitInbox.Keys.Any(k => k.Desc == w.Desc);
            if (outfitsPending) continue; // new outfits first
            SimPos? local;
            lock (_local) _local.TryGetValue(w.Desc, out local);
            if (local == null || !local.Present) continue;
            (bool ok, string report) = await _admin!.SendAsync($"MP_OUTFIT_WEAR {local.LocalId} {w.Wear.Cat} {w.Wear.Index}");
            lock (_wearInbox) if (_wearInbox.TryGetValue(w.Desc, out var cur) && cur == w.Wear) _wearInbox.Remove(w.Desc);
            if (!ok) Trace($"não consegui vestir a roupa {w.Wear.Cat}:{w.Wear.Index}: {report}");
        }

        // 2. my own Sims: did CAS change their outfits?
        if ((DateTime.UtcNow - _lastOutfitCheck).TotalSeconds < 3) return;
        _lastOutfitCheck = DateTime.UtcNow;
        List<(ulong Desc, ulong Id)> mine;
        lock (_local) lock (_family)
            mine = _mine.Where(d => _local.TryGetValue(d, out SimPos? p) && p.Present).Select(d => (d, _local[d].LocalId)).ToList();
        foreach ((ulong desc, ulong id) in mine)
        {
            (bool ok, string report) = await _admin!.SendAsync("MP_OUTFIT_SIG " + id);
            if (!ok) continue;
            string wearing = ParseWearing(report);
            if (wearing.Length > 0)
            {
                if (_wearSigs.TryGetValue(desc, out string? lastWear) && lastWear != wearing)
                {
                    string[] cw = wearing.Split(':');
                    if (cw.Length == 2 && uint.TryParse(cw[0], out uint wc) && int.TryParse(cw[1], out int wi))
                        SendRelay(new JsonObject { ["t"] = "wear", ["d"] = desc.ToString(C), ["cat"] = (int)wc, ["idx"] = wi });
                }
                _wearSigs[desc] = wearing;
            }
            Dictionary<uint, string> now = ParseOutfitSig(report);
            if (!_outfitSigs.TryGetValue(desc, out Dictionary<uint, string>? before)) { _outfitSigs[desc] = now; continue; } // first look = baseline
            foreach (uint cat in now.Keys.Union(before.Keys).ToList())
            {
                now.TryGetValue(cat, out string? a);
                before.TryGetValue(cat, out string? b);
                if (a == b) continue;
                (bool ok2, string got) = await _admin.SendAsync($"MP_OUTFIT_GET {id} {cat}");
                if (!ok2) continue;
                var arr = new JsonArray();
                foreach (string r in got.Split(';').Skip(1)) if (r != "-") arr.Add(PackRecipe(r));
                SendRelay(new JsonObject { ["t"] = "outfit", ["d"] = desc.ToString(C), ["cat"] = (int)cat, ["recipes"] = arr });
                Log?.Invoke($"Roupa de um dos seus Sims mudou (CAS): enviada aos outros jogos ({arr.Count} peças).");
            }
            _outfitSigs[desc] = now;
        }
    }

    TaskCompletionSource<(bool, string)>? _leaveWait;

    /// <summary>
    /// Rule of the online game: before leaving, the session is saved (so this player's family comes back where it
    /// was). Asks the bridge to save and waits for the end (up to 5 minutes). No family chosen yet: nothing to save.
    /// </summary>
    public async Task<(bool Ok, string Why)> SaveBeforeLeaveAsync()
    {
        if (_relay == null || !_relay.Connected) return (false, "a conexão com a ponte já caiu");
        if (MyHousehold == 0) return (true, "");
        _leaveWait = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        SendRelay(new JsonObject { ["t"] = "leavesave" });
        Task done = await Task.WhenAny(_leaveWait.Task, Task.Delay(TimeSpan.FromMinutes(5)));
        if (done != _leaveWait.Task) return (false, "o salvamento demorou mais de 5 minutos");
        return _leaveWait.Task.Result;
    }

    JsonObject? _lastClaim;                 // re-sent to a successor bridge after a failover

    void SendRelay(JsonObject msg)
    {
        if (msg["t"]?.GetValue<string>() == "claim") _lastClaim = (JsonObject)msg.DeepClone();
        try { lock (_relayWriter!) _relayWriter.WriteLine(msg.ToJsonString()); }
        catch { }
    }

    void Say(string text, bool ok) => Status?.Invoke(text, ok);

    public void Dispose()
    {
        _cts.Cancel();
        try { _relay?.Dispose(); } catch { }
        _agent?.Dispose();
        try { _promoted?.Dispose(); } catch { }
    }
}
