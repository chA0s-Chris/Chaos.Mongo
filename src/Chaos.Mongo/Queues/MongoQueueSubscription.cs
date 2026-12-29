// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System.Diagnostics;
using System.Globalization;

/// <summary>
/// Index option names that the legacy, unnamed four-key queue processing index never requested. Their presence
/// on an index that otherwise matches the legacy key specification means it is a different, custom-configured
/// index a consumer created independently (for example a partial, unique, or sparse index sharing the same
/// keys), not the one the library created, so it must survive. Kept outside
/// <see cref="MongoQueueSubscription{TPayload}"/>, which is generic, so this does not become a separate static
/// field per closed payload type.
/// </summary>
file static class LegacyProcessingIndexOptions
{
    public static readonly String[] UnexpectedNames =
    [
        "unique", "prepareUnique", "sparse", "partialFilterExpression", "hidden",
        "expireAfterSeconds", "textIndexVersion", "weights", "2dsphereIndexVersion", "bits", "min", "max"
    ];
}

/// <summary>
/// Manages a MongoDB-based queue subscription that monitors and processes queue items.
/// </summary>
/// <typeparam name="TPayload">The type of payload stored in queue items.</typeparam>
/// <remarks>
/// This subscription uses a dual approach for queue processing:
/// <list type="bullet">
///     <item>MongoDB change streams to detect new items in real-time</item>
///     <item>Polling mechanism to process existing items and handle missed events</item>
/// </list>
/// Items are locked during processing to ensure single-consumer semantics.
/// </remarks>
internal class MongoQueueSubscription<TPayload> : IMongoQueueSubscription<TPayload>
    where TPayload : class
{
    private const String ClosedItemTtlIndexName = "IX_Queue_ClosedUtc_TTL";
    private const String NextAttemptIndexName = "IX_Queue_NextAttempt";
    private const String ProcessingIndexName = "IX_Queue_Processing";
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly Object _gate = new();
    private readonly ILogger _logger;
    private readonly IMongoHelper _mongoHelper;
    private readonly IMongoQueuePayloadHandlerFactory _payloadHandlerFactory;
    private readonly IMongoQueuePayloadPrioritizer _payloadPrioritizer;
    private readonly MongoQueueDefinition _queueDefinition;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly SemaphoreSlim _signalSemaphore = new(0, Int32.MaxValue);
    private readonly TimeProvider _timeProvider;
    private Task? _disposeOperation;
    private volatile Boolean _isActive;
    private volatile Boolean _isDisposed;
    private Task _monitorTask = Task.CompletedTask;
    private Task _processingTask = Task.CompletedTask;
    private TaskCompletionSource? _startup;
    private Task? _stopOperation;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoQueueSubscription{TPayload}"/> class.
    /// </summary>
    /// <param name="queueDefinition">The queue configuration.</param>
    /// <param name="mongoHelper">The MongoDB helper for database operations.</param>
    /// <param name="payloadHandlerFactory">The factory for creating payload handlers.</param>
    /// <param name="payloadPrioritizer">The prioritizer for sorting queue items.</param>
    /// <param name="serviceScopeFactory">The service scope factory for resolving a payload handler per queue item.</param>
    /// <param name="timeProvider">The time provider for timestamp operations.</param>
    /// <param name="logger">The logger for diagnostic messages.</param>
    /// <exception cref="ArgumentNullException">Thrown when any parameter is null.</exception>
    public MongoQueueSubscription(MongoQueueDefinition queueDefinition,
                                  IMongoHelper mongoHelper,
                                  IMongoQueuePayloadHandlerFactory payloadHandlerFactory,
                                  IMongoQueuePayloadPrioritizer payloadPrioritizer,
                                  IServiceScopeFactory serviceScopeFactory,
                                  TimeProvider timeProvider,
                                  ILogger<MongoQueueSubscription<TPayload>> logger)
    {
        ArgumentNullException.ThrowIfNull(queueDefinition);
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(payloadHandlerFactory);
        ArgumentNullException.ThrowIfNull(payloadPrioritizer);
        ArgumentNullException.ThrowIfNull(serviceScopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _queueDefinition = queueDefinition;
        _mongoHelper = mongoHelper;
        _payloadHandlerFactory = payloadHandlerFactory;
        _payloadPrioritizer = payloadPrioritizer;
        _serviceScopeFactory = serviceScopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Boolean IsActive => _isActive && !_isDisposed;

    private Boolean HasRetryBackoff => _queueDefinition is { RetryBackoffInitialDelay: not null, RetryBackoffMaxDelay: not null };

    private static async Task AwaitIgnoringCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Builds the acquire/claim aggregation-pipeline update that atomically decides, from the document's own
    /// pre-update <see cref="MongoQueueItem.AttemptCount"/> compared against <see cref="MongoQueueDefinition.MaxRetries"/>,
    /// whether this acquisition is <b>granted</b> a new attempt or the item transitions directly to
    /// <b>terminal</b> without granting a lock. This is the only place <see cref="MongoQueueItem.AttemptCount"/>
    /// is incremented, and it runs on every acquisition regardless of why a previous attempt stopped (a resolved
    /// failure, a crash, or a lease-expiry reclaim), which is what makes every acquisition count as a delivery
    /// attempt. The field paths below rely on <see cref="MongoQueueItem"/>'s class map pinning each element name
    /// to its member name (see <see cref="MongoSerializationSetup"/>).
    /// </summary>
    private static UpdateDefinition<MongoQueueItem<TPayload>> CreateAcquireUpdate(DateTime acquiredLockUtc, Int32? maxRetries)
    {
        BsonValue existingAttemptCount = new BsonDocument("$ifNull", new BsonArray
        {
            $"${nameof(MongoQueueItem.AttemptCount)}",
            0L
        });
        BsonValue grant = maxRetries.HasValue
            ? new BsonDocument("$lte", new BsonArray
            {
                existingAttemptCount,
                maxRetries.Value
            })
            : BsonBoolean.True;
        BsonValue nowLiteral = new BsonDateTime(acquiredLockUtc);

        var setStage = new BsonDocument("$set", new BsonDocument
        {
            {
                nameof(MongoQueueItem.AttemptCount), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    new BsonDocument("$add", new BsonArray
                    {
                        existingAttemptCount,
                        1L
                    }),
                    $"${nameof(MongoQueueItem.AttemptCount)}"
                })
            },
            {
                nameof(MongoQueueItem.IsClosed), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    $"${nameof(MongoQueueItem.IsClosed)}",
                    true
                })
            },
            {
                nameof(MongoQueueItem.IsTerminal), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    $"${nameof(MongoQueueItem.IsTerminal)}",
                    true
                })
            },
            {
                nameof(MongoQueueItem.ClosedUtc), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    "$$REMOVE",
                    nowLiteral
                })
            },
            {
                nameof(MongoQueueItem.IsLocked), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    true,
                    false
                })
            },
            {
                nameof(MongoQueueItem.LockedUtc), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    nowLiteral,
                    "$$REMOVE"
                })
            },
            {
                // A granted attempt clears any DeferredUtc left by an earlier resolved retry, so a stale value
                // never survives into the next cycle and this reacquisition is correctly treated as the deferred
                // retry it is (see ProcessQueueItemAsync's lock.recovered classification), not as recovery of an
                // abandoned lock. The terminal branch leaves it untouched; it is irrelevant once the item is closed.
                nameof(MongoQueueItem.DeferredUtc), new BsonDocument("$cond", new BsonArray
                {
                    grant,
                    "$$REMOVE",
                    $"${nameof(MongoQueueItem.DeferredUtc)}"
                })
            },
            {
                // Both outcomes end the wait for a scheduled retry. A granted attempt that is released at shutdown must be
                // available immediately, and a terminal item has no next attempt.
                nameof(MongoQueueItem.NextAttemptUtc), "$$REMOVE"
            }
        });

        var pipeline = new EmptyPipelineDefinition<MongoQueueItem<TPayload>>()
            .AppendStage<MongoQueueItem<TPayload>, MongoQueueItem<TPayload>, MongoQueueItem<TPayload>>(setStage);

        return Builders<MongoQueueItem<TPayload>>.Update.Pipeline(pipeline);
    }

    /// <summary>
    /// Builds the closed-item TTL index's partial filter from the element names the registered class map of the
    /// non-generic <see cref="MongoQueueItem"/> base type actually uses, instead of raw <c>nameof(...)</c> string
    /// literals, so the filter keeps matching even if a member is ever pinned to a different element name.
    /// <see cref="MongoQueueItem.IsClosed"/>, <see cref="MongoQueueItem.IsTerminal"/> and
    /// <see cref="MongoQueueItem.ClosedUtc"/> are declared on <see cref="MongoQueueItem"/>, not on
    /// <see cref="MongoQueueItem{TPayload}"/>, and <see cref="BsonClassMap.GetMemberMap"/> only searches members
    /// declared on the class whose map it is called on, so the lookup is resolved through the base class's own
    /// registered map.
    /// </summary>
    private static BsonDocumentFilterDefinition<MongoQueueItem<TPayload>> CreateClosedItemTtlPartialFilter()
    {
        var baseClassMap = BsonClassMap.LookupClassMap(typeof(MongoQueueItem));
        var isClosedElementName = baseClassMap.GetMemberMap(nameof(MongoQueueItem.IsClosed)).ElementName;
        var isTerminalElementName = baseClassMap.GetMemberMap(nameof(MongoQueueItem.IsTerminal)).ElementName;
        var closedUtcElementName = baseClassMap.GetMemberMap(nameof(MongoQueueItem.ClosedUtc)).ElementName;

        // IsTerminal keeps the $in: [false, null] shape: it is a supported partialFilterExpression operator, and
        // MongoDB's equality-to-null semantics already make it match false, an explicit BSON null, and a
        // genuinely missing field (documents written before IsTerminal existed) in one expression. An $or of
        // $eq/$not($exists) would need $not/$exists:false, which is not a supported partial-filter operator.
        return new BsonDocumentFilterDefinition<MongoQueueItem<TPayload>>(new BsonDocument
        {
            { isClosedElementName, true },
            { isTerminalElementName, new BsonDocument("$in", new BsonArray([false, BsonNull.Value])) },
            {
                closedUtcElementName, new BsonDocument
                {
                    { "$exists", true },
                    { "$type", (Int32)BsonType.DateTime }
                }
            }
        });
    }

    private static FilterDefinition<MongoQueueItem<TPayload>> CreateLockOwnershipFilter(ObjectId queueItemId, DateTime acquiredLockUtc)
    {
        var filterBuilder = Builders<MongoQueueItem<TPayload>>.Filter;
        return filterBuilder.Eq(x => x.Id, queueItemId) &
               filterBuilder.Eq(x => x.IsClosed, false) &
               filterBuilder.Eq(x => x.IsLocked, true) &
               filterBuilder.Eq(x => x.LockedUtc, acquiredLockUtc);
    }

    /// <summary>
    /// Drops the processing index this library created before it had an explicit name and included the trailing
    /// <see cref="MongoQueueItem.Id"/> sort key: the exact four-key IsClosed/IsLocked/LockedUtc/IsTerminal index,
    /// under the exact name MongoDB generates for that key specification, with none of the extra options
    /// (partial filter, uniqueness, sparsity, collation, ...) that definition never requested. Its key
    /// specification differs from the current, five-key <see cref="ProcessingIndexName"/> definition, so
    /// <see cref="MongoIndexManagerExtensions"/>'s key-specification-based conflict resolution never sees it as
    /// conflicting and leaves it in place untouched. A consumer-created index that happens to share the same four
    /// keys under a custom name, or with extra options this library's definition never had, is left alone.
    /// Tolerates the index already being absent, whether because an earlier run already dropped it or because the
    /// collection never had the four-key shape to begin with.
    /// </summary>
    /// <remarks>
    /// Neither the legacy four-key definition nor the current <see cref="ProcessingIndexName"/> definition ever
    /// specifies an explicit <c>collation</c>, so both inherit whatever default collation the collection itself
    /// has. MongoDB's <c>listIndexes</c> reports that inherited collation on every index regardless, so requiring
    /// the legacy index to have none at all would wrongly leave it behind on any collection with a non-simple
    /// default collation. Comparing against the collation the just-created <see cref="ProcessingIndexName"/> index
    /// itself inherited (rather than requiring either index to have none) still rejects a consumer-created index
    /// that explicitly requested a genuinely different collation.
    /// </remarks>
    private static async Task DropLegacyProcessingIndexAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, CancellationToken cancellationToken)
    {
        var legacyKeys = Builders<MongoQueueItem<TPayload>>.IndexKeys
                                                           .Ascending(x => x.IsClosed)
                                                           .Ascending(x => x.IsLocked)
                                                           .Ascending(x => x.LockedUtc)
                                                           .Ascending(x => x.IsTerminal)
                                                           .Render(new RenderArgs<MongoQueueItem<TPayload>>(
                                                                       collection.DocumentSerializer,
                                                                       collection.Settings.SerializerRegistry));
        var legacyGeneratedName = String.Join("_", legacyKeys.Select(element => $"{element.Name}_{element.Value}"));

        using var cursor = await collection.Indexes.ListAsync(cancellationToken);
        var existingIndexes = await cursor.ToListAsync(cancellationToken);
        var expectedCollation = existingIndexes.FirstOrDefault(index => index["name"].AsString == ProcessingIndexName)
                                               ?.GetValue("collation", null)
                                               ?.AsBsonDocument;

        foreach (var index in existingIndexes)
        {
            if (index["name"].AsString == legacyGeneratedName &&
                index["key"].AsBsonDocument.Equals(legacyKeys) &&
                Equals(index.GetValue("collation", null)?.AsBsonDocument, expectedCollation) &&
                !LegacyProcessingIndexOptions.UnexpectedNames.Any(index.Contains))
            {
                await collection.Indexes.DropOneIfExistsAsync(index["name"].AsString, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Doubles <paramref name="delay"/> for the change-stream retry loop's exponential backoff, capped at
    /// <see cref="MongoQueueSubscriptionDefaults.ChangeStreamRetryMaxDelay"/>.
    /// </summary>
    private static TimeSpan NextChangeStreamRetryDelay(TimeSpan delay)
    {
        var doubled = delay + delay;
        return doubled > MongoQueueSubscriptionDefaults.ChangeStreamRetryMaxDelay
            ? MongoQueueSubscriptionDefaults.ChangeStreamRetryMaxDelay
            : doubled;
    }

    /// <summary>
    /// Cancels the stopping token. A cancellation callback that throws, for example one a payload handler registered on
    /// its token, faults <see cref="CancellationTokenSource.CancelAsync"/> after every callback has run; the failure is
    /// logged instead of failing the stop or the disposal.
    /// </summary>
    private async Task CancelLoggingFailuresAsync()
    {
        try
        {
            await _cancellationTokenSource.CancelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                               "A cancellation callback failed while stopping the queue subscription for payload {PayloadType}",
                               _queueDefinition.PayloadType.FullName);
        }
    }

    /// <summary>
    /// Computes when the item is retried after the failed attempt with the given number, with the same formula as the
    /// outbox: the initial delay doubles with every attempt up to the maximum delay.
    /// </summary>
    /// <returns>
    /// The time of the next attempt, or <c>null</c> if the item has to wait for its lock lease because no backoff is
    /// configured or because <see cref="DateTime"/> cannot represent the time.
    /// </returns>
    private DateTime? ComputeNextAttemptUtc(Int64 attemptCount)
    {
        if (_queueDefinition is not { RetryBackoffInitialDelay: { } delay, RetryBackoffMaxDelay: { } maxDelay })
        {
            return null;
        }

        for (var attempt = 1L; attempt < attemptCount && delay < maxDelay; attempt++)
        {
            // Compared with half of the maximum, so the doubling cannot overflow.
            delay = delay.Ticks > maxDelay.Ticks / 2 ? maxDelay : TimeSpan.FromTicks(delay.Ticks * 2);
        }

        if (delay > maxDelay)
        {
            delay = maxDelay;
        }

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        if (delay > DateTime.MaxValue - utcNow)
        {
            return null;
        }

        // A BSON date has millisecond precision, and the driver cuts off the rest. Rounding up keeps a poll from acquiring the
        // item before its delay has passed.
        var nextAttemptUtc = utcNow + delay;
        var excessTicks = nextAttemptUtc.Ticks % TimeSpan.TicksPerMillisecond;
        if (excessTicks == 0)
        {
            return nextAttemptUtc;
        }

        var missingTicks = TimeSpan.TicksPerMillisecond - excessTicks;
        return missingTicks > DateTime.MaxValue.Ticks - nextAttemptUtc.Ticks ? null : nextAttemptUtc.AddTicks(missingTicks);
    }

    /// <summary>
    /// Creates the filter for items that can be acquired now: unlocked items that don't wait for a scheduled retry, and
    /// locked items whose lease has expired.
    /// </summary>
    /// <remarks>
    /// <see cref="MongoQueueItem.NextAttemptUtc"/> only counts for unlocked items. An instance running 1.0 acquires a waiting
    /// item without clearing the time, and the recovery of that lock must depend on the lease alone. The condition applies
    /// without a configured backoff as well, because items can still be waiting when the backoff is removed.
    /// </remarks>
    private FilterDefinition<MongoQueueItem<TPayload>> CreateAvailableQueueItemFilter()
    {
        var filterBuilder = Builders<MongoQueueItem<TPayload>>.Filter;
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var lockExpiryUtc = utcNow - _queueDefinition.LockLeaseTime;

        // The driver cuts off fractions of a millisecond towards the Unix epoch. Before 1970, that would move the current time
        // forward and make a waiting item available before its next attempt is due.
        var dueUtc = utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerMillisecond));

        return filterBuilder.Eq(x => x.IsClosed, false) &
               filterBuilder.Ne(x => x.IsTerminal, true) &
               ((filterBuilder.Eq(x => x.IsLocked, false) &
                 (filterBuilder.Eq(x => x.NextAttemptUtc, null) |
                  filterBuilder.Lte(x => x.NextAttemptUtc, dueUtc))) |
                (filterBuilder.Eq(x => x.IsLocked, true) &
                 (filterBuilder.Eq(x => x.LockedUtc, null) |
                  filterBuilder.Lt(x => x.LockedUtc, lockExpiryUtc))));
    }

    private FilterDefinition<MongoQueueItem<TPayload>> CreateAvailableQueueItemFilter(ObjectId queueItemId)
        => Builders<MongoQueueItem<TPayload>>.Filter.Eq(x => x.Id, queueItemId) &
           CreateAvailableQueueItemFilter();

    /// <summary>
    /// Ensures that required indexes exist on the queue collection for efficient querying.
    /// </summary>
    /// <param name="collection">The MongoDB collection to create indexes on.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task EnsureIndexesAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, CancellationToken cancellationToken)
    {
        await collection.Indexes
                        .CreateOneOrUpdateAsync(
                            new CreateIndexModel<MongoQueueItem<TPayload>>(
                                Builders<MongoQueueItem<TPayload>>.IndexKeys
                                                                  .Ascending(x => x.IsClosed)
                                                                  .Ascending(x => x.IsLocked)
                                                                  .Ascending(x => x.LockedUtc)
                                                                  .Ascending(x => x.IsTerminal)
                                                                  .Ascending(x => x.Id),
                                new CreateIndexOptions<MongoQueueItem<TPayload>>
                                {
                                    Name = ProcessingIndexName
                                }),
                            cancellationToken: cancellationToken);

        // The index above gained the trailing Id key (and its explicit name) after this library had already
        // created it, unnamed, with only the first four keys. CreateOneOrUpdateAsync resolves a conflicting
        // index by key specification, so a key specification it has never seen before raises no conflict and
        // would otherwise leave the old generated-name index behind forever. Find and drop it explicitly.
        await DropLegacyProcessingIndexAsync(collection, cancellationToken);

        _logger.LogDebug("Ensured queue processing index for collection {CollectionName}", _queueDefinition.CollectionName);

        // Lets the availability check skip any number of items that wait for their retry. A subscription without a backoff
        // leaves an existing index alone, because other instances may still use the backoff.
        if (HasRetryBackoff)
        {
            await collection.Indexes
                            .CreateOneOrUpdateAsync(
                                new CreateIndexModel<MongoQueueItem<TPayload>>(
                                    Builders<MongoQueueItem<TPayload>>.IndexKeys
                                                                      .Ascending(x => x.IsClosed)
                                                                      .Ascending(x => x.IsLocked)
                                                                      .Ascending(x => x.NextAttemptUtc)
                                                                      .Ascending(x => x.Id),
                                    new CreateIndexOptions<MongoQueueItem<TPayload>>
                                    {
                                        Name = NextAttemptIndexName
                                    }),
                                cancellationToken: cancellationToken);
            _logger.LogDebug("Ensured queue next-attempt index for collection {CollectionName}", _queueDefinition.CollectionName);
        }

        if (_queueDefinition.RetentionPeriod.HasValue)
        {
            var ttlIndex = new CreateIndexModel<MongoQueueItem<TPayload>>(
                Builders<MongoQueueItem<TPayload>>.IndexKeys.Ascending(x => x.ClosedUtc),
                new CreateIndexOptions<MongoQueueItem<TPayload>>
                {
                    Name = ClosedItemTtlIndexName,
                    ExpireAfter = _queueDefinition.RetentionPeriod.Value,
                    PartialFilterExpression = CreateClosedItemTtlPartialFilter()
                });

            await collection.Indexes.CreateOneOrUpdateAsync(ttlIndex, cancellationToken: cancellationToken);
            _logger.LogInformation("Ensured TTL cleanup index {IndexName} for collection {CollectionName} with retention {RetentionPeriod}",
                                   ClosedItemTtlIndexName,
                                   _queueDefinition.CollectionName,
                                   _queueDefinition.RetentionPeriod.Value);
        }
        else
        {
            await collection.Indexes.DropOneIfExistsAsync(ClosedItemTtlIndexName, cancellationToken);
            _logger.LogInformation("Successful queue items for collection {CollectionName} will be deleted immediately after processing",
                                   _queueDefinition.CollectionName);
        }
    }

    /// <summary>
    /// Returns the current stop operation, or publishes a new one and reports it in <paramref name="created"/>, in
    /// which case the caller starts it with <see cref="RunStopAsync"/> after leaving the gate. Must be called under
    /// <see cref="_gate"/>.
    /// </summary>
    private Task GetOrCreateStopOperationLocked(out TaskCompletionSource? created)
    {
        _isActive = false;
        if (_stopOperation is not null)
        {
            created = null;
            return _stopOperation;
        }

        created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopOperation = created.Task;
        return _stopOperation;
    }

    /// <summary>
    /// Handles a resolved failure (a handler exception, a DI resolution failure, or a poison-payload secondary
    /// read failure) for the attempt the caller already knows was just granted. Unlike acquisition, a resolved
    /// failure never needs to increment <see cref="MongoQueueItem.AttemptCount"/> itself — that already happened
    /// atomically when this attempt was granted — so this method only decides, from the already-known
    /// <paramref name="attemptCount"/>, whether to retry or to terminalize immediately via an ownership-checked write.
    /// With a backoff, a retry unlocks the item and stores the time of its next attempt, see
    /// <see cref="ScheduleRetryAsync"/>. Without one, or if that time cannot be represented, the item stays locked and
    /// becomes available once its lock lease expires; only a best-effort write records the failure.
    /// </summary>
    private async Task HandleFailedQueueItemAsync(IMongoCollection<MongoQueueItem<TPayload>> collection,
                                                  ObjectId queueItemId,
                                                  DateTime acquiredLockUtc,
                                                  Int64 attemptCount,
                                                  Exception exception,
                                                  CancellationToken cancellationToken)
    {
        if (!IsLastAttempt(attemptCount))
        {
            MongoQueueDiagnostics.RecordProcessingFailed(_queueDefinition, "retry");
            if (ComputeNextAttemptUtc(attemptCount) is { } nextAttemptUtc)
            {
                await ScheduleRetryAsync(collection, queueItemId, acquiredLockUtc, attemptCount, nextAttemptUtc, exception);
                return;
            }

            _logger.LogError(exception,
                             "Processing queue item {QueueItemId} with payload {PayloadType} failed on attempt {AttemptCount}. The item will be retried after the lock lease expires",
                             queueItemId,
                             typeof(TPayload).FullName,
                             attemptCount);

            try
            {
                // Best-effort: marks this as a deliberate, already-logged retry so the next reacquisition does not
                // misclassify it as recovery of an abandoned lock. If ownership already changed, skip silently
                // like the method's other best-effort writes; a missed DeferredUtc only misclassifies that one
                // reacquisition, which is not a correctness issue. The same goes for the failure message.
                await collection.UpdateOneAsync(
                    CreateLockOwnershipFilter(queueItemId, acquiredLockUtc),
                    Builders<MongoQueueItem<TPayload>>.Update
                                                      .Set(x => x.DeferredUtc, _timeProvider.GetUtcNow().UtcDateTime)
                                                      .Set(x => x.Error, exception.Message),
                    cancellationToken: cancellationToken);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Could not mark queue item {QueueItemId} as a deferred retry", queueItemId);
            }

            return;
        }

        var terminalUpdateSucceeded = (await collection.UpdateOneAsync(
            CreateLockOwnershipFilter(queueItemId, acquiredLockUtc),
            Builders<MongoQueueItem<TPayload>>.Update
                                              .Set(x => x.Error, exception.Message)
                                              .Set(x => x.IsClosed, true)
                                              .Set(x => x.IsTerminal, true)
                                              .Set(x => x.ClosedUtc, _timeProvider.GetUtcNow().UtcDateTime)
                                              .Set(x => x.IsLocked, false)
                                              .Unset(x => x.LockedUtc),
            cancellationToken: cancellationToken)).ModifiedCount > 0;

        if (!terminalUpdateSucceeded)
        {
            _logger.LogWarning("Skipping terminal transition for queue item {QueueItemId} with payload {PayloadType} because lock ownership changed",
                               queueItemId,
                               typeof(TPayload).FullName);
            return;
        }

        MongoQueueDiagnostics.RecordProcessingFailed(_queueDefinition, "terminal");
        _logger.LogError(exception,
                         "Marking queue item {QueueItemId} with payload {PayloadType} as terminal after {AttemptCount} failed attempts (max retries: {MaxRetries})",
                         queueItemId,
                         typeof(TPayload).FullName,
                         attemptCount,
                         _queueDefinition.MaxRetries!.Value);
    }

    /// <summary>
    /// Checks whether any item can be acquired now. Unlike the selection of a batch, this query has no sort order, so with
    /// <see cref="NextAttemptIndexName"/> its cost doesn't depend on the number of items that wait for their retry.
    /// </summary>
    private async Task<Boolean> HasAvailableQueueItemsAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, CancellationToken cancellationToken)
        => await collection.CountDocumentsAsync(CreateAvailableQueueItemFilter(),
                                                new CountOptions
                                                {
                                                    Limit = 1
                                                },
                                                cancellationToken) > 0;

    /// <summary>
    /// Decides whether the granted attempt with the given number is the last one this subscription's retry budget
    /// allows. Both the retry decision and <see cref="MongoQueueItemContext.IsLastAttempt"/> use it, so a handler is
    /// told exactly what happens when it fails. Unlimited retries (<c>null</c>) never have a last attempt.
    /// </summary>
    private Boolean IsLastAttempt(Int64 attemptCount)
        => attemptCount > _queueDefinition.MaxRetries;

    private void LogStopWaitCancelled()
    {
        try
        {
            _logger.LogWarning("Stopping queue subscription for payload {PayloadType} has been cancelled, " +
                               "background tasks may still be running", _queueDefinition.PayloadType.FullName);
        }
        catch (Exception)
        {
            // Reporting the timeout is best effort; the stop operation itself continues independently.
        }
    }

    /// <summary>
    /// Monitors a MongoDB change stream for insert operations and signals the processing task when new items arrive.
    /// </summary>
    /// <param name="collection">The MongoDB collection to monitor for insert operations.</param>
    /// <param name="initialCursor">
    /// A cursor already opened by <see cref="StartAsync"/>, reused for the first watch iteration instead of opening
    /// a new one, so an insert that lands after that cursor opened is never missed. <c>null</c> if the initial open
    /// instead failed transiently.
    /// </param>
    /// <param name="initialOpenFailed">
    /// <c>true</c> if the initial open attempted by <see cref="StartAsync"/> failed transiently, so this loop's
    /// first action is the initial backoff delay rather than an immediate retry.
    /// </param>
    /// <param name="cancellationToken">The cancellation token to stop monitoring.</param>
    /// <returns>A task that completes when monitoring stops.</returns>
    private async Task MonitorChangeStreamAsync(IMongoCollection<MongoQueueItem<TPayload>> collection,
                                                IChangeStreamCursor<ChangeStreamDocument<MongoQueueItem<TPayload>>>? initialCursor,
                                                Boolean initialOpenFailed,
                                                CancellationToken cancellationToken)
    {
        _logger.LogInformation("Watching change stream for collection {CollectionName}", _queueDefinition.CollectionName);

        var cursor = initialCursor;
        var retryDelay = MongoQueueSubscriptionDefaults.ChangeStreamRetryInitialDelay;
        var awaitingRetryDelay = initialOpenFailed;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (cursor is null)
                    {
                        if (awaitingRetryDelay)
                        {
                            await Task.Delay(retryDelay, _timeProvider, cancellationToken);
                            retryDelay = NextChangeStreamRetryDelay(retryDelay);
                        }

                        var openResult = await TryOpenChangeStreamAsync(collection, cancellationToken);
                        if (openResult.Outcome == ChangeStreamOpenOutcome.Unsupported)
                        {
                            // Retrying can never succeed for this cause on this server; rely on polling alone.
                            return;
                        }

                        if (openResult.Outcome == ChangeStreamOpenOutcome.Failed)
                        {
                            awaitingRetryDelay = true;
                            continue;
                        }

                        cursor = openResult.Cursor ?? throw new InvalidOperationException("A successful change-stream open must return a cursor.");
                    }

                    while (true)
                    {
                        var hasBatch = await cursor.MoveNextAsync(cancellationToken);
                        // A healthy read, even of an empty batch, is what resets the backoff: WatchAsync only
                        // opens the stream, so a cursor that fails on its first read must still count as a
                        // consecutive failure below.
                        retryDelay = MongoQueueSubscriptionDefaults.ChangeStreamRetryInitialDelay;

                        if (!hasBatch)
                        {
                            break;
                        }

                        if (cursor.Current.Any())
                        {
                            // signal only once per batch
                            _signalSemaphore.Release();
                        }
                    }

                    cursor.Dispose();
                    cursor = null;
                    awaitingRetryDelay = false;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e)
                {
                    cursor?.Dispose();
                    cursor = null;
                    awaitingRetryDelay = true;
                    _logger.LogError(e, "Watching change stream for collection {CollectionName} failed", _queueDefinition.CollectionName);
                }
            }
        }
        finally
        {
            cursor?.Dispose();
            // Logged here so the unsupported-server early return reports the stop like a cancellation does.
            _logger.LogInformation("Stopped watching change stream for collection {CollectionName}", _queueDefinition.CollectionName);
        }
    }

    /// <summary>
    /// Processes a queue item with the given identifier.
    /// </summary>
    /// <param name="collection">The MongoDB collection to process queue items from.</param>
    /// <param name="queueItemId">The identifier of the queue item to process.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <remarks>
    /// The queue item is locked during processing and closed after processing has completed.
    /// If the queue item is already closed, still within its lease or waiting for its scheduled retry, it is skipped.
    /// </remarks>
    private async Task ProcessQueueItemAsync(IMongoCollection<MongoQueueItem<TPayload>> collection,
                                             ObjectId queueItemId,
                                             CancellationToken cancellationToken)
    {
        _logger.LogDebug("Processing queue item {QueueItemId} with payload {PayloadType}", queueItemId, typeof(TPayload).FullName);

        try
        {
            var acquiredLockUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var lockExpiryUtc = acquiredLockUtc - _queueDefinition.LockLeaseTime;
            var processingStartedTimestamp = Stopwatch.GetTimestamp();

            // The acquire/claim itself decides, from the document's own pre-update AttemptCount, whether to
            // grant this acquisition a new attempt or to terminalize the item directly. The projection reads
            // back only the non-generic MongoQueueItem base type, so a payload that can never deserialize into
            // TPayload cannot fail this call: the outcome is decided and written without ever reading Payload.
            var projectedResult = await collection.FindOneAndUpdateAsync(
                CreateAvailableQueueItemFilter(queueItemId),
                CreateAcquireUpdate(acquiredLockUtc, _queueDefinition.MaxRetries),
                new FindOneAndUpdateOptions<MongoQueueItem<TPayload>, MongoQueueItem>
                {
                    ReturnDocument = ReturnDocument.Before,
                    Projection = Builders<MongoQueueItem<TPayload>>.Projection.As<MongoQueueItem>()
                },
                cancellationToken);

            if (projectedResult is null)
            {
                // skip item
                return;
            }

            // The filter above already requires a non-terminal, available document, so this re-derives exactly
            // the predicate the acquire pipeline itself evaluated from the same pre-update AttemptCount.
            var priorAttemptCount = projectedResult.AttemptCount;
            var grant = !_queueDefinition.MaxRetries.HasValue || priorAttemptCount <= _queueDefinition.MaxRetries.Value;
            var queueAge = acquiredLockUtc - projectedResult.CreatedUtc;

            if (!grant)
            {
                // This acquisition's own terminal branch already fired atomically (lock cleared, IsTerminal/
                // IsClosed set): no DI scope, no handler invocation, no payload read of any kind.
                MongoQueueDiagnostics.RecordProcessingFailed(_queueDefinition, "terminal");
                _logger.LogError(
                    "Marking queue item {QueueItemId} with payload {PayloadType} as terminal after {AttemptCount} attempts (max retries: {MaxRetries}) without granting a further attempt",
                    queueItemId,
                    typeof(TPayload).FullName,
                    priorAttemptCount,
                    _queueDefinition.MaxRetries);
                return;
            }

            var attemptCount = priorAttemptCount + 1;

            _logger.LogDebug(
                "Acquired queue item lock {QueueItemId} with payload {PayloadType} (recovered: {RecoveredLock}, attempt: {AttemptCount}, queue age: {QueueAgeMs} ms)",
                queueItemId,
                typeof(TPayload).FullName,
                projectedResult.IsLocked && projectedResult.DeferredUtc is null,
                attemptCount,
                queueAge.TotalMilliseconds);

            if (projectedResult.IsLocked)
            {
                if (projectedResult.DeferredUtc is null)
                {
                    var recoveredLockAge = acquiredLockUtc - (projectedResult.LockedUtc ?? projectedResult.CreatedUtc);
                    MongoQueueDiagnostics.RecordLockRecovered(_queueDefinition, recoveredLockAge);
                    _logger.LogWarning(
                        "Recovering queue item lock {QueueItemId} (previous LockedUtc: {PreviousLockedUtc}, expiry threshold: {ExpiryThreshold}) with payload {PayloadType}",
                        queueItemId,
                        projectedResult.LockedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? "null",
                        lockExpiryUtc.ToString("O"),
                        typeof(TPayload).FullName);
                }
                else
                {
                    _logger.LogDebug(
                        "Reacquiring deferred retry for queue item {QueueItemId} with payload {PayloadType} (deferred at: {DeferredUtc})",
                        queueItemId,
                        typeof(TPayload).FullName,
                        projectedResult.DeferredUtc.Value.ToString("O"));
                }
            }

            MongoQueueItem<TPayload> queueItem;
            try
            {
                // A second, separate, typed read: the only place Payload is deserialized, so a permanently
                // undeserializable payload fails here (handled exactly like a handler exception) instead of
                // ever failing the acquire itself. It always reads from the primary, which just applied the acquire:
                // under a non-primary read preference a lagging secondary may not have the item yet, and that miss
                // would be counted as a failed attempt.
                queueItem = await collection.WithReadPreference(ReadPreference.Primary)
                                            .Find(Builders<MongoQueueItem<TPayload>>.Filter.Eq(x => x.Id, queueItemId))
                                            .FirstAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseLockForShutdownAsync(collection, queueItemId, acquiredLockUtc);
                return;
            }
            catch (Exception e)
            {
                await HandleFailedQueueItemAsync(collection, queueItemId, acquiredLockUtc, attemptCount, e, cancellationToken);
                return;
            }

            await using (var scope = _serviceScopeFactory.CreateAsyncScope())
            {
                IMongoQueuePayloadHandler<TPayload> payloadHandler;
                try
                {
                    payloadHandler = _payloadHandlerFactory.CreateHandler<TPayload>(scope.ServiceProvider);
                }
                catch (Exception e)
                {
                    await HandleFailedQueueItemAsync(collection, queueItemId, acquiredLockUtc, attemptCount, e, cancellationToken);
                    return;
                }

                try
                {
                    _logger.LogDebug("Handling payload {PayloadType} with handler {PayloadHandlerType}", typeof(TPayload).FullName,
                                     payloadHandler.GetType().FullName);
                    if (payloadHandler is IMongoQueueContextPayloadHandler<TPayload> contextPayloadHandler)
                    {
                        var context = new MongoQueueItemContext
                        {
                            AttemptNumber = attemptCount,
                            CreatedUtc = projectedResult.CreatedUtc,
                            IsLastAttempt = IsLastAttempt(attemptCount),
                            ItemId = queueItemId
                        };
                        await contextPayloadHandler.HandlePayloadAsync(queueItem.Payload, context, cancellationToken);
                    }
                    else
                    {
                        await payloadHandler.HandlePayloadAsync(queueItem.Payload, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await ReleaseLockForShutdownAsync(collection, queueItemId, acquiredLockUtc);
                    return;
                }
                catch (Exception e)
                {
                    await HandleFailedQueueItemAsync(collection, queueItemId, acquiredLockUtc, attemptCount, e, cancellationToken);
                    return;
                }
            }

            var completionFilter = CreateLockOwnershipFilter(queueItemId, acquiredLockUtc);
            Boolean completionSucceeded;
            try
            {
                using var completionGracePeriodCts = new CancellationTokenSource(MongoQueueSubscriptionDefaults.CompletionGraceTimeout);
                completionSucceeded = _queueDefinition.RetentionPeriod.HasValue
                    ? (await collection.UpdateOneAsync(
                        completionFilter,
                        Builders<MongoQueueItem<TPayload>>.Update
                                                          .Set(x => x.IsClosed, true)
                                                          .Set(x => x.ClosedUtc, _timeProvider.GetUtcNow().UtcDateTime)
                                                          .Set(x => x.IsLocked, false)
                                                          .Unset(x => x.LockedUtc),
                        cancellationToken: completionGracePeriodCts.Token)).ModifiedCount > 0
                    : (await collection.DeleteOneAsync(completionFilter, completionGracePeriodCts.Token)).DeletedCount > 0;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e,
                                   "Completing queue item {QueueItemId} with payload {PayloadType} failed; it will be reprocessed after the lock lease expires",
                                   queueItemId,
                                   typeof(TPayload).FullName);
                return;
            }

            if (!completionSucceeded)
            {
                _logger.LogWarning("Skipping completion for queue item {QueueItemId} with payload {PayloadType} because lock ownership changed",
                                   queueItemId,
                                   typeof(TPayload).FullName);
                return;
            }

            var cleanupMode = _queueDefinition.RetentionPeriod.HasValue ? "ttl-retention" : "immediate-delete";
            var processingDuration = Stopwatch.GetElapsedTime(processingStartedTimestamp);
            MongoQueueDiagnostics.RecordProcessingSucceeded(_queueDefinition, processingDuration, queueAge, cleanupMode);
            _logger.LogInformation(
                "Processed queue item {QueueItemId} with payload {PayloadType} in {ProcessingDurationMs} ms (attempt: {AttemptCount}, queue age: {QueueAgeMs} ms, cleanup mode: {CleanupMode})",
                queueItemId,
                typeof(TPayload).FullName,
                processingDuration.TotalMilliseconds,
                attemptCount,
                queueAge.TotalMilliseconds,
                cleanupMode);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _logger.LogError(e, "Processing queue item {QueueItemId} with payload {PayloadType} failed", queueItemId, typeof(TPayload).FullName);
        }
    }

    /// <summary>
    /// Continuously processes queue items by polling for unlocked, unclosed items and invoking their handlers.
    /// </summary>
    /// <param name="collection">The MongoDB collection to process queue items from.</param>
    /// <param name="cancellationToken">The cancellation token to stop processing.</param>
    /// <returns>A task that completes when processing stops.</returns>
    /// <remarks>
    /// This method waits for signals from the change stream monitor or self-signals when more items exist.
    /// Items are locked during processing using optimistic concurrency with lease expiry.
    /// Failed operations are retried after a delay.
    /// </remarks>
    private async Task ProcessQueueItemsAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Processing items with payload {PayloadType} for queue {CollectionName}",
                               _queueDefinition.PayloadType.FullName,
                               _queueDefinition.CollectionName);

        var sortDefinition = _payloadPrioritizer.CreateSortDefinition<TPayload>();
        var leaseRecoveryWakeInterval = _queueDefinition.LockLeaseTime < MongoQueueSubscriptionDefaults.MaxLeaseRecoveryWakeInterval
            ? _queueDefinition.LockLeaseTime
            : MongoQueueSubscriptionDefaults.MaxLeaseRecoveryWakeInterval;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _ = await WaitForSignalOrIntervalAsync(leaseRecoveryWakeInterval, cancellationToken);

                // With many items waiting for their retry, the sorted selection can read all of them. The server may also
                // keep using such a plan after the backlog is gone, so idle polls must not run the selection at all.
                if (HasRetryBackoff && !await HasAvailableQueueItemsAsync(collection, cancellationToken))
                {
                    continue;
                }

                var queueItemIds = await collection.Find(CreateAvailableQueueItemFilter())
                                                   .Sort(sortDefinition)
                                                   .Project(x => x.Id)
                                                   .Limit(_queueDefinition.BatchSize)
                                                   .ToListAsync(cancellationToken);

                if (queueItemIds.Count == 0)
                {
                    continue;
                }

                foreach (var queueItemId in queueItemIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await ProcessQueueItemAsync(collection, queueItemId, cancellationToken);
                }

                // check if there are unprocessed items left so we don't wait
                if (await HasAvailableQueueItemsAsync(collection, cancellationToken))
                {
                    _signalSemaphore.Release();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                                 "Processing items with payload {PayloadType} of queue {CollectionName} failed",
                                 _queueDefinition.PayloadType.FullName,
                                 _queueDefinition.CollectionName);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }

        _logger.LogInformation("Stopped processing items with payload {PayloadType} for queue {CollectionName}",
                               _queueDefinition.PayloadType.FullName,
                               _queueDefinition.CollectionName);
    }

    /// <summary>
    /// Releases the lock on a queue item whose handler was cancelled by subscription shutdown, so the item
    /// becomes available again immediately instead of waiting for the lock lease to expire.
    /// </summary>
    /// <param name="collection">The MongoDB collection containing the queue item.</param>
    /// <param name="queueItemId">The identifier of the queue item to release.</param>
    /// <param name="acquiredLockUtc">The timestamp at which the lock being released was acquired.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    private async Task ReleaseLockForShutdownAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, ObjectId queueItemId, DateTime acquiredLockUtc)
    {
        try
        {
            using var gracePeriodCts = new CancellationTokenSource(MongoQueueSubscriptionDefaults.CompletionGraceTimeout);
            var releaseResult = await collection.UpdateOneAsync(
                CreateLockOwnershipFilter(queueItemId, acquiredLockUtc),
                Builders<MongoQueueItem<TPayload>>.Update
                                                  .Set(x => x.IsLocked, false)
                                                  .Unset(x => x.LockedUtc),
                cancellationToken: gracePeriodCts.Token);

            if (releaseResult.ModifiedCount == 0)
            {
                _logger.LogWarning(
                    "Skipping lock release for queue item {QueueItemId} with payload {PayloadType} after shutdown-caused cancellation because lock ownership changed",
                    queueItemId,
                    typeof(TPayload).FullName);
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                               "Releasing the lock for queue item {QueueItemId} with payload {PayloadType} after shutdown-caused cancellation failed; "
                               + "it will be recovered after the lock lease expires",
                               queueItemId,
                               typeof(TPayload).FullName);
        }
    }

    /// <summary>
    /// The one disposal, shared by every caller of <see cref="DisposeAsync"/>: it waits for the stop operation, logs and
    /// swallows a faulted loop, and then releases the token source and the semaphore exactly once.
    /// </summary>
    private async Task RunDisposeAsync(TaskCompletionSource disposal, Task stopOperation)
    {
        try
        {
            await stopOperation;
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogWarning(ex, "A background task of the queue subscription for payload {PayloadType} failed while it was being disposed",
                                   _queueDefinition.PayloadType.FullName);
            }
            catch (Exception)
            {
                // Reporting the failed loop is best effort. A failing logging provider must not turn a disposal that has
                // released its resources into a permanent fault, which would keep a queue from replacing the subscription.
            }
        }

        _cancellationTokenSource.Dispose();
        _signalSemaphore.Dispose();
        disposal.SetResult();
    }

    /// <summary>
    /// The one stop operation, shared by every overlapping <see cref="StopAsync"/> and <see cref="DisposeAsync"/>: it
    /// cancels the stopping token, waits for a startup that is still running, and joins the monitor and processing tasks.
    /// It runs to completion whatever happens to its callers' own waits, so the token source and the semaphore are
    /// released only once nothing uses them.
    /// </summary>
    private async Task RunStopAsync(TaskCompletionSource operation)
    {
        // The operation always cancels, joins and settles, even when logging a failing cancellation callback fails.
        Exception? failure = null;
        try
        {
            await CancelLoggingFailuresAsync();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            TaskCompletionSource? startup;
            lock (_gate)
            {
                startup = _startup;
            }

            if (startup is not null)
            {
                // The outcome of the startup belongs to the caller of StartAsync; it only matters here that it has ended and
                // published the tasks to join.
                await startup.Task;
            }

            await Task.WhenAll(_monitorTask, _processingTask);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        // The stop stays published until it is settled: clearing and settling are one transition, so no caller can start a
        // second stop or admit a startup while this one is still pending.
        lock (_gate)
        {
            if (ReferenceEquals(_stopOperation, operation.Task))
            {
                _stopOperation = null;
            }

            if (failure is null)
            {
                operation.SetResult();
            }
            else
            {
                operation.SetException(failure);
            }
        }

        // Every caller may have abandoned its wait, so the operation observes its own fault.
        _ = operation.Task.Exception;
    }

    /// <summary>
    /// Unlocks an item whose attempt failed and stores the time of its next attempt. If the write isn't applied, the item
    /// stays locked and is retried after its lock lease expires.
    /// </summary>
    /// <remarks>
    /// The write doesn't use the subscription's token, so a handler that fails while the subscription stops doesn't leave its
    /// item locked for the whole lease. <see cref="MongoQueueItem.DeferredUtc"/> stays unset, because it marks items that are
    /// still locked after a handled failure.
    /// </remarks>
    private async Task ScheduleRetryAsync(IMongoCollection<MongoQueueItem<TPayload>> collection,
                                          ObjectId queueItemId,
                                          DateTime acquiredLockUtc,
                                          Int64 attemptCount,
                                          DateTime nextAttemptUtc,
                                          Exception exception)
    {
        _logger.LogError(exception,
                         "Processing queue item {QueueItemId} with payload {PayloadType} failed on attempt {AttemptCount}. The next attempt is due at {NextAttemptUtc}",
                         queueItemId,
                         typeof(TPayload).FullName,
                         attemptCount,
                         nextAttemptUtc.ToString("O", CultureInfo.InvariantCulture));

        try
        {
            using var gracePeriodCts = new CancellationTokenSource(MongoQueueSubscriptionDefaults.CompletionGraceTimeout);
            var result = await collection.UpdateOneAsync(
                CreateLockOwnershipFilter(queueItemId, acquiredLockUtc),
                Builders<MongoQueueItem<TPayload>>.Update
                                                  .Set(x => x.NextAttemptUtc, nextAttemptUtc)
                                                  .Set(x => x.Error, exception.Message)
                                                  .Set(x => x.IsLocked, false)
                                                  .Unset(x => x.LockedUtc),
                cancellationToken: gracePeriodCts.Token);

            // An unacknowledged write reports no count.
            if (result is { IsAcknowledged: true, ModifiedCount: 0 })
            {
                _logger.LogWarning("Skipping the scheduled retry for queue item {QueueItemId} with payload {PayloadType} because lock ownership changed",
                                   queueItemId,
                                   typeof(TPayload).FullName);
            }
        }
        catch (Exception e)
        {
            // The server may have applied the write even though it reported an error, for example when the reply was lost.
            _logger.LogWarning(e,
                               "The retry of queue item {QueueItemId} with payload {PayloadType} may not have been scheduled; "
                               + "in that case, the item will be retried after the lock lease expires",
                               queueItemId,
                               typeof(TPayload).FullName);
        }
    }

    /// <summary>
    /// Opens one change-stream cursor and classifies the outcome, so <see cref="StartAsync"/> and
    /// <see cref="MonitorChangeStreamAsync"/>'s retry loop share one failure policy: a standalone/non-replica-set
    /// server (<see cref="MongoCommandException.Code"/> <see cref="MongoQueueSubscriptionDefaults.StandaloneServerErrorCode"/>)
    /// logs a single clear warning and is reported as <see cref="ChangeStreamOpenOutcome.Unsupported"/>, since
    /// retrying can never succeed for this cause on this server; every other failure is logged like the existing
    /// retry-loop failure handling and reported as <see cref="ChangeStreamOpenOutcome.Failed"/>, so the caller can
    /// back off and retry.
    /// </summary>
    private async Task<ChangeStreamOpenResult> TryOpenChangeStreamAsync(IMongoCollection<MongoQueueItem<TPayload>> collection, CancellationToken cancellationToken)
    {
        var options = new ChangeStreamOptions
        {
            FullDocument = ChangeStreamFullDocumentOption.Default
        };
        var pipeline = new EmptyPipelineDefinition<ChangeStreamDocument<MongoQueueItem<TPayload>>>()
            .Match(x => x.OperationType == ChangeStreamOperationType.Insert);

        try
        {
            var cursor = await collection.WatchAsync(pipeline, options, cancellationToken);
            return ChangeStreamOpenResult.Succeeded(cursor);
        }
        catch (MongoCommandException e) when (e.Code == MongoQueueSubscriptionDefaults.StandaloneServerErrorCode)
        {
            _logger.LogWarning(
                "The MongoDB server for collection {CollectionName} does not support change streams because it is not a replica set or sharded cluster; "
                + "this queue will rely on polling only",
                _queueDefinition.CollectionName);
            return ChangeStreamOpenResult.Unsupported;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Watching change stream for collection {CollectionName} failed", _queueDefinition.CollectionName);
            return ChangeStreamOpenResult.Failed;
        }
    }

    /// <summary>
    /// Waits for either a real signal (<see cref="_signalSemaphore"/> released by a change-stream wake or the
    /// polling loop's own backlog re-signal) or <paramref name="interval"/> to elapse against <see cref="_timeProvider"/>,
    /// whichever happens first, and returns whether a signal was actually received.
    /// </summary>
    /// <remarks>
    /// <see cref="Task.WhenAny(Task,Task)"/> does not cancel its loser, so racing an untimed
    /// <see cref="SemaphoreSlim.WaitAsync(CancellationToken)"/> against <see cref="Task.Delay(TimeSpan,TimeProvider,CancellationToken)"/>
    /// without unregistering the loser would leave the losing semaphore wait registered in <see cref="SemaphoreSlim"/>'s
    /// internal (FIFO) waiter queue every time the delay wins — the normal case throughout an idle period. A later
    /// <see cref="SemaphoreSlim.Release()"/> would then complete the oldest still-registered waiter from an earlier
    /// idle iteration instead of the current loop's own, freshly registered wait, delaying a burst of inserts right
    /// after an idle stretch by up to one extra wake interval per preceding idle timeout. This method avoids that by
    /// giving the race its own linked <see cref="CancellationTokenSource"/>, canceling it as soon as either side
    /// completes (which unregisters the loser from the semaphore without consuming a permit), and awaiting the
    /// loser before returning. If the semaphore wait still completes successfully despite "losing" the race, that is
    /// treated as a real signal rather than discarded; a genuine external cancellation (<paramref name="cancellationToken"/>
    /// itself firing) is propagated instead of swallowed.
    /// </remarks>
    private async Task<Boolean> WaitForSignalOrIntervalAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalTask = _signalSemaphore.WaitAsync(raceCancellation.Token);
        if (signalTask.IsCompletedSuccessfully)
        {
            return true;
        }

        var delayTask = Task.Delay(interval, _timeProvider, raceCancellation.Token);

        await Task.WhenAny(signalTask, delayTask);
        await raceCancellation.CancelAsync();

        await AwaitIgnoringCancellationAsync(signalTask);
        await AwaitIgnoringCancellationAsync(delayTask);
        cancellationToken.ThrowIfCancellationRequested();
        return signalTask.IsCompletedSuccessfully;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? disposal = null;
        TaskCompletionSource? createdStop = null;
        Task disposeOperation;
        var stopOperation = Task.CompletedTask;
        lock (_gate)
        {
            if (_disposeOperation is null)
            {
                _isDisposed = true;
                disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeOperation = disposal.Task;
                stopOperation = GetOrCreateStopOperationLocked(out createdStop);
            }

            disposeOperation = _disposeOperation;
        }

        // Both operations are published above. Their work, which may complete synchronously and call logging providers, runs
        // off the caller's stack: the caller returns the published disposal and its own token bounds the wait for it.
        if (createdStop is not null)
        {
            _ = Task.Run(() => RunStopAsync(createdStop), CancellationToken.None);
        }

        if (disposal is not null)
        {
            _ = Task.Run(() => RunDisposeAsync(disposal, stopOperation), CancellationToken.None);
        }

        return new ValueTask(disposeOperation);
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource startup;
        lock (_gate)
        {
            if (_isDisposed)
            {
                throw new InvalidOperationException("Subscription is disposed.");
            }

            // A running stop owns the single, non-resettable stopping token source and the tasks it is joining, so it
            // cannot admit another startup, which could publish tasks the stop does not join.
            if (_isActive || _stopOperation is not null)
            {
                return;
            }

            _isActive = true;

            // A stop or disposal that arrives while startup is still running waits for it, because startup uses the
            // token source and the semaphore and hands the cursor it opened to the monitor.
            startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startup = startup;
        }

        try
        {
            var collection = _mongoHelper.Database.GetCollection<MongoQueueItem<TPayload>>(_queueDefinition.CollectionName);
            await EnsureIndexesAsync(collection, cancellationToken);

            // Opening (or attempting to open) the change stream before releasing the startup signal below closes the
            // race between that signal and the change stream becoming active: once a cursor is confirmed open, every
            // subsequent insert is guaranteed to produce a change event, so the startup signal only needs to cover
            // items that existed at or before this point.
            var openResult = await TryOpenChangeStreamAsync(collection, cancellationToken);

            // Signal initially to start processing any existing messages
            _signalSemaphore.Release();

            // From here on the subscription is started: both loops are scheduled without the startup token, so a
            // late startup cancellation can neither skip the monitor delegate (which owns, and in its finally disposes,
            // the pre-opened cursor) nor leave a subscription marked active without its loops. Both stop through
            // _cancellationTokenSource instead, whose token is read here, before the delegates are scheduled, so a
            // stop that already cancelled it cannot keep a delegate from running and its finally from disposing the
            // cursor. The stop operation waits for this method before it joins the tasks and before anything is released.
            var stoppingToken = _cancellationTokenSource.Token;
            if (openResult.Outcome != ChangeStreamOpenOutcome.Unsupported)
            {
                // On a transient first-open failure, the monitor task begins its own retry loop at the initial
                // backoff delay instead of with a pre-opened cursor; a transient failure here never blocks polling
                // from starting, since the processing task below is always started regardless of this outcome.
                var initialOpenFailed = openResult.Outcome == ChangeStreamOpenOutcome.Failed;
                _monitorTask = Task.Run(
                    async () => await MonitorChangeStreamAsync(collection, openResult.Cursor, initialOpenFailed, stoppingToken),
                    CancellationToken.None);
            }

            _processingTask = Task.Run(async () => await ProcessQueueItemsAsync(collection, stoppingToken), CancellationToken.None);
        }
        finally
        {
            startup.SetResult();
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? created = null;
        Task operation;
        lock (_gate)
        {
            // A disposal includes the stop and outlives it, so a stop during disposal joins the disposal.
            operation = _disposeOperation ?? GetOrCreateStopOperationLocked(out created);
        }

        // The operation is published above. Its work runs off the caller's stack, so the caller's token bounds the wait for it.
        if (created is not null)
        {
            _ = Task.Run(() => RunStopAsync(created), CancellationToken.None);
        }

        try
        {
            await operation.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The caller's token has already ended its wait, so the warning is best effort and runs off the caller's stack:
            // a blocked or throwing logging provider neither keeps the caller waiting nor replaces its result.
            _ = Task.Run(LogStopWaitCancelled, CancellationToken.None);
        }
    }

    /// <summary>
    /// The outcome <see cref="TryOpenChangeStreamAsync"/> classifies a change-stream open attempt into.
    /// </summary>
    private enum ChangeStreamOpenOutcome
    {
        /// <summary>The cursor opened successfully and is ready to read.</summary>
        Succeeded,

        /// <summary>
        /// The server is not a replica set or sharded cluster; retrying can never succeed for this cause on this
        /// server.
        /// </summary>
        Unsupported,

        /// <summary>A transient failure; the caller should back off and retry.</summary>
        Failed
    }

    /// <summary>
    /// The result of one <see cref="TryOpenChangeStreamAsync"/> call: <see cref="Cursor"/> is set only when
    /// <see cref="Outcome"/> is <see cref="ChangeStreamOpenOutcome.Succeeded"/>.
    /// </summary>
    private readonly record struct ChangeStreamOpenResult(ChangeStreamOpenOutcome Outcome, IChangeStreamCursor<ChangeStreamDocument<MongoQueueItem<TPayload>>>? Cursor)
    {
        public static ChangeStreamOpenResult Failed { get; } = new(ChangeStreamOpenOutcome.Failed, null);

        public static ChangeStreamOpenResult Unsupported { get; } = new(ChangeStreamOpenOutcome.Unsupported, null);

        public static ChangeStreamOpenResult Succeeded(IChangeStreamCursor<ChangeStreamDocument<MongoQueueItem<TPayload>>> cursor) =>
            new(ChangeStreamOpenOutcome.Succeeded, cursor);
    }
}
