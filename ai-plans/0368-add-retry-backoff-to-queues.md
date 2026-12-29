# Add retry backoff to queues

> Issue: [#368](https://github.com/chA0s-Chris/Chaos.Mongo/issues/368)

## Rationale

When a queue handler fails, the item stays locked until its lease expires, and only then is it retried. The lease must be longer than the slowest handler, but short enough for failed items to be retried soon. With the default of 5 minutes, one transient error delays an item by about that long, and a dependency that stays down is retried at a constant rate.

This plan adds an opt-in exponential backoff to queues, with the API and formula the outbox already has. A failed item is unlocked and gets the time of its next attempt, so the retry delay no longer depends on the lease. The lease then only covers abandoned attempts. Queues that never use a backoff keep working as they do today.

## Acceptance Criteria

- [ ] With a backoff configured, a failed item is retried after the computed delay, even when the lease is much longer. A scheduled retry is never acquired before its delay has passed, also for delays with fractions of a millisecond and when other items wake the subscription earlier.
- [ ] The delay is `initialDelay × 2^(AttemptCount − 1)`, capped at `maxDelay`, also for attempt counts whose uncapped delay would overflow. The retry budget is counted as before.
- [ ] A handler failure, a handler that cannot be resolved and a payload that cannot be deserialized all use the backoff.
- [ ] Other items are processed while a failed item waits, and waiting items alone don't make the subscription poll without a pause.
- [ ] If the update that schedules the retry isn't applied, the item stays locked and is retried after the lease expires. If the lock has changed hands, the update changes nothing.
- [ ] If the time of the next attempt is beyond what `DateTime` can represent, the item isn't unlocked and is retried after the lease expires, as without a backoff.
- [ ] An abandoned attempt is recovered when its lease expires, regardless of any next-attempt time stored on the item.
- [ ] `chaos.mongo.queue.lock.recovered` doesn't count a retry that the backoff scheduled.
- [ ] A queue that has never used a backoff keeps its retry timing, stored documents and indexes.
- [ ] After the backoff is removed from the configuration, an item that is already waiting is still retried at its stored time, and `IX_Queue_NextAttempt` stays. A failure after that is retried when the lease expires.
- [ ] A delay of zero or less throws `ArgumentOutOfRangeException`, as in the outbox.
- [ ] `MongoQueueDefinition` exposes the configured backoff.
- [ ] Requeueing a dead-lettered item clears a stored next-attempt time.
- [ ] With a backoff, a poll whose availability check finds nothing runs no sorted selection. The keys and documents read by the availability check and by the check for remaining items stay within the same fixed limit for a small and a large number of waiting items, also right after a large backlog. An integration test confirms both with the database profiler and passes on all three images of `MongoDbTestImages`.
- [ ] `docs/queues.md` covers the option, how it relates to the lease, the rolling-upgrade behavior, the effect of removing it, the new index and `NextAttemptUtc`. `docs/production-checklist.md` and `docs/compatibility-policy.md` cover the new index.
- [ ] Automated tests cover the behavior above.
- [ ] `bash ./build.sh Test` passes, including the coverage gate.
- [ ] `bash ./build.sh PackCheck` passes, including package validation against 1.0.0.
- [ ] `dotnet build -c Release Chaos.Mongo.slnx` completes without warnings.

## Technical Details

### API

All members are new. The signatures are exact; documentation comments are omitted.

```csharp
// MongoQueueBuilder<TPayload>
public MongoQueueBuilder<TPayload> WithRetryBackoff(TimeSpan initialDelay, TimeSpan maxDelay);

// MongoQueueDefinition
public TimeSpan? RetryBackoffInitialDelay { get; init; }
public TimeSpan? RetryBackoffMaxDelay { get; init; }

// MongoQueueItem
public DateTime? NextAttemptUtc { get; internal set; }
```

- The definition uses the property names of `OutboxOptions`. Both are `null` without a backoff, and the builder always sets both. The subscription uses the backoff only when both are set. They must not be `required`, which would break existing object initializers.
- As in the outbox, an `initialDelay` above `maxDelay` is valid and means a constant delay of `maxDelay`.
- With `WithNoRetry()`, a configured backoff schedules no retries. An item that is already waiting when the option is set still waits for its stored time. The acquisition then makes it terminal, because its retry budget is used up.
- `NextAttemptUtc` is named as in the outbox. Its element name is pinned in `MongoSerializationSetup`, and it is omitted while `null`.
- The documentation comments of `MongoQueueDefinition.MaxRetries`, `MongoQueueItem.DeferredUtc` and `HandleFailedQueueItemAsync` say that a failed item waits for its lease. They must cover the backoff as well.

### Scheduling a retry

- With a backoff, `HandleFailedQueueItemAsync` replaces the retry update it performs today with one that sets `NextAttemptUtc` and `Error`, sets `IsLocked` to `false` and removes `LockedUtc`. It uses the existing ownership filter. All three kinds of failure already go through this method, and `IsLastAttempt` still decides whether there is a retry.
- The delay starts when the failure is handled, not when the item was acquired.
- The doubling stops at `maxDelay`, like `ComputeNextAttemptUtc` in `OutboxProcessor`.
- BSON dates have millisecond precision, and the driver cuts off the rest. The time of the next attempt is therefore rounded up to the next full millisecond before it is stored, after the cap has been applied to the delay. Without this, an insert or the signal for remaining items could trigger a poll that acquires the item too early. All positive delays stay valid, and rounding adds less than a millisecond.
- A valid delay can still lead to a time that `DateTime` cannot represent, for example `TimeSpan.MaxValue`. The same applies if only the rounding exceeds the range. The retry update without a backoff is then used: the item stays locked, and `DeferredUtc` keeps the later acquisition from counting as a recovered lock.
- The update doesn't set `DeferredUtc`. That field marks an item that is still locked after a handled failure. An unlocked item is never counted as a recovered lock, not even by an instance running 1.0.
- The update uses `CompletionGraceTimeout` instead of the subscription's token, like the completion and the lock release at shutdown. Otherwise a handler that fails while the subscription stops would leave its item locked for the whole lease.
- The update has three outcomes besides success, and none of them leads to another write:
  - It isn't applied. The item waits for its lease. When that lease is recovered, `lock.recovered` counts it, as for the other failed follow-up writes.
  - It reports an error although the server applied it, for example when the reply is lost. The item is then unlocked and retried at the stored time.
  - It matches nothing because the lock has changed hands. The state written by the new owner stays as it is.
- The subscription cannot tell the first two apart. The warning it logs for an error therefore says that the retry may not have been scheduled, and that the item is retried after its lease in that case.
- The log message of a scheduled retry names the time of the next attempt instead of the lease.

### Selecting and acquiring items

- `CreateAvailableQueueItemFilter` requires an unlocked item to have no `NextAttemptUtc` or one that is due, that is, not later than the current time. Polling, acquisition and the check for remaining items all use this filter, so waiting items neither fill a batch nor trigger another poll right away.
- The condition applies only to unlocked items. An instance running 1.0 can acquire a waiting item without clearing its `NextAttemptUtc`. If that instance crashes, the lease alone must decide about the recovery.
- The condition applies whether or not the subscription has a backoff itself. Items that are already waiting keep their time when the backoff is removed from the configuration or when instances are configured differently. Removing it only affects later failures. The cost is accepted: `IX_Queue_Processing` doesn't contain `NextAttemptUtc`, so on MongoDB 7.0 and 8.0 a poll of a queue without a backoff can read documents where index keys were enough before. A probe showed this with 10,000 available items and a batch size of 1.
- With a backoff, a poll first checks whether any item is available, and skips the sorted selection if there is none. It uses the same command as the check for remaining items. "Index" explains why. Without a backoff, a poll runs no additional query. After a backoff was removed, its polls can therefore read the items that are still waiting until these are retried.
- Every acquisition removes `NextAttemptUtc`, whether it grants an attempt or makes the item terminal. An attempt released at shutdown is therefore available immediately, as today.
- `MongoQueueDeadLetters` also removes `NextAttemptUtc` when requeueing, because an item that an instance running 1.0 made terminal can still have one.

### Index

- A backlog of waiting items needs an index. Today a poll runs up to two queries on the available items: the sorted selection, and after a batch the check for remaining items. A probe with 30,000 waiting and no available items on MongoDB 7.0, 8.0 and 9.0 gave these results, without a cached query plan:

  | Indexes | Selection: keys / documents read | Remaining items: keys / documents read |
  |---|---|---|
  | `IX_Queue_Processing` as it is | 32,000 / 32,000 | 30,002 / 30,000 |
  | `IX_Queue_Processing` with `NextAttemptUtc` appended | 60,000 / 0 | not measured |
  | `IX_Queue_Processing` and the additional index below | at most 1 / 0 | at most 1 / 0 |

- The additional index alone doesn't bound the sorted selection. "Due" is a range on `NextAttemptUtc`, so the index cannot return available items in the order of the default prioritizer. The server either reads and sorts all available items, or walks the `_id` index past the waiting ones. With many available items it can choose `_id`, and it keeps that plan in its cache after the backlog is gone.
- The availability check has no sort order and isn't affected. A probe on 7.0.45, 8.0.40 and 9.0.4 polled a backlog of 3,000 waiting and 10,000 available items with a batch size of 1, closed the available items, and polled again. The profiler recorded the same pattern on all three versions:

  | Poll | Availability check: keys / documents read | Selection: keys / documents read |
  |---|---|---|
  | During the backlog | 1 / 1 | 3,001 / 3,001, from the `_id` index |
  | No available item left | at most 1 / 0 | 13,000 / 13,000, from the cached `_id` plan |
  | One due item behind the waiting ones | at most 2 / 1 | 3,000 / 3,000, from the cached `_id` plan |

- The check for remaining items after a batch is the same command. Another probe on the same versions compared 1,000 and 10,000 waiting items. It processed available items one by one, each of which was then closed or waiting for a retry, until none was left. No availability check and no check for remaining items read more than 1 key and 1 document.
- This is why a poll checks for available items first. The check adds one small query to a poll that finds an item. It replaces the selection in the polls that repeat every second while a queue is idle.
- A poll whose availability check finds an item can still read all waiting items or all available ones, even if another subscription acquires that item before the selection runs. This limit is accepted: that cost comes with processing items and not with waiting for them. A hint on the new index would not remove it, because the selection would then read all available items.
- A subscription with a backoff also creates `IX_Queue_NextAttempt` on `{ IsClosed: 1, IsLocked: 1, NextAttemptUtc: 1, _id: 1 }` when it starts. The name becomes part of the compatibility contract.
- `IX_Queue_Processing` stays unchanged. Changing its keys under the same name would make instances running 1.0 and newer ones drop and rebuild each other's index during a rolling upgrade.
- A subscription without a backoff neither creates nor drops the new index. Dropping it would remove it from under instances that still use the backoff while a configuration change is rolled out. Once no instance uses the backoff, the index can be dropped by hand.
- The test reads `keysExamined` and `docsExamined` of the executed commands from the profiler. `explain` ignores the plan cache and would miss the case above.
- The test runs with a small and a large number of waiting items, for example 1,000 and 10,000. In both runs, a subscription first polls while items are available, until only waiting items are left. The test then checks the last check for remaining items and the idle polls after it. The limit is the same constant in both runs. It leaves room for the few index ranges of the filter and is far below the small number of waiting items.
- The test makes no assertion about the index the server chose for the selection. That choice belongs to the server and can change with an image update. The idle polls run no selection, so its cached plan cannot affect them.

### Behavior to document

- The lease should now be chosen for the slowest handler only. A crash, or a handler that outlives its lease, is still recovered only after the lease.
- The time of the next attempt is stored in full milliseconds, rounded up. A due retry is found by polling. An idle subscription polls at least once per second, and a busy one gets to the item after its current batch, so delays below a second are not exact.
- A due retry competes with other items in the prioritizer's order. The default prioritizer orders by `Id`, so a due retry is selected before available items with a higher `Id`.
- A next attempt beyond the range of `DateTime` cannot be scheduled. The item is then retried after its lease, so an extremely long delay can lead to an early retry.
- A poll whose availability check finds an item can read all waiting items or all available ones.
- An instance running 1.0 ignores the stored time and retries a waiting item immediately, which can use up a finite retry budget within a short time. Enable the backoff only once every instance runs a version that supports it.
- Removing the backoff doesn't release items that are already waiting. They are retried at their stored time, and later failures wait for the lease again. The index stays until it is dropped by hand.
- On an existing collection, the first start with a backoff waits for the index build, which scans the whole collection. Deployments that provision indexes separately must add the index.
- The descriptions of `lock.recovered` in `docs/queues.md` and `docs/production-checklist.md` list the follow-up writes whose failure leads to an increment. The update that schedules a retry joins that list, for the case that it isn't applied.

### Tests

- Unit tests with a fake time provider cover the delays up to and beyond the cap, a very high attempt count, a next attempt beyond the range of `DateTime`, the three kinds of failure, an update that fails without being applied, an update that matches nothing because the lock has changed hands, a failure while the subscription stops, and the unchanged retry update without a backoff.
- Integration tests use a lease that is much longer than the test, so that a retry can only come from the backoff. The recovery test seeds an item with an expired lock and a `NextAttemptUtc` in the future, as an instance running 1.0 can leave it.
- The precision test uses a real collection, a fake time provider and a computed time between two milliseconds. The item isn't acquired one tick before its stored time, although an inserted item wakes the subscription and is processed. It is acquired once the clock reaches the stored time. A unit test covers a time that only the rounding moves beyond the range of `DateTime`.
- The test for a removed backoff first runs a subscription with the option, so that the index exists and an item is waiting, and then starts one without it. It checks that the item isn't acquired before its time, that it is acquired without its `NextAttemptUtc` once due, that the next failure uses the retry update without a backoff, and that the index still exists.

### Non-goals

Changing the default behavior, renewing the lease while a handler runs, and a custom backoff function or a delay chosen by the handler.

PR/MR description must include:

- State that the backoff is opt-in and that queues that have never used it keep their retry timing, stored documents and indexes.
- State that removing the backoff leaves the stored times of waiting items and the index `IX_Queue_NextAttempt` in place.
- State that the backoff should be enabled only once every instance runs a version that supports it, and why.
- State that a queue with a backoff gets the additional index `IX_Queue_NextAttempt`, why `IX_Queue_Processing` stays unchanged, and that the first start on an existing collection waits for the index build.
