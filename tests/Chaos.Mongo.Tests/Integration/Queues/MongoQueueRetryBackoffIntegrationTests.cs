// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Integration.Queues;

using Chaos.Mongo.Queues;
using Chaos.Mongo.Tests.Queues;
using Chaos.Mongo.TestSupport;
using Chaos.Testing.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// Verifies the retry backoff against a real server. The lease is much longer than any test, so a retry can only come from
/// the backoff, unless a test moves its fake clock past the lease.
/// </summary>
/// <remarks>
/// With a fake clock, nothing happens until a test advances it or publishes an item, which wakes the subscription through the
/// change stream. <see cref="QueueContext.ProcessAnotherItemAsync"/> uses that to run a complete poll at a fixed time. Items
/// are processed one by one in the order of their ID, so an earlier item that is due is acquired before the published one.
/// </remarks>
[Category("Integration")]
public class MongoQueueRetryBackoffIntegrationTests
{
    private const String CollectionName = "backoff-queue";
    private static readonly TimeSpan LeaseTime = TimeSpan.FromDays(1);
    private const String NextAttemptIndexName = "IX_Queue_NextAttempt";
    private const String TestedValue = "tested";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
        => _container = await MongoDbTestContainer.StartContainerAsync();

    [Test]
    public async Task Backoff_FailingItem_IsRetriedAfterEachDelayUntilTheBudgetIsExhausted()
    {
        // Arrange
        using var metrics = new QueueMetricsCollector();
        var time = CreateTimeProvider();
        await using var context = CreateContext(time, AlwaysFail, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15))
                                                                                .WithMaxRetries(2));
        await context.Queue.StartSubscriptionAsync();

        // Act & Assert: attempt 1 fails and schedules attempt 2 after the initial delay
        await context.PublishTestedItemAsync();
        var waiting = await context.WaitForTestedItemAsync(d => d.Contains("NextAttemptUtc"));
        waiting["AttemptCount"].AsInt64.Should().Be(1);
        waiting["NextAttemptUtc"].ToUniversalTime().Should().Be(time.GetUtcNow().UtcDateTime.AddSeconds(10));
        waiting["Error"].AsString.Should().Be("failure 1");
        waiting["IsLocked"].AsBoolean.Should().BeFalse();
        waiting.Contains("LockedUtc").Should().BeFalse();
        waiting.Contains("DeferredUtc").Should().BeFalse();

        // Other items are processed while the failed one waits, up to the last moment
        await context.ProcessAnotherItemAsync();
        time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        (await context.ReadTestedItemAsync()).Should().BeEquivalentTo(waiting);

        // Attempt 2 fails when the delay has passed, and the doubled delay is capped
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        waiting = await context.WaitForTestedItemAsync(d => d["AttemptCount"] == 2 && d.Contains("NextAttemptUtc"));
        waiting["NextAttemptUtc"].ToUniversalTime().Should().Be(time.GetUtcNow().UtcDateTime.AddSeconds(15));

        // Attempt 3 is the last one
        time.Advance(TimeSpan.FromSeconds(15));
        await context.ProcessAnotherItemAsync();
        var terminal = await context.WaitForTestedItemAsync(d => d["IsTerminal"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        terminal["AttemptCount"].AsInt64.Should().Be(3);
        terminal.Contains("NextAttemptUtc").Should().BeFalse();
        CountRecoveredLocks(metrics).Should().Be(0);
    }

    [Test]
    public async Task Backoff_NextAttemptBetweenTwoMilliseconds_IsNotAcquiredBeforeItsDelayHasPassed()
    {
        // Arrange: 0.4 ms after a full millisecond, so the item would be due 0.4 ms too early if the driver cut off the rest
        var time = CreateTimeProvider(TimeSpan.FromTicks(4_000));
        await using var context = CreateContext(time, FailOnce, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)));
        await context.Queue.StartSubscriptionAsync();
        await context.PublishTestedItemAsync();
        var waiting = await context.WaitForTestedItemAsync(d => d.Contains("NextAttemptUtc"));
        var nextAttemptUtc = waiting["NextAttemptUtc"].ToUniversalTime();
        nextAttemptUtc.Should().Be(time.GetUtcNow().UtcDateTime.AddSeconds(10).AddTicks(6_000));

        // Act: one tick before the stored time, an inserted item wakes the subscription
        time.Advance(nextAttemptUtc.AddTicks(-1) - time.GetUtcNow().UtcDateTime);
        await context.ProcessAnotherItemAsync();
        var beforeDueTime = await context.ReadTestedItemAsync();

        time.Advance(TimeSpan.FromTicks(1));
        await context.ProcessAnotherItemAsync();
        var completed = await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);

        // Assert
        beforeDueTime.Should().BeEquivalentTo(waiting);
        completed["AttemptCount"].AsInt64.Should().Be(2);
        completed.Contains("NextAttemptUtc").Should().BeFalse();
    }

    [Test]
    public async Task Backoff_SystemClock_IdleSubscriptionRetriesTheItemLongBeforeItsLeaseExpires()
    {
        // Arrange: nothing wakes the subscription, so its regular poll has to find the due retry
        var delay = TimeSpan.FromSeconds(1.5);
        var attempts = new List<DateTime>();
        await using var context = CreateContext(TimeProvider.System,
                                                (_, attempt, _) =>
                                                {
                                                    attempts.Add(DateTime.UtcNow);
                                                    return attempt == 1 ? throw new InvalidOperationException("failure 1") : Task.CompletedTask;
                                                },
                                                queue => queue.WithRetryBackoff(delay, delay));
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.PublishTestedItemAsync();
        await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        attempts.Should().HaveCount(2);
        (attempts[1] - attempts[0]).Should().BeGreaterThanOrEqualTo(delay);
    }

    [Test]
    public async Task Backoff_RetryUpdateIsRejected_KeepsTheItemLockedUntilItsLeaseExpires()
    {
        // Arrange: a validator makes the server reject the update that schedules the retry
        using var metrics = new QueueMetricsCollector();
        var time = CreateTimeProvider();
        await using var context = CreateContext(time, FailOnce, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)));
        await context.Queue.StartSubscriptionAsync();
        await context.SetValidatorAsync(new BsonDocument("NextAttemptUtc", new BsonDocument("$exists", false)));

        // Act
        await context.PublishTestedItemAsync();
        await context.ProcessAnotherItemAsync();
        time.Advance(LeaseTime);
        await context.ProcessAnotherItemAsync();
        var beforeExpiry = await context.ReadTestedItemAsync();

        await context.SetValidatorAsync([]);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var completed = await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        beforeExpiry["IsLocked"].AsBoolean.Should().BeTrue();
        beforeExpiry["AttemptCount"].AsInt64.Should().Be(1);
        beforeExpiry.Contains("NextAttemptUtc").Should().BeFalse();
        completed["AttemptCount"].AsInt64.Should().Be(2);
        CountRecoveredLocks(metrics).Should().Be(1, "the item was left locked without a marker of the handled failure");
    }

    [Test]
    public async Task Backoff_LockChangesHandsBeforeTheFailure_LeavesTheStateOfTheNewOwner()
    {
        // Arrange: the handler replaces its own lock, as another instance does after the lease has expired
        var time = CreateTimeProvider();
        var newLockUtc = time.GetUtcNow().UtcDateTime.AddMinutes(1);
        var createdContext = new TaskCompletionSource<QueueContext>();
        await using var context = CreateContext(time,
                                                async (_, _, _) =>
                                                {
                                                    var current = await createdContext.Task;
                                                    await current.UpdateTestedItemAsync(Builders<BsonDocument>.Update.Set("LockedUtc", newLockUtc).Set("AttemptCount", 2L));
                                                    throw new InvalidOperationException("failure 1");
                                                },
                                                queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)));
        createdContext.SetResult(context);
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.PublishTestedItemAsync();
        await context.ProcessAnotherItemAsync();
        var item = await context.ReadTestedItemAsync();

        // Assert
        item["AttemptCount"].AsInt64.Should().Be(2);
        item["IsLocked"].AsBoolean.Should().BeTrue();
        item["LockedUtc"].ToUniversalTime().Should().Be(newLockUtc);
        item.Contains("NextAttemptUtc").Should().BeFalse();
        item.Contains("Error").Should().BeFalse();
    }

    [Test]
    public async Task Backoff_NextAttemptBeyondTheRangeOfDateTime_RetriesTheItemAfterItsLease()
    {
        // Arrange
        using var metrics = new QueueMetricsCollector();
        var time = CreateTimeProvider();
        await using var context = CreateContext(time, FailOnce, queue => queue.WithRetryBackoff(TimeSpan.MaxValue, TimeSpan.MaxValue));
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.PublishTestedItemAsync();
        var deferred = await context.WaitForTestedItemAsync(d => d.Contains("DeferredUtc"));
        time.Advance(LeaseTime + TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var completed = await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        deferred["IsLocked"].AsBoolean.Should().BeTrue();
        deferred.Contains("NextAttemptUtc").Should().BeFalse();
        completed["AttemptCount"].AsInt64.Should().Be(2);
        CountRecoveredLocks(metrics).Should().Be(0);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Backoff_AbandonedAttemptWithStoredNextAttempt_IsRecoveredByItsLeaseAlone(Boolean nextAttemptIsDue)
    {
        // Arrange: an instance running 1.0 acquired a waiting item, which leaves the time of the next attempt on it, and crashed
        using var metrics = new QueueMetricsCollector();
        var time = CreateTimeProvider();
        var now = time.GetUtcNow().UtcDateTime;
        await using var context = CreateContext(time, AlwaysSucceed, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)));
        await context.InsertTestedItemAsync(now, d =>
        {
            d["AttemptCount"] = 2L;
            d["IsLocked"] = true;
            d["LockedUtc"] = now;
            d["NextAttemptUtc"] = nextAttemptIsDue ? now : now + (LeaseTime * 10);
        });
        await context.Queue.StartSubscriptionAsync();

        // Act
        time.Advance(LeaseTime);
        await context.ProcessAnotherItemAsync();
        var beforeExpiry = await context.ReadTestedItemAsync();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var completed = await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        beforeExpiry["AttemptCount"].AsInt64.Should().Be(2);
        completed["AttemptCount"].AsInt64.Should().Be(3);
        completed.Contains("NextAttemptUtc").Should().BeFalse();
        CountRecoveredLocks(metrics).Should().Be(1);
    }

    [Test]
    public async Task Backoff_RetryIsInterruptedByShutdown_MakesTheItemAvailableImmediately()
    {
        // Arrange
        var time = CreateTimeProvider();
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = CreateContext(time,
                                                (_, attempt, cancellationToken) => attempt == 1
                                                    ? throw new InvalidOperationException("failure 1")
                                                    : BlockUntilShutdownAsync(cancellationToken),
                                                queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)));
        await context.Queue.StartSubscriptionAsync();
        await context.PublishTestedItemAsync();
        await context.WaitForTestedItemAsync(d => d.Contains("NextAttemptUtc"));
        time.Advance(TimeSpan.FromSeconds(10));
        await context.Queue.PublishAsync(new BackoffPayload());
        await retryStarted.Task.WaitAsync(Timeout);

        // Act
        await context.Queue.StopSubscriptionAsync();
        var item = await context.ReadTestedItemAsync();

        // Assert
        item["AttemptCount"].AsInt64.Should().Be(2);
        item["IsLocked"].AsBoolean.Should().BeFalse();
        item.Contains("NextAttemptUtc").Should().BeFalse();
        return;

        Task BlockUntilShutdownAsync(CancellationToken cancellationToken)
        {
            retryStarted.TrySetResult();
            return Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        }
    }

    [Test]
    public async Task Backoff_NoRetryIsSetWhileAnItemWaits_MakesTheItemTerminalWhenItIsDue()
    {
        // Arrange
        var time = CreateTimeProvider();
        var now = time.GetUtcNow().UtcDateTime;
        await using var context = CreateContext(time, AlwaysSucceed, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
                                                                                   .WithNoRetry());
        await context.InsertTestedItemAsync(now, d =>
        {
            d["AttemptCount"] = 1L;
            d["NextAttemptUtc"] = now.AddSeconds(10);
        });
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.ProcessAnotherItemAsync();
        var waiting = await context.ReadTestedItemAsync();
        time.Advance(TimeSpan.FromSeconds(10));
        await context.ProcessAnotherItemAsync();
        var terminal = await context.WaitForTestedItemAsync(d => d["IsTerminal"].AsBoolean);

        // Assert
        waiting["IsTerminal"].AsBoolean.Should().BeFalse();
        terminal["AttemptCount"].AsInt64.Should().Be(1);
        terminal.Contains("NextAttemptUtc").Should().BeFalse();
    }

    [Test]
    public async Task Backoff_RemovedWhileAnItemWaits_KeepsTheStoredTimeAndTheIndexButNotTheBackoff()
    {
        // Arrange: a subscription with a backoff leaves a waiting item and the index behind
        using var metrics = new QueueMetricsCollector();
        var time = CreateTimeProvider();
        var databaseName = TestDatabases.NewName("QueueRetryBackoffTest");
        await using (var before = CreateContext(time,
                                                AlwaysFail,
                                                queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)),
                                                databaseName))
        {
            await before.Queue.StartSubscriptionAsync();
            await before.PublishTestedItemAsync();
            await before.WaitForTestedItemAsync(d => d.Contains("NextAttemptUtc"));
            await before.Queue.StopSubscriptionAsync();
        }

        // Act
        await using var context = CreateContext(time, AlwaysFail, databaseName: databaseName);
        await context.Queue.StartSubscriptionAsync();
        time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var beforeDueTime = await context.ReadTestedItemAsync();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var failedAgain = await context.WaitForTestedItemAsync(d => d.Contains("DeferredUtc"));

        time.Advance(LeaseTime);
        await context.ProcessAnotherItemAsync();
        var beforeExpiry = await context.ReadTestedItemAsync();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        await context.WaitForTestedItemAsync(d => d["AttemptCount"] == 3);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        beforeDueTime["AttemptCount"].AsInt64.Should().Be(1);
        failedAgain["AttemptCount"].AsInt64.Should().Be(2);
        failedAgain["IsLocked"].AsBoolean.Should().BeTrue();
        failedAgain.Contains("NextAttemptUtc").Should().BeFalse();
        beforeExpiry["AttemptCount"].AsInt64.Should().Be(2);
        (await context.ReadIndexesAsync()).Should().ContainKey(NextAttemptIndexName);
        CountRecoveredLocks(metrics).Should().Be(0);
    }

    [Test]
    public async Task StartSubscription_WithBackoff_AddsTheNextAttemptIndexAndKeepsTheProcessingIndex()
    {
        // Arrange
        await using var context = CreateContext(TimeProvider.System, AlwaysSucceed, queue => queue.WithRetryBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));

        // Act
        await context.Queue.StartSubscriptionAsync();
        await context.Queue.StopSubscriptionAsync();
        var indexes = await context.ReadIndexesAsync();

        // Assert
        indexes.Keys.Should().BeEquivalentTo("_id_", "IX_Queue_Processing", "IX_Queue_ClosedUtc_TTL", NextAttemptIndexName);
        indexes[NextAttemptIndexName].Should().Equal(new BsonDocument
        {
            { "IsClosed", 1 },
            { "IsLocked", 1 },
            { "NextAttemptUtc", 1 },
            { "_id", 1 }
        });
        indexes["IX_Queue_Processing"].Should().Equal(new BsonDocument
        {
            { "IsClosed", 1 },
            { "IsLocked", 1 },
            { "LockedUtc", 1 },
            { "IsTerminal", 1 },
            { "_id", 1 }
        });
    }

    [Test]
    public async Task WithoutBackoff_FailedItem_KeepsTheIndexesTheDocumentAndTheLeaseTiming()
    {
        // Arrange
        var time = CreateTimeProvider();
        await using var context = CreateContext(time, FailOnce);
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.PublishTestedItemAsync();
        var failed = await context.WaitForTestedItemAsync(d => d.Contains("DeferredUtc"));
        time.Advance(LeaseTime);
        await context.ProcessAnotherItemAsync();
        var beforeExpiry = await context.ReadTestedItemAsync();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await context.ProcessAnotherItemAsync();
        var completed = await context.WaitForTestedItemAsync(d => d["IsClosed"].AsBoolean);

        // Assert
        failed.Names.Should().BeEquivalentTo("_id", "AttemptCount", "CreatedUtc", "DeferredUtc", "Error", "IsClosed", "IsLocked", "IsTerminal", "LockedUtc",
                                             "Payload", "PayloadType");
        beforeExpiry.Should().BeEquivalentTo(failed);
        completed.Names.Should().BeEquivalentTo("_id", "AttemptCount", "ClosedUtc", "CreatedUtc", "Error", "IsClosed", "IsLocked", "IsTerminal", "Payload",
                                                "PayloadType");
        (await context.ReadIndexesAsync()).Keys.Should().BeEquivalentTo("_id_", "IX_Queue_Processing", "IX_Queue_ClosedUtc_TTL");
    }

    [TestCase(1_000)]
    [TestCase(10_000)]
    public async Task Backoff_BacklogOfWaitingItems_IdlePollsReadAFixedNumberOfKeysAndDocuments(Int32 waitingCount)
    {
        // Arrange: the limit leaves room for the index ranges of the filter. It is the same for both sizes and far below the
        // smaller one.
        const Int64 maxExamined = 10;
        const Int32 availableCount = 50;
        const Int32 idlePolls = 3;
        var now = DateTime.UtcNow;
        await using var context = CreateContext(TimeProvider.System,
                                                (payload, _, _) => payload.Value == "fail" ? throw new InvalidOperationException("failure") : Task.CompletedTask,
                                                queue => queue.WithRetryBackoff(LeaseTime, LeaseTime));
        await context.InsertAsync(Enumerable.Range(0, waitingCount).Select(_ => CreateDocument("waiting", now, d =>
        {
            d["AttemptCount"] = 1L;
            d["NextAttemptUtc"] = now + LeaseTime;
        })));
        await context.InsertAsync(Enumerable.Range(0, availableCount).Select(i => CreateDocument(i % 2 == 0 ? "fail" : "succeed", now)));
        await context.StartProfilingAsync();

        // Act: process the available items one by one, until only waiting ones are left and the subscription is idle
        await context.Queue.StartSubscriptionAsync();
        var operations = await context.WaitForOperationsAsync(all => SelectionsIn(all) >= availableCount && AfterLastSelection(all).Count > idlePolls);
        await context.Queue.StopSubscriptionAsync();

        // Assert: a selection returns one item, so there is none beyond the available items
        SelectionsIn(operations).Should().Be(availableCount, "a poll that finds nothing available must not run the sorted selection");
        (await context.CountAsync(Builders<BsonDocument>.Filter.Gt("NextAttemptUtc", now))).Should().Be(waitingCount + (availableCount / 2));

        // The check for remaining items after the last batch comes first, then the availability checks of the idle polls
        var checks = AfterLastSelection(operations);
        checks.Should().OnlyContain(check => check["keysExamined"].ToInt64() <= maxExamined && check["docsExamined"].ToInt64() <= maxExamined);
        checks.Zip(checks.Skip(1), (first, second) => second["ts"].ToUniversalTime() - first["ts"].ToUniversalTime())
              .Should().OnlyContain(pause => pause > TimeSpan.FromMilliseconds(500), "waiting items must not make the subscription poll without a pause");
        return;

        static Boolean IsSelection(BsonDocument operation) => operation["command"].AsBsonDocument.Contains("sort");

        static Int32 SelectionsIn(IReadOnlyList<BsonDocument> operations) => operations.Count(IsSelection);

        static IReadOnlyList<BsonDocument> AfterLastSelection(IReadOnlyList<BsonDocument> operations)
            => operations.Reverse()
                         .TakeWhile(operation => !IsSelection(operation))
                         .Where(operation => operation["command"].AsBsonDocument.Contains("aggregate"))
                         .Reverse()
                         .ToList();
    }

    private static Task AlwaysFail(BackoffPayload payload, Int64 attempt, CancellationToken cancellationToken)
        => throw new InvalidOperationException($"failure {attempt}");

    private static Task AlwaysSucceed(BackoffPayload payload, Int64 attempt, CancellationToken cancellationToken) => Task.CompletedTask;

    private static Double CountRecoveredLocks(QueueMetricsCollector metrics)
        => metrics.Measurements
                  .Where(x => x.InstrumentName == MongoQueueMetrics.Instruments.LockRecovered &&
                              x.Tags[MongoQueueMetrics.Tags.QueueCollection] == CollectionName)
                  .Sum(x => x.Value);

    private static BsonDocument CreateDocument(String value, DateTime createdUtc, Action<BsonDocument>? configure = null)
    {
        var document = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "AttemptCount", 0L },
            { "CreatedUtc", createdUtc },
            { "IsClosed", false },
            { "IsLocked", false },
            { "IsTerminal", false },
            { "Payload", new BsonDocument("Value", value) },
            { "PayloadType", typeof(BackoffPayload).FullName }
        };
        configure?.Invoke(document);
        return document;
    }

    /// <summary>
    /// Creates a fake clock at a full millisecond plus <paramref name="offset"/>. It starts at the current time, because the
    /// server's clock decides when the TTL index removes a closed item.
    /// </summary>
    private static FakeTimeProvider CreateTimeProvider(TimeSpan offset = default)
        => new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + offset);

    private static Task FailOnce(BackoffPayload payload, Int64 attempt, CancellationToken cancellationToken)
        => attempt == 1 ? throw new InvalidOperationException("failure 1") : Task.CompletedTask;

    /// <summary>
    /// Creates a queue whose items, except for those of <see cref="QueueContext.ProcessAnotherItemAsync"/>, are handled by
    /// <paramref name="handle"/>, which receives the attempt number.
    /// </summary>
    private QueueContext CreateContext(TimeProvider timeProvider,
                                       Func<BackoffPayload, Int64, CancellationToken, Task> handle,
                                       Action<MongoQueueBuilder<BackoffPayload>>? configureQueue = null,
                                       String? databaseName = null)
    {
        var services = new ServiceCollection();
        services.AddNUnitTestLogging();
        services.AddSingleton(timeProvider);
        services.AddMongo(MongoUrl.Create(_container.GetConnectionString()), databaseName ?? TestDatabases.NewName("QueueRetryBackoffTest"))
                .WithQueue<BackoffPayload>(queue =>
                {
                    queue.WithPayloadHandler(_ => new DelegatingPayloadHandler(handle))
                         .WithCollectionName(CollectionName)
                         .WithLockLeaseTime(LeaseTime)
                         .WithoutAutoStartSubscription();
                    configureQueue?.Invoke(queue);
                });
        return new QueueContext(services.BuildServiceProvider());
    }

    public sealed class BackoffPayload
    {
        public String Value { get; set; } = String.Empty;
    }

    private sealed class DelegatingPayloadHandler : IMongoQueueContextPayloadHandler<BackoffPayload>
    {
        private readonly Func<BackoffPayload, Int64, CancellationToken, Task> _handle;

        public DelegatingPayloadHandler(Func<BackoffPayload, Int64, CancellationToken, Task> handle) => _handle = handle;

        public Task HandlePayloadAsync(BackoffPayload payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
            => payload.Value.StartsWith("other", StringComparison.Ordinal) ? Task.CompletedTask : _handle.Invoke(payload, context.AttemptNumber, cancellationToken);
    }

    private sealed class QueueContext : IAsyncDisposable
    {
        private readonly IMongoDatabase _database;
        private readonly ServiceProvider _serviceProvider;
        private Int32 _otherItems;

        public QueueContext(ServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            _database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
            Queue = serviceProvider.GetRequiredService<IMongoQueue<BackoffPayload>>();
        }

        public IMongoQueue<BackoffPayload> Queue { get; }

        private IMongoCollection<BsonDocument> Documents => _database.GetCollection<BsonDocument>(CollectionName);

        public Task<Int64> CountAsync(FilterDefinition<BsonDocument> filter) => Documents.CountDocumentsAsync(filter);

        public Task InsertAsync(IEnumerable<BsonDocument> documents) => Documents.InsertManyAsync(documents);

        public Task InsertTestedItemAsync(DateTime createdUtc, Action<BsonDocument> configure)
            => Documents.InsertOneAsync(CreateDocument(TestedValue, createdUtc, configure));

        /// <summary>
        /// Publishes another item and waits until it is completed, so the subscription has run a complete poll.
        /// </summary>
        public async Task ProcessAnotherItemAsync()
        {
            var value = $"other {++_otherItems} {Guid.NewGuid():N}";
            await Queue.PublishAsync(new BackoffPayload
            {
                Value = value
            });
            await WaitForItemAsync(value, d => d["IsClosed"].AsBoolean);
        }

        public Task PublishTestedItemAsync()
            => Queue.PublishAsync(new BackoffPayload
            {
                Value = TestedValue
            });

        /// <summary>
        /// Returns the key specifications of all indexes by their name.
        /// </summary>
        public async Task<Dictionary<String, BsonDocument>> ReadIndexesAsync()
            => (await (await Documents.Indexes.ListAsync()).ToListAsync()).ToDictionary(index => index["name"].AsString, index => index["key"].AsBsonDocument);

        public Task<BsonDocument> ReadTestedItemAsync() => Documents.Find(CreateValueFilter(TestedValue)).SingleAsync();

        public Task SetValidatorAsync(BsonDocument validator)
            => _database.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "collMod", CollectionName },
                { "validator", validator }
            });

        /// <summary>
        /// Records every operation on this test's database in a profile collection that is large enough to keep all of them.
        /// </summary>
        public async Task StartProfilingAsync()
        {
            await _database.CreateCollectionAsync("system.profile", new CreateCollectionOptions
            {
                Capped = true,
                MaxSize = 64 * 1024 * 1024
            });
            await _database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
        }

        public Task UpdateTestedItemAsync(UpdateDefinition<BsonDocument> update) => Documents.UpdateOneAsync(CreateValueFilter(TestedValue), update);

        /// <summary>
        /// Waits until the profiled operations on the queue's collection satisfy the predicate and returns them in the order in
        /// which they were completed.
        /// </summary>
        public Task<IReadOnlyList<BsonDocument>> WaitForOperationsAsync(Func<IReadOnlyList<BsonDocument>, Boolean> predicate)
            => PollAsync(async cancellationToken =>
            {
                IReadOnlyList<BsonDocument> operations = await _database.GetCollection<BsonDocument>("system.profile")
                                                                        .Find(
                                                                            Builders<BsonDocument>.Filter.Eq("ns", $"{_database.DatabaseNamespace.DatabaseName}.{CollectionName}"))
                                                                        .Sort(new BsonDocument("$natural", 1))
                                                                        .ToListAsync(cancellationToken);
                return predicate.Invoke(operations) ? operations : null;
            });

        public Task<BsonDocument> WaitForTestedItemAsync(Func<BsonDocument, Boolean> predicate) => WaitForItemAsync(TestedValue, predicate);

        private static FilterDefinition<BsonDocument> CreateValueFilter(String value) => Builders<BsonDocument>.Filter.Eq("Payload.Value", value);

        private static async Task<T> PollAsync<T>(Func<CancellationToken, Task<T?>> readAsync) where T : class
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (true)
            {
                if (await readAsync.Invoke(timeout.Token) is { } result)
                {
                    return result;
                }

                await Task.Delay(50, timeout.Token);
            }
        }

        private Task<BsonDocument> WaitForItemAsync(String value, Func<BsonDocument, Boolean> predicate)
            => PollAsync(async cancellationToken =>
            {
                var document = await Documents.Find(CreateValueFilter(value)).SingleOrDefaultAsync(cancellationToken);
                return document is not null && predicate.Invoke(document) ? document : null;
            });

        public ValueTask DisposeAsync() => _serviceProvider.DisposeAsync();
    }
}
