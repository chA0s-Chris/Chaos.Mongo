# Add several outbox messages in one call

## Rationale

`IOutbox.AddMessageAsync` inserts one message per call, so an operation that writes many messages needs one round trip per message inside the caller's open transaction. The loop is already atomic, but it makes the transaction longer. Transactions have a time limit and conflict more often the longer they run. See [issue #372](https://github.com/chA0s-Chris/Chaos.Mongo/issues/372).

The goal is a method on `IOutbox` that adds several messages of one payload type through a single insert operation, without breaking existing `IOutbox` implementations. Different payload types in one call, publishing several messages to the broker at once and bulk publishing for queues are out of scope.

## Acceptance Criteria

- [ ] `IOutbox` has a method `AddMessagesAsync<TPayload>` that adds several messages of one payload type in one call. The messages are stored when the caller's transaction commits, and none is stored when it aborts.
- [ ] The default outbox and typed outboxes send one `insert` command containing all messages of a call that fits the server's limits for a write command, not one command per message.
- [ ] Apart from `_id` and `CreatedUtc`, a message stored by `AddMessagesAsync` is the same BSON document as one stored by `AddMessageAsync` for the same payload and correlation ID, both with and without a correlation ID.
- [ ] The messages of one call are stored with distinct, non-empty `ObjectId` values as `_id` and with one shared BSON date as `CreatedUtc`, which is the time of the outbox's `TimeProvider`.
- [ ] The default outbox and typed outboxes throw before anything is inserted when the session or the payload collection is `null`, the session has no active transaction, the payload type is not registered, or any payload is `null` or cannot be serialized, including one that follows valid payloads.
- [ ] An empty payload collection completes without sending an `insert` command. The default outbox and typed outboxes still reject a session without an active transaction and an unregistered payload type in that case.
- [ ] An `IOutbox` implementation that only implements `AddMessageAsync` compiles unchanged, and calling `AddMessagesAsync` on it passes every payload to `AddMessageAsync` in order, with the caller's session, correlation ID and cancellation token. A `null` payload throws before the first of these calls.
- [ ] The built-in outboxes and the default interface implementation enumerate `payloads` at most once per call.
- [ ] Automated tests cover the behavior above.
- [ ] `docs/transactional-outbox.md` and the XML documentation describe the method, including the shared correlation ID, the empty collection and the exceptions.
- [ ] `bash ./build.sh PackCheck` passes, which validates the packages against 1.0.0, without a compatibility suppression.
- [ ] `dotnet build -c Release Chaos.Mongo.slnx` completes without warnings.
- [ ] `bash ./build.sh Test` passes with the primary MongoDB image. It runs the complete test suite and enforces at least 95% merged line coverage and 90% for each package.

## Technical Details

### Contract

The signature is the one proposed in the issue. This is the exact contract; the default implementation is described below:

```csharp
Task AddMessagesAsync<TPayload>(IClientSessionHandle session,
                                IEnumerable<TPayload> payloads,
                                String? correlationId = null,
                                CancellationToken cancellationToken = default)
    where TPayload : class;
```

- **One correlation ID per call.** It is stored with every message of the call, because the messages of one call normally belong to one business operation. Callers that need different IDs call the method once per ID or use `AddMessageAsync`. An overload with an ID per message can be added later without breaking this one.
- **An empty collection is accepted and does nothing**, so callers don't need a guard. This has to be handled explicitly, because the driver's `InsertManyAsync` rejects an empty list. `MongoOutbox` checks the transaction and the registration first, so a wrong setup doesn't stay hidden until the first non-empty call.
- **Exceptions** match `AddMessageAsync`: `ArgumentNullException` for `session` and `payloads`, and `InvalidOperationException` for a missing transaction and an unregistered type. A `null` element throws `ArgumentException` with the parameter name `payloads`, because the argument itself is not `null`.
- `payloads` is enumerated at most once, so lazy sequences are safe. A call that is rejected earlier may not enumerate it at all.

### Default interface implementation

The [compatibility policy](../docs/compatibility-policy.md) only allows new interface members that have a default implementation. This one checks `session` and `payloads` for `null`, copies the payloads, rejects `null` elements and then awaits `AddMessageAsync` for each payload in sequence; a session doesn't support parallel operations in a transaction.

It doesn't check `session.IsInTransaction`. The transaction and registration rules belong to the implementation's `AddMessageAsync`, and test doubles may accept a session without a transaction. As a consequence, these checks don't run for an empty collection here. The XML documentation must distinguish what every implementation guarantees from what the built-in outboxes add.

The new member is declared in `PublicAPI.Unshipped.txt`. `CHANGELOG.md` is generated at release and stays unchanged.

### MongoOutbox and TypedOutbox

- `MongoOutbox` overrides the method and shares validation and message creation with `AddMessageAsync`, so the stored shape cannot drift apart.
- All payloads are serialized before the insert, so a serialization error also throws before anything is inserted.
- All messages go to one `InsertManyAsync` call with the session and the driver's default ordered mode. The outbox adds no batching of its own. The driver splits the operation only when it exceeds the server's limits for a write command, and the transaction keeps it atomic in that case too.
- The messages of a call share one `CreatedUtc` value. The driver assigns the `_id` values in payload order, so the approximate ordering described in the documentation is the same as for a loop.
- `TypedOutbox<TOutbox>` must forward the method to its `MongoOutbox`. Without that it compiles, but silently uses the default implementation and sends one insert per message.
- Errors of the insert propagate unchanged. A write error surfaces as the driver's `MongoBulkWriteException` instead of the `MongoWriteException` of a single insert; the documentation mentions this for callers that catch the specific type.

### Tests

- The number of `insert` commands is only visible in the commands the client sends. Subscribe to the driver's `CommandStartedEvent` through `MongoOptions.ConfigureClientSettings`, as `CommandRecorder` in `Chaos.Mongo.GridFS.Tests` does, and cover both the default and a typed outbox. The typed case is the regression test for the forwarding.
- Compare stored documents as raw `BsonDocument`s, so an additional or missing element fails the test. Assert `_id` and `CreatedUtc` on their own before removing them for the comparison; otherwise an uninitialized `CreatedUtc` goes unnoticed.
- A `FakeTimeProvider` makes `CreatedUtc` deterministic. Set its `AutoAdvanceAmount`, because with a clock that stands still, reading the time once per message would also pass.
- For the rejected calls, assert that no `insert` command was sent. An empty outbox collection after an aborted transaction doesn't prove that nothing was inserted.
- Test the default interface implementation with a hand-written `IOutbox` that only implements `AddMessageAsync`. A mocking framework would replace the default implementation.

### Documentation

`docs/transactional-outbox.md` gets a section on adding several messages under "Writing Messages" with an entry in the table of contents. The interface listing under "IOutbox", the exceptions under "Transaction Requirement" and the section "Correlation IDs" are updated to cover both methods.
