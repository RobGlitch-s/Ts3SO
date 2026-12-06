// C#2 ONLY (shell). Engine-free; source-linked into DedicatedServer.Tests (Linked\SavedExitReasons.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO engine types.
namespace SimsOnlineServerHost
{
    // The exit reasons a client's copies load with (docs/design/copy-walk-stair-ends.md, "The writer: the save"). A
    // joining client's world is the server's save, and a Sim's exit reasons are saved with it: the reasons of the
    // interaction the server's Sim was running at the save. The game clears them when the Sim's next interaction starts;
    // a copy never starts one (its interactions are the server's), so the client drops them once per world, in client
    // role, as soon as both hold. The world load resets the "done" flag.
    public static class SavedExitReasons
    {
        public static bool Due(bool clientRole, bool inWorld, bool doneThisWorld)
        {
            return clientRole && inWorld && !doneThisWorld;
        }
    }
}
