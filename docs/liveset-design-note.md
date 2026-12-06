# LiveSet design note: `Shape<TRow>` deltas, fence ordering, `where` forms

Spec §12.1. Verified against `src/ElectricSql` as of 2026-12-05 and a live Electric 1.8.1 (`electricsql/electric:latest`)
with Postgres 16. Findings marked **Change** require spec or `ElectricSql` updates; they are folded into the spec.

## 1. Delta extraction (spec §9.1)

### 1.1 How `Shape<TRow>` versions and publishes

- `CommitState()` (`Shape.cs`) builds every published state: `Version = previous + 1`, `Changes` = everything
  accumulated in `_pendingChanges` since the last publish, `IsReset` = whether a must-refetch happened in between.
  The initial state is version 0 with no changes and is never published.
- A state is published only when a batch completes (up-to-date, or subset-end while the stream is up to date) and
  something changed. A multi-chunk catch-up is therefore one version.
- Publishing runs inside `ProcessAsync`, which the stream calls under its `_processLock`, one batch at a time.
  `Notify` calls each observer's `OnNext` synchronously, outside the shape's `_gate`.
- Two writes replace `_current` *without* a new version and without notifying: must-refetch (same version, empty
  changes, `IsReset`, not up to date) and idle-stale (same version, not up to date). Neither changes `Value` relative to
  what observers already have except must-refetch, whose replacement content arrives as the next version with
  `IsReset = true`.

### 1.2 Replay and ordering for a new subscriber

- `Subscribe` adds the observer and reads `_current` under the same `_gate` that a publish holds while it snapshots
  observers and commits the next state. So a new subscriber either is in the next publish's observer list (and
  `_current` is the version before it), or it isn't (and `_current` already is that version). It cannot fall between
  two versions.
- It then replays `_current` (if up to date, errored, or published and not mid-refetch) from the subscribing thread.
  That replay can race the next publish from the stream thread; `ObserverBox` drops any version not greater than the
  last one delivered, so the observer sees either `v, v+1` or just `v+1`.
- **The replayed state's `Changes` are relative to the version before it**, which this observer never saw. They must
  not be applied.

Conclusion: within one subscription an observer sees strictly increasing versions of one `Shape` instance, and can
skip versions only at the start (replay lost to a newer publish). A shape can't be evicted while the connector is
subscribed (a subscriber counts as usage), but after the connector unsubscribes and later subscribes again,
`ObserveShape` resolves `client.GetShape` afresh and may return a new instance whose versions restart at 1. Version
numbers are therefore only comparable within a subscription. The rule is:

- the first state of every subscription is a rebuild from `Value` (`last` is reset on subscribe, never carried over);
- after that, apply `Changes` only when `Version == last + 1`; on any other version, rebuild from `Value`;
- either way, set `last = Version`.

### 1.3 `Changes` content

- Entries are full rows: partial updates are merged before they are recorded (`Merge`), so `Row` is always complete.
- **Change.** A key can appear several times in one version (inserted then updated during a catch-up, deleted and
  re-inserted, inserted then deleted). `SyncBatch` has separate `Upserts` and `Deletes` lists, which lose that order.
  The connector must collapse per key: for each distinct key in `Changes`, emit an upsert of `state.Value[key]` if
  present, otherwise a delete taking `TKey` from the first entry's `PreviousRow` (a key with no `PreviousRow` was
  inserted within the version, was never in the collection, and deletes nothing). If the key selector gives a
  different `TKey` for `PreviousRow` than for the new row (a table keyed by a mutable column), the old `TKey` is
  deleted too. With a non-unique key selector, a deleted `TKey` that another row in `Value` still has is upserted
  from that row instead (the collection may have held the row that just left). This is O(changes), plus one pass over
  `Value` only when such a delete remains, and always matches `Value`. The spec now states that a key appears at most once across `Upserts` and `Deletes`.
- `Changes` keys are Electric keys (`"public"."todos"/"1"`); `Value` is keyed the same way. `TKey` comes from the
  table's key selector on the row, so the connector needs no key map.
- After a must-refetch, `Changes` holds only post-refetch changes and `IsReset = true`; the connector ignores `Changes`
  and rebuilds from `Value` (spec already says so).

### 1.4 First state and resets cost

The first state an observer receives is a full rebuild from `Value`: O(N) once per subscription. Later versions cost
O(changes). Resets (409, version gap, shape replacement) cost O(N) and go through `EditDiff` with the table comparer.

## 2. Fence ordering (spec §9.2)

### 2.1 What holds

- In `ProcessAsync`, `Notify(observers, state)` runs before `_txIds.CommitBatch()` (in the `finally`). `CommitBatch` is
  what resolves `WaitForTxIdAsync` waiters, and their continuations run asynchronously
  (`RunContinuationsAsynchronously`).
- So if the connector applies the batch to its `LiveCollection` synchronously inside `OnNext`, and the collection's
  `SourceCache.Edit` notifies the scoped tables synchronously (DynamicData does), every table has the synced row
  before any fence continuation runs. The ordering rule holds. The connector must not insert `ObserveOn`, a scheduler
  or any queue between `OnNext` and the edit; a test pins this.
- If a change for the txid was ignored by the shape (a bad row that failed to deserialize, a changes-only update for
  an unknown key), the txid still resolves. The table then shows the synced row (unchanged), which is correct.

### 2.2 Gap: txids are only resolved from change messages

Verified live: snapshot rows carry no `txids` header; only live log entries do (`"txids":[747]`, equal to
`pg_current_xact_id()` of the writing transaction). The initial response ends with
`{"control":"snapshot-end","xmin":"747","xmax":"747","xip_list":[]}`.

`TxIdTracker` resolves waiters only from change-message txids, and `MustRefetch` calls `ResetAll()`, clearing the
remembered txids. Consequences:

- A write that commits before a shape's snapshot (cold shape, 409 rotation, eviction and re-creation) is never seen as
  a txid; the fence waits until the timeout and the transaction is reported as failed, even though the synced row
  already contains the write.
- A wait that starts after a rotation cleared the remembered txids does the same.

TanStack's Electric collection resolves waits from both txids and snapshot evidence (`publishEvidence(newTxids,
newSnapshots)`): a txid is visible in a snapshot when `txid < xmin`, or `txid < xmax` and not in `xip_list`.

**Change (ElectricSql), done.** Subset snapshots are excluded, since they only cover their subset. `Shape<TRow>` records `snapshot-end` metadata (already parsed as `SnapshotMetadata` with
`IsVisible`) with the batch, and `CommitBatch` also resolves waiters whose txid is visible in a snapshot committed in
that batch. `WaitAsync` checks the most recent committed snapshot too, so a wait that starts later still resolves.
Snapshot evidence survives `ResetAll()` only once the new snapshot arrives, which is the point. Added to spec §9.5.

## 3. `where` forms (spec §9.3)

Tested against Electric 1.8.1 with rows `(1,u1,tA) (2,u2,tA) (3,u3,tB) (4,u4,tC)`:

| `where` | params | rows |
| --- | --- | --- |
| `owner_id = $1` | `u1` | 1 |
| `owner_id = $1 OR team_id = ANY($2)` | `u1`, `{tA,tB}` | 1, 2, 3 |
| `team_id = ANY($1::text[])` | `{tA,tB}` | 1, 2, 3 |
| `team_id = ANY($1)` | `{tA,tB}` | 1, 2, 3 |
| `team_id IN ($1, $2)` | `tA`, `tB` | 1, 2, 3 |
| `team_id IN ('tA','tB')` | | 1, 2, 3 |
| `owner_id = $1 OR team_id IN ($2, $3)` | `u4`, `tA`, `tB` | 1, 2, 3, 4 |

All accepted. Recommendation for the spec: use `= ANY($n)` with a Postgres array literal for variable-length lists, so
the `where` text is the same for every user and only the parameters differ. Array literals need element quoting
(`{"a,b","c\"d"}`), so `ElectricSql` ships `PgArray.Literal`, which quotes every element (spec §9.5), rather than leaving
string building to apps.

A row moving between teams inside one combined shape arrives as a single `update` on the same key (verified:
`UPDATE todos SET team_id = 'tB' WHERE id = 2` produced one update message with the changed column), so the
one-shape-per-table invariant keeps moves atomic.

## 4. Transport (spec §9.3)

- Electric 1.8.1 serves HTTP/2 over cleartext with prior knowledge (`curl --http2-prior-knowledge` → HTTP/2 200).
  It does not upgrade from HTTP/1.1 (`--http2` without prior knowledge stays on 1.1). For a direct server → Electric
  connection on a trusted network, configure the named client with `DefaultRequestVersion = HttpVersion.Version20` and
  `DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact`; behind TLS, ALPN negotiates `h2`.
- As noted in spec §9.5, `ShapeStream` must copy those defaults onto the requests it builds, or they have no effect.

## 5. Spec updates made from this note

- §5: a key appears at most once across a batch's `Upserts` and `Deletes`.
- §9.1: collapse rule per key via `state.Value`; the replay and version-restart cases.
- §9.3: `= ANY($n)` with `PgArray.Literal`; HTTP/2 prior-knowledge configuration.
- §9.5: snapshot evidence for txid waits.
