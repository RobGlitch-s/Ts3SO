# The full state resend is for a joiner, not every 10 s (2026-12-06, design note)

## What it is

The server's prop poll (`PollPropVisibility`) keeps per-key state lines that stream on change: H, Pl, Hd, Ou, Qu, Bf,
Rl, Cv, Iv and Us. A full resend sends every key again, whether or not it changed. Two things set it off:

- **A join.** The joiner's history gather asks for a snapshot, and that sets `sStateResendWanted` (e59bd088,
  2026-12-05). The resend's lines follow the history in the joiner's order.
- **Every 10 s of wall time (`FullResendMs`).** The comment calls it "the documented safety net".

## Why the 10 s exists

- **8f0bb264 (2026-10-11):** "Prop visibility (H) is also resent every 10 s, like hands, outfits and
  queues, so a joiner catches up on hidden props." At the time a join had no resend of its own, so a joiner waited for
  the next periodic one.
- **e59bd088 (2026-12-05):** the join's snapshot now asks for the resend itself. The 10 s cadence was kept only as a net.

So the job the 10 s was added for is done by the join path. What the net still does each time is repair: it rewrites
every key on every client, whether or not it changed. That is the repair-after-divergence loop AGENTS.md rules out.
Anything it quietly fixes is a stream defect, and the fix belongs at that defect.

## What it costs

Suite 14 (run 20261206-123506): every 10 s, all three clients had a 200-600 ms frame at the same moment, with H and Pl
lines leading. PR 442 removed the per-line Sim scan. The burst itself is still about 250 H/Pl lines per client every
10 s, and the hold, ordering and drain work run for each one.

## What the flag also drives (kept, on its own clock)

The resend flag gated three other things that aren't line resends:

1. **`FindInventories`:** finding new inventories to watch.
2. **`FindUses`:** finding new objects in use to watch.
3. **The list-pick retest of held menu refusals (`RetestRefusals`).**

These are polls of the server's own game, not repairs of a client. They keep a 10 s wall-clock cadence of their own
(`ScanMs`). The scans are server-side only and add no line unless something changed.

## The one case the net still covers: a prop line before its object

A client applies H and Pl lines through `ReplayObject`. When the client has no copy of the server's object yet (it
hasn't been created, matched or aliased), the line is skipped (`propsUnresolved`, skip sites 6851 and 7103). Until now
the next 10 s resend brought the state again. Without it, the state would wait for the next change.

**The fix belongs at the client's prop seam, not in a resend.** The client keeps the newest skipped H and Pl line for
each server object (`HeldPropLines`). A newer line for the same key supersedes the held one. At each batch end, a held
line whose object (and, for Pl, whose parent) now resolves is applied once. The check reads the alias table and the
object table, not the Sim scan. This is the latest state per key held until it can apply, the same shape as the
stream's other holds. It isn't a timeout, a tolerance or a repair: it applies exactly the server's line, once. The hold
is bounded (256 keys, oldest out).

Not held:

- T, Tx, B and U: these are events, not state, and their order matters.
- A bone placement (Pl with `bone=1`): its offset comes in the B line.

## Conversations a client's save holds (conv-save-stale, suite 15)

The resend's Cv pass also states absence: a self-pair end (`Cv|X|X|0|...`) for each target Sim the server reads
holding no conversation (`ConversationPublisher.Pass` with `resend`, and the late-join snapshot in `BoundaryState`).
That is how a client drops a conversation its save loaded after the server's Sims had ended theirs.

A client gets that conversation from its save, so it holds it when it joins, and the join's resend ends it. Nothing
else can give a copy a conversation that no Cv line names: a client runs no interactions, and a Sim that becomes a
target later gets its absence in its first pass as a target.

conv-save-stale seeded the conversation on client 1 after client 1 had joined, and waited for the 10 s rewrite to end
it. With that rewrite gone it failed in suite 15 (20261206-141458: `absenceDetached` 0 -> 0). The scenario now seeds
and then rejoins (`rejoin:warm`: only the controller restarts, so the game keeps the seeded conversation). The join's
own resend must end the conversation. That is the real case, tested through the path that handles it.

## How to check

- **Telemetry:**
  - server status: `stateResends=N/join:M`, where N should equal M (plus the first poll), and `scans=`;
  - client replay status: `propsHeld=` and `propsHeldApplied=`.
- **Suite:**
  - no client long frames at a 10 s cadence;
  - fridge-snack, carry-paper, sleep-bed, dj-booth and stairs-sit: no prop shown wrong (hidden, parent) in the client
    compare;
  - late-join scenarios still show the joiner's props right, which the join's resend carries.
