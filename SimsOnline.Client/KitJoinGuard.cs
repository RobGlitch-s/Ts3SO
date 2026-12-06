using System.Net;
using System.Text.RegularExpressions;

namespace SimsOnline.Client;

/// <summary>
/// What the controller refuses before it connects anywhere.
///
/// 2026-12-05: a check of an installed tester kit ran its controller with "--help". That was not an option, so the
/// controller took its defaults, joined the live server on the same computer as player 1 and ended the suite of the
/// session that held the stack. Three rules follow:
///   - "--help" prints the usage and connects to nothing.
///   - No "--endpoint" is refused. The default was the live server on this computer.
///   - A tester kit's controller does not join a server on this computer while another session holds the live stack.
///     scripts/stack_claim.py leaves a copy of its claim where a kit can find it (DefaultClaimCopy); the holder's own
///     kit join names the claim with "--stack-claim". A friend's PC has no such file. The repository's own controller
///     (stackctl starts it for the holder) is not a kit and is not checked.
/// </summary>
internal static class KitJoinGuard
{
    internal const string Usage =
        "SimsOnline.Client: the controller that joins a Sims Online server and drives this computer's game.\n" +
        "\n" +
        "  --endpoint <host:port>     the server to join (required)\n" +
        "  --player <n>               the player number (default 1)\n" +
        "  --display <name>           the name the others see\n" +
        "  --role <name>              the client role\n" +
        "  --wire <mode>              the wire format\n" +
        "  --claim-sim <id>           the Sim to play\n" +
        "  --client-ts3 <path>        the game to start; --client-attach-pid <pid> for one that runs\n" +
        "  --client-save <name>       the save the game loads\n" +
        "  --state-file <path>        where the controller writes its state\n" +
        "  --stack-claim <id>         on a developer's computer: this join belongs to the session that holds the stack\n" +
        "  --help                     this text; connects to nothing\n" +
        "\n" +
        "A tester kit starts it through join.ps1; docs/guides/client-options.md lists every option.";

    internal static bool IsHelp(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg == "--help" || arg == "-h" || arg == "-?" || arg == "/?" || arg == "help")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The copy of the stack claim that scripts/stack_claim.py keeps outside the repository.</summary>
    internal static string DefaultClaimCopy()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "SimsOnline-dev", "stack-claim.txt");
    }

    /// <summary>Why this start must not connect, or null when it may.</summary>
    internal static string? Refusal(string[] args, string baseDirectory, string claimCopy)
    {
        string? endpoint = Value(args, "--endpoint");
        if (endpoint == null)
        {
            return "refused: no --endpoint. Name the server to join (--endpoint <host:port>); --help lists the options.";
        }

        if (!IsKit(baseDirectory))
        {
            return null;
        }

        int colon = endpoint.LastIndexOf(':');
        if (!IsThisComputer(colon < 0 ? endpoint : endpoint.Substring(0, colon)))
        {
            return null;
        }

        string? holder = ClaimHolder(claimCopy);
        if (holder == null || holder == Value(args, "--stack-claim"))
        {
            return null;
        }

        return "refused: " + endpoint + " is a server on this computer and session " + holder
            + " holds the live stack (python scripts/stack_claim.py status). Wait for the release, or pass --stack-claim "
            + holder + " if this join is that session's own.";
    }

    /// <summary>A tester kit's controller runs from client\ beside the kit's manifest.json and join.ps1.</summary>
    internal static bool IsKit(string baseDirectory)
    {
        try
        {
            DirectoryInfo directory = new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)));
            return directory.Parent != null
                && string.Equals(directory.Name, "client", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(directory.Parent.FullName, "manifest.json"))
                && File.Exists(Path.Combine(directory.Parent.FullName, "join.ps1"));
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsThisComputer(string host)
    {
        host = host.Trim('[', ']');
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address));
    }

    /// <summary>
    /// The session named on the claim's first line ("&lt;session&gt; &lt;ISO time&gt; &lt;purpose&gt;"), null when there is no claim. A
    /// first line that is not a claim line counts as held, as stack_claim.py reads it. A holder marked ended still
    /// holds: its series may be running.
    /// </summary>
    internal static string? ClaimHolder(string claimCopy)
    {
        string? first;
        try
        {
            first = File.ReadLines(claimCopy).FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(first))
        {
            return null;
        }

        Match match = Regex.Match(first, "^\"?(.+?)\"? \\d{4}-\\d{2}-\\d{2}T");
        return match.Success ? match.Groups[1].Value : first.Trim();
    }

    private static string? Value(string[] args, string name)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
