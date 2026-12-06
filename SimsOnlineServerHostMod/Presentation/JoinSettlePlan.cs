// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests.
using System;

namespace SimsOnline.Presentation
{
    internal static class JoinSettlePlan
    {
        // How long the server's Sim has stood still, for the mirror's rest test. The server's Sim is at rest when the
        // STREAM has moved on that long past its last change, not when this client has received nothing for that long:
        // a client behind the stream holds a place from the middle of a clip, hears nothing newer for a while, and
        // would take that place for the rest place (two-chairs 2026-12-05: a seated copy moved 0.49 m to where the
        // server's Sim was 5 s earlier). The stream's time comes from its clock lines, which the server rings also
        // when nothing else happens. Never longer than the wall time. Without stream times (none read yet, or the
        // clock started again) the wall time is all there is.
        internal static long ServerStillMs(long wallMs, long streamNowMs, long movedStreamMs)
        {
            if (streamNowMs <= 0L || movedStreamMs <= 0L || streamNowMs < movedStreamMs)
            {
                return wallMs;
            }

            long stream = streamNowMs - movedStreamMs;
            return stream < wallMs ? stream : wallMs;
        }

        // A consumed join does not cover root motion from the rest of its history clip, nor a clip the stream plays
        // on the object later. A copy on an object (a seat included) reconciles that drift onto the server's place too,
        // but only after the same playback, stillness and animation gates.
        internal static bool ShouldSettle(bool joinDue, bool joinPlayed, bool onObject, bool transformOff,
            TimeSpan copyStill, TimeSpan serverStill, TimeSpan sinceAnimation, TimeSpan settle, TimeSpan animationHold)
        {
            return (joinDue || (onObject && transformOff)) && joinPlayed
                && copyStill >= settle && serverStill >= settle && sinceAnimation >= animationHold;
        }
    }
}
