# The walker-counter copy is for the client that met the driver mid-life (2026-12-06, design note)

## What the suite showed

Suite 13 late-join-bed (run 20261206-105604; motion `111720`, `111720-c2`, `111720-c3`). Client 1 restarts and joins
while Pablo relaxes in bed, with the server paused. Then Pablo gets up.

- **The server** (00:17:23): the BedRelax request `R 3551080421` ran its whole path in 26 ms (BecameIdle, StateEntered
  3551080421 and then 874216223). The get-up `R 750814861` followed at 23.627 and the get-up ended at 26.548.
- **Client 1, the joiner:** the same path in 32 ms. Its get-up ended at 26.771.
- **Clients 2 and 3, already in the session:** `R 3551080421` played a 2 s path (23.77 to 25.67 and 25.79). Their
  machines entered 3551080421 and 874216223 again after the get-up was requested, and the get-up ended at 28.56 and
  28.72, 2 s after the server's. Meanwhile the standing idle (R at 26.75) started on a copy still in the bed machine,
  so the get-up's root motion played under it. That is client 3's 0.22 m slide. Client 2 had the same machine path; its
  slide stayed under the threshold.

So the history replay was right: the joiner matched the server. The two clients that diverged were the ones that
followed the driver live.

## What they had in common

Clients 2 and 3 had acquired the bed driver from its live `A|` line at 00:15:05 and followed every line after it. At
the join (00:16:49.770) all three clients received the same `AW|546455603|384044186|…|2:0:3:11|…`, the server
driver's walker counters (option C, `SacsWalkerCopy`).

- The server reads and rings an `AW|` line for a driver it introduces to a client (the join's history, its last page).
- The ring goes to every client, and every client wrote the counters onto its copy.
- Option C exists for a copy that meets a driver mid-life: it copies the counters instead of counting from 0. A copy
  that followed the driver from its `A|` line has counted every request and EnterState itself, in step with its own
  machine.
- The server's counters are read on the server's tick, at the server machine's point. The copy's transitions run later:
  the stream delay, and here also the pause, which held the copy's 874216223 transition until 00:17:22.97. Written
  onto a live copy, the counters count those transitions twice. The keyed picks (tier 3, site A', item 3) then differ
  from the server's, and the copy's relax request took another path.

The double count is inferred: no log has the copy's own counters before the write. The divergence is not inferred. The
two live clients that took the line diverged together, and the joiner matched the server.

## The change (ISacsProxy replay, the `AW|` line)

A client writes an `AW|` line only onto a copy that met the server driver mid-life (`WalkerCopyLine.TakesCopy`):

- one it acquired from the join history (its kept `A|` line carries the history's sequence 0);
- one that borrowed the client's own driver;
- one with no kept acquire line, as before;
- once per acquire. A later `AW|` for the same mapping is another client's join, and the copy follows live by then.
  Releasing the mapping forgets it.

A copy this client acquired live skips the line (`awFollowed` in the walker-copy status). The server is unchanged and
still rings the line once for everyone.

## Not this change

- The residual of option C (keyed Random evaluates between a write and the copy's next request) is unchanged.
- The re-resolve carry (`SacsSeedCopy.Apply` → `SacsWalkerCopy.Carry`) is unchanged.

## How to check

The next late-join-bed:

- clients 2 and 3 replay the relax request in the server's time and enter the get-up within the stream delay;
- no client-only slide under `e9a2077ed45629ff:2083806798`;
- the walker-copy status shows `awFollowed` > 0 on the clients that were already in the session, and `awApplied` on
  the joiner.
