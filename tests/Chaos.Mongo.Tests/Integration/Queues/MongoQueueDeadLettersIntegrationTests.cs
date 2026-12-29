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
using Testcontainers.MongoDb;

[Category("Integration")]
public class MongoQueueDeadLettersIntegrationTests
{
    private const String CollectionName = "dead-letter-queue";
    private static readonly DateTime CreatedUtc = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan LeaseTime = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
        => _container = await MongoDbTestContainer.StartContainerAsync();

    [Test]
    public async Task CountAsync_MixedItems_CountsOnlyDeadLetteredItems()
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertAsync([CreateTerminalDocument(), CreateTerminalDocument(), .. NotDeadLetteredDocuments()]);

        // Act
        var count = await context.DeadLetters.CountAsync();

        // Assert
        count.Should().Be(2);
    }

    [Test]
    public async Task DeleteAllAsync_MixedItems_DeletesOnlyDeadLetteredItems()
    {
        // Arrange
        var others = NotDeadLetteredDocuments();
        await using var context = CreateContext();
        await context.InsertAsync([CreateTerminalDocument(), CreateTerminalDocument(), .. others]);

        // Act
        var deleted = await context.DeadLetters.DeleteAllAsync();
        var deletedAgain = await context.DeadLetters.DeleteAllAsync();

        // Assert
        deleted.Should().Be(2);
        deletedAgain.Should().Be(0);
        (await context.ReadAllAsync()).Should().BeEquivalentTo(others);
    }

    [Test]
    public async Task DeleteAsync_DeadLetteredItem_DeletesOnlyThatItem()
    {
        // Arrange
        var item = CreateTerminalDocument();
        var other = CreateTerminalDocument();
        await using var context = CreateContext();
        await context.InsertAsync([item, other]);

        // Act
        var deleted = await context.DeadLetters.DeleteAsync(item["_id"].AsObjectId);
        var deletedAgain = await context.DeadLetters.DeleteAsync(item["_id"].AsObjectId);

        // Assert
        deleted.Should().BeTrue();
        deletedAgain.Should().BeFalse();
        (await context.ReadAllAsync()).Should().Equal(other);
    }

    [TestCaseSource(nameof(ItemsThatAreNotDeadLettered))]
    public async Task DeleteAsync_ItemThatIsNotDeadLettered_ReturnsFalseAndChangesNothing(BsonDocument item)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertAsync([item]);

        // Act
        var deleted = await context.DeadLetters.DeleteAsync(item["_id"].AsObjectId);

        // Assert
        deleted.Should().BeFalse();
        (await context.ReadAllAsync()).Should().Equal(item);
    }

    [Test]
    public async Task GetAsync_DeadLetteredItem_ReturnsItWithItsPayload()
    {
        // Arrange
        var document = CreateTerminalDocument();
        await using var context = CreateContext();
        await context.InsertAsync([document]);

        // Act
        var item = await context.DeadLetters.GetAsync(document["_id"].AsObjectId);

        // Assert
        item.Should().NotBeNull();
        item.Payload.Value.Should().Be(1);
        item.Error.Should().Be("handler failed");
        item.IsTerminal.Should().BeTrue();
    }

    [TestCaseSource(nameof(ItemsThatAreNotDeadLettered))]
    public async Task GetAsync_ItemThatIsNotDeadLettered_ReturnsNull(BsonDocument document)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertAsync([document]);

        // Act
        var item = await context.DeadLetters.GetAsync(document["_id"].AsObjectId);
        var missing = await context.DeadLetters.GetAsync(ObjectId.GenerateNewId());

        // Assert
        item.Should().BeNull();
        missing.Should().BeNull();
    }

    [Test]
    public async Task ListAsync_ItemWithoutStoredError_ReturnsItWithoutError()
    {
        // Arrange: the shape a terminal item has when version 1.0 wrote it
        var document = CreateTerminalDocument(d => d.Remove("Error"));
        await using var context = CreateContext();
        await context.InsertAsync([document]);

        // Act
        var items = await context.DeadLetters.ListAsync();

        // Assert
        items.Should().ContainSingle().Which.Error.Should().BeNull();
    }

    [Test]
    public async Task ListAsync_ManyItems_ReadsOnlyOnePageWithoutPayloadsFromTheProcessingIndex()
    {
        // Arrange: dead-lettered items are a minority, but many more than a page holds
        const Int32 pageSize = 10;
        var explainer = new FindCommandExplainer();
        await using var context = CreateContext(configureClient: explainer.Attach);
        await context.InsertAsync(Enumerable.Range(0, 300).SelectMany(_ => (BsonDocument[])
        [
            CreateTerminalDocument(), .. NotDeadLetteredDocuments(), .. NotDeadLetteredDocuments(), .. NotDeadLetteredDocuments()
        ]));
        await context.Queue.StartSubscriptionAsync();
        await context.Queue.StopSubscriptionAsync();

        // Act
        explainer.Clear();
        var firstPage = await context.DeadLetters.ListAsync(limit: pageSize);
        var firstPlan = await explainer.ExplainSingleAsync(context.Database);
        explainer.Clear();
        await context.DeadLetters.ListAsync(firstPage[^1].Id, pageSize);
        var nextPlan = await explainer.ExplainSingleAsync(context.Database);

        // Assert: MongoDB 7.0 merges two ordered scans of the index (SORT_MERGE), which is no in-memory sort
        foreach (var plan in (FindCommandPlan[])[firstPlan, nextPlan])
        {
            plan.Indexes.Should().NotBeEmpty().And.OnlyContain(name => name == "IX_Queue_Processing");
            plan.Stages.Should().NotContain("SORT");
            plan.KeysExamined.Should().BeLessThanOrEqualTo(pageSize + 5);
            plan.Projection.Should().Equal(new BsonDocument("Payload", 0));
        }
    }

    [Test]
    public async Task ListAsync_SeveralPages_ReturnsEveryDeadLetteredItemOnceInIdOrder()
    {
        // Arrange
        var terminal = Enumerable.Range(0, 5).Select(_ => CreateTerminalDocument()).ToList();
        await using var context = CreateContext();
        await context.InsertAsync([.. NotDeadLetteredDocuments(), .. terminal.AsEnumerable().Reverse(), .. NotDeadLetteredDocuments()]);

        // Act: requeueing a listed item between two pages must not make the next page skip an item
        var first = await context.DeadLetters.ListAsync(limit: 2);
        await context.DeadLetters.RequeueAsync(first[0].Id);
        var second = await context.DeadLetters.ListAsync(first[^1].Id, limit: 2);
        var third = await context.DeadLetters.ListAsync(second[^1].Id, limit: 2);

        // Assert
        first.Should().HaveCount(2);
        second.Should().HaveCount(2);
        third.Should().HaveCount(1);
        first.Concat(second).Concat(third).Select(x => x.Id).Should().Equal(terminal.Select(x => x["_id"].AsObjectId).Order());

        var item = first[0];
        item.AttemptCount.Should().Be(3);
        item.ClosedUtc.Should().Be(CreatedUtc.AddMinutes(5));
        item.CreatedUtc.Should().Be(CreatedUtc);
        item.Error.Should().Be("handler failed");
        item.IsClosed.Should().BeTrue();
        item.IsTerminal.Should().BeTrue();
        item.IsLocked.Should().BeFalse();
    }

    [Test]
    public async Task RequeueAllAsync_MixedItems_RequeuesOnlyDeadLetteredItems()
    {
        // Arrange
        var others = NotDeadLetteredDocuments();
        await using var context = CreateContext();
        await context.InsertAsync([CreateTerminalDocument(), CreateTerminalDocument(), .. others]);

        // Act
        var requeued = await context.DeadLetters.RequeueAllAsync();
        var requeuedAgain = await context.DeadLetters.RequeueAllAsync();

        // Assert
        requeued.Should().Be(2);
        requeuedAgain.Should().Be(0);
        (await context.DeadLetters.CountAsync()).Should().Be(0);
        (await context.ReadAllAsync()).Should().HaveCount(2 + others.Count).And.Contain(others);
    }

    [Test]
    public async Task RequeueAsync_ConcurrentCalls_RequeuesTheItemOnce()
    {
        // Arrange
        var document = CreateTerminalDocument();
        await using var context = CreateContext();
        await context.InsertAsync([document]);
        var deadLetters = context.DeadLetters;

        // Act
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => deadLetters.RequeueAsync(document["_id"].AsObjectId)));

        // Assert
        results.Should().ContainSingle(requeued => requeued);
    }

    [Test]
    public async Task RequeueAsync_DeadLetteredItem_ResetsItToAnItemThatWasNeverAttempted()
    {
        // Arrange: an instance running 1.0 keeps the time of the next attempt when it makes an item terminal
        var document = CreateTerminalDocument(d =>
        {
            d["DeferredUtc"] = CreatedUtc.AddMinutes(1);
            d["NextAttemptUtc"] = CreatedUtc.AddYears(100);
        });
        await using var context = CreateContext();
        await context.InsertAsync([document]);

        // Act
        var requeued = await context.DeadLetters.RequeueAsync(document["_id"].AsObjectId);

        // Assert
        requeued.Should().BeTrue();
        (await context.ReadAllAsync()).Should().ContainSingle()
                                      .Which.ToDictionary().Should().BeEquivalentTo(CreateDocument(d => d["_id"] = document["_id"]).ToDictionary());
    }

    [TestCaseSource(nameof(ItemsThatAreNotDeadLettered))]
    public async Task RequeueAsync_ItemThatIsNotDeadLettered_ReturnsFalseAndChangesNothing(BsonDocument item)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertAsync([item]);

        // Act
        var requeued = await context.DeadLetters.RequeueAsync(item["_id"].AsObjectId);
        var missingRequeued = await context.DeadLetters.RequeueAsync(ObjectId.GenerateNewId());

        // Assert
        requeued.Should().BeFalse();
        missingRequeued.Should().BeFalse();
        (await context.ReadAllAsync()).Should().Equal(item);
    }

    [Test]
    public async Task RequeueAsync_RunningSubscription_ProcessesTheItemWithItsFullRetryBudget()
    {
        // Arrange: with one retry, an item gets two attempts. Failures 1 and 2 dead-letter it. After the requeue, attempt 1
        // fails as well, so the item can only succeed if the requeue restored the whole budget.
        var handler = new FailingPayloadHandler(failures: 3);
        await using var context = CreateContext(handler);
        await context.Queue.StartSubscriptionAsync();
        await context.Queue.PublishAsync(new DeadLetterPayload
        {
            Value = 1
        });
        var deadLettered = await context.WaitForItemAsync(d => d["IsTerminal"].AsBoolean);

        // Act
        var requeued = await context.DeadLetters.RequeueAsync(deadLettered["_id"].AsObjectId);
        var completed = await context.WaitForItemAsync(d => d["IsClosed"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        deadLettered["AttemptCount"].AsInt64.Should().Be(2);
        deadLettered["Error"].AsString.Should().Be("failure 2");
        requeued.Should().BeTrue();
        completed["_id"].Should().Be(deadLettered["_id"]);
        completed["IsTerminal"].AsBoolean.Should().BeFalse();
        completed["AttemptCount"].AsInt64.Should().Be(2);
        completed["CreatedUtc"].Should().Be(deadLettered["CreatedUtc"]);
        completed["Error"].AsString.Should().Be("failure 3", "the message of the last failure stays on an item that succeeds after a retry");
        handler.Calls.Should().Be(4);
    }

    [Test]
    public async Task Subscription_HandledFailureWithRetriesLeft_StoresTheMessageForTheRetry()
    {
        // Arrange: a lease that does not expire during the test keeps the item in its retry state
        var handler = new FailingPayloadHandler(failures: 1);
        await using var context = CreateContext(handler, TimeSpan.FromMinutes(5));
        await context.Queue.StartSubscriptionAsync();

        // Act
        await context.Queue.PublishAsync(new DeadLetterPayload());
        var item = await context.WaitForItemAsync(d => d.Contains("DeferredUtc"));
        await context.Queue.StopSubscriptionAsync();

        // Assert
        item["Error"].AsString.Should().Be("failure 1");
        item["IsTerminal"].AsBoolean.Should().BeFalse();
    }

    [Test]
    public async Task Subscription_ItemIsTerminalizedByAnAcquisition_KeepsTheEarlierMessage()
    {
        // Arrange: the last granted attempt was abandoned, so the next acquisition finds the budget exhausted
        var document = CreateDocument(d =>
        {
            d["AttemptCount"] = 2L;
            d["Error"] = "failure 1";
            d["IsLocked"] = true;
            d["LockedUtc"] = CreatedUtc;
        });
        await using var context = CreateContext();
        await context.InsertAsync([document]);

        // Act
        await context.Queue.StartSubscriptionAsync();
        var item = await context.WaitForItemAsync(d => d["IsTerminal"].AsBoolean);
        await context.Queue.StopSubscriptionAsync();

        // Assert
        item["Error"].AsString.Should().Be("failure 1");
        (await context.DeadLetters.ListAsync()).Should().ContainSingle().Which.Error.Should().Be("failure 1");
    }

    [Test]
    public async Task UnacknowledgedWriteConcern_RequeueAndDelete_ThrowWithoutChangingAnything()
    {
        // Arrange
        var document = CreateTerminalDocument();
        await using var context = CreateContext();
        await context.InsertAsync([document]);
        await using var unacknowledged = CreateContext(configureClient: settings => settings.WriteConcern = WriteConcern.Unacknowledged,
                                                       databaseName: context.Database.DatabaseNamespace.DatabaseName);
        var deadLetters = unacknowledged.DeadLetters;
        var id = document["_id"].AsObjectId;

        // Act
        Func<Task>[] writes =
        [
            () => deadLetters.RequeueAsync(id),
            () => deadLetters.RequeueAllAsync(),
            () => deadLetters.DeleteAsync(id),
            () => deadLetters.DeleteAllAsync()
        ];

        // Assert
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{CollectionName}'*unacknowledged write concern*");
        }

        (await context.ReadAllAsync()).Should().Equal(document);
    }

    [Test]
    public async Task UnreadablePayload_DeadLetteredItem_CanBeListedRequeuedAndDeleted()
    {
        // Arrange
        var toRequeue = CreateTerminalDocument(MakePayloadUnreadable);
        var toDelete = CreateTerminalDocument(MakePayloadUnreadable);
        await using var context = CreateContext();
        await context.InsertAsync([toRequeue, toDelete]);
        var deadLetters = context.DeadLetters;

        // Act
        var listed = await deadLetters.ListAsync();
        var get = () => deadLetters.GetAsync(toRequeue["_id"].AsObjectId);
        await get.Should().ThrowAsync<FormatException>();
        var requeued = await deadLetters.RequeueAsync(toRequeue["_id"].AsObjectId);
        var deleted = await deadLetters.DeleteAsync(toDelete["_id"].AsObjectId);

        // Assert
        listed.Select(x => x.Id).Should().Equal(toRequeue["_id"].AsObjectId, toDelete["_id"].AsObjectId);
        requeued.Should().BeTrue();
        deleted.Should().BeTrue();
        var remaining = (await context.ReadAllAsync()).Should().ContainSingle().Subject;
        remaining["_id"].Should().Be(toRequeue["_id"]);
        remaining["Payload"].Should().Be(toRequeue["Payload"]);
        return;

        static void MakePayloadUnreadable(BsonDocument document)
            => document["Payload"] = new BsonDocument("Value", new BsonDocument("Nested", 1));
    }

    /// <summary>
    /// Documents that the service must not touch: every state of an item that is not dead-lettered.
    /// </summary>
    public static IEnumerable<TestCaseData> ItemsThatAreNotDeadLettered()
    {
        yield return new TestCaseData(CreateDocument()).SetArgDisplayNames("waiting");
        yield return new TestCaseData(CreateDocument(d =>
        {
            d["AttemptCount"] = 1L;
            d["IsLocked"] = true;
            d["LockedUtc"] = CreatedUtc;
        })).SetArgDisplayNames("being processed");
        yield return new TestCaseData(CreateDocument(d =>
        {
            d["AttemptCount"] = 1L;
            d["IsClosed"] = true;
            d["ClosedUtc"] = CreatedUtc;
        })).SetArgDisplayNames("succeeded");
    }

    /// <summary>
    /// Creates the document of an item that was published and never attempted.
    /// </summary>
    private static BsonDocument CreateDocument(Action<BsonDocument>? configure = null)
    {
        var document = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "AttemptCount", 0L },
            { "CreatedUtc", CreatedUtc },
            { "IsClosed", false },
            { "IsLocked", false },
            { "IsTerminal", false },
            { "Payload", new BsonDocument("Value", 1) },
            { "PayloadType", typeof(DeadLetterPayload).FullName }
        };
        configure?.Invoke(document);
        return document;
    }

    private static BsonDocument CreateTerminalDocument(Action<BsonDocument>? configure = null)
        => CreateDocument(d =>
        {
            d["AttemptCount"] = 3L;
            d["ClosedUtc"] = CreatedUtc.AddMinutes(5);
            d["Error"] = "handler failed";
            d["IsClosed"] = true;
            d["IsTerminal"] = true;
            configure?.Invoke(d);
        });

    private static List<BsonDocument> NotDeadLetteredDocuments()
        => ItemsThatAreNotDeadLettered().Select(x => (BsonDocument)x.Arguments[0]!).ToList();

    private QueueContext CreateContext(FailingPayloadHandler? handler = null,
                                       TimeSpan? leaseTime = null,
                                       Action<MongoClientSettings>? configureClient = null,
                                       String? databaseName = null)
    {
        var services = new ServiceCollection();
        services.AddNUnitTestLogging();
        services.AddMongo(MongoUrl.Create(_container.GetConnectionString()),
                          databaseName ?? TestDatabases.NewName("QueueDeadLettersTest"),
                          options => options.ConfigureClientSettings = configureClient)
                .WithQueue<DeadLetterPayload>(queue => queue
                                                       .WithPayloadHandler(_ => handler ?? new FailingPayloadHandler(failures: 0))
                                                       .WithCollectionName(CollectionName)
                                                       .WithLockLeaseTime(leaseTime ?? LeaseTime)
                                                       .WithMaxRetries(1)
                                                       .WithoutAutoStartSubscription());
        return new QueueContext(services.BuildServiceProvider());
    }

    public sealed class DeadLetterPayload
    {
        public Int32 Value { get; set; }
    }

    /// <summary>
    /// Fails the given number of times with a numbered message and succeeds afterwards.
    /// </summary>
    private sealed class FailingPayloadHandler : IMongoQueuePayloadHandler<DeadLetterPayload>
    {
        private readonly Int32 _failures;
        private Int32 _calls;

        public FailingPayloadHandler(Int32 failures) => _failures = failures;

        public Int32 Calls => Volatile.Read(ref _calls);

        public Task HandlePayloadAsync(DeadLetterPayload payload, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return call <= _failures ? Task.FromException(new InvalidOperationException($"failure {call}")) : Task.CompletedTask;
        }
    }

    private sealed class QueueContext : IAsyncDisposable
    {
        private readonly ServiceProvider _serviceProvider;

        public QueueContext(ServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            Database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
            DeadLetters = serviceProvider.GetRequiredService<IMongoQueueDeadLetters<DeadLetterPayload>>();
            Queue = serviceProvider.GetRequiredService<IMongoQueue<DeadLetterPayload>>();
        }

        public IMongoDatabase Database { get; }

        public IMongoQueueDeadLetters<DeadLetterPayload> DeadLetters { get; }

        public IMongoQueue<DeadLetterPayload> Queue { get; }

        private IMongoCollection<BsonDocument> Documents => Database.GetCollection<BsonDocument>(CollectionName);

        public Task InsertAsync(IEnumerable<BsonDocument> documents) => Documents.InsertManyAsync(documents);

        public Task<List<BsonDocument>> ReadAllAsync() => Documents.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

        public async Task<BsonDocument> WaitForItemAsync(Func<BsonDocument, Boolean> predicate)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (true)
            {
                var document = (await Documents.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(timeout.Token)).SingleOrDefault(predicate);
                if (document is not null)
                {
                    return document;
                }

                await Task.Delay(50, timeout.Token);
            }
        }

        public ValueTask DisposeAsync() => _serviceProvider.DisposeAsync();
    }
}
