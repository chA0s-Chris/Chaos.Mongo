// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Queues;

using Chaos.Mongo.Queues;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using NUnit.Framework;
using System.Globalization;

public partial class MongoQueueSubscriptionTests
{
    private static readonly DateTime LastBsonMillisecond = new(DateTime.MaxValue.Ticks - (DateTime.MaxValue.Ticks % TimeSpan.TicksPerMillisecond),
                                                               DateTimeKind.Utc);

    [TestCase(1L, 10)]
    [TestCase(2L, 20)]
    [TestCase(3L, 40)]
    [TestCase(4L, 80)]
    [TestCase(5L, 100)]
    [TestCase(6L, 100)]
    [TestCase(Int32.MaxValue + 5L, 100)]
    [TestCase(Int64.MaxValue - 1, 100)]
    public async Task ProcessQueueItemAsync_FailureWithBackoff_DoublesTheDelayUpToTheMaximum(Int64 attemptCount, Int32 expectedDelaySeconds)
    {
        // Arrange
        var time = new FakeTimeProvider(ItemCreatedUtc);
        var collection = new RetryQueueItemCollection(attemptCount - 1);

        // Act
        await FailAttemptAsync(collection, time, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(100));

        // Assert
        collection.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(ItemCreatedUtc.AddSeconds(expectedDelaySeconds));
    }

    [Test]
    public async Task ProcessQueueItemAsync_InitialDelayAboveMaximum_UsesTheMaximumForEveryAttempt()
    {
        // Arrange
        var time = new FakeTimeProvider(ItemCreatedUtc);
        var first = new RetryQueueItemCollection();
        var second = new RetryQueueItemCollection(1);

        // Act
        await FailAttemptAsync(first, time, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));
        await FailAttemptAsync(second, time, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));

        // Assert
        first.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(ItemCreatedUtc.AddMinutes(1));
        second.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(ItemCreatedUtc.AddMinutes(1));
    }

    [Test]
    public async Task ProcessQueueItemAsync_UncappedDelayWouldOverflow_UsesTheMaximum()
    {
        // Arrange: doubling the initial delay once already exceeds the range of TimeSpan
        var time = new FakeTimeProvider(ItemCreatedUtc);
        var maxDelay = TimeSpan.FromDays(365 * 1000);
        var collection = new RetryQueueItemCollection(100);

        // Act
        await FailAttemptAsync(collection, time, TimeSpan.FromTicks((Int64.MaxValue / 2) + 1), maxDelay);

        // Assert
        collection.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(ItemCreatedUtc + maxDelay);
    }

    [TestCase(FailureKind.Handler)]
    [TestCase(FailureKind.HandlerResolution)]
    [TestCase(FailureKind.PayloadRead)]
    public async Task ProcessQueueItemAsync_AnyFailureWithBackoff_UnlocksTheItemAndStoresTheNextAttempt(FailureKind failureKind)
    {
        // Arrange
        using var metrics = new QueueMetricsCollector();
        var time = new FakeTimeProvider(ItemCreatedUtc);
        var logger = new CapturingLogger();
        var collection = new RetryQueueItemCollection
        {
            PayloadReadFailure = failureKind == FailureKind.PayloadRead ? new FormatException("failed") : null
        };
        IMongoQueuePayloadHandlerFactory handlerFactory = failureKind == FailureKind.HandlerResolution
            ? new FailingPayloadHandlerFactory()
            : new StubPayloadHandlerFactory(() => Task.FromException(new InvalidOperationException("failed")));

        // Act
        await FailAttemptAsync(collection, time, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), handlerFactory, logger);

        // Assert
        var update = collection.Updates.Should().ContainSingle().Subject;
        update.Definition.Should().BeEquivalentTo(new BsonDocument
        {
            {
                "$set", new BsonDocument
                {
                    { nameof(MongoQueueItem.NextAttemptUtc), ItemCreatedUtc.AddSeconds(10) },
                    { nameof(MongoQueueItem.Error), "failed" },
                    { nameof(MongoQueueItem.IsLocked), false }
                }
            },
            { "$unset", new BsonDocument(nameof(MongoQueueItem.LockedUtc), 1) }
        });
        update.Filter.Should().BeEquivalentTo(new BsonDocument
        {
            { "_id", collection.QueueItemId },
            { nameof(MongoQueueItem.IsClosed), false },
            { nameof(MongoQueueItem.IsLocked), true },
            { nameof(MongoQueueItem.LockedUtc), ItemCreatedUtc }
        });
        logger.Count(LogLevel.Error, "failed on attempt 1. The next attempt is due at 2025-06-01T12:00:10.0000000Z").Should().Be(1);
        logger.Count(LogLevel.Error, "lease").Should().Be(0);
        logger.Count(LogLevel.Warning, "").Should().Be(0);
        metrics.Measurements.Should().ContainSingle(x => x.InstrumentName == MongoQueueMetrics.Instruments.ProcessingFailed)
               .Which.Tags[MongoQueueMetrics.Tags.Result].Should().Be("retry");
    }

    [Test]
    public async Task ProcessQueueItemAsync_LastAttemptFailsWithBackoff_MakesTheItemTerminal()
    {
        // Arrange
        var collection = new RetryQueueItemCollection(2);

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(ItemCreatedUtc), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), maxRetries: 2);

        // Assert
        var update = collection.Updates.Should().ContainSingle().Subject;
        update.NextAttemptUtc.Should().BeNull();
        update.Definition["$set"][nameof(MongoQueueItem.IsTerminal)].AsBoolean.Should().BeTrue();
    }

    [TestCase(1L, 10_001)]
    [TestCase(TimeSpan.TicksPerMillisecond - 1, 10_001)]
    [TestCase(0L, 10_000)]
    public async Task ProcessQueueItemAsync_NextAttemptBetweenTwoMilliseconds_RoundsUp(Int64 extraTicks, Int32 expectedMilliseconds)
    {
        // Arrange: the maximum has the extra ticks, so the rounding must come after the cap
        var time = new FakeTimeProvider(ItemCreatedUtc);
        var collection = new RetryQueueItemCollection(5);

        // Act
        await FailAttemptAsync(collection, time, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(extraTicks));

        // Assert
        collection.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(ItemCreatedUtc.AddMilliseconds(expectedMilliseconds));
    }

    [TestCase("1969-12-31T23:59:58.9990000Z")]
    [TestCase("1969-12-31T23:59:59.0000000Z")]
    [TestCase("1970-01-01T00:00:00.0000000Z")]
    [TestCase("2025-06-01T12:00:00.0000000Z")]
    public async Task ProcessQueueItemAsync_OneTickBeforeTheNextAttempt_DoesNotTreatTheItemAsDue(String failedAt)
    {
        // Arrange: the driver cuts off fractions of a millisecond towards the Unix epoch, so times before it move forward
        var time = new FakeTimeProvider(DateTimeOffset.Parse(failedAt, CultureInfo.InvariantCulture));
        var delay = TimeSpan.FromSeconds(1);
        var collection = new RetryQueueItemCollection();
        await FailAttemptAsync(collection, time, delay, delay);
        var nextAttemptUtc = time.GetUtcNow().UtcDateTime + delay;
        collection.Updates.Should().ContainSingle().Which.NextAttemptUtc.Should().Be(nextAttemptUtc);

        // Act
        time.Advance(delay - TimeSpan.FromTicks(1));
        await FailAttemptAsync(collection, time, delay, delay);
        time.Advance(TimeSpan.FromTicks(1));
        await FailAttemptAsync(collection, time, delay, delay);

        // Assert: an unlocked item is due when its next attempt is not later than the limit in the filter
        var limits = collection.AcquireFilters.Select(ReadNextAttemptLimit).ToList();
        limits.Should().HaveCount(3);
        limits[1].Should().Be(nextAttemptUtc.AddMilliseconds(-1), "the delay has not passed yet");
        limits[2].Should().Be(nextAttemptUtc, "the delay has passed");
    }

    [Test]
    public async Task ProcessQueueItemAsync_LastRepresentableNextAttempt_IsScheduled()
    {
        // Arrange
        var delay = TimeSpan.FromHours(1);
        var collection = new RetryQueueItemCollection();

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(LastBsonMillisecond - delay), delay, delay);

        // Assert
        var update = collection.Updates.Should().ContainSingle().Subject;
        update.Definition["$set"][nameof(MongoQueueItem.NextAttemptUtc)].Should().Be(new BsonDateTime(LastBsonMillisecond));
        update.Definition["$set"][nameof(MongoQueueItem.IsLocked)].AsBoolean.Should().BeFalse();
    }

    [TestCaseSource(nameof(UnrepresentableNextAttempts))]
    public async Task ProcessQueueItemAsync_NextAttemptBeyondTheRangeOfDateTime_KeepsTheItemLocked(DateTime now, TimeSpan delay)
    {
        // Arrange
        var logger = new CapturingLogger();
        var collection = new RetryQueueItemCollection();

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(now), delay, delay, logger: logger);

        // Assert
        collection.Updates.Should().ContainSingle().Which.Definition.Should().BeEquivalentTo(CreateLeaseRetryUpdate(now));
        logger.Count(LogLevel.Error, "will be retried after the lock lease expires").Should().Be(1);
    }

    [Test]
    public async Task ProcessQueueItemAsync_RetryUpdateFails_WarnsWithoutAnotherWrite()
    {
        // Arrange
        var failure = new TimeoutException("no reply");
        var logger = new CapturingLogger();
        var collection = new RetryQueueItemCollection
        {
            UpdateFailure = failure
        };

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(ItemCreatedUtc), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), logger: logger);

        // Assert
        collection.Updates.Should().ContainSingle();
        logger.Count(LogLevel.Warning, "may not have been scheduled; in that case, the item will be retried after the lock lease expires", failure).Should().Be(1);
    }

    [Test]
    public async Task ProcessQueueItemAsync_LockChangedHandsBeforeTheRetryUpdate_WarnsWithoutAnotherWrite()
    {
        // Arrange
        var logger = new CapturingLogger();
        var collection = new RetryQueueItemCollection
        {
            UpdateResult = new UpdateResult.Acknowledged(0, 0, null)
        };

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(ItemCreatedUtc), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), logger: logger);

        // Assert
        collection.Updates.Should().ContainSingle();
        logger.Count(LogLevel.Warning, "because lock ownership changed").Should().Be(1);
    }

    [Test]
    public async Task ProcessQueueItemAsync_UnacknowledgedRetryUpdate_ReportsNoProblem()
    {
        // Arrange
        var logger = new CapturingLogger();
        var collection = new RetryQueueItemCollection
        {
            UpdateResult = UpdateResult.Unacknowledged.Instance
        };

        // Act
        await FailAttemptAsync(collection, new FakeTimeProvider(ItemCreatedUtc), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), logger: logger);

        // Assert
        collection.Updates.Should().ContainSingle();
        logger.Count(LogLevel.Warning, "").Should().Be(0);
    }

    [Test]
    public async Task ProcessQueueItemAsync_HandlerFailsWhileTheSubscriptionStops_StillSchedulesTheRetry()
    {
        // Arrange
        using var stopping = new CancellationTokenSource();
        var collection = new RetryQueueItemCollection();
        var handlerFactory = new StubPayloadHandlerFactory(async () =>
        {
            // ReSharper disable once AccessToDisposedClosure
            await stopping.CancelAsync();
            throw new InvalidOperationException("failed");
        });

        // Act
        await FailAttemptAsync(collection,
                               new FakeTimeProvider(ItemCreatedUtc),
                               TimeSpan.FromSeconds(10),
                               TimeSpan.FromMinutes(1),
                               handlerFactory,
                               cancellationToken: stopping.Token);

        // Assert
        stopping.IsCancellationRequested.Should().BeTrue();
        var update = collection.Updates.Should().ContainSingle().Subject;
        update.NextAttemptUtc.Should().Be(ItemCreatedUtc.AddSeconds(10));
        update.WasCanceled.Should().BeFalse("the write must not use the token of the stopping subscription");
    }

    [TestCase(null, null)]
    [TestCase(10, null)]
    [TestCase(null, 10)]
    public async Task ProcessQueueItemAsync_FailureWithoutCompleteBackoff_KeepsTheItemLockedForItsLease(Int32? initialDelaySeconds, Int32? maxDelaySeconds)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var collection = new RetryQueueItemCollection();

        // Act
        await FailAttemptAsync(collection,
                               new FakeTimeProvider(ItemCreatedUtc),
                               initialDelaySeconds is { } initialDelay ? TimeSpan.FromSeconds(initialDelay) : null,
                               maxDelaySeconds is { } maxDelay ? TimeSpan.FromSeconds(maxDelay) : null,
                               cancellationToken: cancellation.Token);

        // Assert
        var update = collection.Updates.Should().ContainSingle().Subject;
        update.Definition.Should().BeEquivalentTo(CreateLeaseRetryUpdate(ItemCreatedUtc));
        update.CancellationToken.Should().Be(cancellation.Token);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StartAsync_IdleQueue_ChecksForAvailableItemsOnlyWithBackoff(Boolean withBackoff)
    {
        // Arrange
        var time = new ObservedTimeProvider();
        var collection = new ObservedPollingCollection();
        await using var sut = CreatePollingSubscription(collection, time, retryBackoff: withBackoff ? TimeSpan.FromSeconds(10) : null);

        // Act: every registered delay means that the preceding poll is finished
        await sut.StartAsync();
        for (var poll = 1; poll <= 3; poll++)
        {
            await time.NextDelayAsync();
            collection.CountCount.Should().Be(withBackoff ? poll : 0);
            collection.QueryCount.Should().Be(withBackoff ? 0 : poll, "with a backoff, the sorted selection only runs when an item is available");
            time.Advance(TimeSpan.FromSeconds(1));
        }

        await time.NextDelayAsync();
        collection.Publish();
        time.Advance(TimeSpan.FromSeconds(1));
        await collection.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await sut.StopAsync();

        // Assert
        collection.CompletionCount.Should().Be(1);
    }

    private static IEnumerable<TestCaseData<DateTime, TimeSpan>> UnrepresentableNextAttempts()
    {
        yield return new TestCaseData<DateTime, TimeSpan>(ItemCreatedUtc, TimeSpan.MaxValue).SetArgDisplayNames("longest delay");
        yield return new TestCaseData<DateTime, TimeSpan>(LastBsonMillisecond, TimeSpan.FromMilliseconds(1)).SetArgDisplayNames("one millisecond too late");
        // The time itself fits into the last, incomplete millisecond of the range, and only rounding it up exceeds the range.
        yield return new TestCaseData<DateTime, TimeSpan>(LastBsonMillisecond, TimeSpan.FromTicks(1)).SetArgDisplayNames("only the rounding is out of range");
    }

    /// <summary>
    /// Creates the retry update of a queue without a backoff.
    /// </summary>
    private static BsonDocument CreateLeaseRetryUpdate(DateTime deferredUtc)
        => new("$set", new BsonDocument
        {
            { nameof(MongoQueueItem.DeferredUtc), deferredUtc },
            { nameof(MongoQueueItem.Error), "failed" }
        });

    /// <summary>
    /// Processes the item of <paramref name="collection"/> once, by default with a handler that fails.
    /// </summary>
    private static async Task FailAttemptAsync(RetryQueueItemCollection collection,
                                               FakeTimeProvider time,
                                               TimeSpan? initialDelay,
                                               TimeSpan? maxDelay,
                                               IMongoQueuePayloadHandlerFactory? handlerFactory = null,
                                               CapturingLogger? logger = null,
                                               Int32? maxRetries = null,
                                               CancellationToken cancellationToken = default)
    {
        await using var sut = CreateSubscription(new MongoQueueDefinition
                                                 {
                                                     AutoStartSubscription = false,
                                                     BatchSize = 1,
                                                     CollectionName = "test-queue",
                                                     LockLeaseTime = TimeSpan.FromHours(1),
                                                     MaxRetries = maxRetries,
                                                     PayloadType = typeof(TestPayload),
                                                     RetryBackoffInitialDelay = initialDelay,
                                                     RetryBackoffMaxDelay = maxDelay
                                                 },
                                                 payloadHandlerFactory: handlerFactory
                                                                        ?? new StubPayloadHandlerFactory(() => Task.FromException(new InvalidOperationException("failed"))),
                                                 timeProvider: time,
                                                 logger: logger);
        var process = GetPrivateMethod("ProcessQueueItemAsync",
                                       [typeof(IMongoCollection<MongoQueueItem<TestPayload>>), typeof(ObjectId), typeof(CancellationToken)]);
        await (Task)process.Invoke(sut, [collection, collection.QueueItemId, cancellationToken])!;
    }

    /// <summary>
    /// Returns the latest <see cref="MongoQueueItem.NextAttemptUtc"/> with which the filter accepts an unlocked item.
    /// </summary>
    private static DateTime ReadNextAttemptLimit(BsonDocument filter)
        => filter["$or"][0]["$or"][1][nameof(MongoQueueItem.NextAttemptUtc)]["$lte"].ToUniversalTime();

    public enum FailureKind
    {
        Handler,
        HandlerResolution,
        PayloadRead
    }

    private sealed class FailingPayloadHandlerFactory : IMongoQueuePayloadHandlerFactory
    {
        public IMongoQueuePayloadHandler<TPayload> CreateHandler<TPayload>(IServiceProvider serviceProvider) where TPayload : class
            => throw new InvalidOperationException("failed");
    }

    /// <summary>
    /// An update that <see cref="RetryQueueItemCollection"/> received.
    /// </summary>
    private sealed record RecordedUpdate(BsonDocument Filter, BsonDocument Definition, CancellationToken CancellationToken, Boolean WasCanceled)
    {
        public DateTime? NextAttemptUtc
            => Definition["$set"].AsBsonDocument.TryGetValue(nameof(MongoQueueItem.NextAttemptUtc), out var value) ? value.ToUniversalTime() : null;
    }

    /// <summary>
    /// Collection double that grants one attempt on its item and records every update that follows, so tests can assert the
    /// exact change and that no second write happened. The payload read and the update can be made to fail.
    /// </summary>
    private sealed class RetryQueueItemCollection : QueueItemCollectionTestDoubleBase
    {
        private readonly Int64 _previousAttempts;

        public RetryQueueItemCollection(Int64 previousAttempts = 0) => _previousAttempts = previousAttempts;

        public List<BsonDocument> AcquireFilters { get; } = [];
        public Exception? PayloadReadFailure { get; init; }
        public ObjectId QueueItemId { get; } = ObjectId.GenerateNewId();
        public Exception? UpdateFailure { get; init; }
        public UpdateResult UpdateResult { get; init; } = new UpdateResult.Acknowledged(1, 1, null);
        public List<RecordedUpdate> Updates { get; } = [];

        public override Task<IAsyncCursor<TProjection>> FindAsync<TProjection>(FilterDefinition<MongoQueueItem<TestPayload>> filter,
                                                                               FindOptions<MongoQueueItem<TestPayload>, TProjection> options,
                                                                               CancellationToken cancellationToken)
            => PayloadReadFailure is not null
                ? Task.FromException<IAsyncCursor<TProjection>>(PayloadReadFailure)
                : Task.FromResult<IAsyncCursor<TProjection>>(new SingleItemAsyncCursor<TProjection>((TProjection)(Object)new MongoQueueItem<TestPayload>
                {
                    CreatedUtc = ItemCreatedUtc,
                    Id = QueueItemId,
                    Payload = new TestPayload()
                }));

        public override Task<TProjection> FindOneAndUpdateAsync<TProjection>(FilterDefinition<MongoQueueItem<TestPayload>> filter,
                                                                             UpdateDefinition<MongoQueueItem<TestPayload>> update,
                                                                             FindOneAndUpdateOptions<MongoQueueItem<TestPayload>, TProjection> options,
                                                                             CancellationToken cancellationToken)
        {
            AcquireFilters.Add(filter.Render(CreateRenderArgs()));
            return Task.FromResult((TProjection)(Object)new MongoQueueItem
            {
                AttemptCount = _previousAttempts,
                CreatedUtc = ItemCreatedUtc,
                Id = QueueItemId
            });
        }

        public override Task<UpdateResult> UpdateOneAsync(FilterDefinition<MongoQueueItem<TestPayload>> filter,
                                                          UpdateDefinition<MongoQueueItem<TestPayload>> update,
                                                          UpdateOptions options,
                                                          CancellationToken cancellationToken)
        {
            var renderArgs = CreateRenderArgs();
            Updates.Add(new RecordedUpdate(filter.Render(renderArgs),
                                           update.Render(renderArgs).AsBsonDocument,
                                           cancellationToken,
                                           cancellationToken.IsCancellationRequested));
            return UpdateFailure is null ? Task.FromResult(UpdateResult) : Task.FromException<UpdateResult>(UpdateFailure);
        }

        private static RenderArgs<MongoQueueItem<TestPayload>> CreateRenderArgs()
            => new(BsonSerializer.SerializerRegistry.GetSerializer<MongoQueueItem<TestPayload>>(), BsonSerializer.SerializerRegistry);
    }
}
