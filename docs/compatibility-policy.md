# Compatibility Policy

This page states the compatibility guarantees Chaos.Mongo 1.x makes. If you are upgrading from 0.x, see
[Migrating from 0.x](migrating-from-0.x.md); for supported platforms and MongoDB server versions, see
[Requirements](requirements.md).

## Public API

Chaos.Mongo follows [Semantic Versioning](https://semver.org/) for source and binary compatibility of its public
API: a breaking change to a public type or member ships only in a major release.

- A public interface only grows through members that carry a default implementation; adding a member without one is
  a breaking change.
- A public enum used as a result type may gain new values in a minor release. Consumers must not assume its value
  set is closed and should handle unrecognized values, for example with a default `switch` arm.
- Adding a `required` member to an existing public type is a breaking change, because it breaks every existing
  object initializer that does not set it.

## Stored data

- Every 1.x release reads data written by every earlier 1.x release.
- Adjacent minor versions can run side by side during a rolling upgrade, as long as no feature introduced in the
  newer version is used yet.
- Default collection names, index names, lock names, persisted enum values (names or numbers, depending on their
  representation) and metric names, tags and units are contract: changing one is a breaking change. The queue's
  processing index is named `IX_Queue_Processing`, and the additional index of a queue with a retry backoff is named
  `IX_Queue_NextAttempt`. The GridFS indexes are named `filename_1_uploadDate_1` and
  `files_id_1_n_1`, as in the GridFS specification.
- A closed generic type's default collection name is derived from its type arguments, recursively formatted the
  same way, and never from the assembly identity of any type argument: `Envelope<A>` and `Envelope<B>` get different
  names, and a package upgrade that only changes a type argument's assembly version never changes the name. A type
  nested in a generic type keeps each type argument on the declaring type that owns it, so `Outer<A>.Inner` is named
  `Outer<A>+Inner` and never collides with a non-nested `Inner<A>`.
- Two event-store aggregate types registered with `WithEventStore<TAggregate>` whose default collection names
  collide (read-model, events, checkpoint, or, when enabled, integrity-state) fail registration with
  `InvalidOperationException` naming both aggregate types, instead of silently sharing data.
- A default collection name is derived from a mapped type's, an aggregate type's, or a queue payload type's CLR type
  name, so renaming that class changes its default collection name. Pin the previous name explicitly across a
  rename with `MongoOptions.CollectionTypeMap`, `WithEventStore<TAggregate>`'s configure callback
  (`MongoEventStoreBuilder<TAggregate>.WithCollectionPrefix(string)`), or `MongoQueueBuilder<TPayload>.WithCollectionName(string)`,
  respectively.
- The lock document's per-acquisition token is an internal implementation detail, not part of the documented
  contract. A document written without it, by an earlier release or by an older instance taking over an expired
  lock, keeps expiring and being reacquired normally. This guarantee assumes no instance sharing a configured
  `HolderId` runs an older, pre-token release concurrently against the same lock; see
  [Migrating from 0.x](migrating-from-0.x.md#distributed-locking-per-acquisition-token) for the rolling-upgrade
  boundary this implies.
- The lock document's `FenceCounter` field is likewise an internal implementation detail. The migration runner
  increments it inside a migration transaction to check ownership on the server; documents without it stay valid,
  and extension, release and takeover leave it alone. Older instances ignore it and do not run that check, so
  transactional migrations are only fenced against a takeover while every instance runs a release that has it.
- The `_rebuildId` element of a [rebuilt read model](event-store.md#rebuilding-read-models-and-checkpoints) is an internal
  implementation detail: its value and lifetime can change. The name is reserved. Instances of earlier releases ignore
  the element, so they can overwrite a rebuilt read model with an append that started before the rebuild. Rebuild only
  while every instance runs a release that supports it.

## Metrics

Metric names, tags and units are part of the stored-data contract above. Each package that records metrics uses one
meter, and the linked section lists its instruments with their tags and units:

| Meter | Constant | Package | Instruments, tags and units |
|---|---|---|---|
| `Chaos.Mongo.Queues` | `MongoQueueMetrics.MeterName` | `Chaos.Mongo` | [Message Queues: Diagnostics](queues.md#diagnostics) |
| `Chaos.Mongo.Outbox` | `OutboxMetrics.MeterName` | `Chaos.Mongo.Outbox` | [Transactional Outbox: Metrics](transactional-outbox.md#metrics) |
| `Chaos.Mongo.EventStore.Integrity` | `IntegrityMetrics.MeterName` | `Chaos.Mongo.EventStore` | [Tamper Evidence: Metrics](tamper-evidence.md#metrics) |

`Chaos.Mongo.EventStore.Integrity` is the Event Store integrity meter: integrity anchoring and the sealing sweep both
record into it. `Chaos.Mongo.GridFS` exposes no meter.

## Tamper-evidence format

The tamper-evidence format (see [Tamper Evidence](tamper-evidence.md) and its
[specification](tamper-evidence-specification.md)) is versioned separately from the packages:

- Format v1 stays verifiable by every future package version, including future majors.
- A new format version arrives at most as opt-in in a minor release. Writing it by default requires a major
  release.

## Platform

- .NET versions and MongoDB server versions are dropped in a minor release when their vendor ends support.
- Dependency minimums are raised in a minor release only when needed.

## Not covered

This policy does not cover: internal types, the text of log and exception messages, performance characteristics, and
undocumented behavior. These can change in any release.
