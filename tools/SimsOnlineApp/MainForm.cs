using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SimsOnlineApp;

/// <summary>
/// Sims3Online, per-player-lot model (PLANO-ONLINE-TS3.md):
///  - "Hospedar (ponte)": a bridge-only server, no game. Picks the session save, admits players, owns the speed.
///  - "Jogar (conectar)": every player, the host included, opens their own game and joins the bridge.
/// </summary>
public sealed class MainForm : Form
{
    readonly Settings _settings = Settings.Load();

    // Game / mod
    readonly Label _gameLabel = new() { AutoSize = true };
    readonly Label _modLabel = new() { AutoSize = true };
    readonly Button _browseGame = new() { Text = "Procurar jogo...", AutoSize = true };
    readonly Button _modOn = new() { Text = "Ativar mod", AutoSize = true };
    readonly Button _modOff = new() { Text = "Desativar mod (jogar normal)", AutoSize = true };

    // Bridge (host)
    readonly ComboBox _save = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly CheckBox _useCopy = new() { Text = "Usar uma cópia (não mexe no save original)", AutoSize = true };
    readonly ComboBox _ip = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Width = 80 };
    readonly Button _relayStart = new() { Text = "▶ Ligar a ponte", AutoSize = true };
    readonly Button _relayStop = new() { Text = "■ Desligar", AutoSize = true, Enabled = false };
    readonly Button _firewall = new() { Text = "Liberar firewall", AutoSize = true };
    readonly Button _copyAddress = new() { Text = "Copiar endereço", AutoSize = true };
    readonly Button _speed1 = new() { Text = "Velocidade 1", AutoSize = true, Enabled = false };
    readonly Button _speed2 = new() { Text = "Velocidade 2", AutoSize = true, Enabled = false };
    readonly Button _speed3 = new() { Text = "Velocidade 3", AutoSize = true, Enabled = false };
    readonly Button _speed4 = new() { Text = "Velocidade 4", AutoSize = true, Enabled = false };
    readonly Button _pause = new() { Text = "⏸ Pausar", AutoSize = true, Enabled = false };
    readonly Button _saveSession = new() { Text = "💾 Salvar a sessão", AutoSize = true, Enabled = false };
    readonly CheckBox _autoSave = new() { Text = "Salvar automaticamente a cada", AutoSize = true, Margin = new Padding(3, 6, 0, 3) };
    readonly NumericUpDown _autoSaveMinutes = new() { Minimum = 1, Maximum = 120, Width = 55 };
    TaskCompletionSource<bool>? _saveWait;
    readonly System.Windows.Forms.Timer _clockTimer = new() { Interval = 1000 };
    readonly Label _relayStatus = new() { AutoSize = true, Font = new Font(SystemFonts.DefaultFont.FontFamily, 11, FontStyle.Bold) };
    readonly ListBox _relayPlayers = new() { Dock = DockStyle.Fill };
    readonly TextBox _relayLog = NewLog();

    // Player (join)
    readonly TextBox _server = new() { Width = 200 };
    readonly TextBox _playerName = new() { Width = 140 };
    readonly CheckBox _samePc = new() { Text = "Segundo jogo neste PC (caixa do Sandboxie, para testar sozinho)", AutoSize = true };
    readonly Button _join = new() { Text = "▶ Entrar", AutoSize = true };
    readonly Button _leave = new() { Text = "■ Sair", AutoSize = true, Enabled = false };
    readonly ListBox _sims = new() { Dock = DockStyle.Fill };
    readonly Button _claim = new() { Text = "Assumir família do Sim escolhido", AutoSize = true, Enabled = false };
    readonly Label _joinStatus = new() { AutoSize = true, Font = new Font(SystemFonts.DefaultFont.FontFamily, 11, FontStyle.Bold) };
    readonly Label _joinPlayers = new() { AutoSize = true };
    readonly TextBox _joinLog = NewLog();

    RelayServer? _relay;
    PlayerLink? _player;

    public MainForm()
    {
        Text = "Sims3Online";
        Width = 800;
        Height = 760;
        MinimumSize = new Size(700, 620);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(8) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(BuildGameBox(), 0, 0);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildJoinTab());
        tabs.TabPages.Add(BuildRelayTab());
        root.Controls.Add(tabs, 0, 1);
        Controls.Add(root);

        FormClosing += OnClosing;
        Load += (_, _) => Init();
    }

    static TextBox NewLog() => new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        Font = new Font("Consolas", 8.5f), BackColor = SystemColors.Window,
    };

    static Label Lbl(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 0, 0) };

    // ---------- layout ----------

    Control BuildGameBox()
    {
        var box = new GroupBox { Text = "The Sims 3", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var flow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        flow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        flow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        flow.Controls.Add(_gameLabel, 0, 0);
        flow.Controls.Add(_browseGame, 1, 0);
        var modButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        modButtons.Controls.AddRange(new Control[] { _modOn, _modOff });
        flow.Controls.Add(_modLabel, 0, 1);
        flow.Controls.Add(modButtons, 1, 1);
        box.Controls.Add(flow);
        _browseGame.Click += (_, _) => BrowseGame();
        _modOn.Click += (_, _) => RunModAction(true);
        _modOff.Click += (_, _) => RunModAction(false);
        return box;
    }

    TabPage BuildJoinTab()
    {
        var page = new TabPage("Jogar (conectar)") { Padding = new Padding(8) };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8 };
        var row1 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row1.Controls.AddRange(new Control[] { Lbl("Ponte (IP:porta):"), _server, Lbl("Seu nome:"), _playerName });
        var row2 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row2.Controls.AddRange(new Control[] { _samePc });
        var row3 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row3.Controls.AddRange(new Control[] { _join, _leave });
        var row5 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        row5.Controls.Add(_claim);
        grid.Controls.Add(row1);
        grid.Controls.Add(row2);
        grid.Controls.Add(row3);
        grid.Controls.Add(_joinStatus);
        grid.Controls.Add(Lbl("Sims do mundo, por família (escolha um e assuma a família dele):"));
        grid.Controls.Add(_sims);
        grid.Controls.Add(row5);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bottom.Controls.Add(_joinPlayers);
        bottom.Controls.Add(_joinLog);
        grid.Controls.Add(bottom);
        for (int i = 0; i < 5; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.Controls.Add(grid);

        _join.Click += async (_, _) => await StartPlayerAsync();
        _leave.Click += async (_, _) => { if (await SaveBeforeLeaveAsync()) StopPlayer(askGame: true); };
        _claim.Click += async (_, _) => await ClaimAsync();
        _samePc.CheckedChanged += (_, _) =>
        {
            if (_samePc.Checked && _server.Text.Trim().Length == 0) _server.Text = RelayEndpoint;
        };
        return page;
    }

    TabPage BuildRelayTab()
    {
        var page = new TabPage("Hospedar (ponte)") { Padding = new Padding(8) };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 10 };
        var row1 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row1.Controls.AddRange(new Control[] { Lbl("Save da sessão:"), _save, _useCopy });
        var row2 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row2.Controls.AddRange(new Control[] { Lbl("Endereço:"), _ip, Lbl("Porta:"), _port });
        var row3 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row3.Controls.AddRange(new Control[] { _relayStart, _saveSession, _relayStop, _firewall, _copyAddress });
        var row4 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row4.Controls.AddRange(new Control[] { Lbl("Tempo do jogo (para todos):"), _pause, _speed1, _speed2, _speed3, _speed4 });
        var row5 = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
        row5.Controls.AddRange(new Control[] { _autoSave, _autoSaveMinutes, Lbl("minutos de jogo") });
        grid.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(740, 0),
            Text = "A ponte não abre o jogo: ela só liga os jogadores. Para jogar também, depois de ligar a ponte use a aba \"Jogar\" com o mesmo endereço.",
        });
        grid.Controls.Add(row1);
        grid.Controls.Add(row2);
        grid.Controls.Add(row3);
        grid.Controls.Add(row4);
        grid.Controls.Add(row5);
        grid.Controls.Add(_relayStatus);
        grid.Controls.Add(Lbl("Jogadores conectados:"));
        grid.Controls.Add(_relayPlayers);
        grid.Controls.Add(_relayLog);
        for (int i = 0; i < 8; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.Controls.Add(grid);

        _relayStart.Click += (_, _) => StartRelay();
        _relayStop.Click += async (_, _) => await StopRelayAsync();
        _saveSession.Click += async (_, _) => await SaveSessionAsync();
        _firewall.Click += (_, _) => AllowFirewall();
        _copyAddress.Click += (_, _) => { Clipboard.SetText(RelayEndpoint); RelayLog("Endereço copiado: " + RelayEndpoint); };
        _speed1.Click += (_, _) => _relay?.SetSpeed("Normal");
        _speed2.Click += (_, _) => _relay?.SetSpeed("Double");
        _speed3.Click += (_, _) => _relay?.SetSpeed("Triple");
        _speed4.Click += (_, _) => _relay?.SetSpeed("Skip");
        _pause.Click += (_, _) => _relay?.SetSpeed("Pause");
        _autoSave.CheckedChanged += (_, _) => ApplyAutoSave(true);
        _autoSaveMinutes.ValueChanged += (_, _) => ApplyAutoSave(true);
        return page;
    }

    // ---------- startup ----------

    void Init()
    {
        if (!Game.IsGameDir(_settings.GameDir)) _settings.GameDir = Game.FindGame();
        RefreshGame();

        foreach (string save in Game.ListSaves()) _save.Items.Add(save);
        if (_settings.HostSave != null && _save.Items.Contains(_settings.HostSave)) _save.SelectedItem = _settings.HostSave;
        else if (_save.Items.Count > 0) _save.SelectedIndex = 0;
        _useCopy.Checked = _settings.HostUseCopy;

        foreach (IpChoice choice in IpChoice.List()) _ip.Items.Add(choice);
        IpChoice? remembered = _ip.Items.Cast<IpChoice>().FirstOrDefault(c => c.Ip == _settings.HostIp);
        _ip.SelectedItem = remembered ?? _ip.Items.Cast<IpChoice>().FirstOrDefault();
        _port.Value = Math.Clamp(_settings.HostPort, 1024, 65535);
        bool autoOn = _settings.HostAutoSave;
        int autoMinutes = Math.Clamp(_settings.HostAutoSaveMinutes, 1, 120);
        _autoLoading = true;
        _autoSaveMinutes.Value = autoMinutes;
        _autoSave.Checked = autoOn;
        _autoLoading = false;
        _autoSaveMinutes.Enabled = _autoSave.Checked;

        _server.Text = _settings.JoinServer ?? "";
        _playerName.Text = string.IsNullOrWhiteSpace(_settings.PlayerName) ? Environment.UserName : _settings.PlayerName;

        _relayStatus.Text = "Ponte desligada.";
        _joinStatus.Text = "Digite o endereço da ponte e clique em Entrar.";
        RelayLog("Antes de chamar o amigo, clique em \"Liberar firewall\" uma vez.");
    }

    void RefreshGame()
    {
        if (Game.IsGameDir(_settings.GameDir))
        {
            bool ok = Game.IsSupportedVersion(_settings.GameDir!);
            _gameLabel.Text = $"Jogo: {_settings.GameDir}" + (ok ? "   ✔ versão 1.67 (Steam)" : "   ⚠ versão diferente da 1.67 Steam: pode não funcionar");
            _gameLabel.ForeColor = ok ? Color.DarkGreen : Color.DarkOrange;
        }
        else
        {
            _gameLabel.Text = "Jogo não encontrado: clique em \"Procurar jogo...\" e escolha a pasta do The Sims 3.";
            _gameLabel.ForeColor = Color.Firebrick;
        }
        bool mod = Game.ModInstalled;
        _modLabel.Text = mod ? "Mod SimsOnline: ATIVO" : "Mod SimsOnline: desativado (ativado sozinho ao entrar)";
        _modLabel.ForeColor = mod ? Color.DarkGreen : Color.DimGray;
    }

    void BrowseGame()
    {
        using var dialog = new FolderBrowserDialog { Description = "Escolha a pasta do The Sims 3 (a que tem Game\\Bin\\TS3W.exe)" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string dir = dialog.SelectedPath;
        for (int i = 0; i < 3 && !Game.IsGameDir(dir); i++) dir = Path.GetDirectoryName(dir) ?? dir;
        if (!Game.IsGameDir(dir))
        {
            MessageBox.Show(this, "Não achei Game\\Bin\\TS3W.exe nessa pasta.", "Sims3Online", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _settings.GameDir = dir;
        _settings.Save();
        RefreshGame();
    }

    void RunModAction(bool install)
    {
        if (Game.IsRunning)
        {
            MessageBox.Show(this, "Feche o The Sims 3 antes de ativar ou desativar o mod.", "Sims3Online", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            if (install) foreach (string line in Game.InstallMod()) JoinLog(line);
            else { Game.RemoveMod(); JoinLog("Mod removido de Mods\\Packages. O jogo normal volta ao que era."); }
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, "Sims3Online", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        RefreshGame();
    }

    // ---------- bridge (host) ----------

    string RelayEndpoint => $"{(_ip.SelectedItem as IpChoice)?.Ip ?? "127.0.0.1"}:{_port.Value}";

    void StartRelay()
    {
        if (_save.SelectedItem is not string save)
        {
            MessageBox.Show(this, "Nenhum save encontrado em Documentos\\Electronic Arts\\The Sims 3\\Saves.", "Sims3Online");
            return;
        }
        try
        {
            if (_useCopy.Checked)
            {
                string copy = Game.EnsureCopy(save);
                if (copy != save) RelayLog($"Sessão no save {copy} (o save {save} fica intacto).");
                save = copy;
            }
            _relay = new RelayServer((_ip.SelectedItem as IpChoice)?.Ip ?? "127.0.0.1", (int)_port.Value, save);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, "A ponte não ligou: " + e.Message, "Sims3Online", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _settings.HostSave = _save.SelectedItem as string;
        _settings.HostUseCopy = _useCopy.Checked;
        _settings.HostIp = (_ip.SelectedItem as IpChoice)?.Ip;
        _settings.HostPort = (int)_port.Value;
        _settings.Save();

        ApplyAutoSave(false);
        _relay.Log += t => BeginInvoke(() => RelayLog(t));
        _relay.PlayersChanged += () => BeginInvoke(RefreshRelayPlayers);
        _relay.SaveFinished += (ok, why) => BeginInvoke(() =>
        {
            RelayLog(ok ? "✔ Sessão salva." : "A sessão NÃO foi salva: " + why);
            _saveWait?.TrySetResult(ok);
        });
        _relayStart.Enabled = false;
        _relayStop.Enabled = _speed1.Enabled = _speed2.Enabled = _speed3.Enabled = _speed4.Enabled = _pause.Enabled = _saveSession.Enabled = true;
        RelayLog($"Os jogadores recebem o save {save} da ponte ao entrar (quem já tem igual não baixa de novo).");
        _relayStatus.ForeColor = Color.DarkGreen;
        _relayStatus.Text = $"✔ Ponte ligada em {RelayEndpoint} — save {save}";
        string statusBase = _relayStatus.Text;
        _clockTimer.Tick += (_, _) =>
        {
            if (_relay == null) return;
            string speed = _relay.Speed switch { "Pause" => "pausado", "Double" => "velocidade 2", "Triple" => "velocidade 3", "Skip" => "velocidade 4", _ => "velocidade 1" };
            _relayStatus.Text = $"{statusBase}" + Environment.NewLine + $"🕐 Relógio da sessão: {_relay.ClockText} ({speed})";
        };
        _clockTimer.Start();
        RelayLog($"Ponte ligada. Os jogadores entram pela aba \"Jogar\" com o endereço {RelayEndpoint}.");
        RelayLog(_relay.FamiliesKnown
            ? "A lista de famílias deste save já é conhecida: os jogadores escolhem a família antes de o jogo carregar."
            : "Save novo: a lista de famílias aparece quando o primeiro jogador carregar o jogo (e fica guardada para as próximas vezes).");
        if (_server.Text.Trim().Length == 0) _server.Text = RelayEndpoint;
    }

    /// <summary>The reference player's game saves the session and sends the save back to the bridge (waits up to 5 min).</summary>
    async Task<bool> SaveSessionAsync()
    {
        if (_relay == null) return false;
        _saveSession.Enabled = false;
        _saveWait = new TaskCompletionSource<bool>();
        try
        {
            if (!_relay.RequestSessionSave()) return false;
            Task finished = await Task.WhenAny(_saveWait.Task, Task.Delay(TimeSpan.FromMinutes(5)));
            if (finished != _saveWait.Task) { RelayLog("A sessão NÃO foi salva: o jogo demorou demais para responder."); return false; }
            return _saveWait.Task.Result;
        }
        finally { _saveSession.Enabled = _relay != null; }
    }

    /// <summary>The host's automatic-save choice: remembered, and passed to the running bridge right away.</summary>
    bool _autoLoading;

    void ApplyAutoSave(bool changed)
    {
        if (_autoLoading) return;
        _autoSaveMinutes.Enabled = _autoSave.Checked;
        if (changed)
        {
            _settings.HostAutoSave = _autoSave.Checked;
            _settings.HostAutoSaveMinutes = (int)_autoSaveMinutes.Value;
            _settings.Save();
        }
        if (_relay == null) return;
        _relay.AutoSave = _autoSave.Checked;
        _relay.AutoSaveEvery = TimeSpan.FromMinutes((int)_autoSaveMinutes.Value);
        if (changed)
            RelayLog(_autoSave.Checked ? $"Salvamento automático: a cada {(int)_autoSaveMinutes.Value} min de jogo." : "Salvamento automático desligado.");
    }

    async Task StopRelayAsync()
    {
        if (_relay != null && _relay.Describe().Count > 0)
        {
            // Rule of the online game: the session is always saved before the bridge goes down.
            if (MessageBox.Show(this, "Desligar a ponte? A sessão será salva antes (o save fica guardado para a próxima sessão).",
                    "Sims3Online", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            if (!await SaveSessionAsync() &&
                MessageBox.Show(this, "A sessão não foi salva. Desligar mesmo assim?", "Sims3Online", MessageBoxButtons.YesNo) != DialogResult.Yes)
                return;
        }
        StopRelay();
    }

    void StopRelay()
    {
        _relay?.Dispose();
        _relay = null;
        _relayStart.Enabled = true;
        _relayStop.Enabled = _speed1.Enabled = _speed2.Enabled = _speed3.Enabled = _speed4.Enabled = _pause.Enabled = _saveSession.Enabled = false;
        _relayStatus.ForeColor = Color.DimGray;
        _relayStatus.Text = "Ponte desligada.";
        _relayPlayers.Items.Clear();
        RelayLog("Ponte desligada.");
    }

    void RefreshRelayPlayers()
    {
        _relayPlayers.Items.Clear();
        if (_relay == null) return;
        foreach (string p in _relay.Describe()) _relayPlayers.Items.Add(p);
    }

    void AllowFirewall()
    {
        string ip = (_ip.SelectedItem as IpChoice)?.Ip ?? "127.0.0.1";
        if (ip == "127.0.0.1")
        {
            MessageBox.Show(this, "Com 127.0.0.1 só este PC conecta; não precisa de firewall. Escolha o IP do Radmin para jogar com um amigo.", "Sims3Online");
            return;
        }
        RelayLog("O Windows vai pedir permissão de administrador ...");
        bool ok = Firewall.Allow(ip, (int)_port.Value);
        RelayLog(ok ? $"Firewall liberado: porta {_port.Value} em {ip}." : "O firewall não foi alterado (permissão negada ou erro).");
    }

    // ---------- player ----------

    async Task StartPlayerAsync()
    {
        if (!Game.IsGameDir(_settings.GameDir))
        {
            MessageBox.Show(this, "Primeiro escolha a pasta do The Sims 3 (botão \"Procurar jogo...\").", "Sims3Online");
            return;
        }
        bool sandboxed = _samePc.Checked;
        if (sandboxed && !Sandbox.Installed)
        {
            MessageBox.Show(this, "Para o segundo jogo neste PC é preciso o Sandboxie-Plus instalado.", "Sims3Online");
            return;
        }
        string server = _server.Text.Trim();
        try { SimsList.SplitEndpoint(server); }
        catch (Exception e) { MessageBox.Show(this, e.Message, "Sims3Online"); return; }

        if (!sandboxed && Game.IsRunning)
        {
            if (MessageBox.Show(this, "O The Sims 3 já está aberto. O Sims3Online precisa abrir o jogo ele mesmo.\n\nFechar o jogo agora? (o que não foi salvo será perdido)",
                    "Sims3Online", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            Game.KillGame();
            await Task.Delay(3000);
        }
        if (!Game.ModUpToDate && !Game.IsRunning)
        {
            JoinLog(Game.ModInstalled ? "Atualizando o mod SimsOnline ..." : "Ativando o mod SimsOnline ...");
            foreach (string line in Game.InstallMod()) JoinLog("  " + line);
            RefreshGame();
        }
        if (sandboxed) Sandbox.EnsureBox();

        _settings.JoinServer = server;
        _settings.PlayerName = _playerName.Text.Trim();
        _settings.Save();

        _player = new PlayerLink(server, _playerName.Text.Trim(), sandboxed, Game.Ts3Exe(_settings.GameDir!));
        _player.Log += t => BeginInvoke(() => JoinLog(t));
        _player.Status += (t, ok) => BeginInvoke(() => { _joinStatus.Text = t; _joinStatus.ForeColor = ok ? Color.DarkGreen : Color.DarkOrange; });
        _player.Players += list => BeginInvoke(() => _joinPlayers.Text = "Na sessão: " + string.Join("  |  ", list));
        _player.SimsReady += () => BeginInvoke(FillSims);
        _player.Ended += why => BeginInvoke(() => OnPlayerEnded(why));
        _join.Enabled = false;
        _leave.Enabled = true;
        _sims.Items.Clear();
        try
        {
            await _player.StartAsync();
            JoinLog("Log do jogo: " + _player.LogPath);
        }
        catch (Exception e)
        {
            JoinLog("ERRO: " + e.Message);
            _joinStatus.ForeColor = Color.Firebrick;
            _joinStatus.Text = e.Message;
            StopPlayer(askGame: false);
        }
    }

    sealed record SimItem(SimEntry Sim, string Label) { public override string ToString() => Label; }

    void FillSims()
    {
        ulong? selected = (_sims.SelectedItem as SimItem)?.Sim.DescId;
        int top = _sims.TopIndex;
        _sims.BeginUpdate();
        _sims.Items.Clear();
        if (_player == null) { _sims.EndUpdate(); return; }
        Dictionary<ulong, string> others = _player.ClaimedByOthers;
        foreach (var family in _player.Sims.Where(s => s.HouseholdId != 0).GroupBy(s => s.HouseholdId)
                     .OrderBy(g => g.Key == _player.MyHousehold ? 0 : others.ContainsKey(g.Key) ? 1 : 2)
                     .ThenBy(g => g.First().Name, StringComparer.CurrentCultureIgnoreCase))
        {
            string members = string.Join(", ", family.Select(s => s.Name));
            string mark = family.Key == _player.MyHousehold ? "   ★ (sua família)"
                : others.TryGetValue(family.Key, out string? who) ? $"   (jogando: {who})" : "";
            foreach (SimEntry s in family.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
                _sims.Items.Add(new SimItem(s, $"{s.Name}    — família: {members}{mark}"));
        }
        if (selected != null)
            _sims.SelectedItem = _sims.Items.Cast<SimItem>().FirstOrDefault(i => i.Sim.DescId == selected);
        if (top < _sims.Items.Count) _sims.TopIndex = top;
        _sims.EndUpdate();
        _claim.Enabled = true;
        _claim.Text = _player.MyHousehold != 0 ? "Trocar para a família do Sim escolhido" : "Assumir família do Sim escolhido";
    }

    async Task ClaimAsync()
    {
        if (_player == null || _sims.SelectedItem is not SimItem item)
        {
            MessageBox.Show(this, "Escolha um Sim na lista.", "Sims3Online");
            return;
        }
        if (!_player.Ready)
        {
            _player.ClaimWhenReady(item.Sim); // the choice is taken once the game is in the world
            return;
        }
        if (item.Sim.HouseholdId == _player.MyHousehold) return; // already this family
        if (_player.ClaimedByOthers.TryGetValue(item.Sim.HouseholdId, out string? who) &&
            MessageBox.Show(this, $"{who} já está jogando com essa família. Vocês vão dividir o controle dela. Continuar?",
                "Sims3Online", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        _claim.Enabled = false;
        try { await _player.ClaimAsync(item.Sim); }
        catch (Exception e) { JoinLog("ERRO: " + e.Message); }
        finally { _claim.Enabled = true; }
    }

    void OnPlayerEnded(string why)
    {
        if (_player == null) return;
        JoinLog(why);
        _joinStatus.ForeColor = Color.Firebrick;
        _joinStatus.Text = why;
        StopPlayer(askGame: false);
    }

    void StopPlayer(bool askGame)
    {
        bool sandboxed = _samePc.Checked;
        _player?.Dispose();
        _player = null;
        _join.Enabled = true;
        _leave.Enabled = false;
        _claim.Enabled = false;
        if (sandboxed) { Sandbox.Terminate(); return; }
        if (askGame && Game.IsRunning &&
            MessageBox.Show(this, "Fechar também o The Sims 3?", "Sims3Online", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            Game.KillGame();
    }

    // ---------- shared ----------

    void RelayLog(string text) => Append(_relayLog, text);
    void JoinLog(string text) => Append(_joinLog, text);

    static void Append(TextBox box, string text)
    {
        if (box.TextLength > 200_000) box.Text = box.Text[^100_000..];
        box.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }

    /// <summary>
    /// Rule of the online game: nobody leaves without saving the session first. Returns true when the player may
    /// go (saved, nothing to save, or they chose to leave anyway after a failed save).
    /// </summary>
    async Task<bool> SaveBeforeLeaveAsync()
    {
        if (_player == null) return true;
        _leave.Enabled = false;
        _joinStatus.ForeColor = Color.DarkOrange;
        _joinStatus.Text = "Salvando a sessão antes de sair (espere, pode levar alguns minutos) ...";
        JoinLog("Salvando a sessão antes de sair ...");
        (bool ok, string why) = await _player.SaveBeforeLeaveAsync();
        if (ok) { JoinLog("✔ Sessão salva. Saindo."); return true; }
        JoinLog("A sessão NÃO foi salva: " + why);
        bool leave = MessageBox.Show(this, $"A sessão não foi salva ({why}).\n\nSe sair agora, o que você fez desde o último save será perdido. Sair mesmo assim?",
            "Sims3Online", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        if (!leave && _player != null) { _leave.Enabled = true; _joinStatus.Text = "Você continua na sessão."; }
        return leave;
    }

    bool _closeReady;

    async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_closeReady && (_relay != null || _player != null))
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "O Sims3Online ainda está rodando (ponte ou jogo).\n\nA sessão será salva antes de sair. Continuar?", "Sims3Online",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            if (_player != null)
            {
                if (!await SaveBeforeLeaveAsync()) return;
            }
            else if (_relay != null && _relay.Describe().Count > 0 && !await SaveSessionAsync() &&
                     MessageBox.Show(this, "A sessão não foi salva. Sair mesmo assim?", "Sims3Online", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            _closeReady = true;
            BeginInvoke(Close);
            return;
        }
        _player?.Dispose();
        if (_samePc.Checked) Sandbox.Terminate();
        _relay?.Dispose();
    }
}

/// <summary>A local IPv4 address the bridge can listen on, labelled with its network adapter.</summary>
public sealed record IpChoice(string Ip, string Label)
{
    public override string ToString() => Label;

    public static List<IpChoice> List()
    {
        var list = new List<IpChoice>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (UnicastIPAddressInformation a in nic.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = a.Address.ToString();
                if (ip.StartsWith("169.254.")) continue;
                list.Add(new IpChoice(ip, $"{ip}  ({nic.Name})"));
            }
        }
        list = list.OrderBy(c => c.Ip.StartsWith("26.") || c.Label.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ? 0
                                : c.Ip.StartsWith("100.") || c.Ip.StartsWith("25.") ? 1 : 2).ToList();
        list.Add(new IpChoice("127.0.0.1", "127.0.0.1  (só este PC)"));
        return list;
    }
}
