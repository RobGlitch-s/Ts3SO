namespace SimsOnlineApp;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Headless test modes (no window), for end-to-end checks from a script:
        //   SimsOnline.exe --relay <ip:port> <save>
        //   SimsOnline.exe --player <relay ip:port> <name> [--sandbox] [--claim <simDescriptionId>]
        // Everything they say goes to %LOCALAPPDATA%\SimsOnline\logs.
        if (args.Length > 0 && args[0] == "--relay") return RunRelay(args);
        if (args.Length > 0 && args[0] == "--player") return RunPlayer(args);

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    static int RunRelay(string[] args)
    {
        (string host, int port) = SimsList.SplitEndpoint(args[1]);
        string log = Path.Combine(AppPaths.LogsDir, $"ponte-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var relay = new RelayServer(host, port, args[2]);
        relay.Log += t => File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] {t}{Environment.NewLine}");
        relay.SaveFinished += (ok, why) => File.AppendAllText(log, $"[{DateTime.Now:HH:mm:ss}] salvar sessão: {(ok ? "OK" : "FALHOU " + why)}{Environment.NewLine}");
        File.AppendAllText(log, $"ponte ligada em {args[1]}, save {args[2]}, famílias conhecidas: {relay.FamiliesKnown}{Environment.NewLine}");
        // Test hook: a file "salvar.flag" in the data folder asks for a session save.
        string flag = Path.Combine(AppPaths.DataDir, "salvar.flag");
        while (true)
        {
            Thread.Sleep(2000);
            // Test hook: "speed.flag" holding Pause/Normal/Double/Triple/Skip, as the host's speed buttons.
            string speedFlag = Path.Combine(AppPaths.DataDir, "speed.flag");
            if (File.Exists(speedFlag))
            {
                string speed = File.ReadAllText(speedFlag).Trim();
                File.Delete(speedFlag);
                relay.SetSpeed(speed);
            }
            if (!File.Exists(flag)) continue;
            File.Delete(flag);
            relay.RequestSessionSave();
        }
    }

    static int RunPlayer(string[] args)
    {
        string relay = args[1], name = args[2];
        bool sandbox = args.Contains("--sandbox");
        int ci = Array.IndexOf(args, "--claim");
        ulong claim = ci > 0 ? ulong.Parse(args[ci + 1]) : 0;
        Settings settings = Settings.Load();
        string? gameDir = Game.IsGameDir(settings.GameDir) ? settings.GameDir : Game.FindGame();
        if (gameDir == null) return 2;
        if (sandbox) Sandbox.EnsureBox();

        var player = new PlayerLink(relay, name, sandbox, Game.Ts3Exe(gameDir));
        bool claimed = false;
        player.SimsReady += () =>
        {
            if (claimed || claim == 0) return;
            SimEntry? sim = player.Sims.FirstOrDefault(s => s.DescId == claim);
            if (sim == null) return;
            claimed = true;
            if (player.Ready) _ = player.ClaimAsync(sim);
            else player.ClaimWhenReady(sim);
        };
        player.StartAsync().GetAwaiter().GetResult();
        // Test hook: "sair-<name>.flag" in the data folder leaves the session as the "Sair" button does (save first).
        string leaveFlag = Path.Combine(AppPaths.DataDir, $"sair-{name}.flag");
        string leaveLog = Path.Combine(AppPaths.LogsDir, $"sair-{name}.log");
        while (true)
        {
            Thread.Sleep(2000);
            if (!File.Exists(leaveFlag)) continue;
            File.Delete(leaveFlag);
            File.AppendAllText(leaveLog, $"[{DateTime.Now:HH:mm:ss}] salvando a sessão antes de sair ...{Environment.NewLine}");
            (bool ok, string why) = player.SaveBeforeLeaveAsync().GetAwaiter().GetResult();
            File.AppendAllText(leaveLog, $"[{DateTime.Now:HH:mm:ss}] resultado: {(ok ? "OK" : "FALHOU " + why)}{Environment.NewLine}");
            player.Dispose();
            if (sandbox) Sandbox.Terminate();
            return ok ? 0 : 1;
        }
    }
}
