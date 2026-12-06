using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The session's binding hooks (piece 7 lane C): the streamed set (piece 5) and the baseline transactions (piece 7) both
/// hear a rebind. One hook per owner name; a later registration under the same name replaces it (a reloaded owner).
/// </summary>
internal static partial class Program
{
    [Test("PresentationSessionHooks.TheStreamedSetAndTheBaselineStoreBothHearARebind")]
    private static void PresentationSessionHooksTheStreamedSetAndTheBaselineStoreBothHearARebind()
    {
        PresentationSession session = new PresentationSession();
        List<ulong> streamed = new List<ulong>();
        List<ulong> replaced = new List<ulong>();
        StreamedSet set = new StreamedSet();
        session.Register(set, delegate(ulong id) { replaced.Add(id); });
        session.Register(set, delegate(ulong id) { streamed.Add(id); }); // a reloaded owner: its hook replaces the old

        BaselineTxnStore store = new BaselineTxnStore();
        store.Session = session;
        session.Register(store); // registering drops what a store holds, so before any transaction
        session.OnRebound(store.Name, new SessionRebound(store.Rebound));
        store.Add(new BaselineTxn("resync", 77uL, SessionStamp.Bind(session, 77uL)).Add("acquire", new[] { "1|Da|77" }, TxnNeeds.None, "-", 1.0));
        store.Add(new BaselineTxn("resync", 78uL, SessionStamp.Bind(session, 78uL)).Add("acquire", new[] { "2|Da|78" }, TxnNeeds.None, "-", 1.0));

        session.Rebound(77uL);
        Assert(streamed.Count == 1 && streamed[0] == 77uL, "The streamed set hears the rebind.");
        Assert(replaced.Count == 0, "The replaced hook is not called.");
        Assert(store.Waiting == 1 && store.Transactions[0].Subject == 78uL, "The baseline store rejects 77's transaction and keeps 78's.");

        session.OnRebound(store.Name, null!);
        session.Rebound(78uL);
        Assert(streamed.Count == 2 && store.Waiting == 1, "A removed hook is no longer called; the other still is.");
    }
}
