# Inventory Reservation API

[![CI](https://github.com/husseinbbassam/inventory-reservation-api/actions/workflows/ci.yml/badge.svg)](https://github.com/husseinbbassam/inventory-reservation-api/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

An inventory (stock) reservation API in C# / .NET 10 and PostgreSQL that does not oversell, even when many buyers
want the last unit at the same moment. It implements three ways to guarantee that behind one interface,
tests them with many parallel buyers on a real database, and measures what each one costs.

## The problem

Two buyers ask for the last unit. Both requests read "1 available", both write "reserved", and the shop
has sold something it does not have. In a quiet test this never happens; in a flash sale it does.

The same service also has to get these right:

- An order with several items is reserved as a whole or not at all, and overlapping orders must not deadlock.
- Unpaid reservations expire, and an expiry may collide with a payment that arrives in the same millisecond.
- Clients retry after a timeout, and a retry must not reserve twice.

## Quick start

Needs Docker.

```sh
git clone https://github.com/husseinbbassam/inventory-reservation-api.git
cd inventory-reservation-api
docker compose up --build
```

The API listens on `http://localhost:18473`. In a POSIX shell (on Windows, Git Bash):

```sh
# 10 units arrive
curl -X POST localhost:18473/stock/TSHIRT-M/receipts \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: delivery-1' -d '{"quantity": 10}'

# Reserve 2 of them for 10 minutes
curl -X POST localhost:18473/reservations \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: order-1' \
  -d '{"lines": [{"sku": "TSHIRT-M", "quantity": 2}], "ttlSeconds": 600}'

# Paid: ship it (use the id from the previous answer)
curl -X POST localhost:18473/reservations/<id>/confirm

curl localhost:18473/stock/TSHIRT-M
curl localhost:18473/ledger/drift   # [] means the counters match the ledger
```

Choose a strategy with `STRATEGY=pessimistic docker compose up --build` (or `optimistic`; the default is `atomic`).

## API

| Request | Answer |
|---|---|
| `POST /stock/{sku}/receipts` | Adds stock. Needs `Idempotency-Key`. |
| `GET /stock/{sku}` | `onHand`, `reserved`, `available` |
| `POST /reservations` | Reserves 1 to 50 lines. Needs `Idempotency-Key`. 201 new, 200 repeated, 409 not enough stock, 422 key used for another order, 503 too much contention (optimistic only) |
| `GET /reservations/{id}` | State: `pending`, `confirmed`, `released` or `expired` |
| `POST /reservations/{id}/confirm` | Ships the units. 409 if expired or released |
| `POST /reservations/{id}/release` | Gives the units back. 409 if already confirmed |
| `GET /ledger/drift` | SKUs whose counters differ from the ledger; normally empty |

`ttlSeconds` is optional: 15 minutes by default, 24 hours at most.

## How it works

`stock_items` holds two counters per SKU, `on_hand` and `reserved`. The three strategies differ in how they
check and change them:

| Strategy | Idea |
|---|---|
| [Pessimistic](src/StockReservation/Strategies/PessimisticStrategy.cs) | Lock the rows, check, update. Others wait. |
| [Optimistic](src/StockReservation/Strategies/OptimisticStrategy.cs) | Read, then update only if the row's version has not changed. Otherwise retry, up to 10 attempts. |
| [Atomic](src/StockReservation/Strategies/AtomicStrategy.cs) | One conditional `UPDATE` that checks and changes together. |

Rows are always locked in SKU order, so overlapping orders cannot deadlock. Every change also appends to
`stock_movements`, an append-only ledger from which both counters can be checked and rebuilt.

[docs/design-notes.md](docs/design-notes.md) explains each decision and its cost.

## Results

64 clients send orders as fast as they get answers. Each value is the median of 5 rounds of 5 seconds, with the
lowest and highest round in brackets. A conflict is an attempt that lost a race and was rolled back.

**Hot item: every buyer wants the same SKU**

| Strategy | Reservations/s | p50 ms | p95 ms | p99 ms | Conflict rate | Gave up (503) |
|---|---|---|---|---|---|---|
| Pessimistic | 283 (258–287) | 167.7 | 614.0 | 930.1 | 0 | 0 |
| Optimistic | 122 (113–124) | 294.6 | 875.4 | 974.7 | 87.8 % | 29.0 % |
| Atomic | 303 (291–308) | 173.3 | 459.5 | 670.6 | 0 | 0 |

**Spread out: 1 random SKU out of 1,000**

| Strategy | Reservations/s | p50 ms | p95 ms | p99 ms | Conflict rate | Gave up (503) |
|---|---|---|---|---|---|---|
| Pessimistic | 2635 (2589–2749) | 23.7 | 32.4 | 37.6 | 0 | 0 |
| Optimistic | 2491 (2306–2526) | 24.3 | 36.7 | 57.6 | 3.0 % | 0 |
| Atomic | 3011 (2995–3106) | 20.7 | 28.9 | 34.1 | 0 | 0 |

**Basket: 3 random SKUs out of 100 in one order**

| Strategy | Reservations/s | p50 ms | p95 ms | p99 ms | Conflict rate | Gave up (503) |
|---|---|---|---|---|---|---|
| Pessimistic | 1553 (1511–1572) | 27.3 | 113.3 | 262.8 | 0 | 0 |
| Optimistic | 934 (909–988) | 30.0 | 298.8 | 489.6 | 65.1 % | 2.1 % |
| Atomic | 1838 (1809–1868) | 21.9 | 92.9 | 242.3 | 0 | 0 |

**Sold out: the hot item with no stock left, so every answer is a rejection**

| Strategy | Rejections/s | p50 ms | p95 ms | p99 ms |
|---|---|---|---|---|
| Pessimistic | 1350 (1243–1366) | 59.1 | 79.6 | 90.6 |
| Optimistic | 5049 (4381–5093) | 12.4 | 17.6 | 21.6 |
| Atomic | 4180 (4082–4233) | 14.9 | 20.7 | 24.7 |

What stands out:

- **One hot row is the bottleneck, whatever the strategy.** The best result on the hot item is about a tenth of the
  spread-out one. Orders for the same row commit one after another, and each commit waits for the disk.
- **On the hot item, atomic and pessimistic are close** (303 against 283 per second). Atomic has clearly lower p95 and p99.
- **Optimistic does badly under contention.** On the hot item, 29.0 % of the buyers were turned away with 503
  although there was plenty of stock.
- **After the item sells out, pessimistic is the slowest**, because every buyer still queues for the lock just to hear "no".

### Which strategy when

| Choose | When |
|---|---|
| **Atomic** | By default. It reserved the most in all three selling scenarios. The rule must fit in one `UPDATE`. |
| **Pessimistic** | The decision needs code or several rows, for example "at most 2 per customer" or choosing a warehouse. It keeps up under contention. |
| **Optimistic** | Conflicts are rare, or time passes between reading and writing, such as a user editing a form, when a lock cannot be held. Avoid it for flash sales. |

### Method and caveats

- **Hardware:** Intel Core i7-12700F (12 cores, 20 threads), 16 GB RAM, Kingston SNV3S1000G NVMe SSD, Windows 11,
  balanced power plan.
- **Software:** .NET 10.0.14 on Windows; PostgreSQL 18.1 in Docker Desktop (WSL 2). Default database settings except
  `max_connections=200`. Every commit is flushed to disk. The API uses up to 50 database connections.
- **Fairness:** every run has a new database and a new API process, and the strategy order rotates between rounds. Each
  run ends with a check that the counters match the ledger and that PostgreSQL saw no deadlock.
- **One desktop PC ran everything:** load generator, API and database. Memory was tight, with 2.2 to 2.6 GB free during
  the run, and normal desktop programs were open. Other projects were being built on this PC the same day; they were
  paused for the run, and no other container was running.
- **Use the numbers to compare strategies, not to predict production.** A real network makes each round trip longer,
  which costs the strategies with more round trips more.
- **Unexplained slowdowns outside this run.** In two other runs, one `basket` round collapsed for two strategies in a
  row. In a full run with crash safety off, atomic fell to 89 orders per second (2,004 to 2,257 in its other rounds) and
  pessimistic to 602 (1,658 to 2,006). In a one-second check with crash safety on, while other work ran on the PC,
  optimistic fell to 28 and atomic to 450 (medians above: 934 and 1838). The strategies share neither a database nor an
  API process, which points to a stall of the whole PC, but the cause was not found. A repeat of 36 `basket`
  measurements with crash safety off and the 15 published ones showed no collapse.
- **Closed loop:** a client waits for its answer before it sends the next order. Latency under a fixed arrival rate
  would look worse once the system is overloaded.

Every round is in [docs/benchmark/runs.csv](docs/benchmark/runs.csv), and all ranges are in
[docs/benchmark/summary.md](docs/benchmark/summary.md). To repeat the test (about 8 minutes):

```sh
dotnet run -c Release --project bench/StockReservation.Bench
```

Options: `--rounds`, `--seconds`, `--clients`, `--scenario hot|spread|basket|sold-out`, `--out <folder>`. By default it
overwrites the files in `docs/benchmark`.

## Tests

Needs the .NET 10 SDK and Docker; the tests start their own PostgreSQL.

```sh
dotnet test
```

They cover, for every strategy where it matters:

- 300 parallel buyers for 40 units of one item: never more than 40 sold
- 400 overlapping multi-item orders, mixed with confirms, releases and expiry: no deadlock
- 300 confirms aimed at the moment of expiry: each reservation ends exactly once, and its stock moves once
- parallel requests with the same idempotency key: one reservation

Two control tests show that the harness can fail: an unprotected read-then-write strategy oversells under the
same load, and opposite lock orders deadlock.

## Limitations

- No authentication, and no rate limiting. Do not expose it to the internet as it is.
- One PostgreSQL database is the single source of truth. An order cannot span several databases or warehouses.
- An overdue reservation holds its units until the next sweep, about a second later.
- An order is all or nothing; there are no partial reservations or back orders.
- Closed reservations, idempotency keys and ledger rows are never archived, and the drift check reads the whole ledger.
- The schema is created at startup. There is no migration tool for later changes.

## License

[MIT](LICENSE)
