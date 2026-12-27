# Changelog

## [0.1.14](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.13...nuget-v0.1.14) (2026-12-27)


### Features

* **liveset:** TryDelete, for a row that may be gone ([#512](https://github.com/vezaynk/landbridge/issues/512)) ([1a5a9f7](https://github.com/vezaynk/landbridge/commit/1a5a9f7775637c1c0db3486cc95aaad5ffee6754))

  ```csharp
  // false, rather than an exception, when someone else deleted the row first
  if (presence.TryDelete(userId, out var tx)) await tx;
  ```


### Bug Fixes

* **liveset:** views of a shared local table no longer disagree after parallel adds and deletes ([#509](https://github.com/vezaynk/landbridge/issues/509)) ([a390087](https://github.com/vezaynk/landbridge/commit/a390087179531765e40ad9d52c8fa6e074ce8c82))
* **nuget:** packages carry their release notes ([#510](https://github.com/vezaynk/landbridge/issues/510)) ([6c5a56e](https://github.com/vezaynk/landbridge/commit/6c5a56e7f6ba02cb3051a917afb46c672f213743))

## [0.1.13](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.12...nuget-v0.1.13) (2026-12-27)


### Features

* **liveset:** Upsert on local tables ([#507](https://github.com/vezaynk/landbridge/issues/507)) ([e3d5760](https://github.com/vezaynk/landbridge/commit/e3d57608cc5de37cbfc8bf5c7ab6e1a88a76c56a))

  ```csharp
  .AddTable<Presence, Guid>(p => p.UserId, t => t.Local().Public())

  await presence.Upsert(new Presence(userId, page)); // adds or replaces, without a lock
  ```


### Bug Fixes

* **liveset:** keep the server's version of derived rows, and report txids dropped by handlers ([#506](https://github.com/vezaynk/landbridge/issues/506)) ([1aaa557](https://github.com/vezaynk/landbridge/commit/1aaa55728ce1f9a17079ad2df8ade07ec4d1e1df))

## [0.1.12](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.11...nuget-v0.1.12) (2026-12-26)


### Bug Fixes

* **liveset:** hold server copies once, keep Min and Max on a real value, warn about ignored txids ([#502](https://github.com/vezaynk/landbridge/issues/502)) ([47c3dc7](https://github.com/vezaynk/landbridge/commit/47c3dc7dbf917871f15924d6e6ddb69092d7cd72))

## [0.1.11](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.10...nuget-v0.1.11) (2026-12-26)


### Features

* **liveset:** GroupBy with totals that follow the rows ([#499](https://github.com/vezaynk/landbridge/issues/499)) ([d1e6d7a](https://github.com/vezaynk/landbridge/commit/d1e6d7a962e97dbdc41aa839dc01034ada9f9677))

  ```csharp
  issues.GroupBy(i => i.ProjectId, g => g.Select(
      g.Count(), g.Max(i => i.UpdatedAt),
      (projectId, count, lastChange) => new ProjectSummary(projectId, count, lastChange)))
  ```

* **liveset:** handlers can return the transaction id to wait for ([#497](https://github.com/vezaynk/landbridge/issues/497)) ([8125100](https://github.com/vezaynk/landbridge/commit/8125100e1fd2cb116cef5676da4eb7a8a717321b))

  ```csharp
  .OnUpdate(async ctx => (await api.SaveIssueAsync(ctx.Row)).TxId) // was: await ctx.WaitForTxAsync(result.TxId)
  ```


### Bug Fixes

* **liveset:** show late save errors, log dropped exceptions, free per-user shapes ([#496](https://github.com/vezaynk/landbridge/issues/496)) ([a6dfb84](https://github.com/vezaynk/landbridge/commit/a6dfb84ba17a98a03507583e24c9f54ecb6b8666))


### Performance Improvements

* **liveset:** a table keeps each user's rows once instead of three times ([#498](https://github.com/vezaynk/landbridge/issues/498)) ([0824f8b](https://github.com/vezaynk/landbridge/commit/0824f8bd14c496b8db51edcaa4ce21d85b7c0637))

## [0.1.10](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.9...nuget-v0.1.10) (2026-12-26)


### Features

* **liveset:** add Upsert, saved by PostgREST and Supabase tables or by OnUpsert ([#494](https://github.com/vezaynk/landbridge/issues/494)) ([33328bf](https://github.com/vezaynk/landbridge/commit/33328bf840ca540b0615eed79c574dcdee5bf19c))

  ```csharp
  await settings.Upsert(new Setting("theme", "dark")); // adds the row, or replaces the one with its key
  ```

## [0.1.9](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.8...nuget-v0.1.9) (2026-12-25)


### Features

* **liveset:** load rows once with ToListAsync ([#492](https://github.com/vezaynk/landbridge/issues/492)) ([9e8b6a8](https://github.com/vezaynk/landbridge/commit/9e8b6a8ac5bbeddec50318b481c43114f1cca9c8))

  ```csharp
  var open = await issues.Where(i => i.Status == "open").ToListAsync(cancellationToken);
  ```


### Performance Improvements

* **liveset:** many changes at once no longer slow each other down ([#491](https://github.com/vezaynk/landbridge/issues/491)) ([ae5eba8](https://github.com/vezaynk/landbridge/commit/ae5eba8001b74b3f09ac283f1d43c54e6563ea3b))

## [0.1.8](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.7...nuget-v0.1.8) (2026-12-25)


### ⚠ BREAKING CHANGES

* **liveset:** queries take their inputs explicitly ([#487](https://github.com/vezaynk/landbridge/issues/487))

### Features

* **liveset:** local tables that everyone shares ([#488](https://github.com/vezaynk/landbridge/issues/488)) ([acbccbe](https://github.com/vezaynk/landbridge/commit/acbccbebdce772b04f869d20c94b3ea75981d617))
* **liveset:** queries take their inputs explicitly ([#487](https://github.com/vezaynk/landbridge/issues/487)) ([7018e36](https://github.com/vezaynk/landbridge/commit/7018e36b6fb92510f6f529f1010a16185718230d))


### Performance Improvements

* **liveset:** compile a filter once for all users ([#489](https://github.com/vezaynk/landbridge/issues/489)) ([228288d](https://github.com/vezaynk/landbridge/commit/228288d9d122b158a2491ce5c25870ab97c2b6e6))

## [0.1.7](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.6...nuget-v0.1.7) (2026-12-24)


### ⚠ BREAKING CHANGES

* **liveset:** remove duplicate and earlier names ([#484](https://github.com/vezaynk/landbridge/issues/484))
* **liveset:** transactions can be awaited, TryGet, and fewer missing overloads ([#483](https://github.com/vezaynk/landbridge/issues/483))
* **liveset:** one set of names for all connectors ([#482](https://github.com/vezaynk/landbridge/issues/482))

### Features

* **liveset:** one set of names for all connectors ([#482](https://github.com/vezaynk/landbridge/issues/482)) ([2972b1c](https://github.com/vezaynk/landbridge/commit/2972b1c06f0d7ee1cc781b2462f10b3b5ca31436))
* **liveset:** remove duplicate and earlier names ([#484](https://github.com/vezaynk/landbridge/issues/484)) ([2c5e98b](https://github.com/vezaynk/landbridge/commit/2c5e98bf287c7782e266ce7bd513d9b2b48e7507))
* **liveset:** transactions can be awaited, TryGet, and fewer missing overloads ([#483](https://github.com/vezaynk/landbridge/issues/483)) ([24ad8e4](https://github.com/vezaynk/landbridge/commit/24ad8e46e67c0eb7423608311fa2dc52a5728e32))


### Bug Fixes

* **liveset:** the order of query and registration calls no longer changes their meaning ([#481](https://github.com/vezaynk/landbridge/issues/481)) ([5700305](https://github.com/vezaynk/landbridge/commit/5700305e4232f4861a1aa48e6c7cf48acb0363ad))

## [0.1.6](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.5...nuget-v0.1.6) (2026-12-24)


### ⚠ BREAKING CHANGES

* **liveset:** someone else's change to a field you are saving shows once your save finishes, and Value + 1 is no longer added to values that arrive meanwhile.

### Features

* clearer names, with the old ones still working ([#465](https://github.com/vezaynk/landbridge/issues/465)) ([8ccbae1](https://github.com/vezaynk/landbridge/commit/8ccbae1771f5fb0ce37904e162cba955a89359e5))
* everyday code that didn't compile or misled now works ([#464](https://github.com/vezaynk/landbridge/issues/464)) ([ac86043](https://github.com/vezaynk/landbridge/commit/ac86043899ff85f9b013704feaa6ea106da7865f))
* failures that were silent are logged, refused or suggested ([#463](https://github.com/vezaynk/landbridge/issues/463)) ([450c90b](https://github.com/vezaynk/landbridge/commit/450c90b1479ada8419a0bbd7008905b4418de5ba))
* **liveset-postgrest:** PostgREST connector, and Supabase built on it ([#473](https://github.com/vezaynk/landbridge/issues/473)) ([88afe8d](https://github.com/vezaynk/landbridge/commit/88afe8d4303315bd2150ee856ab0ae847f6fa250))
* **liveset-supabase:** Supabase connector ([#471](https://github.com/vezaynk/landbridge/issues/471)) ([3a308a5](https://github.com/vezaynk/landbridge/commit/3a308a53c8a704fc6c6d7e35b2863ccb1e22a375))
* **liveset:** a change costs a query only the rows it touches ([#472](https://github.com/vezaynk/landbridge/issues/472)) ([166bd01](https://github.com/vezaynk/landbridge/commit/166bd017418fbf0451bbffd9a8087b6221398db0))
* **liveset:** a pending update keeps the values it set until it is saved ([#469](https://github.com/vezaynk/landbridge/issues/469)) ([50b72c0](https://github.com/vezaynk/landbridge/commit/50b72c0a314c786e6fcc215126bcff7e3cbf14a8))
* **liveset:** keys of several columns ([#478](https://github.com/vezaynk/landbridge/issues/478)) ([d7ca4ae](https://github.com/vezaynk/landbridge/commit/d7ca4ae56980c97de4d9fa0d62afd1d8a0dfd046))
* **liveset:** read a table's key property from its lambda, and report a Limit the source can't apply ([#470](https://github.com/vezaynk/landbridge/issues/470)) ([e3fb3f3](https://github.com/vezaynk/landbridge/commit/e3fb3f3b06c525089dd32290827dd8e8b4734659))


### Bug Fixes

* **electric:** a query opened during a refill waits for the missing rows ([#468](https://github.com/vezaynk/landbridge/issues/468)) ([cf99ee8](https://github.com/vezaynk/landbridge/commit/cf99ee8493443dd3d371166e9b1c827dd935e260))
* **liveset-postgrest:** a long list of values is read in several requests ([#477](https://github.com/vezaynk/landbridge/issues/477)) ([54975be](https://github.com/vezaynk/landbridge/commit/54975bed33f15db4b45838f03c31f7e4bc51d2dc))
* **liveset-postgrest:** every session reads with its own token ([#480](https://github.com/vezaynk/landbridge/issues/480)) ([3001fa9](https://github.com/vezaynk/landbridge/commit/3001fa915e05d5140d23f9b382cb44e4775636fb))
* **liveset.fetch:** Public() on another connector's table names the option to use ([#476](https://github.com/vezaynk/landbridge/issues/476)) ([de6aa5d](https://github.com/vezaynk/landbridge/commit/de6aa5d40748ddc2074e34c9290ca70b182aa34e))
* **liveset:** the Strict error suggests Filter only for a condition ([#475](https://github.com/vezaynk/landbridge/issues/475)) ([beeee78](https://github.com/vezaynk/landbridge/commit/beeee786b90453fb8210618cabc59d3cd9f5cec7))
* **preview:** a response isn't lost when the server closes right after it ([#467](https://github.com/vezaynk/landbridge/issues/467)) ([3c66a68](https://github.com/vezaynk/landbridge/commit/3c66a687c07c58ca3e43c572398fb3aae1a0014d))

## [0.1.5](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.4...nuget-v0.1.5) (2026-12-23)


### Features

* **blazor:** LiveQuery, LiveRow and LiveValue, and a guide that keeps queries in fields ([#461](https://github.com/vezaynk/landbridge/issues/461)) ([8a11e80](https://github.com/vezaynk/landbridge/commit/8a11e8098a4e219781be7f9c0eaab8e2eb113713))


### Bug Fixes

* **blazor:** no LIVESET001 for variables that outlive a local binder ([#460](https://github.com/vezaynk/landbridge/issues/460)) ([dbfe3fb](https://github.com/vezaynk/landbridge/commit/dbfe3fb3aeb195279e57fae64a8a3909ae847bf4))

## [0.1.4](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.3...nuget-v0.1.4) (2026-12-23)


### Bug Fixes

* **browser-storage:** keep other tabs' rows when saving to localStorage ([#456](https://github.com/vezaynk/landbridge/issues/456)) ([f29c684](https://github.com/vezaynk/landbridge/commit/f29c68422d91d805fbc897d3b7647a331c92bb5e))
* client feedback on shape setup, nullable index lookups and ordering ([#458](https://github.com/vezaynk/landbridge/issues/458)) ([5cbe5b6](https://github.com/vezaynk/landbridge/commit/5cbe5b6c3f19958de0dbee3b551c35d14d593140))
* don't hold a thread at the scope gate while a source keeps posting ([#457](https://github.com/vezaynk/landbridge/issues/457)) ([052de01](https://github.com/vezaynk/landbridge/commit/052de01c228d76d9fa1ec9d659b63552c40b138b))

## [0.1.3](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.2...nuget-v0.1.3) (2026-12-23)


### Bug Fixes

* critical data-loss, crash and deadlock bugs from the 0.1.2 review ([#453](https://github.com/vezaynk/landbridge/issues/453)) ([9da10eb](https://github.com/vezaynk/landbridge/commit/9da10eba92b280e2055710ae0cd6277a5cb83b69))
* stop on-demand tables downloading history and reloading for unrelated edits ([#454](https://github.com/vezaynk/landbridge/issues/454)) ([258f032](https://github.com/vezaynk/landbridge/commit/258f0325774228a6bdc299d0189683ac56dc5b4c))

## [0.1.2](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.1...nuget-v0.1.2) (2026-12-22)


### Bug Fixes

* **liveset-electricsql:** page subset snapshots so the shape proxy accepts them ([#452](https://github.com/vezaynk/landbridge/issues/452)) ([8916ca8](https://github.com/vezaynk/landbridge/commit/8916ca89c836f1ef56fef8f6c4e6416eb1e405ae))


### Performance Improvements

* **liveset:** maintain OrderBy + Limit/Offset windows incrementally ([#450](https://github.com/vezaynk/landbridge/issues/450)) ([c29e2b2](https://github.com/vezaynk/landbridge/commit/c29e2b24289a4bc00a62be502ebf170b37bcdae5))

## [0.1.1](https://github.com/vezaynk/landbridge/compare/nuget-v0.1.0...nuget-v0.1.1) (2026-12-20)


### Features

* **liveset:** add pluggable ILiveIndexer SPI and built-in Ordered, Elements, Prefix, and Trigram client indexes ([#448](https://github.com/vezaynk/landbridge/issues/448)) ([9f421da](https://github.com/vezaynk/landbridge/commit/9f421daf6c9867c8c17e2b795a0042e41a36c4d9))

## [0.1.0](https://github.com/vezaynk/landbridge/compare/nuget-v0.0.2...nuget-v0.1.0) (2026-12-20)


### Features

* **liveset:** add join FK pushdown, manual draft transactions, and AddIndex routing ([#446](https://github.com/vezaynk/landbridge/issues/446)) ([57bd469](https://github.com/vezaynk/landbridge/commit/57bd46950997c15766f0541d3c6f343ec1e17665))

## [0.0.2](https://github.com/vezaynk/landbridge/compare/nuget-v0.0.1...nuget-v0.0.2) (2026-12-20)


### Features

* **liveset:** expand docs, add reactive Where expressions, LiveIndex.By, paced writes, and explicit state machines ([#443](https://github.com/vezaynk/landbridge/issues/443)) ([9a03f27](https://github.com/vezaynk/landbridge/commit/9a03f27b44c725affa5e2ac486eb041cf655cc7a))

## 0.0.1 (2026-12-20)


### Features

* **liveset-fetch:** add direct synced writes (WriteUpsert, WriteDelete, WriteBatch) ([#440](https://github.com/vezaynk/landbridge/issues/440)) ([1fcca77](https://github.com/vezaynk/landbridge/commit/1fcca7727ab4d1ef35c9a2b08adf6b5676550e2f))
* **liveset:** keyed tables, direct LiveSubset queries, and DynamicColumns ([#442](https://github.com/vezaynk/landbridge/issues/442)) ([8ce1b8d](https://github.com/vezaynk/landbridge/commit/8ce1b8dfea33730bda364c22df1f68c9ef2f88a2))
* **liveset:** query-driven sync (OnDemand & Progressive) with Where expression pushdown ([#438](https://github.com/vezaynk/landbridge/issues/438)) ([8af4393](https://github.com/vezaynk/landbridge/commit/8af439336fb9415e54ad2484150974c7092aa2c1))


### Bug Fixes

* **deps:** move past two .NET advisories that fail NuGet audit ([#432](https://github.com/vezaynk/landbridge/issues/432)) ([cb7259e](https://github.com/vezaynk/landbridge/commit/cb7259ebd1cf71e36f981cc0c4c19a99789f0243))


### LiveSet

* add multi-circuit memory and batch fan-out benchmarks ([#427](https://github.com/vezaynk/landbridge/issues/427)) ([#436](https://github.com/vezaynk/landbridge/issues/436)) ([55455e0](https://github.com/vezaynk/landbridge/commit/55455e0b4205baf40349cda2f2573dab9bd4b21b))
* atomic Batch, cross-table transactions, and tombstones ([#403](https://github.com/vezaynk/landbridge/issues/403)) ([67f34f3](https://github.com/vezaynk/landbridge/commit/67f34f304d9b3f5864c1deaff075ca8546437ccb))
* explicit state enums for collection run and table lifetime/switching ([#398](https://github.com/vezaynk/landbridge/issues/398)) ([efa747f](https://github.com/vezaynk/landbridge/commit/efa747f416f74ff11fda7915de041c9466963916))
* fix O(N) per-change costs in queries and local tables ([#410](https://github.com/vezaynk/landbridge/issues/410)) ([d16441b](https://github.com/vezaynk/landbridge/commit/d16441b169fc93dbd69dc4496eca6a766fa43f5c))
* LINQ queries, O(1) LeftJoin/InnerJoin, LiveOrder, and Blazor DX hooks ([#402](https://github.com/vezaynk/landbridge/issues/402)) ([88b1394](https://github.com/vezaynk/landbridge/commit/88b139414f99d0429efbfd2f19057b736b14af85))
* move .Fetch into its own package and refetch through the fence ([#430](https://github.com/vezaynk/landbridge/issues/430)) ([8df6629](https://github.com/vezaynk/landbridge/commit/8df66296d2cd25edcd76faba458459f317a3254d))
* paced mutations (debounce, throttle, queue) ([#412](https://github.com/vezaynk/landbridge/issues/412)) ([042352a](https://github.com/vezaynk/landbridge/commit/042352a92aa322491ee45e68a7bd4d09a18bc6a3))
* per-scope LiveContext replaces ILiveIdentity ([#429](https://github.com/vezaynk/landbridge/issues/429)) ([599b59c](https://github.com/vezaynk/landbridge/commit/599b59c0485d83535490bfdf56b41717b06ead6b))
* scoped source lifetime and local tables (.Local) ([#399](https://github.com/vezaynk/landbridge/issues/399)) ([e1e7e0f](https://github.com/vezaynk/landbridge/commit/e1e7e0fd3ad2d90375c841c1c79386ead9024216))
* share one Fetch pull per source key ([#431](https://github.com/vezaynk/landbridge/issues/431)) ([4ef6c3a](https://github.com/vezaynk/landbridge/commit/4ef6c3aa445c014844caef5605d2c704cded2b58))
* single-threaded scopes with one serial gate ([#421](https://github.com/vezaynk/landbridge/issues/421)) ([477ffa6](https://github.com/vezaynk/landbridge/commit/477ffa6b88a233084636b03c28362ac868efdfc7))
* spec and core package ([#392](https://github.com/vezaynk/landbridge/issues/392)) ([6110b73](https://github.com/vezaynk/landbridge/commit/6110b73bb6465910f415b4be4e42f7c36febfc94))
* switch sources inside the scope gate, create them outside it ([#424](https://github.com/vezaynk/landbridge/issues/424)) ([636d73e](https://github.com/vezaynk/landbridge/commit/636d73eca3ce04e9a33c142f5b83e328fc9c1587))
* tables belong to their scope and own their sources ([#422](https://github.com/vezaynk/landbridge/issues/422)) ([e10bb6c](https://github.com/vezaynk/landbridge/commit/e10bb6cddb7caffe8dced97840b092fb6975ab7a))
* throw on mutations with no handler, as TanStack DB does ([#411](https://github.com/vezaynk/landbridge/issues/411)) ([3fe7000](https://github.com/vezaynk/landbridge/commit/3fe70004fc3702687508568e0fb792a423cbc3d5))


### LiveSet.Blazor

* bundle exhaustive-deps Roslyn analyzer (LIVESET001) ([#405](https://github.com/vezaynk/landbridge/issues/405)) ([a2da408](https://github.com/vezaynk/landbridge/commit/a2da408cd9a86fd066bc45d8332a444fc9dd5b38))
* hooks, render batching, auth identity, prerender seeding ([#394](https://github.com/vezaynk/landbridge/issues/394)) ([6602e92](https://github.com/vezaynk/landbridge/commit/6602e9223ab43f0df55ad135a5254ae0011dec74))
* make prerender seeding trim/AOT-safe ([#408](https://github.com/vezaynk/landbridge/issues/408)) ([#435](https://github.com/vezaynk/landbridge/issues/435)) ([673ca9e](https://github.com/vezaynk/landbridge/commit/673ca9e8a2ddc5217e1daebb35e51eb8be1938b8))


### LiveSet.BrowserStorage

* IndexedDB and cross-tab sync ([#413](https://github.com/vezaynk/landbridge/issues/413)) ([7e539f8](https://github.com/vezaynk/landbridge/commit/7e539f8245c112bd318da06c3002ff8790a309a1))
* local tables in localStorage/sessionStorage ([#400](https://github.com/vezaynk/landbridge/issues/400)) ([9b8f754](https://github.com/vezaynk/landbridge/commit/9b8f754b042e409ba4af9dc61bda6870dc5c0f0e))


### LiveSet.ElectricSql

* Electric connector ([#393](https://github.com/vezaynk/landbridge/issues/393)) ([d5cfa4d](https://github.com/vezaynk/landbridge/commit/d5cfa4d7dd6203c674fb73d5c531260635dcada5))


### ElectricSql

* seeded shapes, HTTP version, snapshot txid evidence, PgArray ([#397](https://github.com/vezaynk/landbridge/issues/397)) ([23a386a](https://github.com/vezaynk/landbridge/commit/23a386a1c28eaf43e0d6e2eef11f6132fb4523fd))


### ElectricSql.AspNetCore

* allow-list shape proxy (MapElectricShapes) ([#396](https://github.com/vezaynk/landbridge/issues/396)) ([2598b37](https://github.com/vezaynk/landbridge/commit/2598b376e7d6ab7d5a0cfa3a3fa5ce9ed4f01c77))
