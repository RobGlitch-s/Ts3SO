using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SimsOnlineApp;

/// <summary>Where the app and its data live.</summary>
public static class AppPaths
{
    /// <summary>Folder of SimsOnline.exe; the server, client and mod files are installed next to it.</summary>
    public static string AppDir => AppContext.BaseDirectory;
    public static string ServerExe => Path.Combine(AppDir, "SimsOnline.DedicatedServer.exe");
    public static string ClientExe => Path.Combine(AppDir, "SimsOnline.Client.exe");
    public static string ModDir => Path.Combine(AppDir, "mod");

    /// <summary>%LOCALAPPDATA%\SimsOnline: settings, logs, state files (the controllers run with this as working dir).</summary>
    public static string DataDir
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimsOnline");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LogsDir
    {
        get
        {
            string dir = Path.Combine(DataDir, "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}

/// <summary>Values remembered between runs.</summary>
public sealed class Settings
{
    public string? GameDir { get; set; }
    public string? HostSave { get; set; }
    public bool HostUseCopy { get; set; } = true;
    public bool HostStable { get; set; }
    public string? HostIp { get; set; }
    public int HostPort { get; set; } = 34019;
    public bool HostAutoSave { get; set; } = true;
    public int HostAutoSaveMinutes { get; set; } = 10;
    public string? JoinServer { get; set; }
    public string? JoinSim { get; set; }
    public int JoinPlayer { get; set; } = 2;
    public string? PlayerName { get; set; }

    static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }
}

/// <summary>The Sims 3 install, the user's profile folder and the SimsOnline mod in it.</summary>
public static class Game
{
    /// <summary>TS3W.exe of The Sims 3 1.67 (Steam), the build SimsOnline is made for.</summary>
    public const string Ts3Sha256 = "10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609";
    public const string ModPackage = "SimsOnlineServerHostMod.package";

    public static string Ts3Exe(string gameDir) => Path.Combine(gameDir, "Game", "Bin", "TS3W.exe");

    public static bool IsGameDir(string? dir) => !string.IsNullOrWhiteSpace(dir) && File.Exists(Ts3Exe(dir));

    /// <summary>The same search as the tester kit's install.ps1: registry, Steam, usual folders.</summary>
    public static string? FindGame()
    {
        var candidates = new List<string?>();
        foreach (string key in new[] { @"SOFTWARE\WOW6432Node\Sims\The Sims 3", @"SOFTWARE\Sims\The Sims 3" })
        {
            using RegistryKey? k = Registry.LocalMachine.OpenSubKey(key);
            candidates.Add(k?.GetValue("Install Dir") as string);
        }
        using (RegistryKey? steam = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 47890"))
            candidates.Add(steam?.GetValue("InstallLocation") as string);
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Steam\steamapps\common\The Sims 3"));
        foreach (DriveInfo drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, @"SteamLibrary\steamapps\common\The Sims 3"));
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, @"Games\The Sims 3"));
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, @"Games\Electronic Arts\The Sims 3"));
            candidates.Add(Path.Combine(drive.RootDirectory.FullName, @"Program Files (x86)\Electronic Arts\The Sims 3"));
        }
        return candidates.FirstOrDefault(IsGameDir);
    }

    /// <summary>True when TS3W.exe is the 1.67 Steam build.</summary>
    public static bool IsSupportedVersion(string gameDir)
    {
        try
        {
            using FileStream stream = File.OpenRead(Ts3Exe(gameDir));
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(Ts3Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Documents\Electronic Arts\The Sims 3.</summary>
    public static string ProfileDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Electronic Arts", "The Sims 3");

    public static string SavesDir => Path.Combine(ProfileDir, "Saves");
    static string PackagesDir => Path.Combine(ProfileDir, "Mods", "Packages");

    public static bool IsRunning => Process.GetProcessesByName("TS3W").Length > 0;

    public static bool ModInstalled => File.Exists(Path.Combine(PackagesDir, ModPackage));

    /// <summary>True when every mod package in Mods\Packages is byte-identical to the one shipped with this app.</summary>
    public static bool ModUpToDate
    {
        get
        {
            foreach (string source in Directory.GetFiles(AppPaths.ModDir, "*.package"))
            {
                string target = Path.Combine(PackagesDir, Path.GetFileName(source));
                if (!File.Exists(target) || !File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                    return false;
            }
            return true;
        }
    }

    /// <summary>The player's saves (folders named *.sims3), newest first, without SimsOnline checkpoints.</summary>
    public static List<string> ListSaves()
    {
        if (!Directory.Exists(SavesDir)) return new List<string>();
        return new DirectoryInfo(SavesDir).GetDirectories("*.sims3")
            .Where(d => !d.Name.Contains("-checkpoint", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.LastWriteTimeUtc)
            .Select(d => d.Name)
            .ToList();
    }

    /// <summary>
    /// Copies the mod packages into Mods\Packages, makes sure Resource.cfg loads Mods\Packages, and moves the script
    /// cache aside (the game rebuilds it). Returns a line per change.
    /// </summary>
    public static List<string> InstallMod()
    {
        var done = new List<string>();
        Directory.CreateDirectory(PackagesDir);
        foreach (string source in Directory.GetFiles(AppPaths.ModDir, "*.package"))
        {
            File.Copy(source, Path.Combine(PackagesDir, Path.GetFileName(source)), true);
            done.Add("Mods\\Packages\\" + Path.GetFileName(source));
        }
        string cfg = Path.Combine(ProfileDir, "Mods", "Resource.cfg");
        string kitCfg = Path.Combine(AppPaths.ModDir, "Resource.cfg");
        if (!File.Exists(cfg))
        {
            File.Copy(kitCfg, cfg);
            done.Add("Mods\\Resource.cfg (criado)");
        }
        else if (!File.ReadAllText(cfg).Contains("Packages/*.package", StringComparison.OrdinalIgnoreCase))
        {
            string backup = cfg + ".simsonline-backup";
            if (!File.Exists(backup)) File.Copy(cfg, backup);
            File.Copy(kitCfg, cfg, true);
            done.Add("Mods\\Resource.cfg (substituído; cópia em Resource.cfg.simsonline-backup)");
        }
        ClearScriptCache();
        return done;
    }

    /// <summary>Removes only the files SimsOnline put in Mods\Packages.</summary>
    public static void RemoveMod()
    {
        foreach (string source in Directory.GetFiles(AppPaths.ModDir, "*.package"))
        {
            string target = Path.Combine(PackagesDir, Path.GetFileName(source));
            if (File.Exists(target)) File.Delete(target);
        }
        ClearScriptCache();
    }

    static void ClearScriptCache()
    {
        string cache = Path.Combine(ProfileDir, "scriptCache.package");
        if (File.Exists(cache)) File.Delete(cache);
    }

    /// <summary>Copies a save folder to "SimsOnline-&lt;name&gt;.sims3" once, so the original is never touched.</summary>
    public static string EnsureCopy(string save)
    {
        if (save.StartsWith("SimsOnline-", StringComparison.OrdinalIgnoreCase)) return save;
        string copy = "SimsOnline-" + save;
        string target = Path.Combine(SavesDir, copy);
        if (!Directory.Exists(target)) CopyDir(Path.Combine(SavesDir, save), target);
        return copy;
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string dir in Directory.GetDirectories(from)) CopyDir(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    public static void KillGame()
    {
        foreach (Process p in Process.GetProcessesByName("TS3W"))
        {
            try { p.Kill(); } catch { }
        }
    }
}

/// <summary>
/// A second game on the same PC, isolated by Sandboxie-Plus (The Sims 3 refuses a second normal instance). The box
/// reads the real Documents (so it sees the same Mods) and keeps its own writes under C:\Sandbox.
/// </summary>
public static class Sandbox
{
    public const string BoxName = "SimsOnline2";
    public static string StartExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sandboxie-Plus", "Start.exe");
    static string IniExe => Path.Combine(Path.GetDirectoryName(StartExe)!, "SbieIni.exe");
    public static bool Installed => File.Exists(StartExe);

    /// <summary>The box's own Documents\...\The Sims 3\Saves (the client writes the host's world there).</summary>
    public static string SavesDir => Path.Combine(@"C:\Sandbox", Environment.UserName, BoxName, "user", "current",
        "Documents", "Electronic Arts", "The Sims 3", "Saves");

    public static void EnsureBox()
    {
        RunQuiet(IniExe, "set", BoxName, "Enabled", "y");
        Directory.CreateDirectory(SavesDir);
    }

    /// <summary>Closes everything running in the box (its game only).</summary>
    public static void Terminate() => RunQuiet(StartExe, "/box:" + BoxName, "/terminate");

    static void RunQuiet(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using Process? p = Process.Start(psi);
            p?.WaitForExit(15000);
        }
        catch { }
    }
}

public sealed record SimEntry(string Id, string Name, string? Owner, ulong HouseholdId = 0, ulong DescId = 0)
{
    public override string ToString() => Owner == null ? Name : $"{Name}  (jogador {Owner})";
}

/// <summary>A save folder (Name.sims3) as a list of files with size and SHA-256: what the bridge distributes.</summary>
public static class SaveFiles
{
    public const int ChunkBytes = 256 * 1024;

    public static System.Text.Json.Nodes.JsonArray Manifest(string dir)
    {
        var list = new System.Text.Json.Nodes.JsonArray();
        if (!Directory.Exists(dir)) return list;
        foreach (string file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            using FileStream s = File.OpenRead(file);
            list.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["n"] = Path.GetFileName(file), ["s"] = s.Length, ["h"] = Convert.ToHexString(SHA256.HashData(s)),
            });
        }
        return list;
    }

    /// <summary>True when the folder holds exactly these files with these hashes.</summary>
    public static bool Matches(string dir, System.Text.Json.Nodes.JsonArray manifest)
    {
        if (!Directory.Exists(dir)) return false;
        var local = Manifest(dir).ToDictionary(n => n!["n"]!.GetValue<string>(), n => n!["h"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        if (local.Count != manifest.Count) return false;
        foreach (var n in manifest)
            if (!local.TryGetValue(n!["n"]!.GetValue<string>(), out string? h) || h != n["h"]!.GetValue<string>()) return false;
        return true;
    }

    /// <summary>Puts a downloaded folder in place of the save, keeping the previous one as Name.sims3.anterior.</summary>
    public static void Replace(string staging, string dir)
    {
        string previous = dir + ".anterior";
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
        if (Directory.Exists(dir)) Directory.Move(dir, previous);
        Directory.Move(staging, dir);
    }

    public static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A local game's admin port (the controller's --bridgectl-listen): one "[@timeout] NAME args" line, one JSON reply.</summary>
public sealed class AdminClient
{
    readonly int _port;
    readonly SemaphoreSlim _gate = new(1, 1);
    public AdminClient(int port) => _port = port;

    public static string Hex(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));

    /// <summary>Returns (accepted, report or reason).</summary>
    public async Task<(bool Ok, string Text)> SendAsync(string line, int timeoutSeconds = 15)
    {
        await _gate.WaitAsync();
        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds + 5));
            await tcp.ConnectAsync("127.0.0.1", _port, timeout.Token);
            NetworkStream stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"@{timeoutSeconds} {line}\n"), timeout.Token);
            string? reply = await new StreamReader(stream, Encoding.UTF8).ReadLineAsync(timeout.Token);
            if (reply == null) return (false, "sem resposta");
            using JsonDocument doc = JsonDocument.Parse(reply);
            JsonElement r = doc.RootElement;
            bool ok = r.TryGetProperty("ok", out JsonElement o) && o.ValueKind == JsonValueKind.True;
            bool accepted = !r.TryGetProperty("accepted", out JsonElement a) || a.ValueKind != JsonValueKind.False;
            string text = r.TryGetProperty("report", out JsonElement rep) && rep.ValueKind == JsonValueKind.String ? rep.GetString()!
                : r.TryGetProperty("reason", out JsonElement rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString()!
                : r.TryGetProperty("error", out JsonElement er) && er.ValueKind == JsonValueKind.String ? er.GetString()! : "";
            return (ok && accepted, text);
        }
        catch (Exception e) { return (false, e.Message); }
        finally { _gate.Release(); }
    }

    public static int FreePort()
    {
        var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>Reads the server's Sims the way the tester kit's join.ps1 does (JSON wire, one request_snapshot).</summary>
public static class SimsList
{
    public static async Task<List<SimEntry>> FetchAsync(string server, int playerId, CancellationToken cancel)
    {
        (string host, int port) = SplitEndpoint(server);
        using var tcp = new TcpClient();
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await tcp.ConnectAsync(host, port, timeout.Token); }
            catch (Exception e) when (e is OperationCanceledException or SocketException)
            {
                throw new InvalidOperationException(
                    $"O servidor {server} não respondeu. Confira se o host está no ar (READY), se o Radmin está conectado nos dois PCs e se o firewall do host libera a porta {port}.");
            }
        }
        NetworkStream stream = tcp.GetStream();
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
        var reader = new StreamReader(stream, Encoding.UTF8);
        string commandId = Guid.NewGuid().ToString();
        await writer.WriteLineAsync("{\"$type\":\"request_snapshot\",\"commandId\":\"" + commandId + "\",\"playerId\":" + playerId + ",\"sinceTick\":null}");
        await writer.FlushAsync();

        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(90));
        string? snapshot = null;
        while (snapshot == null)
        {
            string? line = await reader.ReadLineAsync(readTimeout.Token);
            if (line == null) throw new InvalidOperationException("O servidor fechou a conexão antes de mandar a lista de Sims.");
            if (line.Contains("\"command_rejected\"") && line.Contains(commandId))
                throw new InvalidOperationException("O servidor recusou o pedido da lista: " + line);
            if (line.Contains("\"$type\":\"full_snapshot\"")) snapshot = line;
        }

        var sims = new List<SimEntry>();
        foreach (string chunk in snapshot.Split("{\"objectId\":"))
        {
            Match m = Regex.Match(chunk, "^(\\d+),\"name\":\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) continue;
            string name = JsonSerializer.Deserialize<string>("\"" + m.Groups[2].Value + "\"") ?? m.Groups[2].Value;
            Match owner = Regex.Match(chunk, "\"owningPlayerId\":(null|\\d+)");
            string? ownerId = owner.Success && owner.Groups[1].Value != "null" ? owner.Groups[1].Value : null;
            Match household = Regex.Match(chunk, "\"householdId\":(\\d+)");
            Match desc = Regex.Match(chunk, "\"simDescriptionId\":(\\d+)");
            sims.Add(new SimEntry(m.Groups[1].Value, name, ownerId,
                household.Success ? ulong.Parse(household.Groups[1].Value) : 0,
                desc.Success ? ulong.Parse(desc.Groups[1].Value) : 0));
        }
        return sims.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static (string Host, int Port) SplitEndpoint(string server)
    {
        Match m = Regex.Match(server.Trim(), "^([^:\\s]+):(\\d{1,5})$");
        if (!m.Success) throw new InvalidOperationException("Endereço inválido. Use IP:porta, por exemplo 26.0.0.1:34019");
        return (m.Groups[1].Value, int.Parse(m.Groups[2].Value));
    }

    public static async Task<bool> IsAcceptingAsync(string server)
    {
        try
        {
            (string host, int port) = SplitEndpoint(server);
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch { return false; }
    }
}

/// <summary>A controller process (server or client) with its output sent to a log file and a callback.</summary>
public sealed class Controller : IDisposable
{
    readonly Process _process;
    readonly StreamWriter _log;
    public string LogPath { get; }
    public event Action<string>? Line;
    public event Action<int>? Exited;

    public Controller(string exe, IEnumerable<string> args, IDictionary<string, string?> env, string logName)
    {
        LogPath = Path.Combine(AppPaths.LogsDir, $"{logName}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        _log = new StreamWriter(new FileStream(LogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppPaths.DataDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        foreach (var (key, value) in env)
        {
            if (value == null) psi.Environment.Remove(key);
            else psi.Environment[key] = value;
        }
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => OnLine(e.Data);
        _process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        _process.Exited += (_, _) =>
        {
            int code = -1;
            try { code = _process.ExitCode; } catch { }
            Exited?.Invoke(code);
        };
        _log.WriteLine($"# {exe} {string.Join(' ', psi.ArgumentList)}");
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    void OnLine(string? text)
    {
        if (text == null) return;
        lock (_log) { try { _log.WriteLine(text); } catch { } }
        Line?.Invoke(text);
    }

    public bool Running
    {
        get { try { return !_process.HasExited; } catch { return false; } }
    }

    public void Stop()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        Stop();
        lock (_log) { try { _log.Dispose(); } catch { } }
        _process.Dispose();
    }
}

/// <summary>The server's loopback admin listener (--bridgectl-listen): one "[@timeout] NAME args" line, one JSON reply.</summary>
public static class HostAdmin
{
    public const string Endpoint = "127.0.0.1:34029";

    /// <summary>Saves the world the host game has loaded, over the save it was loaded from (SAVE_GAME).</summary>
    public static async Task<(bool Ok, string Message)> SaveAsync(string saveName)
    {
        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(saveName));
        try
        {
            using var tcp = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(200));
            await tcp.ConnectAsync("127.0.0.1", 34029, timeout.Token);
            NetworkStream stream = tcp.GetStream();
            byte[] line = Encoding.UTF8.GetBytes($"@180 SAVE_GAME {hex}\n");
            await stream.WriteAsync(line, timeout.Token);
            var reader = new StreamReader(stream, Encoding.UTF8);
            string? reply = await reader.ReadLineAsync(timeout.Token);
            if (reply == null) return (false, "o servidor fechou a conexão sem responder");
            using JsonDocument doc = JsonDocument.Parse(reply);
            JsonElement root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out JsonElement o) && o.ValueKind == JsonValueKind.True;
            bool accepted = !root.TryGetProperty("accepted", out JsonElement a) || a.ValueKind != JsonValueKind.False;
            if (ok && accepted) return (true, "salvo");
            string reason = root.TryGetProperty("reason", out JsonElement r) ? r.ToString()
                : root.TryGetProperty("error", out JsonElement e) ? e.ToString() : reply;
            return (false, reason);
        }
        catch (Exception e) { return (false, e.Message); }
    }
}

public static class Firewall
{
    public const string RuleName = "SimsOnline";

    /// <summary>
    /// Asks Windows (UAC) to add an inbound rule for the port, only on the chosen local address. On a Radmin address
    /// (26.x) only Radmin peers may connect; otherwise only the local subnet.
    /// </summary>
    public static bool Allow(string ip, int port)
    {
        string remote = ip.StartsWith("26.") ? "26.0.0.0/8" : "LocalSubnet";
        string script =
            $"Remove-NetFirewallRule -DisplayName '{RuleName}' -ErrorAction SilentlyContinue; " +
            $"New-NetFirewallRule -DisplayName '{RuleName}' -Direction Inbound -Protocol TCP -LocalPort {port} " +
            $"-LocalAddress {ip} -RemoteAddress {remote} -Action Allow | Out-Null";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        try
        {
            using Process? p = Process.Start(psi);
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch { return false; } // the user said no to UAC
    }
}
