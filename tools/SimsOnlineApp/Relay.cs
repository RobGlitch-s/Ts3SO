using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SimsOnlineApp;

/// <summary>
/// The bridge-only server of the per-player-lot model (PLANO-ONLINE-TS3.md). It runs no game: it admits players,
/// remembers which families each one controls, owns the game speed and relays the players' messages.
///
/// Wire: one JSON object per line, field "t" is the type.
///   client → server: hello{name}, claim{household,family,sims[]}, status{sims[]}, go{d,x,y,z}, chat{text}
///   server → client: welcome{player,save,speed}, players{list[]}, speed{value}, claim/status/go/chat{from,...},
///                    leave{from}
/// </summary>
public sealed class RelayServer : IDisposable
{
    sealed class Peer
    {
        public int Id;
        public string Name = "";
        public TcpClient Tcp = null!;
        public StreamWriter Writer = null!;
        public JsonObject? Claim;   // the last claim message of this player (re-sent to late joiners)
        public string Ip = "";      // where the bridge sees this player from (the address a successor bridge is reached at)
        public bool IsHost;         // this player runs the bridge on this very machine
    }

    readonly TcpListener _listener;
    readonly Dictionary<int, Peer> _peers = new();
    readonly CancellationTokenSource _cts = new();
    int _nextId = 1;
    JsonArray? _families;   // the save's families, as the first player's game read them
    JsonArray _manifest;    // the session save's files (name, size, SHA-256), sent to every player
    readonly object _saveLock = new();

    public string Save { get; }
    public string SaveDir { get; }
    public string Speed { get; private set; } = "Normal";
    public event Action<string>? Log;
    public event Action? PlayersChanged;
    /// <summary>A session save finished (true) or failed (false), with the reason.</summary>
    public event Action<bool, string>? SaveFinished;

    public RelayServer(string ip, int port, string save)
    {
        Save = save;
        SaveDir = Path.Combine(Game.SavesDir, save);
        if (!Directory.Exists(SaveDir)) throw new InvalidOperationException($"O save {save} não está em {Game.SavesDir}.");
        _manifest = SaveFiles.Manifest(SaveDir);
        // The save's families, remembered from an earlier session with this save: players pick before loading.
        try
        {
            if (File.Exists(FamiliesCache)) _families = JsonNode.Parse(File.ReadAllText(FamiliesCache)) as JsonArray;
        }
        catch { _families = null; }
        _listener = new TcpListener(IPAddress.Parse(ip), port);
        _listener.Start();
        _ = AcceptLoopAsync();
        _ = AutoSaveLoopAsync();
    }

    // ---------------------------------------------------------------- automatic save
    //
    // Every 10 minutes of play the session is saved on its own, so a game that crashes or is closed from inside
    // the game loses at most those minutes. Any save (manual, before a player leaves) restarts the count.

    /// <summary>Automatic save on or off (the host's choice; can change while the bridge runs).</summary>
    public bool AutoSave { get; set; } = true;

    /// <summary>Time between automatic saves: 10 min unless the host picks another (SIMSONLINE_AUTOSAVE_SECONDS
    /// overrides it for tests).</summary>
    public TimeSpan AutoSaveEvery { get; set; } =
        int.TryParse(System.Environment.GetEnvironmentVariable("SIMSONLINE_AUTOSAVE_SECONDS"), out int s) && s > 0
            ? TimeSpan.FromSeconds(s) : TimeSpan.FromMinutes(10);

    DateTime _lastSave = DateTime.UtcNow;

    async Task AutoSaveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TimeSpan every = AutoSaveEvery;
            try { await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token); } catch { return; }
            bool playing;
            lock (_peers) playing = _peers.Values.Any(p => p.Claim != null);
            bool saving;
            lock (_leavers) saving = _saving;
            // Counts only time played with the automatic save on (turning it on starts a fresh count).
            if (!playing || saving || !AutoSave) { if (!playing || !AutoSave) _lastSave = DateTime.UtcNow; continue; }
            if (DateTime.UtcNow - _lastSave < every) continue;
            _lastSave = DateTime.UtcNow;
            Log?.Invoke($"Salvamento automático (a cada {every.TotalMinutes:0.#} min) ...");
            RequestSessionSave();
        }
    }

    string FamiliesCache
    {
        get
        {
            string dir = Path.Combine(AppPaths.DataDir, "familias");
            Directory.CreateDirectory(dir);
            string safe = string.Concat(Save.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            return Path.Combine(dir, safe + ".json");
        }
    }

    public bool FamiliesKnown { get { lock (_peers) return _families != null; } }

    public List<string> Describe()
    {
        lock (_peers)
        {
            return _peers.Values.OrderBy(p => p.Id).Select(p =>
                $"Jogador {p.Id}: {p.Name}" + (p.Claim?["family"] is JsonNode f ? $" — família {f}" : " — escolhendo a família")).ToList();
        }
    }

    // ---------------------------------------------------------------- the session clock
    //
    // The bridge owns the session time: a minute of the week that runs at the session speed (stopped when paused;
    // ×3, ×10, ×20 at speeds 2, 3 and 4, as Gameflow's time rates) from the first player's game clock on. Every 10 s
    // it is sent to every player, whose game is set to it when it is off by 2 minutes or more.

    /// <summary>Game minutes per real second at speed 1, measured on TS3 1.67 (two games on one PC): about 0.75.
    /// It varies a little with the PC; the 10 s check sets any game that drifts 3 minutes or more.</summary>
    public const double MinutesPerSecondNormal = 0.75;
    const int MinutesPerWeek = 7 * 24 * 60;
    double _clock = -1;                  // minute of the week; -1 = not started
    DateTime _clockAt = DateTime.UtcNow;
    readonly object _clockLock = new();

    static double Rate(string speed) => speed switch
    {
        "Pause" => 0, "Double" => 3, "Triple" => 10, "Skip" => 20, _ => 1,
    } * MinutesPerSecondNormal;

    void AdvanceClock()
    {
        DateTime now = DateTime.UtcNow;
        if (_clock >= 0) _clock = (_clock + (now - _clockAt).TotalSeconds * Rate(Speed)) % MinutesPerWeek;
        _clockAt = now;
    }

    void SeedClock(int minute, string from)
    {
        lock (_clockLock)
        {
            if (_clock >= 0) return;
            _clock = minute;
            _clockAt = DateTime.UtcNow;
        }
        Log?.Invoke($"Relógio da sessão começou em {ClockText} (hora do jogo de {from}); agora ele anda sozinho na ponte.");
        _ = Task.Run(ClockLoopAsync);
    }

    /// <summary>The session clock as "Seg 13:45", or "—" before the first player reports.</summary>
    public string ClockText
    {
        get
        {
            int m;
            lock (_clockLock) { AdvanceClock(); m = _clock < 0 ? -1 : (int)_clock; }
            if (m < 0) return "—";
            string[] days = { "Dom", "Seg", "Ter", "Qua", "Qui", "Sex", "Sáb" };
            return $"{days[m / 1440]} {m % 1440 / 60:00}:{m % 60:00}";
        }
    }

    async Task ClockLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            int m;
            lock (_clockLock) { AdvanceClock(); m = (int)Math.Round(_clock) % MinutesPerWeek; }
            Broadcast(new JsonObject { ["t"] = "clock", ["m"] = m, ["speed"] = Speed }, null);
            try { await Task.Delay(10000, _cts.Token); } catch { return; }
        }
    }

    public void SetSpeed(string speed)
    {
        lock (_clockLock) AdvanceClock(); // time so far at the old speed
        Speed = speed;
        Broadcast(new JsonObject { ["t"] = "speed", ["value"] = speed }, null);
        Log?.Invoke($"Velocidade do jogo: {speed}");
    }

    async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(tcp));
        }
    }

    async Task ServeAsync(TcpClient tcp)
    {
        tcp.NoDelay = true;
        var stream = tcp.GetStream();
        var reader = new StreamReader(stream, Encoding.UTF8);
        var peer = new Peer { Tcp = tcp, Writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true } };
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(_cts.Token);
                if (line == null) break;
                JsonObject? msg;
                try { msg = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                if (msg == null) continue;
                string type = msg["t"]?.GetValue<string>() ?? "";

                if (type == "hello" && peer.Id == 0)
                {
                    peer.Name = (msg["name"]?.GetValue<string>() ?? "").Trim();
                    if (peer.Name.Length == 0) peer.Name = "Jogador";
                    List<Peer> others;
                    try
                    {
                        IPAddress remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
                        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
                        peer.Ip = remote.ToString();
                        peer.IsHost = IPAddress.IsLoopback(remote) ||
                            System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(remote));
                    }
                    catch { }
                    int resume = msg["resume"]?.GetValue<int>() ?? 0;   // a player coming back to a successor bridge keeps its number
                    lock (_peers)
                    {
                        if (resume > 0 && !_peers.ContainsKey(resume)) { peer.Id = resume; _nextId = Math.Max(_nextId, resume + 1); }
                        else peer.Id = _nextId++;
                        others = _peers.Values.ToList();
                        _peers[peer.Id] = peer;
                    }
                    var welcome = new JsonObject { ["t"] = "welcome", ["player"] = peer.Id, ["save"] = Save, ["speed"] = Speed };
                    lock (_peers) welcome["leader"] = _peers.Keys.Min();
                    lock (_saveLock) welcome["manifest"] = _manifest.DeepClone();
                    lock (_peers) if (_families != null) welcome["families"] = _families.DeepClone();
                    Send(peer, welcome);
                    foreach (Peer o in others)
                        if (o.Claim != null) Send(peer, (JsonObject)o.Claim.DeepClone());
                    lock (_outfits) foreach (JsonObject o in _outfits.Values) Send(peer, (JsonObject)o.DeepClone());
                    lock (_lotPackages)
                        foreach (List<JsonObject> pkg in _lotPackages.Values)
                            if (pkg.Count > 0 && pkg[^1]["t"]?.GetValue<string>() == "lotend")
                                foreach (JsonObject m in pkg) Send(peer, (JsonObject)m.DeepClone());
                    Log?.Invoke($"{peer.Name} entrou (jogador {peer.Id}).");
                    BroadcastPlayers();
                    continue;
                }
                if (peer.Id == 0) continue; // nothing before hello

                switch (type)
                {
                    case "claim":
                        msg["from"] = peer.Id;
                        msg["name"] = peer.Name;
                        peer.Claim = (JsonObject)msg.DeepClone();
                        Log?.Invoke($"{peer.Name} assumiu a família {msg["family"]}.");
                        Broadcast(msg, peer);
                        BroadcastPlayers();
                        break;
                    case "families":
                        if (msg["list"] is JsonArray list && list.Count > 0)
                        {
                            bool first;
                            lock (_peers)
                            {
                                first = _families == null;
                                _families = (JsonArray)list.DeepClone(); // the latest read wins (cache stays fresh)
                            }
                            try { File.WriteAllText(FamiliesCache, list.ToJsonString()); } catch { }
                            if (first)
                            {
                                Log?.Invoke($"Famílias do save lidas pelo jogo de {peer.Name} (guardadas para as próximas sessões).");
                                Broadcast(new JsonObject { ["t"] = "families", ["list"] = list.DeepClone() }, peer);
                            }
                        }
                        break;
                    case "speedreq":
                        string wanted = msg["value"]?.GetValue<string>() ?? "";
                        if ((wanted == "Normal" || wanted == "Double" || wanted == "Triple" || wanted == "Skip") && wanted != Speed && Speed != "Pause")
                        {
                            Log?.Invoke($"{peer.Name} mudou a velocidade.");
                            SetSpeed(wanted);
                        }
                        break;
                    case "famstate":
                        msg["from"] = peer.Id;
                        msg["name"] = peer.Name;
                        lock (_famStates) _famStates[peer.Id] = msg;
                        break;
                    case "leavesave":
                        LeaveWithSave(peer);
                        break;
                    case "getsave":
                        await SendSaveAsync(peer);
                        break;
                    case "upstart":
                    case "upchunk":
                    case "upend":
                    case "upfail":
                        ReceiveUpload(peer, type, msg);
                        break;
                    case "clock":
                        // Players report their game's clock; the bridge's own clock starts from the first report and
                        // then runs on its own (the reports only show how far each game drifts).
                        int reported = msg["m"]?.GetValue<int>() ?? -1;
                        if (reported >= 0) SeedClock(reported, peer.Name);
                        break;
                    case "lotstart":
                    {
                        string lot = msg["lot"]!.GetValue<string>();
                        int baseVersion = msg["base"]?.GetValue<int>() ?? 0;
                        bool accepted; int version;
                        lock (_lotPackages)
                        {
                            int current = _lotVersions.GetValueOrDefault(lot);
                            accepted = baseVersion == current;
                            version = accepted ? current + 1 : current;
                            if (accepted)
                            {
                                _lotVersions[lot] = version;
                                msg["from"] = peer.Id;
                                msg["ver"] = version;
                                _lotPackages[lot] = new List<JsonObject> { (JsonObject)msg.DeepClone() };
                                _lotUploading[peer.Id] = lot;
                            }
                        }
                        if (accepted)
                        {
                            Send(peer, new JsonObject { ["t"] = "lotok", ["lot"] = lot, ["ver"] = version });
                            Log?.Invoke($"{peer.Name} enviou o lote (versão {version}, {msg["size"]} bytes).");
                            Broadcast(msg, peer);
                        }
                        else
                        {
                            Log?.Invoke($"{peer.Name} mudou o lote ao mesmo tempo que outro jogador: a mudança dele foi descartada (versão atual {version}).");
                            Send(peer, new JsonObject { ["t"] = "lotreject", ["lot"] = lot, ["ver"] = version });
                            SendPackageOrWait(peer, lot);
                        }
                        break;
                    }
                    case "lotchunk":
                    case "lotend":
                    {
                        string lot = msg["lot"]!.GetValue<string>();
                        bool mine;
                        lock (_lotPackages) mine = _lotUploading.TryGetValue(peer.Id, out string? up) && up == lot;
                        if (!mine) break; // a rejected upload: nothing to forward
                        msg["from"] = peer.Id;
                        List<Peer>? waiting = null;
                        lock (_lotPackages)
                        {
                            if (_lotPackages.TryGetValue(lot, out List<JsonObject>? pkg)) pkg.Add((JsonObject)msg.DeepClone());
                            if (type == "lotend")
                            {
                                _lotUploading.Remove(peer.Id);
                                if (_lotWaiting.Remove(lot, out List<Peer>? w)) waiting = w;
                            }
                        }
                        Broadcast(msg, peer);
                        if (waiting != null) foreach (Peer w in waiting) SendPackageOrWait(w, lot);
                        break;
                    }
                    case "funds":
                        // A family's funds changed in a player's game: the others apply the same difference.
                        msg["from"] = peer.Id;
                        Broadcast(msg, peer);
                        break;
                    case "wear":
                        // The outfit a Sim is wearing now (kept for late joiners like the outfits).
                        msg["from"] = peer.Id;
                        lock (_outfits) _outfits[$"wear:{msg["d"]}"] = (JsonObject)msg.DeepClone();
                        Broadcast(msg, peer);
                        break;
                    case "outfit":
                        // CAS online: a player's new outfits for one Sim. Kept for players who join later (until the next
                        // session save, which already holds them).
                        msg["from"] = peer.Id;
                        lock (_outfits) _outfits[$"{msg["d"]}:{msg["cat"]}"] = (JsonObject)msg.DeepClone();
                        Broadcast(msg, peer);
                        break;
                    case "status":
                    case "go":
                    case "act":
                    case "device":
                    case "rel":
                    case "preg":
                    case "baby":
                    case "babyname":
                    case "life":
                    case "tp":
                    case "recon":
                    case "reconreq":
                    case "inv":
                    case "svc":
                    case "needs":
                    case "skills":
                    case "weather":
                    case "drag":
                    case "fire":
                    case "fireout":
                    case "chat":
                        msg["from"] = peer.Id;
                        Broadcast(msg, peer);
                        break;
                }
            }
        }
        catch { }
        finally
        {
            bool known;
            lock (_peers) known = peer.Id != 0 && _peers.Remove(peer.Id);
            try { tcp.Dispose(); } catch { }
            if (known)
            {
                Log?.Invoke($"{peer.Name} saiu (jogador {peer.Id}).");
                Broadcast(new JsonObject { ["t"] = "leave", ["from"] = peer.Id }, null);
                BroadcastPlayers();
            }
        }
    }

    // ---------------------------------------------------------------- the session save

    /// <summary>Sends the session save's files to a player who does not have them (chunks of base64 on its line).</summary>
    async Task SendSaveAsync(Peer peer)
    {
        Log?.Invoke($"Enviando o save para {peer.Name} ...");
        JsonArray manifest;
        lock (_saveLock) manifest = (JsonArray)_manifest.DeepClone();
        byte[] buffer = new byte[SaveFiles.ChunkBytes];
        foreach (JsonNode? f in manifest)
        {
            string name = f!["n"]!.GetValue<string>();
            using FileStream s = new(Path.Combine(SaveDir, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long offset = 0;
            do
            {
                int read = await s.ReadAsync(buffer);
                Send(peer, new JsonObject
                {
                    ["t"] = "savechunk", ["n"] = name, ["o"] = offset, ["d"] = Convert.ToBase64String(buffer, 0, read),
                });
                offset += read;
            } while (offset < s.Length);
        }
        Send(peer, new JsonObject { ["t"] = "saveend" });
        Log?.Invoke($"Save enviado para {peer.Name}.");
    }

    // The reference game's save, coming back after "Salvar a sessão".
    string? _uploadStaging;
    JsonArray? _uploadManifest;
    bool _uploadSkip;

    // Family states collected for a session save: player id → its "famstate" message.
    readonly Dictionary<int, JsonObject> _famStates = new();

    /// <summary>
    /// Session save: every other player's game reports its family's state (needs, moods, job, funds, skills); the
    /// reference player's game (lowest number with a family) applies them to its copies of those Sims, saves and
    /// sends the save back.
    /// </summary>
    public bool RequestSessionSave()
    {
        lock (_leavers) { if (_saving) return true; _saving = true; } // one save at a time; a second request waits for it
        Peer? reference;
        List<Peer> others;
        lock (_peers)
        {
            reference = _peers.Values.OrderBy(p => p.Id).FirstOrDefault(p => p.Claim != null);
            others = _peers.Values.Where(p => p.Claim != null && p != reference).ToList();
        }
        if (reference == null)
        {
            FinishSave(false, "nenhum jogador está jogando com uma família.");
            return false;
        }
        _ = Task.Run(async () =>
        {
            lock (_famStates) _famStates.Clear();
            foreach (Peer p in others) Send(p, new JsonObject { ["t"] = "statereq" });
            if (others.Count > 0) Log?.Invoke($"Pedindo o estado das famílias de {string.Join(", ", others.Select(o => o.Name))} ...");
            for (int i = 0; i < 40; i++) // up to 20 s
            {
                lock (_famStates) if (others.All(o => _famStates.ContainsKey(o.Id))) break;
                await Task.Delay(500);
            }
            var states = new JsonArray();
            lock (_famStates)
            {
                foreach (Peer p in others)
                {
                    if (_famStates.TryGetValue(p.Id, out JsonObject? st)) states.Add(st.DeepClone());
                    else Log?.Invoke($"AVISO: {p.Name} não mandou o estado da família; ela fica como está no jogo de referência.");
                }
            }
            Log?.Invoke($"Pedindo ao jogo de {reference.Name} para salvar a sessão ...");
            Send(reference, new JsonObject { ["t"] = "dosave", ["states"] = states });
        });
        return true;
    }

    // Players who asked to leave: they get "leaveok" when the session save they started (or joined) ends.
    // Build/buy online: the last lot package of each lot (kept for players who join later,
    // until the next session save, which already holds it).
    readonly Dictionary<string, List<JsonObject>> _lotPackages = new();
    // Conflicts: every lot has a version. A player's package is accepted only if it was made on top of the current version;
    // otherwise another player got there first (both edited at the same time): theirs is discarded and the winner's package
    // is sent to them instead. A package is only forwarded while its upload was accepted.
    readonly Dictionary<string, int> _lotVersions = new();
    readonly Dictionary<int, string> _lotUploading = new();       // peer id -> lot whose upload was accepted
    readonly Dictionary<string, List<Peer>> _lotWaiting = new();  // rejected peers waiting for the winner's package
    readonly Dictionary<string, JsonObject> _outfits = new();   // CAS online: last "outfit" message per Sim and category
    readonly List<Peer> _leavers = new();
    bool _saving;

    /// <summary>The end of a session save: tells the host's window and every player waiting to leave.</summary>
    void FinishSave(bool ok, string why)
    {
        List<Peer> leavers;
        lock (_leavers) { _saving = false; leavers = _leavers.ToList(); _leavers.Clear(); }
        if (ok) _lastSave = DateTime.UtcNow; // the next automatic save counts from this one
        if (ok) lock (_outfits) _outfits.Clear();    // the saved session already holds every outfit change
        if (ok) lock (_lotPackages) _lotPackages.Clear(); // ... and every lot built so far
        foreach (Peer p in leavers) Send(p, new JsonObject { ["t"] = "leaveok", ["ok"] = ok, ["why"] = why });
        SaveFinished?.Invoke(ok, why);
    }

    /// <summary>A player wants to leave: the session is saved first (rule of the online game), then they may go.</summary>
    void LeaveWithSave(Peer peer)
    {
        if (peer.Claim == null) { Send(peer, new JsonObject { ["t"] = "leaveok", ["ok"] = true, ["why"] = "" }); return; }
        Log?.Invoke($"{peer.Name} quer sair: salvando a sessão antes ...");
        lock (_leavers) _leavers.Add(peer);
        RequestSessionSave();
    }

    void ReceiveUpload(Peer peer, string type, JsonObject msg)
    {
        try
        {
            switch (type)
            {
                case "upfail":
                    FinishSave(false, msg["why"]?.GetValue<string>() ?? "o jogo não salvou");
                    return;
                case "upstart":
                    _uploadManifest = msg["manifest"] as JsonArray;
                    // The reference game is on this PC and saved straight into this very folder: nothing to copy.
                    _uploadSkip = msg["dir"]?.GetValue<string>() is string dir && SaveFiles.SameFolder(dir, SaveDir);
                    _uploadStaging = SaveDir + ".recebendo";
                    if (Directory.Exists(_uploadStaging)) Directory.Delete(_uploadStaging, true);
                    if (!_uploadSkip) Directory.CreateDirectory(_uploadStaging);
                    return;
                case "upchunk":
                    if (_uploadSkip || _uploadStaging == null) return;
                    string name = Path.GetFileName(msg["n"]!.GetValue<string>());
                    using (var fs = new FileStream(Path.Combine(_uploadStaging, name), FileMode.OpenOrCreate, FileAccess.Write))
                    {
                        fs.Position = msg["o"]!.GetValue<long>();
                        byte[] data = Convert.FromBase64String(msg["d"]!.GetValue<string>());
                        fs.Write(data);
                    }
                    return;
                case "upend":
                    if (!_uploadSkip)
                    {
                        if (_uploadStaging == null || _uploadManifest == null || !SaveFiles.Matches(_uploadStaging, _uploadManifest))
                            throw new InvalidOperationException("o save recebido não confere com a lista de arquivos");
                        SaveFiles.Replace(_uploadStaging, SaveDir);
                    }
                    lock (_saveLock) _manifest = SaveFiles.Manifest(SaveDir);
                    Log?.Invoke($"✔ Sessão salva pelo jogo de {peer.Name}" + (_uploadSkip ? " (mesmo PC)." : $" e guardada em {SaveDir} (anterior em .anterior)."));
                    FinishSave(true, "");
                    return;
            }
        }
        catch (Exception e)
        {
            Log?.Invoke("ERRO ao receber o save: " + e.Message);
            FinishSave(false, e.Message);
        }
    }

    // The winner's package to a player whose own was rejected: now if it is complete, else when its upload ends.
    void SendPackageOrWait(Peer peer, string lot)
    {
        List<JsonObject>? copy = null;
        lock (_lotPackages)
        {
            if (_lotPackages.TryGetValue(lot, out List<JsonObject>? pkg) && pkg.Count > 0 && pkg[^1]["t"]?.GetValue<string>() == "lotend")
                copy = pkg.Select(m => (JsonObject)m.DeepClone()).ToList();
            else
            {
                if (!_lotWaiting.TryGetValue(lot, out List<Peer>? w)) _lotWaiting[lot] = w = new List<Peer>();
                if (!w.Contains(peer)) w.Add(peer);
            }
        }
        if (copy != null) foreach (JsonObject m in copy) Send(peer, m);
    }

    void BroadcastPlayers()
    {
        var list = new JsonArray();
        foreach (string s in Describe()) list.Add(s);
        int leader;
        lock (_peers) leader = _peers.Count == 0 ? 0 : _peers.Keys.Min();
        var peerList = new JsonArray();
        int host = 0;
        lock (_peers)
            foreach (Peer p in _peers.Values)
            {
                peerList.Add(new JsonObject { ["id"] = p.Id, ["ip"] = p.Ip });
                if (p.IsHost && (host == 0 || p.Id < host)) host = p.Id;
            }
        Broadcast(new JsonObject { ["t"] = "players", ["list"] = list, ["leader"] = leader, ["host"] = host, ["peers"] = peerList }, null);
        PlayersChanged?.Invoke();
    }

    void Broadcast(JsonObject msg, Peer? except)
    {
        List<Peer> targets;
        lock (_peers) targets = _peers.Values.Where(p => p != except).ToList();
        string text = msg.ToJsonString();
        foreach (Peer p in targets) SendRaw(p, text);
    }

    static void Send(Peer p, JsonObject msg) => SendRaw(p, msg.ToJsonString());

    static void SendRaw(Peer p, string text)
    {
        try { lock (p.Writer) p.Writer.WriteLine(text); }
        catch { try { p.Tcp.Dispose(); } catch { } }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        lock (_peers)
        {
            foreach (Peer p in _peers.Values) try { p.Tcp.Dispose(); } catch { }
            _peers.Clear();
        }
    }
}
