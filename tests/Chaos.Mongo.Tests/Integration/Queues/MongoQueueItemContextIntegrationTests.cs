// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Integration.Queues;

using Chaos.Mongo.Queues;
using Chaos.Mongo.TestSupport;
using Chaos.Testing.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using System.Threading.Channels;
using Testcontainers.MongoDb;

[Category("Integration")]
public class MongoQueueItemContextIntegrationTests
{
    private const String CollectionName = "context-queue";
    private static readonly TimeSpan LeaseTime = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
        => _container = await MongoDbTestContainer.StartContainerAsync();

    [Test]
    public async Task ContextHandler_AttemptFailsThenRetries_KeepsItemIdAndIncreasesAttemptNumber()
    {
        // Arrange
        var handler = new RecordingHandler(context => context.AttemptNumber == 1
                                               ? Task.FromException(new InvalidOperationException("first attempt failed"))
                                               : Task.CompletedTask);
        await using var serviceProvider = CreateServiceProvider(_ => handler, maxRetries: 1);
        var queue = serviceProvider.GetRequiredService<IMongoQueue<PaymentReceived>>();
        await queue.PublishAsync(new PaymentReceived());
        var item = await GetItemAsync(serviceProvider);

        // Act
        await queue.StartSubscriptionAsync();
        var first = await handler.NextAsync();
        var second = await handler.NextAsync();
        await queue.StopSubscriptionAsync();

        // Assert
        first.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 1, isLastAttempt: false));
        second.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 2, isLastAttempt: true));
    }

    [Test]
    public async Task ContextHandler_LeaseExpiresDuringAttempt_KeepsItemIdAndIncreasesAttemptNumber()
    {
        // Arrange: the first handler outlives its lease without failing, so a second instance reclaims the item.
        var databaseName = TestDatabases.NewName("QueueItemContextTest");
        var hangingHandler = new RecordingHandler((_, cancellationToken) => Task.Delay(System.Threading.Timeout.Infinite, cancellationToken));
        var reclaimingHandler = new RecordingHandler(_ => Task.CompletedTask);
        await using var firstProvider = CreateServiceProvider(_ => hangingHandler, maxRetries: 1, databaseName);
        await using var secondProvider = CreateServiceProvider(_ => reclaimingHandler, maxRetries: 1, databaseName);
        var firstQueue = firstProvider.GetRequiredService<IMongoQueue<PaymentReceived>>();
        var secondQueue = secondProvider.GetRequiredService<IMongoQueue<PaymentReceived>>();
        await firstQueue.PublishAsync(new PaymentReceived());
        var item = await GetItemAsync(firstProvider);

        // Act
        await firstQueue.StartSubscriptionAsync();
        var first = await hangingHandler.NextAsync();
        await secondQueue.StartSubscriptionAsync();
        var second = await reclaimingHandler.NextAsync();
        await secondQueue.StopSubscriptionAsync();
        await firstQueue.StopSubscriptionAsync();

        // Assert
        first.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 1, isLastAttempt: false));
        second.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 2, isLastAttempt: true));
    }

    [Test]
    public async Task ContextHandler_DeadLetteredItemIsRequeued_KeepsItemIdAndRestartsAttemptNumber()
    {
        // Arrange
        var handler = new RecordingHandler(_ => Task.FromException(new InvalidOperationException("always fails")));
        await using var serviceProvider = CreateServiceProvider(_ => handler, maxRetries: 0);
        var queue = serviceProvider.GetRequiredService<IMongoQueue<PaymentReceived>>();
        var deadLetters = serviceProvider.GetRequiredService<IMongoQueueDeadLetters<PaymentReceived>>();
        await queue.PublishAsync(new PaymentReceived());
        var item = await GetItemAsync(serviceProvider);

        // Act
        await queue.StartSubscriptionAsync();
        var beforeRequeue = await handler.NextAsync();
        await WaitUntilAsync(async () => await deadLetters.CountAsync() == 1);
        var requeued = await deadLetters.RequeueAsync(item.Id);
        var afterRequeue = await handler.NextAsync();
        await queue.StopSubscriptionAsync();

        // Assert
        requeued.Should().BeTrue();
        beforeRequeue.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 1, isLastAttempt: true));
        afterRequeue.Should().BeEquivalentTo(CreateContext(item, attemptNumber: 1, isLastAttempt: true));
    }

    [Test]
    public async Task IdempotentHandler_AttemptFailsAfterCommit_AppliesChangeOnce()
    {
        // Arrange
        var attempts = new RecordingHandler(context => context.AttemptNumber == 1
                                                ? Task.FromException(new InvalidOperationException("failed after the commit"))
                                                : Task.CompletedTask);
        await using var serviceProvider = CreateServiceProvider(
            sp => new FailAfterHandler(new PaymentReceivedHandler(sp.GetRequiredService<IMongoHelper>()), attempts),
            maxRetries: 1);
        var mongo = serviceProvider.GetRequiredService<IMongoHelper>();
        var queue = serviceProvider.GetRequiredService<IMongoQueue<PaymentReceived>>();
        await queue.PublishAsync(new PaymentReceived
        {
            Amount = 42
        });
        var item = await GetItemAsync(serviceProvider);

        // Act
        await queue.StartSubscriptionAsync();
        _ = await attempts.NextAsync();
        var entriesAfterFirstAttempt = await CountLedgerEntriesAsync(mongo);
        var second = await attempts.NextAsync();
        await queue.StopSubscriptionAsync();

        // Assert
        entriesAfterFirstAttempt.Should().Be(1, "the first attempt must have committed before it failed");
        second.AttemptNumber.Should().Be(2);
        (await CountLedgerEntriesAsync(mongo)).Should().Be(1);
        (await GetProcessedItemIdsAsync(mongo)).Should().Equal(item.Id);
    }

    [Test]
    public async Task IdempotentHandler_OverlappingAttemptsBothFindNoRecord_AppliesChangeOnce()
    {
        // Arrange: both transactions look up the record before either writes one. A transaction that the driver runs
        // again after a write conflict must not wait for the other one, so the gate stays open once both have arrived.
        await using var serviceProvider = CreateServiceProvider(_ => new RecordingHandler(_ => Task.CompletedTask), maxRetries: 1);
        var mongo = serviceProvider.GetRequiredService<IMongoHelper>();
        // A transaction cannot rely on creating its collections while another one does the same.
        await mongo.Database.CreateCollectionAsync(mongo.GetCollection<LedgerEntry>().CollectionNamespace.CollectionName);
        await mongo.Database.CreateCollectionAsync(mongo.GetCollection<ProcessedQueueItem>().CollectionNamespace.CollectionName);
        var bothFoundNoRecord = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        var itemId = ObjectId.GenerateNewId();
        var payload = new PaymentReceived
        {
            Amount = 42
        };

        // Act
        await Task.WhenAll(HandleAsync(attemptNumber: 1), HandleAsync(attemptNumber: 2));

        // Assert
        arrivals.Should().BeGreaterThanOrEqualTo(2);
        (await CountLedgerEntriesAsync(mongo)).Should().Be(1);
        (await GetProcessedItemIdsAsync(mongo)).Should().Equal(itemId);
        return;

        Task HandleAsync(Int64 attemptNumber)
            => new PaymentReceivedHandler(mongo, NoRecordFoundAsync).HandlePayloadAsync(payload, new MongoQueueItemContext
            {
                AttemptNumber = attemptNumber,
                CreatedUtc = DateTime.UtcNow,
                IsLastAttempt = attemptNumber == 2,
                ItemId = itemId
            });

        Task NoRecordFoundAsync()
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                bothFoundNoRecord.SetResult();
            }

            return bothFoundNoRecord.Task.WaitAsync(Timeout);
        }
    }

    private static Task<Int64> CountLedgerEntriesAsync(IMongoHelper mongo)
        => mongo.GetCollection<LedgerEntry>().CountDocumentsAsync(FilterDefinition<LedgerEntry>.Empty);

    private static MongoQueueItemContext CreateContext(MongoQueueItem item, Int64 attemptNumber, Boolean isLastAttempt)
        => new()
        {
            AttemptNumber = attemptNumber,
            CreatedUtc = item.CreatedUtc,
            IsLastAttempt = isLastAttempt,
            ItemId = item.Id
        };

    private static async Task<MongoQueueItem> GetItemAsync(IServiceProvider serviceProvider)
        => await serviceProvider.GetRequiredService<IMongoHelper>().Database
                                .GetCollection<MongoQueueItem<PaymentReceived>>(CollectionName)
                                .Find(FilterDefinition<MongoQueueItem<PaymentReceived>>.Empty)
                                .SingleAsync();

    private static async Task<List<ObjectId>> GetProcessedItemIdsAsync(IMongoHelper mongo)
        => (await mongo.GetCollection<ProcessedQueueItem>().Find(FilterDefinition<ProcessedQueueItem>.Empty).ToListAsync())
           .Select(x => x.Id).ToList();

    private static async Task WaitUntilAsync(Func<Task<Boolean>> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!await condition.Invoke())
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private ServiceProvider CreateServiceProvider(Func<IServiceProvider, IMongoQueuePayloadHandler<PaymentReceived>> createHandler,
                                                  Int32 maxRetries,
                                                  String? databaseName = null)
    {
        var services = new ServiceCollection();
        services.AddNUnitTestLogging();
        services.AddMongo(MongoUrl.Create(_container.GetConnectionString()), databaseName ?? TestDatabases.NewName("QueueItemContextTest"))
                .WithQueue<PaymentReceived>(queue =>
                {
                    queue.WithPayloadHandler(createHandler)
                         .WithCollectionName(CollectionName)
                         .WithLockLeaseTime(LeaseTime)
                         .WithoutAutoStartSubscription();
                    _ = maxRetries == 0 ? queue.WithNoRetry() : queue.WithMaxRetries(maxRetries);
                });
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Runs one handler to completion before the other, so the second can fail an attempt whose changes are committed.
    /// It wraps handlers the way the documentation asks for: it implements the interface with the context and passes the
    /// context on.
    /// </summary>
    private sealed class FailAfterHandler : IMongoQueueContextPayloadHandler<PaymentReceived>
    {
        private readonly IMongoQueueContextPayloadHandler<PaymentReceived> _after;
        private readonly IMongoQueueContextPayloadHandler<PaymentReceived> _handler;

        public FailAfterHandler(IMongoQueueContextPayloadHandler<PaymentReceived> handler, IMongoQueueContextPayloadHandler<PaymentReceived> after)
        {
            _handler = handler;
            _after = after;
        }

        public async Task HandlePayloadAsync(PaymentReceived payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            await _handler.HandlePayloadAsync(payload, context, cancellationToken);
            await _after.HandlePayloadAsync(payload, context, cancellationToken);
        }
    }

    public sealed class LedgerEntry
    {
        public Int32 Amount { get; init; }

        public ObjectId Id { get; init; }
    }

    public sealed class PaymentReceived
    {
        public Int32 Amount { get; init; }
    }

    /// <summary>
    /// The idempotency example from <c>docs/queues.md</c>. The ledger entries get their own identifiers and never conflict
    /// with each other, so only the unique identifier of the record keeps a change from being applied twice.
    /// </summary>
    private sealed class PaymentReceivedHandler : IMongoQueueContextPayloadHandler<PaymentReceived>
    {
        private readonly IMongoHelper _mongo;
        private readonly Func<Task>? _noRecordFound;

        public PaymentReceivedHandler(IMongoHelper mongo, Func<Task>? noRecordFound = null)
        {
            _mongo = mongo;
            _noRecordFound = noRecordFound;
        }

        public Task HandlePayloadAsync(PaymentReceived payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
            => _mongo.ExecuteInTransactionAsync(async (helper, session, token) =>
            {
                var processedItems = helper.GetCollection<ProcessedQueueItem>();
                if (await processedItems.Find(session, item => item.Id == context.ItemId).AnyAsync(token))
                {
                    return;
                }

                if (_noRecordFound is not null)
                {
                    await _noRecordFound.Invoke();
                }

                await processedItems.InsertOneAsync(session, new ProcessedQueueItem
                {
                    Id = context.ItemId,
                    ProcessedUtc = DateTime.UtcNow
                }, cancellationToken: token);
                await helper.GetCollection<LedgerEntry>().InsertOneAsync(session, new LedgerEntry
                {
                    Id = ObjectId.GenerateNewId(),
                    Amount = payload.Amount
                }, cancellationToken: token);
            }, cancellationToken: cancellationToken);
    }

    public sealed class ProcessedQueueItem
    {
        public ObjectId Id { get; init; }

        public DateTime ProcessedUtc { get; init; }
    }

    /// <summary>
    /// Hands every context it receives to the test and then behaves as configured.
    /// </summary>
    private sealed class RecordingHandler : IMongoQueueContextPayloadHandler<PaymentReceived>
    {
        private readonly Channel<MongoQueueItemContext> _contexts = Channel.CreateUnbounded<MongoQueueItemContext>();
        private readonly Func<MongoQueueItemContext, CancellationToken, Task> _handle;

        public RecordingHandler(Func<MongoQueueItemContext, Task> handle)
            : this((context, _) => handle.Invoke(context)) { }

        public RecordingHandler(Func<MongoQueueItemContext, CancellationToken, Task> handle) => _handle = handle;

        public Task<MongoQueueItemContext> NextAsync() => _contexts.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        public Task HandlePayloadAsync(PaymentReceived payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            _contexts.Writer.TryWrite(context);
            return _handle.Invoke(context, cancellationToken);
        }
    }
}
