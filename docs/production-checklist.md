# Production Checklist

Go through this list before a deployment that uses Chaos.Mongo goes to production. For each package, it states which
indexes are created and how, which data expires or is kept, and which meters to export. It links to the detailed
sections instead of repeating them.

## All packages

- [ ] **Pin collection names.** Default names derive from CLR type names, so a rename moves data to an empty
  collection. Pin every name explicitly; see [Collection names](configuration.md#collection-names).
- [ ] **Decide who creates indexes.** Run configurators at startup with `MongoOptions.RunConfiguratorsOnStartup`
  or in a deployment step with `IMongoConfiguratorRunner.RunConfiguratorsAsync`. Grant the identity that reconciles
  indexes permission to create, list and drop them on the affected collections. To run the application with a role
  that lacks index privileges, provision its indexes before deployment and disable every runtime path that manages
  them. For event-store appends, this includes setting `WithoutConcurrencyIndexVerification()`. For outboxes,
  start the processor manually after provisioning because `WithAutoStartProcessor()` also runs configurators.
  Queue subscriptions always reconcile their own indexes at startup. See [Database Configurators](configurators.md).
- [ ] **Create the indexes your own queries need**, for example on read models and mapped collections, with a
  migration or a configurator. `CreateOneOrUpdateAsync` replaces an index whose definition changed; see
  [Index Management](index-management.md).
- [ ] **Export the meters** listed below to your monitoring backend, for example by adding each meter name to your
  OpenTelemetry `MeterProviderBuilder` with `AddMeter`. Duration histograms record seconds.

## Chaos.Mongo

**Indexes**

| Collection | Index | Created |
|---|---|---|
| Every queue's collection | `IX_Queue_Processing`, which serves acquisition and the listing of dead-lettered items; `IX_Queue_NextAttempt` once a [retry backoff](queues.md#retry-backoff) is configured; `IX_Queue_ClosedUtc_TTL` while a retention period is configured | By the queue's subscription when it starts, through `WithAutoStartSubscription()` or `IMongoQueue<TPayload>.StartSubscriptionAsync` |
| Your mapped collections | Whatever your migrations and configurators create | By your migrations and configurators |

Grant each queue worker `createIndex` and `listIndexes` on its queue collection even when the indexes already
exist. Reconciliation also needs `dropIndex` to remove obsolete or conflicting indexes and to remove the TTL
index when immediate deletion is configured.

`IX_Queue_NextAttempt` keeps polls cheap while many items wait for their retry. On an existing collection, the first start
with a backoff builds it and waits for the build, which scans the whole collection and can delay startup. If you provision
indexes separately, add it before you enable the backoff. Removing the backoff doesn't drop the index; drop it by hand once no
instance uses the backoff. Enable the backoff only once every instance runs a version that supports it.

**Retention**

| Data | Kept | Configure with |
|---|---|---|
| Successfully processed queue items | One hour (`MongoDefaults.QueueRetentionPeriod`), then removed by the TTL index on `ClosedUtc` | `MongoQueueBuilder<TPayload>.WithRetentionPeriod(...)`, or `WithImmediateDelete()` to delete them right away |
| Terminal queue items (attempts exhausted), including the message of their last failure | Indefinitely, for inspection and dead-letter handling | Requeue or delete them with [`IMongoQueueDeadLetters<TPayload>`](queues.md#dead-lettered-items) |
| Migration history (`_migrations`) | Indefinitely; it records which migrations ran | — |

**Metrics:** the meter `MongoQueueMetrics.MeterName` (`Chaos.Mongo.Queues`); see [Diagnostics](queues.md#diagnostics).
Alert on a sustained rate of `chaos.mongo.queue.processing.failed`, on any increase of
`chaos.mongo.queue.lock.recovered`, and on a high percentile of `chaos.mongo.queue.processing.queue_age`, which
only successfully processed items record.
`chaos.mongo.queue.lock.recovered` increases when an acquisition recovers an expired or malformed lock, grants
another attempt and finds no deferred-retry marker. Usually the previous attempt was abandoned: the process crashed,
or a handler outlived its lease. A failed follow-up write of an attempt also leads to an increment if a later
acquisition grants another attempt: the deferred-retry marker of a handled failure, the update that schedules a retry
with a backoff if it isn't applied, the completion of a successful handler (which can then run again), or the lock
release after a shutdown-caused cancellation. With no attempt left, that acquisition marks the item terminal instead.
A retry that the backoff scheduled is not counted. Each transition of an item to terminal increments
`chaos.mongo.queue.processing.failed` with `queue.result` = `terminal`, but no instrument reports how many terminal
documents have accumulated; check `IMongoQueueDeadLetters<TPayload>.CountAsync` as well. Requeueing old items raises
`chaos.mongo.queue.processing.queue_age`, because it is measured from the item's creation.

## Chaos.Mongo.EventStore

**Indexes**

| Collection | Index | Created |
|---|---|---|
| `{prefix}_Events` | `AggregateId_with_Version_Unique`, unique, on `{ AggregateId: 1, Version: 1 }` (the default element names; a class map can rename them, see [MongoDB Roles](event-store.md#mongodb-roles)), which optimistic concurrency relies on | By configurators, and verified (or created) by the first append on each connection unless `WithoutConcurrencyIndexVerification()` is set; see [Builder Options](event-store.md#builder-options) |
| `{prefix}_Checkpoints` | `Checkpoint_AggregateId_with_Version` on `{ _id.AggregateId: 1, _id.Version: -1 }` and `Checkpoint_AggregateId_with_Revision` on `{ _id.AggregateId: 1, Revision: -1 }` | By configurators when checkpoints are enabled with `WithCheckpoints(...)` |
| `{prefix}` (read model) | None beyond `_id` | Create the indexes that your queries through `IAggregateRepository<TAggregate>.Collection` need |
| Anchors, with [integrity anchoring](tamper-evidence.md#anchoring) | `Sequence_Unique` for assigned sequence numbers, `Status`, and the partial indexes `Unnotified_Sequence` and `Unconfirmed_Sequence` | By the anchoring configurator |
| Anchor leaves | `AggregateType_with_AggregateId_with_AnchorSequence_with_Version`, `AnchorId_with_Index_Unique`, and `AggregateId_with_AggregateType` | By the anchoring configurator |

For protected stores, check [tamper-evidence permissions](tamper-evidence.md#mongodb-roles) in addition to
[core Event Store roles](event-store.md#mongodb-roles). The core guide covers the
`MongoConcurrencyIndexMissingException` an application role without `createIndex` otherwise gets.

**Retention.** The event store retains events, read models and checkpoints indefinitely. Use
[`IPersonalDataEraser<TAggregate>`](tamper-evidence.md#erasing-personal-data) to remove personal data.
The anchoring worker updates anchor status and timestamps. Completed anchors, their leaves and their evidence are
retained indefinitely. During cleanup the worker deletes the leaves of discarded attempts and removes attempt
records discarded more than 24 hours ago.

**Metrics.** Export `IntegrityMetrics.MeterName` (`Chaos.Mongo.EventStore.Integrity`) when anchoring or the
retroactive sealing sweep is enabled. Alert on increases in `chaos.mongo.eventstore.anchoring.malformed_candidates_skipped`
for either feature. With anchoring enabled, also alert on increases in `chaos.mongo.eventstore.anchoring.delay_exceeded`,
`chaos.mongo.eventstore.anchoring.revocation_confirmation_delay_exceeded`, and
`chaos.mongo.eventstore.anchoring.revoked_timestamps`. See [Anchoring](tamper-evidence.md#anchoring).

## Chaos.Mongo.Outbox

**Indexes**

| Collection | Index | Created |
|---|---|---|
| Every outbox's collection | `IX_Outbox_Polling`; `IX_Outbox_Failed`, which serves the listing of failed messages; `IX_Outbox_ProcessedUtc_TTL` while a retention period is configured; `IX_Outbox_FailedUtc_TTL` while `WithExpireFailedMessages()` is configured as well | By configurators: `RunConfiguratorsOnStartup`, `IOutboxConfiguratorRunner.RunConfiguratorsAsync`, or `WithAutoStartProcessor()` for the outboxes it starts; see [Processor Startup](transactional-outbox.md#processor-startup) |

Version 1.0 did not create `IX_Outbox_Failed`. If you provision indexes separately, add it to existing outboxes. Otherwise
the first configurator run after the upgrade builds it and waits for the build, which can delay startup; see
[Managed Indexes](transactional-outbox.md#managed-indexes).

**Retention**

| Data | Kept | Configure with |
|---|---|---|
| `Processed` messages | Indefinitely, unless a retention period is configured | `OutboxBuilder.WithRetentionPeriod(...)` |
| `Failed` messages | Indefinitely by default; they expire after the retention period only when `WithExpireFailedMessages()` is also enabled | `WithExpireFailedMessages()` together with `WithRetentionPeriod(...)`, or requeue and delete them with [`IOutboxFailedMessages`](transactional-outbox.md#failed-messages) |

A message only reaches `Failed` with a finite `WithMaxRetries(...)`; by default, delivery is retried indefinitely. See
[Retention and Cleanup](transactional-outbox.md#retention-and-cleanup).

**Metrics:** the meter `OutboxMetrics.MeterName` (`Chaos.Mongo.Outbox`), tagged per outbox with `outbox.destination`;
see [Metrics](transactional-outbox.md#metrics) and set up the [Suggested Alerts](transactional-outbox.md#suggested-alerts).
No instrument reports how many `Failed` messages have accumulated; check `IOutboxFailedMessages.CountAsync` as well.

## Chaos.Mongo.GridFS

**Indexes**

| Collection | Index | Created |
|---|---|---|
| `{bucketName}.files` | `filename_1_uploadDate_1` on `{ filename: 1, uploadDate: 1 }` | While automatic index creation is on (the default): by the bucket's configurator for registered buckets, and by the lazy check before the first upload or replace. The lazy check creates indexes on a populated collection only for registered buckets. Always by `IGridFSBucket<TMetadata, TFileId>.EnsureIndexesAsync`. See [GridFS: Indexes](gridfs.md#indexes) |
| `{bucketName}.chunks` | `files_id_1_n_1`, unique, on `{ files_id: 1, n: 1 }` | As above. Uploads with caller-supplied IDs require it and fail without it |

Existing indexes with the same keys are kept, whatever their names. Uploads and replacements check the indexes
before using a bucket whose service provider has no cached result. A pending unique chunks index build is checked again
on the next use. The check needs `listIndexes` and can also need `find` on the chunks collection for the readiness hint.
Automatic index preparation on unregistered buckets and uploads with caller-supplied IDs also require `find` on the
files collection. Caller-supplied IDs require that access even when automatic index creation is off.
See [GridFS index permissions](gridfs.md#permissions). Creating indexes needs `createIndex`. With a role that lacks
it, create the indexes before deployment and turn automatic index creation off. Create the indexes before a
transaction first uses a bucket: the lazy index check runs outside the caller's session, and an upload or replace
inside a transaction throws when it waits more than 5 seconds for another caller's index check, or when MongoDB stops
the check's index creation at its 5-second `maxTimeMS`, for example because the transaction already touched the
files collection. See [Indexes and Transactions](gridfs.md#indexes-and-transactions).

**Retention.** Files are kept until deleted. Uploads that fail without clean-up, for example after a crash, leave
orphaned chunks; remove them with [`DeleteOrphanedChunksAsync`](gridfs.md#orphaned-chunks).

**Metrics:** none.

## Related documentation

- [Configuration](configuration.md)
- [Database Configurators](configurators.md)
- [Index Management](index-management.md)
- [Message Queues](queues.md)
- [Event Store](event-store.md)
- [Tamper Evidence](tamper-evidence.md)
- [Transactional Outbox](transactional-outbox.md)
- [GridFS](gridfs.md)
- [Compatibility Policy](compatibility-policy.md)
- [Requirements](requirements.md)
