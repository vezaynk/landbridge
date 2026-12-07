# LiveSet frozen public API (build phase 1)

The public API of `src/LiveSet` is frozen while the three packages are built in parallel. It is the code itself; this
note lists where things are and the rules. Spec: `docs/liveset-spec.md`. Design note: `docs/liveset-design-note.md`.

## Files (`src/LiveSet`)

| File | Types |
| --- | --- |
| `Contracts.cs` | `SyncBatch<TRow,TKey>`, `ILiveSync<TRow,TKey>`, `ITxFence<TTxToken>` (§5) |
| `Sources.cs` | `LiveSourceRef` (pool key, equality by `Key` only), `LiveSource<TRow,TKey>` (sync + fence + seed capture), `ILiveSourceFactory<TRow,TKey>` (connector extension point), `LiveSeed<TRow>`, `LiveSeedRow<TRow>` (§8.3) |
| `Status.cs` | `ILiveStatus` (§6.1; `PendingCount` is 0 for collections) |
| `Tables.cs` | `ILiveTable<TRow,TKey>`, `LiveItem<TRow>`, `ILiveCollection<TRow,TKey>`, `ILiveCollectionLease<TRow,TKey>`, `ILiveCollectionSource<TRow,TKey>`, `ILiveTableSeeding<TRow>` (§4.2, §6.2, §8.3) |
| `Transactions.cs` | `LiveTransactionState`, `LiveTransaction` (internal `SetState`/`TryComplete`/`TryFail`), `MutationContext<TRow,TKey>` (internal ctor; `WaitForTxAsync<TTxToken>` finds the fence by token type), `LiveIdentityChangedException` (§6.2) |
| `Identity.cs` | `ILiveIdentity` (scoped stream of `ClaimsPrincipal`), `FixedLiveIdentity` (§4.4) |
| `ReactiveVar.cs`, `LiveQueryExtensions.cs` | `ReactiveVar<T>`, `DistinctRecords`, `Filter` with 1–3 reactive variables (§7), implemented |
| `Registration.cs` | `AddLiveSet()`, `LiveSetBuilder.AddTable<TRow,TKey>(keySelector, configure)`, `LiveTableBuilder` (`Source`, `VisibleWhen`, `OnInsert/OnUpdate/OnDelete`, `Comparer`, `FenceTimeout`, `Persist(JsonTypeInfo)`), `LiveTableOptions` (registered as singleton) |
| `LiveSetRegistration.cs` | internal; throws on a duplicate table registration or a missing source |
| `Testing/InMemoryLiveSync.cs`, `Testing/InMemoryLiveSource.cs` | in-memory source and factory, implemented; `.InMemory(source)` builder extension |

## Decisions the spec left open

- **Connector extension point.** A connector implements `ILiveSourceFactory<TRow,TKey>` and exposes builder extensions
  that call `LiveTableBuilder.Source(sp => factory)`. The pool keys collections by `LiveSourceRef` (string key, stable
  across processes, no secrets); `State` carries what `Create` needs (Electric: the `ShapeDefinition<TRow>`).
- **Fence lookup.** `LiveSource.Fence` is an untyped `ITxFence<TTxToken>`; `MutationContext.WaitForTxAsync<TTxToken>`
  casts. Electric uses `ulong`, in-memory uses `long`.
- **Seeds.** `LiveSource.CreateSeed()` captures rows with the source's own row ids plus a resume token; the table fills
  in `SourceKey`. With `VisibleWhen`, a table seeds only visible rows and drops the token (the seed would otherwise
  carry hidden rows to the browser and an incomplete shape to resume). `ILiveTableSeeding.TrySeed` is honoured only for
  a matching source key and only if the pool has no collection for it yet.
- **Identity.** Core depends only on `ILiveIdentity`. `AddLiveSet()` registers `FixedLiveIdentity` (anonymous) with
  `TryAddScoped`; `LiveSet.Blazor` replaces it with an `AuthenticationStateProvider`-backed one.
- **Handlers** get scoped services through `MutationContext.Services`.

## Rules

- Don't change a public signature in `src/LiveSet` on your own. If one is wrong or missing, stop and report the exact
  change you need; the orchestrator applies it for everyone.
- Each agent edits only its own `src/<Package>` and `tests/<Package>.Tests`. `ElectricSql`, `ElectricSql.Blazor`,
  `landbridge.slnx` and `docs/` are off limits.
- Build and test with a private artifacts path (`--artifacts-path <your dir>`) so parallel builds don't collide.
- 0 warnings (warnings are errors, `AnalysisLevel latest-recommended`), XML docs on every public member, both
  `net8.0` and `net10.0` for libraries.
