# Changelog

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
