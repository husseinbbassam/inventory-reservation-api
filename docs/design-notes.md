# Design notes

Each section states a decision, the reason, and what it costs.

## 1. What "never oversell" means here

Every SKU has two counters: `on_hand` (units in the warehouse) and `reserved` (units promised to open
reservations). A buyer may take `on_hand - reserved`. The rule is `reserved <= on_hand`, always.

A bug breaks this rule when two requests read the same free quantity and both act on it. The check and
the change must therefore behave as one step. The three strategies are three ways to get that.

The table also has a `CHECK (reserved <= on_hand)` constraint. It is a safety net, not the mechanism.
It would not catch a lost update, where two buyers both write "reserved = 1" and both believe they own
the unit: the counter looks fine, but two units are promised. The control test
`The_same_load_oversells_when_the_strategy_reads_then_writes_without_protection` shows exactly this.

## 2. The three strategies

All run in a READ COMMITTED transaction and differ only in how they reserve (`src/StockReservation/Strategies`).

**Pessimistic.** `SELECT ... FOR NO KEY UPDATE` locks the rows, C# checks them, then they are updated.
Buyers of the same item queue on the lock. Easy to reason about, and the check can be any code, because
nothing can change under it. The cost is one more round trip to the database while the lock is held, and
even a buyer who gets "sold out" has to queue for the lock first.

`FOR NO KEY UPDATE` instead of the better-known `FOR UPDATE`: it is the lock a normal `UPDATE` of these
columns takes. It still blocks other buyers, but not the foreign key checks of other transactions.

**Optimistic.** Read without a lock, remember `version`, then `UPDATE ... WHERE version = <what I saw>`.
Zero rows updated means somebody was faster: roll back, wait a random moment, try again, at most 10
times. After that the API answers 503 and nothing is reserved. The random wait matters: without it, the
losers of one race would all come back together and race again.

A conflict is not the same as "sold out". On a busy item with plenty of stock, buyers still conflict,
because any change to the row changes its version.

**Atomic.** `UPDATE ... SET reserved = reserved + n WHERE on_hand - reserved >= n`. The check is part of
the write. If the row is locked, PostgreSQL waits, then *re-evaluates the WHERE clause on the new version
of the row* before writing. That behaviour of READ COMMITTED is what makes the statement safe. The cost:
the rule has to be expressible in SQL.

## 3. Why there are no deadlocks

A deadlock needs a cycle: I hold A and want B, you hold B and want A. If everybody takes locks in the
same order, no cycle can form. Every transaction here follows one order:

1. the reservation row,
2. stock rows, sorted by SKU.

Three details make this true in practice:

- **One statement per SKU.** A single `UPDATE ... WHERE sku = ANY(...)` does not promise in which order it
  locks rows. The updates are separate statements in sorted order, sent together in one batch.
- **The same sort order on both sides.** C# sorts with `StringComparer.Ordinal`. A database collation such
  as `en_US` would sort `a-1` and `A-2` differently, so the column uses `COLLATE "C"` (byte order), and
  SKUs are limited to ASCII, where both orders are identical.
- **The optimistic strategy needs it too.** It reads without locks, but its updates hold row locks until
  commit.

The code does not catch or retry deadlock errors, on purpose. If the ordering were wrong, the tests
would fail with error 40P01 instead of hiding it. A control test shows that opposite orders do deadlock.

## 4. Multi-line orders

One order is one transaction. If any line fails, the transaction rolls back, and the earlier lines with
it. No compensation code is needed, because all stock lives in one database. That is also the limit of
this approach: with stock spread over several databases it would need a saga or similar.

## 5. Idempotency

A client that times out does not know whether its order went through, so it must be able to send it again.

- **Reserve** requires an `Idempotency-Key` header. The key is a UNIQUE column on `reservations` and is
  inserted *first* in the transaction. A second request with the same key waits on the unique index until
  the first one finishes: if it committed, the second returns the same reservation; if it rolled back,
  the second proceeds normally. No separate key table or lock is needed.
- **The same key with a different order** gets 422. Returning the old reservation would hide a client bug.
- **A rejected order does not use up its key.** Rejection rolls everything back, so a retry is judged
  again and may succeed if stock has arrived. Some APIs replay the first error instead; here a rejection
  changed nothing, so there is nothing to protect.
- **Confirm and release** need no key. The reservation's state already says whether they happened.

Keys are never deleted in v0.1, so they are remembered for as long as the reservation exists.

## 6. Expiry, and the race with confirm

A background worker sweeps every second. Confirm and expire compete through one condition:
`UPDATE reservations SET status = ... WHERE id = ... AND status = 'pending'`. Row locking makes sure only
one of them sees `pending`. The winner moves the stock in the same transaction; the loser changes nothing.

- **One clock.** Both sides compare `expires_at` with the database's `clock_timestamp()`. Application
  servers with slightly different clocks therefore cannot disagree.
- **`SKIP LOCKED`.** The sweeper skips rows that a confirm is working on, and two service instances can
  sweep at the same time without waiting for each other.
- **A late confirm is refused** even if the sweeper has not run yet. Until it does, the units stay
  reserved. The error is on the safe side: for about a second the shop may sell too little, never too much.

## 7. The ledger

`stock_movements` gets one row for every change to a counter, in the same transaction as the change. A
trigger rejects UPDATE, DELETE and TRUNCATE.

- **Why keep counters as well?** Summing the ledger on every order would be slow, and there would be no
  single row to lock. The counters are the fast answer; the ledger is the evidence.
- **Check:** the view `stock_drift` lists SKUs where the two disagree; `GET /ledger/drift` returns it.
- **Repair:** `SELECT rebuild_stock_from_ledger();` rewrites wrong counters from the ledger. It locks the
  stock table while it runs, so it is an operator's tool and has no HTTP endpoint.

The trigger protects against mistakes, not against a database owner who disables it. The check reads the
whole ledger, so it slows down as history grows; periodic snapshots would be the next step.

## 8. What was left out, and why

- **No ORM.** The SQL is the subject of this project, so it is visible. Npgsql is the only runtime
  dependency.
- **No Redis or message queue.** The final decision must be made where the stock is stored. A cache or
  queue in front can reduce load, but it adds a second truth, and nothing measured here called for one.
- **No repository, mediator or domain layers.** There are two services and one real point of variation,
  the reserve strategy. That is the only interface.
- **Not SERIALIZABLE isolation.** It would also be correct, with retries on serialization failures. That
  makes it another optimistic strategy, with conflicts detected by PostgreSQL instead of a version column.

## 9. How the claims are tested

The tests use a real PostgreSQL in a container, because locking is exactly what a fake would get wrong.
Each test has its own database.

A concurrency test that passes proves little unless it could have failed. So there are two controls: an
unprotected strategy that oversells under the same load, and opposite lock orders that deadlock.
Tests can show the presence of bugs, not their absence; the argument for correctness is in sections 2, 3
and 6, and the tests check that the code matches it.

## 10. What the benchmark can and cannot say

The numbers and the method are in the [README](../README.md#results). Three points are worth knowing:

- **Crash safety must be on.** Testcontainers starts PostgreSQL with `fsync`, `synchronous_commit` and
  `full_page_writes` off, which is fine for tests. In a benchmark it hides the cost that matters most here:
  the stock row stays locked while the commit waits for the disk. A first run had this mistake and was thrown
  away. The load test now switches all three on and refuses to start if they are off.
- **Why the hot item is slow.** Only one transaction at a time can hold the row lock, and it holds it until its
  commit is on disk. More clients or a faster API do not help; they only make the queue longer. Ways out are to
  split the item's stock over several rows, or to reserve for several buyers in one transaction. Both add
  complexity and are not part of v0.1.
- **Why optimistic is fastest when sold out.** It finds out with one plain read. Atomic needs its update plus a
  second query to tell "sold out" from "unknown SKU". Pessimistic has to wait for the row lock first.

The explanations come from how the code and PostgreSQL work. The benchmark measured the totals, not each part.
