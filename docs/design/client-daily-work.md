# The game's daily jobs on a display client (2026-12-06, design note)

## Why

Suite 8 two-social-cut (run 20261206-035458): client 1's game stopped answering at about 18:21:12.7 UTC. That was about 3 s
after game midnight (day 5 23:59 → day 6 00:03), and its ring re-arm got no answer. The bridge closed and the game
was killed. Nothing named what the simulator thread was doing. The stuck check that hung client 3 twice in the same
suite is a daily job too. So Main asked for every daily or day-change callback that still runs on a display client,
gated where it plans, routes or simulates, and for stall words that name the alarm being run.

## The daily jobs, and what a client does with each

A subagent surveyed the engine's alarm-driven daily work (`AlarmManager` daily alarms, day-passed and midnight
callbacks, aging, bills, the lot manager's daily work) against our existing gates. The times are the engine defaults;
tuning can move them.

**Already the server's on a client, before this change:**
- the stuck check (stuck-check gate, PRs 384 and 385);
- the pushes that send Sims home or to venues (authority gate, slice 6), which covers curfew and party moves;
- service and role NPCs (world services, spawn gate);
- story progression (its timer is off on a client);
- the aging loop (lifecycle gate).

**Gated by this change (one gate, `AuthorityHook.SkipDailyWork`):**

| Job | When | What it does | Why it is the server's |
|---|---|---|---|
| Venue cleanup (`LotManager.CleanUpLotsAndInventories`) | 3:00 | Cleans and destroys objects on every lot that isn't the player's, empties fridges, seeds NPC inventories, arms every Sim's stuck check, picks the day's hot spots. The heaviest whole-world job. | It changes objects and Sims the server owns, and it is where the stuck checks are armed. |
| Alien visit (`AlienUtils.AlienVisitationCallBack`) | one of 0:00 to 3:00, with the expansion | Makes an alien visitor or abduction and sends it to a lot. | It makes a Sim and routes it. |
| Pet pool refill (`PetPoolManager.AlarmCallBack`) | from 0:05 | Makes new pet Sims' descriptions (genetics, outfits: slow). | It makes Sims. |
| Adoption pool refresh (`PetAdoption.RefreshCallBack`) | 0:00 | Drops adoption-pool pets and asks for new ones. | It changes the pool the refill fills. |

**Left alone, with the reason:**
- **Relationship decay at 0:00** walks every relationship once, without yielding. It changes liking values. It plans and simulates nothing. Whether the server should mirror relationships is a separate decision. Gating the decay alone would make a client's values drift the other way.
- **The once-a-day autonomy job at 0:06** purges old family-tree and life-event data and keeps every household's money above a floor. The floor writes the funds field directly, so the money gate never sees it. That is worth its own ticket. It plans and simulates nothing.
- **Aging's day-passed work at 0:06:** the lifecycle gate covers the aging loop. The rest is vacation-world aging and graduation, which are bookkeeping.
- **The client's own household:** object value changes at 0:00 and the bill on billing days. Both are the player's own, presented locally.
- **Magic gnome tricks** (22:00 to 3:00, every 15 min, with the expansion) move a gnome. They live in the objects assembly, outside the fork. Worth a swap only if one is seen in a run.
- **Flags only:** laundry, outdoor trash, the teen hangout and similar. They are cheap.

## The 00:03 hang: what this does and does not settle

Nothing in the survey plans a route on a client around midnight. Hangs measured in seconds on these clients have
been native route searches. The 7.1 s stuck-check search (client 3) is one. The 3.0 s search from the same caller in
the 04:55 dump is another.

The stuck check is armed by the venue cleanup, then fires 20 to 60 game minutes later, up to three rounds. Suite 8's
clients ran fork 374, which has no stuck-check gate. The no-fork swap is not installed beside a fork. So the stuck
check ran ungated on every suite 8 client. Of the jobs above, it is still the best candidate for the 00:03 stop, but
it fits that time only if the cleanup ran near 23:00. That is inference, not evidence. Suite 9 runs fork 374+384 with the stuck-check
gate, and this change stops the cleanup that arms it.

## The change

1. **One gate, `AuthorityHook.SkipDailyWork(work)`,** with a number for each job, in the same style as `SkipStuckCheck`:
   - Off (the server, a solo game): the job runs.
   - Observe: the job runs and is counted.
   - Enforce: the job is skipped.
   - No owned exemption: none of these jobs is about one Sim.
   - Counters: `dailyWorkChecked` and `dailyWorkSkipped` in the authority status.
2. **Fork, slice `daily-work-gate`:** each job's alarm callback asks the gate first. The pet pool refill asks it just
   after it clears its alarm handle, so its state stays the game's own.
3. **No fork, MethodSwap's sixth swap, `InstallDailyWork`:** the same gate in front of the same four static methods.
   - All four or none.
   - Installed with the insert-gate swap and under its switch, and never beside the fork.
   - Status: `dailySwap=`.
4. **Stall words name the alarm (fork, slice `alarm-watch`):**
   - Each alarm callback the alarm manager runs is noted as it starts and ends. That covers inline alarms and yielding
     alarms on their own task.
   - The ring re-arm's stall words gain `alarm:<type.method>.<ms running>`, `slowAlarm:<type.method>.<ms>.<ms ago>`
     (the slowest since the last read) and `alarmsRun:N`.
   - The method is named only when the words are read, so each alarm costs two counter writes.
   - Observation only, in every mode, on the server too.

Boundary: the fork choke point (AuthorityHook, as the autonomy and stuck-check gates) and its no-fork MethodSwap twin.
These are per-job gates at each job's own entry, not at a call site. A single gate on the alarm manager would have to
name the jobs by text and would stop every alarm.

## What it does not cover yet

- **Without the fork, only the swapped jobs are named.** The watch sits inside the alarm manager's loop, which has no
  swap. The no-fork swaps note their own game method around its run instead. That covers the stuck check and the four
  daily jobs, the suspects for a midnight stop, so `alarm:` reads `RunStuckCheckHelper.RunStuckCheck.<ms>` there. Any
  other alarm is unnamed without the fork.
- **A stall that never returns is named only if the re-arm is answered.** Suite 8's was not: the simulator thread
  answers the re-arm, and it was the thread that stopped. The words name a long stall that ends, and the slowest alarm
  since the last read. A stop that never returns needs the name where a thread other than the simulator's can read
  it. That means the native stall watch (SimLink) copying a word the mod sets, which is a native change and a
  follow-up.

## How to check

- Suite 9 and later, on each client:
  - the authority status shows `dailyWorkSkipped` rising at 3:00 (Enforce), and `stuckCheckSkipped` stays near zero
    once the cleanup no longer arms checks;
  - `dailySwap=skipped:fork` beside the fork, `on` without it;
  - a re-armed ring's words carry `alarm:` and `slowAlarm:` words.
- No client hang between 23:00 and 3:30 game time. If one comes, the words name its alarm, or show that no alarm was running.
