using System;
using System.IO;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 9 (20261206-054136, no fork), conv-client-cancel: the cancel of a conversation the client's Cv replay built (no
// social-group situation) went down the engine's leave path and threw NullReferenceException. The fork's
// conversation-mirror slice asks PresenterHook.StreamOwnsConversation there; without the fork a startup swap asks the
// same rule in front of the leave, the join, AddSim and RemoveSim.
internal static partial class Program
{
    [Test("MethodSwap.NoForkConversationAsksTheMirrorRule")]
    private static void MethodSwapNoForkConversationAsksTheMirrorRule()
    {
        string root = SolutionRoot();
        string swap = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MethodSwap.cs"));
        int gate = swap.IndexOf("if (Initializer.InsertGateSwapWanted)", StringComparison.Ordinal);
        Assert(gate > 0 && swap.IndexOf("sConvStatus = InstallConversation();", gate, StringComparison.Ordinal) - gate < 400,
            "Installed with the insert-gate swap, under its switch.");

        int rule = swap.IndexOf("internal static bool StreamOwnsConversation(Conversation conv)", StringComparison.Ordinal);
        Assert(rule > 0 && swap.IndexOf("NoForkAuthorityHook.Mode == 0 || conv == null || conv.SocialGroupSituation != null", rule, StringComparison.Ordinal) > rule,
            "The fork's rule: a client only, a conversation with no social-group situation");
        string forkPath = Path.Combine(root, "fork", "SimsOnlineHooks", "PresenterHook.cs");
        string overlayPath = Path.Combine(root, "scratch", "g02_overlay.py");
        if (!File.Exists(forkPath) || !File.Exists(overlayPath))
            throw Skipped("fork hook/overlay sources excluded in public mirror");
        string fork = File.ReadAllText(forkPath);
        Assert(fork.Contains("conv == null || conv.SocialGroupSituation != null", StringComparison.Ordinal), "the same test as the fork's");

        int body = swap.IndexOf("private static string InstallConversation()", StringComparison.Ordinal);
        int end = swap.IndexOf("private static string InstallLoopIdle()", body, StringComparison.Ordinal);
        Assert(body > 0 && end > body, "InstallConversation found");
        string installer = swap.Substring(body, end - body);
        Assert(installer.Contains("return \"skipped:fork\";", StringComparison.Ordinal), "Not beside the fork");
        foreach (string target in new[] { "typeof(SocialComponent).GetMethod(\"LeaveConversation\"",
                     "typeof(SocialComponent).GetMethod(\"JoinConversationWith\"", "typeof(Conversation).GetMethod(\"AddSim\"",
                     "typeof(Conversation).GetMethod(\"RemoveSim\"" })
        {
            Assert(installer.Contains(target, StringComparison.Ordinal), target);
        }

        Assert(installer.IndexOf("RuntimeMethodWord(targets[i]) != 0", StringComparison.Ordinal)
            < installer.IndexOf("Swap(stubs[i], targets[i]);", StringComparison.Ordinal), "all four checked before any swap");

        // The fork's AddSim edit returns before the method's first statement; the hook in front of the whole method skips
        // the same calls (the list add and SocialGroupSituation.SimAddedToConversation on the missing situation).
        int add = swap.IndexOf("public void AddHook(Sim sim)", StringComparison.Ordinal);
        int addRule = swap.IndexOf("StreamOwnsConversation(conv)", add, StringComparison.Ordinal);
        int addStub = swap.IndexOf("AddStub(sim);", add, StringComparison.Ordinal);
        Assert(add > 0 && addRule > add && addStub > addRule, "AddSim asks the rule, then runs the game's method through its stub");
        string overlay = File.ReadAllText(overlayPath);
        int forkAdd = overlay.IndexOf("CONV_ADD_SIM_PATCH = ", StringComparison.Ordinal);
        Assert(forkAdd > 0 && overlay.IndexOf("StreamOwnsConversation(this)", forkAdd, StringComparison.Ordinal)
            < overlay.IndexOf("mMembers.Add(sim);", forkAdd, StringComparison.Ordinal), "the fork asks before the list add");
        Assert(swap.Contains("\",convSwap=\" + sConvStatus", StringComparison.Ordinal), "reported");
    }
}
