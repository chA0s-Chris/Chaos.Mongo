# Update, tighten, and complete Core, Outbox, GridFS, and lifecycle documentation

> Issue: [#351](https://github.com/chA0s-Chris/Chaos.Mongo/issues/351)

## Rationale

A pre-1.0 review of the Markdown documentation outside the Event Store and Tamper Evidence guides (covered by #350) found statements that contradict the code, public API that is not documented, an Outbox package README and guide that repeat the same snippets and explanations and leak internal type names, and navigation footers that differ from page to page. The goal is documentation that matches the 1.0 implementation, keeps the Outbox material concise, covers the missing public API and lets readers move between pages without broken links.

The work stays one issue because it is one documentation pass for 1.0 over the same set of pages. It is delivered as a stack because the parts need different kinds of review: corrections and completions of the pages that contradict the code, checked against code; an editorial rewrite of the Outbox guide; new reference material for pages that are accurate but incomplete; and a cross-cutting navigation and style pass. The navigation layer comes last because it touches every page and runs the final link check over the result.

## Acceptance Criteria

### Layer 1: Factual fixes and repository documents

- [x] `docs/production-checklist.md` states that a queue item's transition to terminal increments `chaos.mongo.queue.processing.failed` with `queue.result` = `terminal`, and that no instrument reports how many terminal documents have accumulated. Its `chaos.mongo.queue.lock.recovered` alert (`:46-47`) describes an increment as an acquisition that recovered an expired or malformed lock, granted another attempt and found no deferred-retry marker: usually an abandoned attempt (a crash, or a handler that outlived its lease), but also an attempt whose follow-up write failed: the deferred-retry marker of a handled failure, the completion of a successful handler (which then runs again), or the lock release after a shutdown-caused cancellation. It no longer names only a crashed handler and keeps the link to Queue Diagnostics. In `docs/queues.md`, the `chaos.mongo.queue.lock.recovered` row of the diagnostics table (`:245`) states that condition, and the bullet at `:220-222` is replaced by a link to the table.
- [x] The Event Store rows of `docs/production-checklist.md` name `AggregateId_with_Version_Unique`, `Checkpoint_AggregateId_with_Version` and `Checkpoint_AggregateId_with_Revision` with their key specifications, including the descending keys of the checkpoint indexes, in the name-and-keys form of the GridFS rows, label the unique index's keys as the default element names, and link `event-store.md#mongodb-roles` for a class map that renames them.
- [x] `docs/index-management.md` states that, after the initial create, each conflict-resolution loop of `CreateOneOrUpdateAsync` attempts creation up to three times, that an explicit `Hidden` mismatch can trigger additional recreation and conflict resolution, and that removing the collation probe index is best-effort. It states that, once a conflict is caught, an explicit non-simple collation is always probed, and an omitted collation is probed when an existing index with the same keys stores a collation or when the same-name index appears to satisfy the request despite the conflict, and no longer says that a rename or option change without a custom default collation never pays for the probe.
- [x] `docs/index-management.md` uses `##` for `Resolving a Conflicting Index` and documents both overloads (without and with `IClientSessionHandle`, each taking optional `CreateOneIndexOptions` and returning `Task<string?>` that completes with the index name) and the cases that throw `MongoCommandException`. It states that the session overload should not reconcile inside an active transaction, because conflict resolution and an explicit `Hidden` read-back issue `listIndexes`, which MongoDB does not allow in a transaction.
- [x] `docs/index-management.md` presents the matching and comparison rules of `## Resolving a Conflicting Index` (concurrent callers and retries, text, wildcard and 2d indexes, `Hidden` and `StorageEngine`, the `Hidden` read-back, the collation probe and the 64-index limit; `:29-45`) as bullets or a table instead of paragraphs. The sentence at `:31` that says creation is retried when neither index can be found is replaced by the code's condition (see Technical Details). The rules state which index is dropped, in order: none when a same-name index already satisfies the request, otherwise the same-name index even if its keys differ, otherwise the only index whose identity matches; a missing or ambiguous match leaves the existing indexes in place. This replaces the claim at `:29` that the conflicting index is found by key specification and options rather than by name. The XML summaries and `<exception cref="MongoCommandException">` blocks of both `CreateOneOrUpdateAsync` overloads (`src/Chaos.Mongo/MongoIndexManagerExtensions.cs:28-29,41-47,90-91,104-110`) describe the same selection order and the same `MongoCommandException` cases as the guide.
- [x] `docs/queues.md` and `docs/requirements.md` state that an idle subscription waits at most `min(LockLeaseTime, 1 second)` before polling again, so a lease above one second does not slow polling on a standalone server. `docs/queues.md` also states that a processing-loop error adds a separate 2-second wait.
- [x] `docs/requirements.md` states that CI runs the test suite against the 7.0.x, 8.0.x and 9.0.x lines, and that the benchmarks target 8.0.x and do not run in CI.
- [x] `docs/migrating-from-0.x.md` states that the renamed properties and `MongoDefaults` members exist for queues only and that an outbox is configured only through the `OutboxBuilder.With*` methods, replaces the internal `RetryBackoffMaxDelay` with the `maxDelay` argument of `WithRetryBackoff`, describes the new outbox default as omitting `WithMaxRetries(...)`, meaning unlimited attempts, without presenting `MaxRetries` as a nullable property (`:298`), and names `Chaos.Mongo.GridFS` as a package new in 1.0. Its paragraphs at `:364` and `:379` name neither `MongoHostedService` nor `MongoMigrationRunner`; they state that the duplicate-ID `ArgumentException` is thrown when `IMongoMigrationRunner` is resolved, and that hosted startup throws `InvalidOperationException` when the run is skipped under a non-zero `MigrationLockWaitTimeout`.
- [x] `docs/migrations.md` names no internal type. It states that the duplicate-ID `ArgumentException` is thrown when `IMongoMigrationRunner` is resolved: the library resolves it at startup only when `ApplyMigrationsOnStartup` is enabled, and any application service that injects it triggers the exception when it is constructed. It also states that hosted startup throws `InvalidOperationException` when the run is skipped because the lock wait exceeded a non-zero `MigrationLockWaitTimeout`.
- [x] Neither `docs/migrations.md` nor `docs/distributed-locking.md` cites issue #317.
- [x] `docs/migrations.md` splits `## Behavior` into `###` subsections and documents `MongoMigrationHistoryItem`, how lock loss surfaces (see Technical Details), what remains applied after a partial run, why the DDL example passes no session, and that DDL outside the session must not target a collection the migration's transaction has already accessed. The `migrations.md#behavior` links at `docs/distributed-locking.md:115` and `docs/migrating-from-0.x.md:376` point to the transactions subsection, and the one at `docs/configurators.md:83` points to the locking and lock wait subsection, which also covers lease renewal and the hosted-startup failure on a timed-out wait.
- [x] `docs/gridfs.md` states where each member takes the session (see Technical Details), says that the index check runs outside the caller's session and that an upload or replace inside a transaction throws `InvalidOperationException` when waiting for another caller's index check exceeds 5 seconds or MongoDB stops an index creation command at its 5-second `maxTimeMS`, documents `BucketName`, and documents `AbortAsync` on faulted, completing, aborted, completed and disposed upload streams. `docs/production-checklist.md:115-116` likewise says that the lazy index check runs outside the caller's session and links to the guide for both timeout cases.
- [x] In `src/Chaos.Mongo.GridFS/README.md`, `using Chaos.Mongo.GridFS;` and `using MongoDB.Bson;` appear in the snippet that uses `ObjectId`, `using MongoDB.Bson;` does not appear in the first snippet, and `InvoiceArchive` in the snippet that uses `ObjectId` declares an explicit constructor instead of a primary constructor.
- [x] The `## Release 1.0` checklist in `RELEASING.md` no longer lists releasing `1.0.0-rc.2` or `1.0.0-rc.3`, its first step handles what the published `v1.0.0-rc.3` turns up, and it requires folding `src/Chaos.Mongo.GridFS/PublicAPI.Unshipped.txt` before `1.0.0`, and reminds the maintainer to update the supported-versions table in `SECURITY.md` when `1.0.0` ships.
- [x] `CONTRIBUTING.md` and `tests/AGENTS.md` state the 90% per-package coverage threshold alongside the 95% merged threshold. Neither `CONTRIBUTING.md` nor root `AGENTS.md` asks to remove `artifacts/test-coverage` before a coverage run. `CONTRIBUTING.md` lists `benchmarks/AGENTS.md` among the rule documents.
- [x] `CHANGELOG.md` has exactly one blank line between its header and `## v0.9.0`. `.github/scripts/release/changelog.sh` writes exactly one blank line between the header and the release heading it inserts, and `bash .github/scripts/release/tests/run.sh` passes with its expectation updated accordingly. The test fixture's header contains an internal blank line, as `CHANGELOG.md` does, and the test asserts that it survives.
- [x] `dotnet repo-baseline check .` passes.
- [x] No class in a snippet this layer adds or changes uses a primary constructor, and a class that takes constructor parameters declares an explicit constructor. Every option default, retry count, metric name or tag, and exception this layer adds or changes matches the implementation cited in Technical Details, or the code at this layer's tip where Technical Details cites none.
- [x] Every C# example this layer adds or changes that demonstrates public API compiles verbatim in a temporary, uncommitted project that references the repository's projects and `Directory.Packages.props` versions (see Verification for the permitted support files).
- [x] The link check reports no broken links on this layer.

### Layer 2: Outbox documentation

- [x] `## Multiple destinations` in `src/Chaos.Mongo.Outbox/README.md` is a short summary with at most one snippet and links to `https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/docs/transactional-outbox.md#multiple-typed-outboxes`, and the README has no more lines (`wc -l`) than 108, one fewer than `src/Chaos.Mongo.GridFS/README.md` at `2f155489` (109), leaving one line for the Production Checklist link layer 4 adds.
- [x] `docs/transactional-outbox.md` contains exactly one snippet with an `AddMongo(…)` call that registers an outbox with `WithOutbox`, and exactly one snippet that opens a transaction around `AddMessageAsync` (Quick start, with `ExecuteInTransactionAsync`); the transaction requirement section describes manual sessions and `TryStartTransactionAsync` in prose. The Event Store Integration snippet, which calls `AddMessageAsync` inside the transaction opened by `AppendEventsAsync`, is not counted. Snippets outside Quick start omit the `AddMongo` call, `using` directives and session setup. Publisher lifetime, processor startup and the `MaxRetries` semantics are each explained in one named section; any other passage that describes their behavior links to that section instead of restating it. Bare references to the names, table rows and code identifiers need no link.
- [x] `docs/transactional-outbox.md` names no internal type or member and describes the registrations in terms of the public API (see Technical Details).
- [x] `docs/transactional-outbox.md` states that each `WithOutbox` registers an `IMongoConfigurator`, lists the managed indexes `IX_Outbox_Polling`, `IX_Outbox_ProcessedUtc_TTL` and `IX_Outbox_FailedUtc_TTL` with the configuration under which each exists, and names the exceptions `AddMessageAsync` throws and their causes.
- [x] `docs/transactional-outbox.md` states that `WithMaxRetries(0)` is valid and grants one processing attempt, consumed when a processor claims the message, with no retries (see Technical Details).
- [x] The delivery, shutdown and metrics wording of `docs/transactional-outbox.md` promises redelivery only where another attempt is granted, and links to the retry contract in `### Retries and Backoff`. The guide's and `src/Chaos.Mongo.Outbox/README.md`'s at-least-once claims state that a finite retry budget can run out before the publisher runs. The shutdown wording says the processor attempts to release the lock; if the release fails and the message is still `Pending` under the old lock, lease expiry lifts that lock's restriction, and the usual claim conditions and retry budget decide what happens next.
- [x] The `Failed` row of the Outbox retention table in `docs/production-checklist.md:91` says failed messages are kept indefinitely by default and expire after the retention period only when `WithExpireFailedMessages()` is also enabled.
- [x] No class in a snippet this layer adds or changes uses a primary constructor, and a class that takes constructor parameters declares an explicit constructor. Every option default, retry count, metric name or tag, and exception this layer adds or changes matches the implementation cited in Technical Details, or the code at this layer's tip where Technical Details cites none.
- [x] Every C# example this layer adds or changes that demonstrates public API compiles verbatim in a temporary, uncommitted project that references the repository's projects and `Directory.Packages.props` versions (see Verification for the permitted support files).
- [x] The link check reports no broken links on this layer.

### Layer 3: Missing reference coverage

- [ ] `docs/transactions.md` documents `TryStartSessionAsync`, when it returns `null`, that a returned handle confirms only client-side session creation (the server may still reject later operations) and that the caller disposes it, the optional `TransactionOptions` argument of `ExecuteInTransactionAsync` and `TryStartTransactionAsync`, and the non-generic `ExecuteInTransactionAsync` overload.
- [ ] `docs/transactions.md` states that `ExecuteInTransactionAsync` runs the callback through the driver's `WithTransactionAsync`, which can run it again in a new transaction after transient errors. The callback must be safe to run again: its in-transaction writes from an aborted attempt are rolled back, but effects outside the transaction must be deferred until after commit or made idempotent, and it must not swallow `MongoException`. Its introduction presents `TryStartTransactionAsync`'s check as best-effort: it returns `null` when the driver already knows the deployment lacks transaction support, and a returned session can still be rejected by the server; and its opening says that the driver attempts to commit when the callback returns normally with the transaction still active, and that a callback which aborts the transaction itself and returns normally can complete successfully.
- [ ] The `TryStartTransactionAsync` fallback section of `docs/transactions.md` (`:44-75`) states when `null` is returned, that a non-null session can still meet a server rejection of its first operation, and that falling back is appropriate only where partial completion is acceptable. Its sample, which declares a top-level `public` method today, is wrapped in a class (with an explicit constructor if it takes dependencies) or reduced to top-level statements, so it compiles verbatim. Its cleanup aborts only while `session.IsInTransaction` and keeps the original exception if the abort fails, so a failed commit is not replaced by an `InvalidOperationException`.
- [ ] `docs/queues.md` has a builder options table listing every public `MongoQueueBuilder` method with its default and validation, including that `WithMaxRetries(0)` throws `ArgumentOutOfRangeException` and `WithNoRetry()` disables retries, in contrast to the Outbox, linking to `transactional-outbox.md#retries-and-backoff`. It documents `WithoutAutoStartSubscription()`, `WithPayloadHandler(Type)` and the exceptions `WithQueue` registration throws. Its at-least-once wording states that the handler can run more than once and that a finite retry budget can run out before the handler runs, because a granted acquisition consumes an attempt before the payload is deserialized (`MongoQueueSubscription.cs:655-708`).
- [ ] `docs/queues.md` gives the value `Chaos.Mongo.Queues` of `MongoQueueMetrics.MeterName`, the four `MongoQueueMetrics.Tags` with their values, and for each instrument the tags it carries and when it is recorded. It briefly covers `MongoQueueItem` and `MongoQueueItem<T>`, `MongoQueueCollectionNameGenerator`, `MongoQueuePayloadPrioritizer` and the managed index names. It states the `lock.recovered` recording condition only in the diagnostics table.
- [ ] `docs/distributed-locking.md` states the 5-minute default lease, the 500 ms retry delay of `AcquireLockAsync` and the `_locks` default collection where they apply, and that `ExtendAsync` throws `InvalidOperationException` when the lock is no longer held.
- [ ] `docs/configurators.md` shows a manual `IMongoConfiguratorRunner.RunConfiguratorsAsync()` call, documents `WithConfiguratorAutoDiscovery(assemblies)`, and lists which registrations add built-in configurators and that queues and locks add none.
- [ ] `docs/configuration.md` lists the five anchoring collections for the default `Integrity` prefix and states that `MigrationLockLeaseTime` is validated when the migration lock is acquired, not by options validation at startup.
- [ ] `docs/testing.md` has an Event Store testing subsection covering test doubles for `IEventStore<TAggregate>` and `IAggregateRepository<TAggregate>` and a stub `ITimestampAuthority` for tests that register anchoring without reaching it, shows a replica-set Testcontainers setup under its integration tests section that, run as published, starts a container whose connection string supports a committed transaction (see Verification), and uses `string` (sample) and `behavior` (prose).
- [ ] No class in a snippet this layer adds or changes uses a primary constructor, and a class that takes constructor parameters declares an explicit constructor. Every option default, retry count, metric name or tag, and exception this layer adds or changes matches the implementation cited in Technical Details, or the code at this layer's tip where Technical Details cites none.
- [ ] Every C# example this layer adds or changes that demonstrates public API compiles verbatim in a temporary, uncommitted project that references the repository's projects and `Directory.Packages.props` versions (see Verification for the permitted support files).
- [ ] The link check reports no broken links on this layer.

### Layer 4: Navigation, metrics policy and consistency

- [ ] `docs/distributed-locking.md`, `docs/index-management.md`, `docs/migrations.md`, `docs/queues.md`, `docs/transactions.md` and `docs/transactional-outbox.md` end with a related-documentation footer.
- [ ] `docs/getting-started.md#next-steps` links every other page in `docs/` except `tamper-evidence-specification.md`. The related-documentation footers of `configuration.md`, `configurators.md`, `distributed-locking.md`, `gridfs.md`, `index-management.md`, `migrations.md`, `production-checklist.md`, `queues.md`, `testing.md`, `transactions.md` and `transactional-outbox.md` each link at least every other `docs/` page their own page's body links to.
- [ ] The `## Documentation` sections of `src/Chaos.Mongo/README.md`, `src/Chaos.Mongo.Outbox/README.md` and `src/Chaos.Mongo.GridFS/README.md` link the Production Checklist, and all four package READMEs use `## Package relationships`.
- [ ] `docs/compatibility-policy.md#metrics` presents the Outbox, Queues and Event Store Integrity meters in the same form and states that GridFS exposes no meter.
- [ ] The tables of contents of `docs/gridfs.md` and `docs/transactional-outbox.md` list every `##` heading of their page except `## Table of Contents`, including the related-documentation footer, and every `###` heading outside Quick Start.
- [ ] Root `README.md` links `CHANGELOG.md`, `CONTRIBUTING.md` and `SECURITY.md`, and its Outbox package row (`:17`) qualifies "at-least-once" with a link to `docs/transactional-outbox.md#retries-and-backoff`.
- [ ] Every Markdown file outside `ai-plans/` changed by this stack, except `CHANGELOG.md`, repo-baseline managed blocks and the three pages owned by #350, uses one capitalization style for its `##` and `###` headings, and prose in `docs/` (except those three pages) and the package READMEs contains no `cancelled`, `cancelling`, `behaviour` or `labelled` outside inline code, code blocks and identifiers. Identifiers and string literals in code are unchanged.
- [ ] The cumulative diff of the stack still satisfies the constructor and implementation-fidelity criteria of layers 1-3, and `src/Chaos.Mongo.Outbox/README.md` still has no more than 109 lines.
- [ ] The link check reports zero broken relative links, heading anchors and GitHub URLs in the package READMEs over the whole stack.

## Technical Details

Line numbers refer to commit `2f155489`. All changes are to documentation, except the changelog script and its test, and the XML doc comments of `CreateOneOrUpdateAsync` in layer 1. No public API or runtime behavior changes.

Out of scope:

- `docs/event-store.md`, `docs/tamper-evidence.md` and `docs/tamper-evidence-specification.md` beyond link fixes (#350).
- Class snippets the stack does not otherwise touch keep their current constructor style.
- `acknowledgement`, which is also accepted American spelling.
- The `<Description>` of `src/Chaos.Mongo.Outbox/Chaos.Mongo.Outbox.csproj` keeps "at-least-once"; it is package metadata, not documentation. `src/AGENTS.md:7` keeps its at-least-once wording; it is agent guidance, not user documentation.

Deliberate departures from the issue:

- Constructors in snippets. `CODESTYLE.md:19` bans primary constructors on classes and forbids adding empty constructors only to satisfy that rule. The issue's request to convert the Outbox snippets (`OrderService`, `OutboxAdminService`) to primary constructors is dropped. Each layer converts the primary constructors in the snippets it adds or changes; layer 1 converts `InvoiceArchive` in `src/Chaos.Mongo.GridFS/README.md:39`. Data classes and parameterless stubs get no constructor.
- Correcting the `CreateOneOrUpdateAsync` XML summaries and exception blocks extends the issue, which covers Markdown only; they repeat the claim layer 1 removes from `docs/index-management.md:29`.
- Fixing `.github/scripts/release/changelog.sh` and its test extends the issue, which asks only for the `CHANGELOG.md` blank lines; without the script fix the gap returns at the next release.
- The issue's first acceptance criterion is narrowed to statements this stack adds or changes. The issue's fix list is the result of the review audit; untouched statements are not re-audited.
- Naming `Chaos.Mongo.GridFS` as new in 1.0 in `docs/migrating-from-0.x.md` makes the issue's optional mention mandatory.
- The issue asks for the 90% per-package threshold in `CONTRIBUTING.md` and `AGENTS.md`. It goes into `tests/AGENTS.md` next to the 95% rule instead, because root `AGENTS.md:30` defers to that file; root `AGENTS.md` only loses the obsolete cleanup sentence.

### Stack Design

1. `0351-update-tighten-and-complete-core-outbox-fixes`: correct and complete the existing pages that contradict the code or leave out the API they describe (production checklist, index management, queue polling, requirements, migration guide, migrations and the #317 citation in distributed locking, GridFS), and update the repository documents and the changelog script.
2. `0351-update-tighten-and-complete-core-outbox-outbox`: tighten the Outbox README and guide and remove internal names. It needs nothing from layer 1, but each later layer builds on it.
3. `0351-update-tighten-and-complete-core-outbox-reference`: add the missing reference material to transactions, queues, locking, configurators, configuration and testing. It builds on the corrected `queues.md` from layer 1, and the queue retry contrast links to the `MaxRetries` section that layer 2 makes the single definition.
4. `0351-update-tighten-and-complete-core-outbox-navigation`: add footers, align package READMEs, unify the metrics policy and run the style pass and the final link check over all pages, including those added or restructured below.

Each layer must pass the link check on its own, because each PR merges into `main` separately.

### Layer 1 contracts

- **Queue lock recovery** (`docs/production-checklist.md:46-47`, `docs/queues.md:220-222,245`): `RecordLockRecovered` runs after the attempt is granted, when the item was locked and `DeferredUtc` is null (`MongoQueueSubscription.cs:658-692`). The `DeferredUtc` marker of a handled failure is written best-effort (`:452-462`), so a failed write also leads to a recovery count. The same holds when the completion write after a successful handler fails (`:778-785`; the handler runs again) and when the lock release after a shutdown-caused cancellation fails (`:917-923`).
- **Terminal queue items** (`docs/production-checklist.md:48`): `MongoQueueSubscription.cs:490,665` record `RecordProcessingFailed(…, "terminal")`. `:665` also covers an abandoned item whose attempts are exhausted when it is re-acquired, without the handler running. The seven instruments are in `MongoQueueMetrics.cs:18-54`. None is a gauge.
- **Event Store indexes** (`production-checklist.md:56-57`; `src/Chaos.Mongo.EventStore/IndexNames.cs:15,21,27`):
  - `AggregateId_with_Version_Unique`: `{ AggregateId: 1, Version: 1 }`, unique (`EventStoreIndexes.cs:20-25`).
  - `Checkpoint_AggregateId_with_Version`: `{ _id.AggregateId: 1, _id.Version: -1 }` (`MongoEventStoreConfigurator.cs:40-45`).
  - `Checkpoint_AggregateId_with_Revision`: `{ _id.AggregateId: 1, Revision: -1 }` (`MongoEventStoreConfigurator.cs:49-54`).
  - Checkpoint indexes exist only when checkpoints are enabled. Follow the GridFS rows (`:105-106`) for the format.
- **Index management** (`docs/index-management.md:27-45`; `src/Chaos.Mongo/MongoIndexManagerExtensions.cs`):
  - The initial `CreateOneAsync` (`:55`) is followed, after a conflict, by a retry loop of up to `MaxCreateAttempts = 3` attempts (`:17`, `:845-863`).
  - The loop rethrows the original conflict when its attempts run out, or earlier when no listed index satisfies the request (`:857-861`).
  - A `Hidden` mismatch drops and recreates the index before the loop (`:815-816`). An explicit `Hidden` triggers one read-back, after the initial create succeeds (`:801-807`); the recreate path returns when its create succeeds and is not read back again.
  - A conflict after that recreate enters its own loop (`:818-828`), so the three attempts apply per loop, not per call. If that loop rethrows the conflict, the outer handler (`:66-84`, `:130` for the session overload) resolves it once more with a fresh loop, so do not state a per-call total for the `Hidden` path.
  - Collation probes create separate throwaway indexes and do not count as attempts. The probe is dropped best-effort with a separate, bounded cancellation token (`:299-310`); if that drop fails, the probe index may remain and the primary result or exception is kept. Replace the guarantee at `docs/index-management.md:43` that the probe "is removed even if the caller's own cancellation token is triggered". Also replace the claim there that a rename or option change on a collection without a custom default collation never pays for the probe: an explicit non-simple collation is always probed (`:705-723`), and an omitted collation is probed when a same-key index stores a collation (`RequiresCollationProbe`, `:720-723`) or when the same-name index appears to satisfy the request despite the conflict (`:281-286`, `:384-385`).
  - Overloads: `PublicAPI.Shipped.txt:204-205`. The session overload passes the session to `listIndexes` during conflict resolution and the `Hidden` read-back (`:119-128`, `:801-807`); MongoDB disallows `listIndexes` in a transaction.
  - Index to drop (`FindIndexNameToDrop`, `:388-405`): none when a same-name index fully satisfies the request; otherwise the same-name index; otherwise the single identity match; none when the match is missing or ambiguous.
  - Retry condition (`:845-863`): after conflict resolution, the first recreation runs unconditionally; if it conflicts again, creation is retried only when a listed index satisfies the request and attempts remain. This replaces the "neither the old nor the new index can be found" sentence at `docs/index-management.md:31`.
  - Show the `Task<string?>` signature and describe the result as the index name. The nullable annotation is declarative; no path returns `null`, so do not document a `null` case.
  - The `MongoCommandException` cases are:
    - non-conflict errors;
    - a conflict whose requested index name, read from the failed command, is empty (`:69-72`, `:821-824`);
    - the original conflict, rethrown when the retry loop runs out of attempts or no listed index satisfies the request (`:853-861`);
    - a `CannotCreateIndex` error while creating the collation probe, for example at the 64-index limit, which rethrows the original conflict (`:739-745`).
- **Polling** (`docs/queues.md:224-226`, `docs/requirements.md:17`):
  - The wake interval is `min(LockLeaseTime, 1 s)` on every deployment (`MongoQueueSubscription.cs:832-843`). On replica sets, change streams only add earlier wake-ups.
  - Handler and database time come on top of that wait, and a processing-loop error waits a fixed 2 s (`:880`).
- **CI and benchmarks** (`docs/requirements.md:43`):
  - CI matrix: `.github/workflows/ci.yml:33`, mapped in `tests/MongoDbTestImages.cs:13-19`.
  - Benchmarks pin `MongoDbTestImages.Primary` (`benchmarks/Chaos.Mongo.EventStore.Benchmarks/EventStoreAppendBenchmarks.cs:296`) and are not part of `tests/Tests.slnf` or any workflow.
- **Migration guide** (`docs/migrating-from-0.x.md`):
  - The table at `:245-249` and the text at `:251-253` imply that Outbox properties and defaults exist. `OutboxOptions` is internal (`src/Chaos.Mongo.Outbox/OutboxOptions.cs:11`), and `MongoDefaults` has queue members only.
  - `:300` names `RetryBackoffMaxDelay`. The public route is `WithRetryBackoff(TimeSpan initialDelay, TimeSpan maxDelay)` (`OutboxBuilder.cs:285`).
  - The GridFS mention belongs near `:5-6`.
- **Migrations** (`docs/migrations.md`):
  - **Exceptions:**
    - Duplicate IDs: `MongoMigrationRunner.cs:72-83`, registered as transient (`ServiceCollectionExtensions.cs:212`), resolved at startup only under `ApplyMigrationsOnStartup` (`MongoHostedService.cs:66-69`, default `false`).
    - Hosted failure: `MongoHostedService.cs:74-80` throws when `MongoMigrationResult.Skipped` and `MigrationLockWaitTimeout != TimeSpan.Zero`. With `null`, the runner waits indefinitely and never skips.
  - **#317:** remove the citations at `:113` and `docs/distributed-locking.md:115`. Keep the behavior they describe.
  - **`## Behavior` (`:102-163`):** split it into sentence-case `###` subsections covering ordering and history, locking and lock wait, lock loss and partial runs, transactions, and deployment topology. Retarget the `migrations.md#behavior` links at `docs/distributed-locking.md:115`, `docs/migrating-from-0.x.md:376` and `docs/configurators.md:83` as follows: `docs/distributed-locking.md:115` and `docs/migrating-from-0.x.md:376` to the transactions subsection (ownership check; the lease is not renewed while a transaction is open), and `docs/configurators.md:83` to the locking and lock wait subsection.
    - `MongoMigrationHistoryItem`: `Id`, `AppliedUtc`, `Description`, `DurationMs`. `DurationMs` excludes transaction setup and history recording (`MongoMigrationHistoryItem.cs:14-43`).
    - Lock loss: detected loss cancels the token passed to `ApplyAsync`. The ownership checks before `ApplyAsync`, before the history insert and before commit throw `OperationCanceledException` (`MongoMigrationRunner.cs:137,306`). An unexpected renewal failure signals lock loss and is rethrown (`:368-374`), but an exception from the protected migration work, including the `OperationCanceledException` of a later ownership check (`:233,245`), takes precedence (`:498-506`). The renewal error therefore reaches the caller only when the migration work produced no exception; callers must not assume `OperationCanceledException` is the only outcome.
    - Partial runs: each migration finishes, including its history entry, before the next starts. With a transaction, the migration's session writes commit together with the history entry. Without one (`UseTransactionsForMigrationsIfAvailable` off, or `TryStartTransactionAsync` returning `null`, for example on a standalone server; keep the sharded-cluster caveat at `docs/migrations.md:159-161`), `ApplyAsync` runs before a separate history insert (`MongoMigrationRunner.cs:219,237`), so a failure between the two leaves the changes applied without a history entry and the next run applies the migration again (the idempotency advice at `docs/migrations.md:111,168` stays). On failure, earlier migrations stay applied; an active transaction of the current migration is aborted best-effort (abort errors are ignored, `MongoMigrationRunner.cs:141-153`), and once a commit is in flight MongoDB decides its outcome (keep the caveat at `docs/migrations.md:133`). `RunMigrationsAsync` rethrows without a result, and the next run resumes from the recorded history. Non-transactional side effects are not rolled back.
    - DDL without a session: MongoDB allows creating an index inside a transaction only on a collection that does not exist yet or was created empty earlier in the same transaction, with read concern `local`, and not in cross-shard write transactions. The sample omits the session so it can create or reconcile an index on an existing collection. Link MongoDB's "Create collections and indexes in a transaction" documentation. Note that DDL outside the session is not covered by the in-transaction ownership check (`:149-150`). State that such DDL must not target a collection the migration's transaction has already accessed, by reads as well as writes: the build waits for the migration's own transaction, which cannot commit until `ApplyAsync` returns (`MongoMigrationRunner.cs:199,219,246`), so the build can block behind that transaction until the migration's token is canceled or the server's transaction lifetime limit aborts it (`docs/migrations.md:155`). Do such index DDL before the transaction accesses that collection, or in a separate migration. DDL that takes a database-wide lock, such as `renameCollection`, can also wait behind a transaction on another collection of the same database, including the runner's own lock write (`MongoMigrationRunner.cs:197-210`); run it before the migration transaction starts, or in a migration without a transaction.
- **GridFS** (`docs/gridfs.md`; `src/Chaos.Mongo.GridFS/IGridFSBucket.cs`, `IGridFSBucketOfT.cs`):
  - **Session parameter** (replace `:538`):
    - Optional and first on `DropAsync` (`:182`).
    - Required and first on `ReplaceFromBytesAsync` and `ReplaceFromStreamAsync` (`:328,369`).
    - None on `EnsureIndexesAsync` (`:195`).
    - Optional `IClientSessionHandle? session = null` just before `cancellationToken` on every other operation member.
  - **Index-check timeout** (`:444-452`):
    - The index check runs outside the caller's session (`GridFSBucket.cs:146`). Replace the wording "Index creation inside a transaction therefore sends `maxTimeMS: 5000`" at `:448`: when the caller is in a transaction, the check sends `maxTimeMS: 5000` to its index creation.
    - Two `InvalidOperationException` messages exist: waiting more than 5 s for another caller's index check (`GridFSIndexes.cs:108-113`) and the index creation exceeding its time limit (`:353-370`). Document both.
    - Replace runs the same lazy index check (`GridFSBucket.Replace.cs:189`) and throws before staging any chunk.
  - **`BucketName`:** declared at `IGridFSBucket.cs:21`.
  - **`AbortAsync`** (`GridFSBucketUploadStream.cs:92-113`):
    - Disposed streams throw `ObjectDisposedException`.
    - Faulted streams return without cleanup, but still throw `InvalidOperationException` if the session's transaction state changed.
    - Completing, aborted or completed streams throw `InvalidOperationException`.
    - Open streams check the transaction state (`InvalidOperationException` if it changed), become aborted and clean up. Chunks are deleted only when the ID was generated or a non-partial unique `{ files_id: 1, n: 1 }` chunks index is confirmed; otherwise a warning names the orphaned chunks and points to `DeleteOrphanedChunksAsync` (`:330-340`).
- **`RELEASING.md:51-59`:**
  - rc.3 is the latest tag. Steps 1-2 (release rc.2, fix what it turns up) are replaced by one step that fixes what rc.3 turns up.
  - `src/Chaos.Mongo.GridFS/PublicAPI.Unshipped.txt` holds the whole GridFS API. The other packages' unshipped files are empty. Folding follows `:15-20`.
  - Keep step 4 (#307).
  - The `SECURITY.md:13-14` reminder covers swapping the pre-release row for the 1.x row.
- **Coverage documents:**
  - The thresholds are in `build/CoverageThresholds.cs:6-13`. The gate is enforced only for the primary MongoDB image (`:45-46`).
  - `BuildPipeline.Test.cs:42` cleans `artifacts/test-coverage` on every `Test` run.
  - Edit `CONTRIBUTING.md:58-62,78-83`, `tests/AGENTS.md:15` and the last sentence of root `AGENTS.md:30`. That text is outside the repo-baseline managed blocks.
- **Changelog:**
  - `changelog.sh:42-47` keeps the header up to the first `## ` with its trailing blank lines and then adds another, so the gap grows by one per release.
  - Trim trailing blank lines from the header before writing the single separator.
  - Update the expected output in `.github/scripts/release/tests/run.sh:523-536`. Its fixture at `:65` has two blank lines, and the expected result has three. The fixture has blank lines only at the end of its header; add a second header paragraph so a fix that strips every blank line in the header fails the test.

### Layer 2 contracts

- **README:** `## Multiple destinations` currently runs from `src/Chaos.Mongo.Outbox/README.md:77` to `:164`, with three code blocks. The section list stays Installation, Quick start, Multiple destinations, Package relationships, Documentation.
- **Guide duplication** (`docs/transactional-outbox.md`). Target roughly 550–580 lines as guidance, not as a criterion.
  - `WithOutbox` blocks are at `:102-113`, `:253-270`, `:286-299`, `:320-339`, `:453-466` and `:569-578`.
  - Identical `AddMessageAsync` snippets are at `:552-556` and `:591-595`. Near-identical manual-transaction snippets are at `:408-420` and `:548-559`.
  - `MaxRetries` is explained at `:197-198`, `:437`, `:616-633`, `:654-655`, `:663` and `:728-729`.
  - Publisher lifetime is explained at `:301-309` and `:370-377`. Startup is explained at `:379-384`, `:494-498` and `:537`.
- **`MaxRetries` and `LockLeaseTime`:** they stay the concept names for the values set by `WithMaxRetries` and `WithLockLeaseTime`. The section defining each introduces it once as the value passed to that method, and neither is presented as a property; they are not internal names in the sense of the criterion.
- **Typed registration snippet:** `### Multiple Typed Outboxes` keeps one short fragment showing two `WithOutbox<TOutbox>` registrations with distinct collection names on an existing `MongoBuilder`; it does not count as the single `AddMongo` snippet.
- **Multi-destination snippet:** it calls both `AddMessageAsync` methods with a `session` from the caller's transaction, and the sentence before it says that both writes share that transaction, linking to the Quick start example.
- **Defining sections:** publisher lifetime stays under `### Publisher Factories` (`:281`) and processor startup under `### Processor Startup` (`:492`); other passages link there.
- **Retries section:** the `MaxRetries` semantics stay under `### Retries and Backoff` (`#retries-and-backoff`, `:614`), which layer 3 links to.
- **Internal names and their public replacements:**
  - `RetryBackoffMaxDelay` (`:620`) becomes `WithRetryBackoff(initialDelay, maxDelay)`. Both arguments must be positive. A `maxDelay` below `initialDelay` caps the first delay (`OutboxProcessor.cs:127-130`).
  - `OutboxConfigurator` becomes the outbox's `IMongoConfigurator`.
  - `MongoOutbox` and `OutboxProcessor` become `IOutbox`/`IOutbox<TOutbox>` and `IOutboxProcessor`/`IOutboxProcessor<TOutbox>`.
  - `OutboxHostedService` becomes a hosted service.
  - "Internal registration token" (`OutboxRegistration`) becomes a description of keyed publisher registration without naming the key type.
  - The names occur at `:277-279`, `:343-351` and `:496`.
  - The log property names `OutboxIdentity` and `CollectionName` (`:405-406`) are observable output and may stay.
- **Registrations** (`src/Chaos.Mongo.Outbox/MongoBuilderExtensions.cs:26-29,56-63,116-127`): each `WithOutbox` exposes its per-outbox index configurator through `IMongoConfigurator` (the guide does not state the descriptor lifetime), so `RunConfiguratorsOnStartup` and `IMongoConfiguratorRunner` create its indexes. `IOutboxConfiguratorRunner` runs only outbox configurators.
- **Indexes** (`OutboxConfigurator.cs:41-93`):

  | Index | Keys | Partial filter | Ensured by the configurator when |
  |---|---|---|---|
  | `IX_Outbox_Polling` | `{ NextAttemptUtc: 1, LockedUtc: 1, _id: 1 }` | `State` is `Pending` | Always |
  | `IX_Outbox_ProcessedUtc_TTL` | `ProcessedUtc` | `State` is `Processed` and `ProcessedUtc` exists as a date | A retention period is set |
  | `IX_Outbox_FailedUtc_TTL` | `FailedUtc` | `State` is `Failed` and `FailedUtc` exists as a date | A retention period is set and `WithExpireFailedMessages()` is called |

  The configurator drops indexes that are no longer configured.
- **`AddMessageAsync`** (`MongoOutbox.cs:42-58`, `IOutbox.cs:31-35`): it throws `ArgumentNullException` for a null session or payload, and `InvalidOperationException` when the session is not in a transaction or `TPayload` is not registered. The lookup uses `typeof(TPayload)` exactly (`:52-53`): register the type used as `TPayload`; if only its base type is registered, a call that infers the derived type throws `InvalidOperationException`. This replaces "throws an exception" at `:561`.
- **`WithMaxRetries(0)`** (`OutboxBuilder.cs:140-143`, `OutboxProcessor.cs:167-173,545-557`): only negative values throw. 0 grants one claim. Every state change after it is a separate update filtered on the claim's lock and applies only while the claim still owns the message (`:267-318`, `:326-342`). A failed publish leads to a failure update that marks the message `Failed` when it succeeds. A successful publish marks it `Processed` if the finalizing update succeeds; if that update throws, the error is handled like a publish failure (`:386-389`). If finalization times out during shutdown, the processor attempts to release the lock (`:377-384`). In that case, and whenever the claim lost its lock or was abandoned without a result, another processor may already have reclaimed the message. If it is still `Pending` after its only granted attempt, the next eligible claim marks it `Failed` without calling the publisher again, even though the earlier attempt may already have published it (`:514-557`). Qualify the redelivery wording in the metrics section (`docs/transactional-outbox.md:718-719`) with "if another attempt is granted". Omitting the call means unlimited retries.

### Layer 3 contracts

- **Transactions** (`src/Chaos.Mongo/MongoHelperExtensions.cs`, `PublicAPI.Shipped.txt:200-203`):
  - Both `ExecuteInTransactionAsync` overloads call `session.WithTransactionAsync` (`:90-94,126-134`). The driver reruns the callback on `TransientTransactionError` and retries the commit on `UnknownTransactionCommitResult`, subject to its own timeout rules. Link the driver documentation instead of restating limits it owns.
  - A callback that aborts the transaction itself and returns completes successfully (`:65-67`).
  - `TryStartSessionAsync` returns `null` only when `StartSessionAsync` throws a `MongoException` (`:167-174`). Argument, cancellation and timeout exceptions propagate. A returned handle confirms only that the client created a session, and the caller disposes it (`:146-157`). Correct the introduction at `docs/transactions.md:3`, which presents the helpers as detecting deployments without transaction support.
  - `TryStartTransactionAsync` returns `null` when `TryStartSessionAsync` returns `null`, or when `StartTransaction` throws any exception, after disposing the session (`:207-233`). Other session-creation exceptions propagate (see `TryStartSessionAsync` above), and so does an exception from that disposal. `null` therefore means a transaction could not be started, not that the deployment is proven to lack support.
- **Queues** (`src/Chaos.Mongo/Queues/`):
  - **Builder:**
    - `WithAutoStartSubscription`/`WithoutAutoStartSubscription`: default false.
    - `WithBatchSize`: default 1, must be greater than 0.
    - `WithCollectionName`: default generated, must not be blank.
    - `WithLockLeaseTime`: default 5 min, must be greater than 0.
    - `WithMaxRetries`: default unlimited, must be greater than 0. Use `WithNoRetry()` to disable retries.
    - `WithRetentionPeriod`: default 1 h, must be greater than 0. `WithImmediateDelete()` deletes instead.
    - The three `WithPayloadHandler` forms. The `Type` form throws `ArgumentNullException` for `null` and `InvalidOperationException` immediately unless the type is a non-abstract class implementing `IMongoQueuePayloadHandler<TPayload>` (`MongoQueueBuilder.cs:178-190`).
    - Defaults are in `MongoDefaults.cs:55-77`.
  - **Registration:** `ArgumentNullException` for `configure`. `InvalidOperationException` for a duplicate payload type (`MongoBuilder.cs:209-214`), and for having neither a handler nor a factory, or both (`MongoQueueBuilder.cs:322-338`).
  - **Metrics** (`MongoQueueMetrics.cs:13-80`, `MongoQueueDiagnostics.cs`):
    - Every instrument carries `queue.collection` and `queue.payload_type`.
    - `processing.failed` adds `queue.result` (`retry`/`terminal`).
    - `processing.succeeded`, `processing.duration` and `processing.queue_age` add `queue.cleanup_mode` (`ttl-retention`/`immediate-delete`) and are recorded only on success. `queue_age` therefore covers successful items only.
    - `published` is recorded on publish.
    - Layer 1 already states the `lock.recovered` condition in the diagnostics table and replaced the bullet at `docs/queues.md:220-222` with a link; layer 3 extends the rest of the table.
    - `lock.recovered` and `lock.recovery_age` are recorded only when a further attempt is granted on an item that was still locked and not deferred (`MongoQueueSubscription.cs:658-692`). An item that reaches terminal on reacquisition records `processing.failed` instead. The recovery age is measured from `LockedUtc`, or from `CreatedUtc` when `LockedUtc` is missing.
    - Extend the existing table at `docs/queues.md:241-251`.
  - **Types:**
    - `MongoQueueItem` and `MongoQueueItem<T>` (`PublicAPI.Shipped.txt:142-159`).
    - `MongoQueueCollectionNameGenerator` produces `_Queue.<hash>.<Name>`.
    - `MongoQueuePayloadPrioritizer` orders by `Id` ascending.
    - Both are registered with `TryAddSingleton` (`ServiceCollectionExtensions.cs:181,183`), so an application can register its own.
  - **Indexes:**
    - `IX_Queue_Processing` on `IsClosed, IsLocked, LockedUtc, IsTerminal, _id`.
    - `IX_Queue_ClosedUtc_TTL` on `ClosedUtc` with a partial filter, only while a retention period is set; `WithImmediateDelete()` drops it (`MongoQueueSubscription.cs:45-46,366-406`).
    - They are created by the subscription, not by a configurator.
- **Locking** (`MongoDefaults.cs:13,34,39`, `MongoLockExtensions.cs`, `MongoLock.cs:141-153`): `ExtendAsync` throws `InvalidOperationException` when `TryExtendAsync` returns `false`, that is, when the lock is disposed, already lost, or refused by the server. It also throws `ArgumentOutOfRangeException` for a lease under 1 ms. MongoDB errors propagate without marking the lock lost.
- **Configurators** (`PublicAPI.Shipped.txt:3-6,49-50`, `MongoBuilder.cs:106-121`):
  - `WithConfiguratorAutoDiscovery(IEnumerable<Assembly>?)` scans the calling assembly when given `null` or an empty list, and skips types already registered through the same builder's `WithConfigurator<T>()` or an earlier discovery call (`MongoBuilder.cs:18,88-91,116`).
  - Built-in configurators come from:
    - `WithEventStore<T>`, one per aggregate.
    - `WithIntegrityAnchoring`.
    - `WithOutbox`, one per outbox.
    - GridFS bucket registration, only with automatic index creation (`GridFSBucketRegistration.cs:55-58`).
- **Configuration** (`docs/configuration.md:19,170`):
  - The collection names come from the prefix (`IntegrityAnchoringOptions.cs:15-48`): `IntegrityAnchors`, `IntegrityAnchorLeaves`, `IntegrityAnchorEvidence`, `IntegrityAnchorEvidenceChunks`, `IntegrityChangeStreamState`.
  - `MigrationLockLeaseTime` is checked in `MongoHelper.cs:168-171` with `ArgumentOutOfRangeException` when the migration lock is acquired. That happens at hosted startup with `ApplyMigrationsOnStartup`, otherwise on the first manual run. `MongoOptionsValidation.cs:36-48` does not check it.
- **Testing** (`docs/testing.md`):
  - `IEventStore<TAggregate>` and `IAggregateRepository<TAggregate>` both have the constraint `class, IAggregate, new()`. The repository double must provide `Collection`.
  - `ITimestampAuthority` has `Name`, `TimestampAsync` and `GetRevocationListsAsync` (`src/Chaos.Mongo.EventStore/PublicAPI.Shipped.txt:280-283`). The stub throws `NotSupportedException` from both methods, like `UnusedTimestampAuthority` in `tests/Chaos.Mongo.EventStore.Tests/Integrity/IntegrityAnchoringServiceStopTests.cs:308-319`. The authority is called only when an anchor is waiting for a timestamp (`src/Chaos.Mongo.EventStore/Integrity/AnchoringRun.cs:450`) and during revocation confirmation (`TimestampRevocationConfirmer.cs:141`), while registering anchoring always adds a hosted service (`MongoBuilderExtensions.cs:240`). The guide limits the throwing stub to tests that never run anchoring (the host is not started), or that use an isolated database with no candidates, pending anchors or stored tokens: a pending anchor (`AnchoringRun.cs:374-376`) or a stored token (`TimestampRevocationConfirmer.cs:90`) reaches the authority without any new append. For tests that anchor end to end, link `tamper-evidence.md#authorities-and-timing`, which requires a validated RFC 3161 token, instead of documenting a fake authority.
  - The `FakeMongoHelper` snippet (`docs/testing.md:18-28`) drops its `private` modifier so it compiles verbatim; the `String`→`string` fix at `:26` brings it under the compile criterion.
  - Base the replica-set example on `new MongoDbBuilder("mongo:8.0").WithReplicaSet()`, passing the image to the constructor as `benchmarks/Chaos.Mongo.EventStore.Benchmarks/EventStoreAppendBenchmarks.cs:296` does. The parameterless constructor in `tests/Chaos.Mongo.Tests/Integration/MongoDbTestContainer.cs:45` is obsolete in Testcontainers 4.17 (`CS0618` is suppressed in `tests/Directory.Build.props:6`). Keep the `GLIBC_TUNABLES=glibc.pthread.rseq=1` environment variable with a comment linking https://jira.mongodb.org/browse/SERVER-121912 (MongoDB 8.x crashes on newer Linux kernels without it; `MongoDbTestContainer.cs:45-50`). Leave out the repository-specific tmpfs and server tuning. `:159-160` already links to that section.

### Layer 4 contracts

- **Footer:**
  - The footer heading text is "Related documentation" (`#related-documentation`), capitalized in the style of its page.
  - `getting-started.md` keeps `## Next steps`.
  - The rule for footer links is in the criteria. Apply it to the six new footers and to the existing footers of `configuration.md`, `configurators.md`, `gridfs.md`, `production-checklist.md` and `testing.md`.
- **Package READMEs:**
  - Rename `## Related packages` in `src/Chaos.Mongo/README.md:48` to `## Package relationships`. No tracked file links `#related-packages`.
  - Use the full GitHub URL form of the existing Documentation links.
- **Compatibility policy** (`docs/compatibility-policy.md:52-68`):
  - Replace the Outbox-only instrument table and the cross-reference sentence with one table that has a row per meter: meter name, package, and a link to where its instruments, tags and units are listed (`transactional-outbox.md#metrics`, `queues.md#diagnostics`, `tamper-evidence.md#metrics`, the `### Metrics` heading at `:206`).
  - Keep the statement that names, tags and units are contract.
  - Describe `Chaos.Mongo.EventStore.Integrity` as the Event Store integrity meter, not only an anchoring meter. The sealing sweep also records into it (`EventStreamSealingSweep.cs:236`).
  - State that `Chaos.Mongo.GridFS` exposes no meter.
- **Root README:** add links to `CHANGELOG.md`, `CONTRIBUTING.md` and `SECURITY.md`, for example in a short section before `## License`.
- **Style:**
  - Heading capitalization follows each file's majority style. Sentence case capitalizes only the first word, product and package names (Event Store, MongoDB, `Chaos.Mongo.*`), acronyms and code identifiers; Title Case capitalizes every major word. Headings that consist only of names or identifiers count toward neither style. GitHub lowercases anchors, so case changes do not break links.
  - Known British spellings in prose (`testing.md:159` is fixed in layer 3): `migrations.md:136`, `distributed-locking.md:9`, `queues.md:232`, `migrating-from-0.x.md:389`, `transactional-outbox.md:245` and `gridfs.md:310,446,489,500`. Leave `OrderCancelled` and the string literals at `event-store.md:584-585`.

### Verification

- **Link check:** use a temporary, uncommitted script, as #350 did. The repository has no link checker.
  - Check every tracked Markdown file (`git ls-files -- '*.md'`, excluding `ai-plans/`) for relative links and heading anchors, using GitHub's heading slugs.
  - Resolve `https://github.com/chA0s-Chris/Chaos.Mongo/blob/main/<path>[#<anchor>]` URLs in `src/*/README.md` against the layer's working tree. Report every relative or anchor-only link in `src/*/README.md` as broken, because the packages ship these READMEs to nuget.org.
  - Fetch every other `https://github.com/chA0s-Chris/Chaos.Mongo…` URL in `src/*/README.md` (repository root, `/commits/`, `/actions/workflows/ci.yml`) with a read-only HTTP request that follows redirects and expect a final status 200. Retry a `429` with backoff; if throttling persists, the URL is inconclusive and is confirmed with `gh api` instead. NuGet and shields.io URLs are not covered.
- **Facts:** check documented facts against the contracts above and the cited code.
- **Snippets:** compile every C# example a layer adds or changes that demonstrates public API; find them in each layer's diff. The temporary project lives outside the repository tree, targets `net10.0` and `net11.0` with each target's default language version, enables `<Nullable>enable</Nullable>` and treats nullable warnings as errors, uses the SDK's implicit usings and compiles each example verbatim; a snippet with top-level statements gets its own project. Separate support files may declare names the snippet uses but does not declare, such as `IServiceCollection services`, application types like `Order`, and types that earlier snippets on the same page declare. Library receivers and dependencies, such as `_eventStore`, are declared with the real package interfaces; support files never declare types or extension methods that shadow the API under test. Expected examples include the Outbox registration and transaction snippets, the GridFS README snippets, the testing guide's doubles, stub and Testcontainers setup, and any class or `using`-headed example layer 3 adds to `transactions.md`, `configurators.md`, `queues.md` or `distributed-locking.md`. Support files may also contain `global using` and `global using static` directives, for example a static class that exposes `services`, `session` and `cancellationToken` for top-level fragments; they never change the snippet's text. Signature listings that reproduce public API declarations without bodies are not compiled; check them against `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`. Layer 3 also runs the Testcontainers sample as published (Docker is required), inserts a document through a session in a transaction, commits, and reads it back outside the transaction through the connection string the container returns; an empty transaction does not reach the server.
- **Commands:**
  - Layer 1 runs `bash .github/scripts/release/tests/run.sh` and, because it edits root `AGENTS.md`, `dotnet repo-baseline check .`.
  - Layer 1 edits XML doc comments in `src/Chaos.Mongo/MongoIndexManagerExtensions.cs`, so it also runs `./cleanup_code.sh`, `./inspect_code.sh` and `dotnet build -c Release Chaos.Mongo.slnx`. No other layer changes C#, so those commands and the .NET tests do not apply to layers 2-4.
