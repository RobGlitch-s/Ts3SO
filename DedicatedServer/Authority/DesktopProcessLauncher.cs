using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SimsOnline.DedicatedServer.Authority;

/// <summary>
/// Launches Windows child processes on <c>WinSta0\Default</c> when the controller runs on a
/// non-interactive virtual desktop (such as Antigravity's <c>WinSta0\exebox-*</c> desktop).
/// On <c>exebox-*</c>, D3D9 HAL enumeration fails (<c>D3DERR_NOTAVAILABLE</c>) and <c>TS3W.exe</c>
/// stalls in an invisible modal dialog; forcing <c>STARTUPINFOW.lpDesktop = "WinSta0\Default"</c>
/// via <c>CreateProcessW</c> restores normal GPU initialization.
/// </summary>
public static class DesktopProcessLauncher
{
    public const string DefaultDesktopTarget = @"WinSta0\Default";
    public const string DesktopOverrideEnvVar = "SIMSONLINE_WINDOWS_DESKTOP";

    private const int UoiName = 2;
    private const int StartfUseShowWindow = 0x00000001;
    private const short SwHide = 0;
    private const short SwShowMinNoActive = 7;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    /// <summary>
    /// Returns the current thread's desktop name (for example <c>Default</c> or
    /// <c>exebox-...</c>) on Windows, or <c>null</c> on non-Windows / query failure.
    /// </summary>
    public static string? GetCurrentDesktopName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        IntPtr hDesktop = GetThreadDesktop(GetCurrentThreadId());
        return hDesktop == IntPtr.Zero ? null : QueryUserObjectName(hDesktop);
    }

    /// <summary>
    /// Returns the current process window station name (typically <c>WinSta0</c>) on Windows,
    /// or <c>null</c> on non-Windows / query failure.
    /// </summary>
    public static string? GetCurrentWindowStationName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        IntPtr hWinSta = GetProcessWindowStation();
        return hWinSta == IntPtr.Zero ? null : QueryUserObjectName(hWinSta);
    }

    /// <summary>
    /// True when <paramref name="desktopName"/> identifies a non-Default Windows desktop
    /// (such as <c>exebox-*</c>) where D3D9 hardware enumeration fails.
    /// </summary>
    public static bool ShouldForceDefaultDesktop(string? desktopName)
    {
        if (string.IsNullOrWhiteSpace(desktopName))
        {
            return false;
        }

        return !string.Equals(desktopName.Trim(), "Default", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the target <c>lpDesktop</c> value for Windows <c>CreateProcessW</c>, or <c>null</c>
    /// when standard <see cref="Process.Start(ProcessStartInfo)"/> inheritance should be used.
    /// </summary>
    public static string? ResolveDesktopOverride(
        string? currentDesktopName,
        string? envOverride,
        string? windowStationName = null)
    {
        string station = string.IsNullOrWhiteSpace(windowStationName) ? "WinSta0" : windowStationName.Trim();

        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            string trimmed = envOverride.Trim();
            if (string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "inherit", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return trimmed.Contains('\\') ? trimmed : $"{station}\\{trimmed}";
        }

        if (ShouldForceDefaultDesktop(currentDesktopName))
        {
            return $"{station}\\Default";
        }

        return null;
    }

    /// <summary>
    /// Starts <paramref name="startInfo"/>. On Windows, when running on a non-<c>Default</c>
    /// desktop (or when <see cref="DesktopOverrideEnvVar"/> requests a desktop), spawns via
    /// <c>CreateProcessW</c> with <c>STARTUPINFOW.lpDesktop</c> set to <c>WinSta0\Default</c>.
    /// </summary>
    public static Process StartProcess(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        if (!OperatingSystem.IsWindows())
        {
            return Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start process '{startInfo.FileName}'.");
        }

        string? currentDesktop = GetCurrentDesktopName();
        string? envOverride = Environment.GetEnvironmentVariable(DesktopOverrideEnvVar);
        string? targetDesktop = ResolveDesktopOverride(currentDesktop, envOverride, GetCurrentWindowStationName());
        if (targetDesktop == null)
        {
            return Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start process '{startInfo.FileName}'.");
        }

        Console.WriteLine(
            $"[host] Launching '{Path.GetFileName(startInfo.FileName)}' on Windows desktop '{targetDesktop}' " +
            $"(thread desktop was '{currentDesktop ?? "unknown"}').");

        return StartOnDesktopWindows(startInfo, targetDesktop);
    }

    /// <summary>Formats a Windows <c>CreateProcessW</c> command line from <paramref name="startInfo"/>.</summary>
    public static string BuildCommandLine(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        StringBuilder sb = new();
        sb.Append(QuoteWindowsArg(startInfo.FileName));

        if (startInfo.ArgumentList.Count > 0)
        {
            foreach (string arg in startInfo.ArgumentList)
            {
                sb.Append(' ');
                sb.Append(QuoteWindowsArg(arg));
            }
        }
        else if (!string.IsNullOrEmpty(startInfo.Arguments))
        {
            sb.Append(' ');
            sb.Append(startInfo.Arguments);
        }

        return sb.ToString();
    }

    internal static string QuoteWindowsArg(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = false;
        foreach (char c in arg)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return arg;
        }

        StringBuilder sb = new(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    internal static char[] BuildUnicodeEnvironmentBlock(IDictionary<string, string?> environment)
    {
        List<KeyValuePair<string, string?>> entries = new(environment);
        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));

        StringBuilder sb = new();
        foreach (KeyValuePair<string, string?> entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Key) || entry.Value == null)
            {
                continue;
            }

            sb.Append(entry.Key);
            sb.Append('=');
            sb.Append(entry.Value);
            sb.Append('\0');
        }

        sb.Append('\0');
        char[] block = new char[sb.Length];
        sb.CopyTo(0, block, 0, sb.Length);
        return block;
    }

    [SupportedOSPlatform("windows")]
    private static Process StartOnDesktopWindows(ProcessStartInfo startInfo, string desktop)
    {
        STARTUPINFOW si = new()
        {
            cb = Marshal.SizeOf<STARTUPINFOW>(),
            lpDesktop = desktop,
        };

        uint creationFlags = CreateUnicodeEnvironment;
        if (startInfo.CreateNoWindow)
        {
            creationFlags |= CreateNoWindow;
            si.dwFlags |= StartfUseShowWindow;
            si.wShowWindow = SwHide;
        }
        else if (startInfo.WindowStyle == ProcessWindowStyle.Hidden)
        {
            si.dwFlags |= StartfUseShowWindow;
            si.wShowWindow = SwHide;
        }
        else if (startInfo.WindowStyle == ProcessWindowStyle.Minimized)
        {
            si.dwFlags |= StartfUseShowWindow;
            si.wShowWindow = SwShowMinNoActive;
        }

        string? applicationName = Path.IsPathRooted(startInfo.FileName) ? startInfo.FileName : null;
        StringBuilder commandLine = new(BuildCommandLine(startInfo));
        string? workingDirectory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
            ? null
            : startInfo.WorkingDirectory;

        char[] envBlock = BuildUnicodeEnvironmentBlock(startInfo.Environment);
        GCHandle envHandle = GCHandle.Alloc(envBlock, GCHandleType.Pinned);
        PROCESS_INFORMATION pi = default;

        try
        {
            bool created = CreateProcessW(
                applicationName,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                creationFlags,
                envHandle.AddrOfPinnedObject(),
                workingDirectory,
                ref si,
                out pi);

            if (!created)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(
                    err,
                    $"CreateProcessW failed for '{startInfo.FileName}' on desktop '{desktop}' (Win32 error {err}).");
            }

            try
            {
                return Process.GetProcessById(pi.dwProcessId);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(
                    $"Process '{startInfo.FileName}' (PID {pi.dwProcessId}) exited immediately after launch on desktop '{desktop}'.",
                    ex);
            }
        }
        finally
        {
            if (envHandle.IsAllocated)
            {
                envHandle.Free();
            }

            if (pi.hThread != IntPtr.Zero)
            {
                CloseHandle(pi.hThread);
            }

            if (pi.hProcess != IntPtr.Zero)
            {
                CloseHandle(pi.hProcess);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? QueryUserObjectName(IntPtr handle)
    {
        byte[] buffer = new byte[512];
        if (!GetUserObjectInformationW(handle, UoiName, buffer, (uint)buffer.Length, out uint needed))
        {
            if (needed == 0 || needed > 65536)
            {
                return null;
            }

            buffer = new byte[needed];
            if (!GetUserObjectInformationW(handle, UoiName, buffer, needed, out needed))
            {
                return null;
            }
        }

        int byteCount = (int)Math.Min(needed, (uint)buffer.Length);
        if (byteCount <= 0)
        {
            return null;
        }

        string text = Encoding.Unicode.GetString(buffer, 0, byteCount);
        int nul = text.IndexOf('\0');
        return nul >= 0 ? text[..nul] : text;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(
        IntPtr hObj,
        int nIndex,
        [Out] byte[] pvInfo,
        uint nLength,
        out uint lpnLengthNeeded);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
