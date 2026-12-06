using System;
using System.IO;

#if OMO_FORK_HOOKS
using SimsOnline.Hooks;
#endif

namespace SimsOnline.DedicatedServer.Tests;

// Suite 8 two-social-cut (2026-12-06): client 1's game stopped answering 3 s after game midnight and its stall words
// named nothing. docs/design/client-daily-work.md: the game's daily world jobs the server owns ask one gate on a client
// (AuthorityHook.SkipDailyWork, the fork's slice or the no-fork swap), and the fork notes every alarm callback it runs
// so the next stall names its alarm.
internal static partial class Program
{
#if OMO_FORK_HOOKS
    [Test("AuthorityHook.DailyWorkIsTheServersOnAnEnforcingClient")]
    private static void AuthorityHookDailyWorkIsTheServersOnAnEnforcingClient()
    {
        try
        {
            AuthorityHook.SetMode(AuthorityHook.ModeOff);
            Assert(!AuthorityHook.SkipDailyWork(AuthorityHook.DailyLotCleanup), "Off (the server, a solo game): the job runs.");
            AuthorityHook.SetMode(AuthorityHook.ModeObserve);
            long skipped = AuthorityHook.DailyWorkSkipped;
            Assert(!AuthorityHook.SkipDailyWork(AuthorityHook.DailyAlienVisit) && AuthorityHook.DailyWorkSkipped == skipped + 1,
                "Observe: it runs and is counted as one Enforce would skip.");
            AuthorityHook.SetMode(AuthorityHook.ModeEnforce);
            Assert(AuthorityHook.SkipDailyWork(AuthorityHook.DailyPetPoolRefill)
                && AuthorityHook.LastDailyWorkSkipped == AuthorityHook.DailyPetPoolRefill, "Enforce: the server's job.");
            AuthorityHook.GateDailyWork = false;
            Assert(!AuthorityHook.SkipDailyWork(AuthorityHook.DailyPetAdoptionRefresh), "With the gate switched off the job runs.");
        }
        finally
        {
            AuthorityHook.GateDailyWork = true;
            AuthorityHook.SetMode(AuthorityHook.ModeOff);
        }
    }

    private static void SomeDailyAlarm()
    {
    }

    [Test("AuthorityHook.TheAlarmWatchNamesTheRunningAndTheSlowestAlarm")]
    private static void AuthorityHookTheAlarmWatchNamesTheRunningAndTheSlowestAlarm()
    {
        AuthorityHook.AlarmWords(); // take whatever an earlier test left
        System.Action alarm = SomeDailyAlarm;
        int alarmHandle = AuthorityHook.AlarmBegin(alarm);
        string running = AuthorityHook.AlarmWords();
        Assert(running.StartsWith("alarm:Program.SomeDailyAlarm.", StringComparison.Ordinal), "running: " + running);
        AuthorityHook.AlarmEnd(alarmHandle);
        string after = AuthorityHook.AlarmWords();
        Assert(after.StartsWith("alarm:-/slowAlarm:Program.SomeDailyAlarm.", StringComparison.Ordinal), "ended: " + after);
        Assert(AuthorityHook.AlarmWords().Contains("/slowAlarm:-/", StringComparison.Ordinal), "a read takes the slowest");

        // A yielding alarm parked while another began: the newer one is the one running, and only its end counts.
        int parked = AuthorityHook.AlarmBegin(alarm);
        int inline = AuthorityHook.AlarmBegin((System.Action)AuthorityHookTheAlarmWatchNamesTheRunningAndTheSlowestAlarm);
        AuthorityHook.AlarmEnd(parked);
        Assert(AuthorityHook.AlarmWords().Contains("AuthorityHookTheAlarmWatchNamesTheRunningAndTheSlowestAlarm.", StringComparison.Ordinal),
            "the older end leaves the newer one running");
        AuthorityHook.AlarmEnd(inline);
        AuthorityHook.AlarmWords();

        // Without the fork a swap notes its game method's name.
        int named = AuthorityHook.AlarmBegin("RunStuckCheckHelper.RunStuckCheck");
        Assert(AuthorityHook.AlarmWords().StartsWith("alarm:RunStuckCheckHelper.RunStuckCheck.", StringComparison.Ordinal), "a swap's name");
        AuthorityHook.AlarmEnd(named);
        string words = AuthorityHook.AlarmWords();
        Assert(words.IndexOf('=') < 0 && words.IndexOf(';') < 0 && words.IndexOf(',') < 0, "stall-word safe: " + words);
    }
#endif

    [Test("AuthorityHook.TheDailyWorkAndAlarmSlicesAskTheHook")]
    private static void AuthorityHookTheDailyWorkAndAlarmSlicesAskTheHook()
    {
        string root = SolutionRoot();
        string overlayPath = Path.Combine(root, "scratch", "g02_overlay.py");
        if (!File.Exists(overlayPath))
            throw Skipped("fork overlay script excluded in public mirror");
        string overlay = File.ReadAllText(overlayPath);
        int slice = overlay.IndexOf("\"daily-work-gate\",", StringComparison.Ordinal);
        Assert(slice > 0, "the daily-work slice");
        foreach (string target in new[] { "(DAILY_CLEANUP, DAILY_CLEANUP_PATCH)", "(DAILY_ALIEN, DAILY_ALIEN_PATCH)",
                     "(DAILY_POOL, DAILY_POOL_PATCH)", "(DAILY_ADOPTION, DAILY_ADOPTION_PATCH)" })
        {
            Assert(overlay.IndexOf(target, slice, StringComparison.Ordinal) > slice, target);
        }

        Assert(overlay.Contains("SimsOnline.Hooks.AuthorityHook.SkipDailyWork(", StringComparison.Ordinal),
            "each job asks the one gate");
        int watch = overlay.IndexOf("\"alarm-watch\",", StringComparison.Ordinal);
        Assert(watch > 0 && overlay.IndexOf("(ALARM_INLINE, ALARM_INLINE_PATCH)", watch, StringComparison.Ordinal) > watch
            && overlay.IndexOf("(ALARM_YIELDING, ALARM_YIELDING_PATCH)", watch, StringComparison.Ordinal) > watch,
            "the alarm watch covers inline and yielding alarms");

        string noFork = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "NoForkAuthorityHook.cs"));
        Assert(noFork.Contains("public static bool SkipDailyWork(int work)", StringComparison.Ordinal)
            && noFork.Contains("public static string AlarmWords()", StringComparison.Ordinal),
            "The no-fork copy carries the gate and the words (scripts/nofork_hook_sync.py).");
    }

    [Test("MethodSwap.NoForkDailyWorkAsksTheSameGate")]
    private static void MethodSwapNoForkDailyWorkAsksTheSameGate()
    {
        string root = SolutionRoot();
        string swap = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MethodSwap.cs"));
        int install = swap.IndexOf("sStuckStatus = InstallStuckCheck();", StringComparison.Ordinal);
        Assert(install > 0 && swap.IndexOf("sDailyStatus = InstallDailyWork();", install, StringComparison.Ordinal) - install < 80,
            "Installed with the insert-gate swap, under its switch.");
        int body = swap.IndexOf("private static string InstallDailyWork()", StringComparison.Ordinal);
        int end = swap.IndexOf("private static string InstallLoopIdle()", body, StringComparison.Ordinal);
        Assert(body > 0 && end > body, "InstallDailyWork found");
        string installer = swap.Substring(body, end - body);
        Assert(installer.Contains("return \"skipped:fork\";", StringComparison.Ordinal), "Not installed beside the fork.");
        foreach (string target in new[] { "typeof(LotManager).GetMethod(\"CleanUpLotsAndInventories\"",
                     "typeof(AlienUtils).GetMethod(\"AlienVisitationCallBack\"", "PetPoolManager).GetMethod(\"AlarmCallBack\"",
                     "PetAdoption).GetMethod(\"RefreshCallBack\"" })
        {
            Assert(installer.Contains(target, StringComparison.Ordinal), target);
        }

        Assert(installer.IndexOf("RuntimeMethodWord(targets[i]) != 0", StringComparison.Ordinal)
            < installer.IndexOf("Swap(stubs[i], targets[i]);", StringComparison.Ordinal), "all four checked before any swap");
        int shape = swap.IndexOf("public static class DailyWorkShape", StringComparison.Ordinal);
        Assert(shape > 0 && swap.IndexOf("NoForkAuthorityHook.SkipDailyWork(work)", shape, StringComparison.Ordinal) > shape,
            "the swap asks the same gate");
        Assert(swap.Contains("\",dailySwap=\" + sDailyStatus", StringComparison.Ordinal), "reported");
        Assert(swap.Contains("NoForkAuthorityHook.AlarmBegin(sDailyNames[0])", StringComparison.Ordinal)
            && swap.Contains("NoForkAuthorityHook.AlarmBegin(sStuckName)", StringComparison.Ordinal)
            && swap.Contains("sDailyNames[i] = targets[i].DeclaringType.Name + \".\" + targets[i].Name;", StringComparison.Ordinal),
            "without the fork the swaps name the jobs they run, from the game method itself");
    }

    [Test("Stall.TheRingWordsNameTheAlarm")]
    private static void StallTheRingWordsNameTheAlarm()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int words = main.IndexOf("private static string RingStallWords()", StringComparison.Ordinal);
        int alarm = main.IndexOf("+ \"/\" + AlarmStallWords();", words, StringComparison.Ordinal);
        Assert(words > 0 && alarm > words && alarm < main.IndexOf("return words.Replace(';', ',')", words, StringComparison.Ordinal),
            "the re-arm's words carry the alarm words, before the separators are made safe");
        Assert(main.Contains("hook.GetMethod(\"AlarmWords\", BindingFlags.Public | BindingFlags.Static)", StringComparison.Ordinal),
            "read from the fork's hook (or the no-fork copy) by name");
    }
}
