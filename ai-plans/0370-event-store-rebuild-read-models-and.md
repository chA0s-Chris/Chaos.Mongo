# Event store: rebuild read models and checkpoints from events

> Issue: [#370](https://github.com/chA0s-Chris/Chaos.Mongo/issues/370)

## Rationale

Every append starts from the stored read model, so a wrong read model stays wrong: after a fix in an event's `Execute`, stored state keeps the old result, and a missing read model makes every further append to its stream fail. Derived data verification can report both cases, but nothing repairs them, and a workaround in application code can lose against concurrent appends. This plan adds a maintenance API that replays the events and replaces the read model and the existing checkpoints, for one aggregate or for all aggregates of a store.

The work stays one issue because both operations share the replay and the protection against concurrent appends. It is delivered as a stack so that the change to the append path is reviewed with the single rebuild that needs it, separately from the run over a whole store.

## Acceptance Criteria

### Layer 1: One aggregate

- [x] After a change to `Execute`, rebuilding an aggregate replaces its read model and the state of every existing checkpoint with the result of a replay from the first event. This also works when a stored state is missing or can no longer be deserialized.
- [x] A missing read model is restored, and appends to that stream work again.
- [x] `CreatedUtc` keeps the read model's stored value. If that is missing or unreadable, the rebuild uses the value of the earliest checkpoint with a readable one, and then the first event's `CreatedUtc`. The read model and all checkpoints carry the same value afterwards, unless `Execute` assigns `CreatedUtc`.
- [x] A rebuild that commits during an append loses neither the appended events' changes nor the rebuilt state. An append that would replace a read model rebuilt since it was loaded rolls back completely. It retries within its retry budget when all its versions are store-assigned, and otherwise throws `MongoConcurrencyException`. This holds for single and multi-stream appends, with and without the bulk-write optimization.
- [x] A rebuild that fails before its commit, for example because `Execute` throws, leaves the read model and the checkpoints of the aggregate unchanged.
- [x] A rebuild fails when events are detectably missing, including when the stored read model is ahead of the events.
- [x] A rebuild fails before it writes when the aggregate's mapping rejects the element that marks a rebuilt read model, or would make it part of the aggregate.
- [x] Rebuilding an aggregate that has no events, no read model and no checkpoints returns `null`. If a read model or checkpoint exists without any events, the rebuild fails and changes nothing.
- [x] When a rebuild and a personal data erasure of the same aggregate overlap, the read model and the checkpoints end up with the rebuilt state and without the erased values. A `CreatedUtc` that `Execute` took from personal data is excluded and documented as a limit.
- [x] An erasure removes the erased values from every checkpoint document at or after the first affected version, including one whose identifier fields are in another order and several documents at the same version. If the read model is missing inside its transaction, the erasure fails and changes nothing.
- [x] For a protected stream with an intact chain, `VerifyDerivedDataAsync` reports consistent data after a rebuild, including for streams with erased personal data. If `Execute` assigns `CreatedUtc`, `CreationTimeConsistent` can be `false` and values derived from `CreatedUtc` can differ, as they can after ordinary appends. The documentation says so. Events, hash chains and anchors are unchanged.
- [x] `docs/event-store.md` covers when and how to rebuild one aggregate, including during a deployment, the limits and the required MongoDB permissions. `docs/tamper-evidence.md` names the rebuild as the repair for differing or missing read models.
- [x] Automated tests cover the behavior above. On this branch, package validation against 1.0.0 passes, the Release build has no warnings and `bash ./build.sh Test` passes, including the coverage gate.

### Layer 2: All aggregates

- [x] Rebuilding all aggregates of a store includes those without a read model and reports one result for each aggregate it visits while it runs.
- [x] An aggregate that cannot be rebuilt is reported with its error and keeps its stored data, and the run continues with the next one.
- [x] A run can be cancelled, and a later run can continue after the last reported aggregate.
- [x] An error that affects the whole store, such as a lost connection, a missing permission or an unsuitable aggregate mapping, ends the run with an exception instead of being reported for every aggregate. So does a commit whose outcome is unknown.
- [x] `docs/event-store.md` covers rebuilding all aggregates, including progress, failures and resuming.
- [x] Automated tests cover the behavior above. On the complete stack, package validation against 1.0.0 passes, the Release build has no warnings and `bash ./build.sh Test` passes, including the coverage gate.

## Technical Details

### Stack Design

1. `0370-event-store-rebuild-read-models-and-single` — let appends detect a rebuilt read model and add the rebuild of one aggregate, with documentation.
2. `0370-event-store-rebuild-read-models-and-all` — add the rebuild of all aggregates of a store; depends on the single rebuild.

Both layers ship in the same release, because the second adds a member to the interface that the first introduces.

### API

New types in the `Chaos.Mongo.EventStore` namespace. The signatures are exact; documentation comments are omitted.

```csharp
public interface IDerivedDataRebuilder<TAggregate>
    where TAggregate : class, IAggregate, new()
{
    // Layer 1
    Task<TAggregate?> RebuildAsync(Guid aggregateId, CancellationToken cancellationToken = default);

    // Layer 2
    IAsyncEnumerable<DerivedDataRebuildResult> RebuildAllAsync(Guid? afterAggregateId = null, CancellationToken cancellationToken = default);
}

// Layer 2
public sealed class DerivedDataRebuildResult
{
    public required Guid AggregateId { get; init; }
    public Exception? Error { get; init; }
    public Boolean Succeeded { get; }
}
```

- `WithEventStore` registers the service as a singleton for every store, protected or not.
- `RebuildAsync` returns the rebuilt aggregate. It accepts every ID that appends accept, including an empty one.
- `RebuildAllAsync` does its work while the caller enumerates it. To resume, the caller passes the last reported `AggregateId`. Only `null` starts from the beginning.
- An incomplete stream throws `MongoEventStoreException`. The rebuild sets `AggregateType` and `AggregateId` on it, and on a `MongoEventStoreException` that `Execute` throws. Other exceptions from `Execute` propagate unchanged.

### Detecting a rebuild during an append

- An append loads the read model before its transaction and later replaces it by ID only, so a rebuild that commits in between would be overwritten. The stream position does not change, so the unique `(AggregateId, Version)` index cannot detect this.
- A rebuild stores the read model with a new random value in the additional element `_rebuildId`. An append remembers the value it loaded, or its absence, and replaces the read model of an existing stream only if the value is still the same. No match is a conflict like a taken stream position and rolls back the whole batch. The upsert remains only for the first append to a stream. Appends that write no read model, such as observational ones, stay as they are. So do appends of aggregates whose mapping rules out a rebuild. They write their data unchanged, including an own `_rebuildId`.
- The append's own replacement drops the element. This is safe, because that append also took a stream position, on which every older append fails.
- An append needs no additional round trip, on either write path. The bulk write checks the matched count of its result.
- The mismatch gets its own internal signal, as a duplicate event key has today. Only that signal is retried, not every `MongoConcurrencyException`, because the eraser and `onBeforeCommit` callbacks can throw that type for other reasons.
- Derived data verification ignores the element in the read model, unless the aggregate maps that name itself.
- Class maps that the event store registers ignore unknown elements. Other mappings can reject `_rebuildId`, capture it in an extra-elements member, which would carry it into later checkpoints, or already use the name. Before it reads a stream, a rebuild therefore checks the class map of the aggregate, including inherited members. It throws `InvalidOperationException` and names the cause if the class map does not ignore unknown elements, has an extra-elements member or maps a member to `_rebuildId`. It also throws for an aggregate with a custom serializer that is not based on a class map, because that cannot be checked.
- Rejected alternatives: comparing the complete read model in every append costs a round trip or a larger command for a rare operation. Recording the rebuild as an event adds a permanent event to every stream. Requiring that no appends run loses data silently when the requirement is not met.

### Rebuild

- One transaction with snapshot read concern and primary read preference, both set explicitly, reads the events, checkpoint versions and creation times, and writes the results. A concurrent state-changing append writes the same read model, so MongoDB aborts one of the two transactions and the driver repeats it. Two rebuilds that restore the same missing read model conflict in the same way.
- `PersonalDataEraser<TAggregate>` and the rebuild share the replay, which executes only state-changing events. Observational events are not validated again. The eraser keeps its behavior: it starts from a checkpoint before the first erased version and rewrites only the later checkpoints. It changes in four points:
  - It reads the read model's `CreatedUtc`, version and revision inside its transaction, so that it does not work with values that a concurrent rebuild has repaired. If the read model is missing there, the erasure fails and rolls back, because it could not conflict with an overlapping rebuild.
  - It updates every checkpoint document of a version, as the rebuild does. Today it misses a document whose identifier fields are in another order, and the erased values stay in it. If a version has two documents, the erasure fails today.
  - It stores the `CreatedUtc` that the replay gives, instead of putting the previous value back. This also removes a date that `Execute` took from erased data if the replay starts with the original value. It does not if the read model or the starting checkpoint already contains that date. Detecting this needs a second replay in the rebuild, the erasure and the verification, so the documentation tells applications not to assign `CreatedUtc` in `Execute`, and never from personal data.
  - It always modifies the read model document. MongoDB treats a replacement with identical content as no write, so an overlapping rebuild that read the events before the erasure would not conflict and could store the erased values again. If the replacement changes nothing, the eraser writes the same elements in another order and then replaces the read model again, in the same transaction. This forces the conflict and leaves no trace in the stored document. The extra write must not add an element or change a value, because a validator on the collection could reject it and the erasure would fail. A validator that checks the order of the elements can still reject it. If the second replacement changes nothing either, because the class map stores only the identifier, the erasure fails and rolls back.
- Stored states are never deserialized as a whole. Only `CreatedUtc` is read from them, and the version and revision from the read model. `CreatedUtc` is read with the serializer of its mapped member, and each source without a readable value falls through to the next. The replay starts with the selected value. If `Execute` assigns `CreatedUtc`, the new value is stored like any other state, as appends do, so that a replay from a checkpoint gives the same result as a full replay.
- `DerivedDataVerifier<TAggregate>` picks its source before it checks the value and reads only BSON dates. It changes to read the value with the same serializer, because it would otherwise report a difference after a rebuild when `Execute` uses a creation time with a custom representation.
- The rebuild also serves unprotected stores, whose class maps can use other ID representations and element names. Its filters therefore use the active serializers of the mapped members, not the standard UUIDs that the integrity code assumes.
- A rebuilt checkpoint gets a new state and revision, and the chain hash of its event if that event is sealed. Every document stored for a version is updated, also when the fields of its identifier are in another order, by filtering on the identifier's fields or on the stored identifier. Existing checkpoints are rebuilt even when checkpoints are disabled. Missing ones are not created.
- An incomplete stream must not replace a good read model. The rebuild fails when:
  - the revisions of the state-changing events do not increase by one from 1, after `LegacyRevision` has filled in the revisions of events stored without one;
  - the stream has events, but none that changes state;
  - a state-changing event has a version below 1;
  - the last event, which can be observational, records a different revision than the replay reaches, because later appends would fail;
  - the stream has no events, but a read model or checkpoint exists;
  - a checkpoint has no state-changing event at its version;
  - the stored read model has a readable version or revision higher than the replay reaches.
- If the read model or a checkpoint that causes such a failure is itself wrong, it must be deleted before the rebuild. The documentation says so.
- Missing observational events are not detected, because they do not affect the result.
- Events are read through a cursor, so memory use does not grow with the stream. The replay must finish within the server's transaction lifetime, 60 seconds by default. The documentation names this limit and `transactionLifetimeLimitSeconds`. It also says that the driver repeats a rebuild that exceeds the limit or conflicts with an append, for up to about two minutes, so long streams should be rebuilt while they receive few appends.
- The concurrency tests must reach the races. Append tests commit the rebuild after the append has loaded the read model and before its transaction, which the existing `AfterStreamHeadRead` hook is too early for. One of them uses a multi-stream batch in which a different stream has explicit versions. Another test commits an append that creates a checkpoint after the rebuild has read the events, and checks that the repeated rebuild includes both. The erasure test commits an erasure with an unchanged read model after the rebuild has read the events.

### Rebuilding all aggregates

- The run finds the streams in stored ID order through the events collection, one indexed lookup per stream as in the sealing sweep. `SealingSweepQueries<TAggregate>` and `StoredAggregateId` assume standard UUIDs, but an unprotected store can map the ID differently. The run therefore reads and compares IDs with the active event serializer. The lookup reads from the primary and only visits IDs of the BSON type that the mapping writes. An ID that the mapping would write differently is logged and skipped, because the store cannot find its events either.
- Each aggregate has its own transaction. Documents whose aggregate ID cannot be read are logged and skipped. Read models and checkpoints without any events are neither visited nor reported, which the documentation says.
- These errors propagate and end the run: cancellation, connection failures, server selection timeouts, missing permissions, an unsuitable aggregate mapping, and a commit whose write concern is not met or whose outcome is still unknown after the driver's retries. Every other error becomes the result of its aggregate, including one that exceeds the transaction lifetime.
- The origin of an error decides, not only its type. An exception that `Execute` throws always belongs to its aggregate, even if it is a `TimeoutException` like the driver's server selection timeout. Only a cancellation that the caller requested ends the run in every case.
- A resumed run starts after the given ID. It does not visit streams created before that ID in the meantime, does not repeat reported failures, and may repeat a rebuild that was committed but not yet reported. The documentation covers this and how to repeat a failure with `RebuildAsync`.

### Documentation

- Deployment: rebuild only after every instance runs the new `Execute` code. Older instances keep writing old state, and instances before this release also overwrite a rebuild without noticing. If a rebuild ran too early, run it again.
- Fields that the application writes to the read model outside `Execute` are reset, as they are after an erasure.
- Tamper evidence: a difference can be a sign of tampering. Verify the stream and find the cause before a rebuild replaces the differing data. The rebuild itself does not verify the chain.
- `_rebuildId` is a reserved element of the read model. Other readers of the collection must ignore unknown elements, and a strict schema on the collection must allow it before a rebuild is used. Applications must change their own fields with field updates, because replacing the document removes the element. Verifiers before this release report a rebuilt read model as differing until the next state-changing append. `docs/compatibility-policy.md` lists the element as an internal detail.
- A rebuild does not change the revision, so `expectedRevision` does not detect it. An event whose content was copied from state loaded before the rebuild can write the old values back. A validation in an observational event can likewise pass on state loaded before the rebuild. Callers must reload after a rebuild, and appends that depend on the repaired fields should be paused during it. The existing promise about `expectedRevision` is corrected accordingly.
- The existing descriptions of append conflicts, `MongoConcurrencyException`, the missing read model and the affected stream in `docs/event-store.md` are updated. So is the XML documentation of `IEventStore<TAggregate>`, `IMultiEventStreamAppender`, `IAggregateRepository<TAggregate>.Collection`, `MongoConcurrencyException` and `MongoEventStoreException`.
- Unknown commit outcome: the rebuild may have been applied, and repeating it is safe, unless `Execute` calculates `CreatedUtc` from its previous value.
- Permissions: `find` on events, `find`, `insert` and `update` on the read model, `find` and `update` on checkpoints.
