// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox.Tests.Integration;

using Chaos.Mongo.TestSupport;
using Chaos.Testing.Logging;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

[Category("Integration")]
public class OutboxFailedMessagesIntegrationTests
{
    private static readonly DateTime CreatedUtc = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private const String FirstCollectionName = "First";
    private const String SecondCollectionName = "Second";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
        => _container = await MongoDbTestContainer.StartContainerAsync();

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task CountAsync_MixedMessages_CountsOnlyFailedMessagesOfItsOutbox(String outbox)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [CreateFailedDocument(), CreateFailedDocument(), .. NotFailedDocuments()]);
        await context.Documents(outbox).InsertOneAsync(CreateFailedDocument());

        // Act
        var count = await context.FailedMessages(outbox).CountAsync();

        // Assert
        count.Should().Be(3);
    }

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task DeleteAllAsync_MixedMessages_DeletesOnlyFailedMessagesOfItsOutbox(String outbox)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [CreateFailedDocument(), CreateFailedDocument(), .. NotFailedDocuments()]);
        var before = await context.ReadEverywhereAsync();

        // Act
        var deleted = await context.FailedMessages(outbox).DeleteAllAsync();
        var deletedAgain = await context.FailedMessages(outbox).DeleteAllAsync();

        // Assert
        deleted.Should().Be(2);
        deletedAgain.Should().Be(0);
        var after = await context.ReadEverywhereAsync();
        after[outbox].Should().Equal(before[outbox].Where(d => d["State"] != (Int32)OutboxMessageState.Failed));
        AssertOtherOutboxesUnchanged(outbox, before, after);
    }

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task DeleteAsync_FailedMessage_DeletesOnlyThatMessageOfItsOutbox(String outbox)
    {
        // Arrange: the same identifier exists in every outbox
        var message = CreateFailedDocument();
        var other = CreateFailedDocument();
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [message, other]);
        var before = await context.ReadEverywhereAsync();

        // Act
        var deleted = await context.FailedMessages(outbox).DeleteAsync(message["_id"].AsObjectId);
        var deletedAgain = await context.FailedMessages(outbox).DeleteAsync(message["_id"].AsObjectId);

        // Assert
        deleted.Should().BeTrue();
        deletedAgain.Should().BeFalse();
        var after = await context.ReadEverywhereAsync();
        after[outbox].Should().Equal(other);
        AssertOtherOutboxesUnchanged(outbox, before, after);
    }

    [TestCaseSource(nameof(MessagesThatAreNotFailed))]
    public async Task DeleteAsync_MessageThatIsNotFailed_ReturnsFalseAndChangesNothing(BsonDocument message)
    {
        // Arrange
        await using var context = CreateContext();
        await context.Documents().InsertOneAsync(message);

        // Act
        var deleted = await context.FailedMessages().DeleteAsync(message["_id"].AsObjectId);
        var missingDeleted = await context.FailedMessages().DeleteAsync(ObjectId.GenerateNewId());

        // Assert
        deleted.Should().BeFalse();
        missingDeleted.Should().BeFalse();
        (await context.ReadAllAsync()).Should().Equal(message);
    }

    [Test]
    public async Task ListAsync_ManyMessages_ReadsOnlyOnePageFromTheFailedIndex()
    {
        // Arrange: failed messages are a minority, but many more than a page holds
        const Int32 pageSize = 10;
        var explainer = new FindCommandExplainer();
        await using var context = CreateContext(configureClient: explainer.Attach);
        await context.RunConfiguratorsAsync();
        await context.Documents().InsertManyAsync(Enumerable.Range(0, 300).SelectMany(_ => (BsonDocument[])
        [
            CreateFailedDocument(), .. NotFailedDocuments(), .. NotFailedDocuments(), .. NotFailedDocuments()
        ]));

        // Act
        explainer.Clear();
        var firstPage = await context.FailedMessages().ListAsync(limit: pageSize);
        var firstPlan = await explainer.ExplainSingleAsync(context.Database);
        explainer.Clear();
        await context.FailedMessages().ListAsync(firstPage[^1].Id, pageSize);
        var nextPlan = await explainer.ExplainSingleAsync(context.Database);

        // Assert
        foreach (var plan in (FindCommandPlan[])[firstPlan, nextPlan])
        {
            plan.Indexes.Should().Equal("IX_Outbox_Failed");
            plan.Stages.Should().NotContain("SORT");
            plan.KeysExamined.Should().BeLessThanOrEqualTo(pageSize + 1);
        }
    }

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task ListAsync_SeveralPages_ReturnsEveryFailedMessageOfItsOutboxOnceInIdOrder(String outbox)
    {
        // Arrange
        var failed = Enumerable.Range(0, 5).Select(_ => CreateFailedDocument()).ToList();
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [CreateFailedDocument()]);
        await context.Documents(outbox).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await context.Documents(outbox).InsertManyAsync([.. NotFailedDocuments(), .. failed.AsEnumerable().Reverse(), .. NotFailedDocuments()]);
        var failedMessages = context.FailedMessages(outbox);

        // Act: requeueing a listed message between two pages must not make the next page skip a message
        var first = await failedMessages.ListAsync(limit: 2);
        await failedMessages.RequeueAsync(first[0].Id);
        var second = await failedMessages.ListAsync(first[^1].Id, limit: 2);
        var third = await failedMessages.ListAsync(second[^1].Id, limit: 2);

        // Assert
        first.Should().HaveCount(2);
        second.Should().HaveCount(2);
        third.Should().HaveCount(1);
        first.Concat(second).Concat(third).Select(m => m.Id).Should().Equal(failed.Select(d => d["_id"].AsObjectId).Order());

        var message = first[0];
        message.AttemptCount.Should().Be(3);
        message.CorrelationId.Should().Be("correlation");
        message.CreatedUtc.Should().Be(CreatedUtc);
        message.Error.Should().Be("publish failed");
        message.FailedUtc.Should().Be(CreatedUtc.AddMinutes(5));
        message.IsLocked.Should().BeFalse();
        message.Payload.Should().Equal(new BsonDocument("Name", "stored"));
        message.State.Should().Be(OutboxMessageState.Failed);
        message.Type.Should().Be("TestPayload");
    }

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task RequeueAllAsync_MixedMessages_RequeuesOnlyFailedMessagesOfItsOutbox(String outbox)
    {
        // Arrange
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [CreateFailedDocument(), CreateFailedDocument(), .. NotFailedDocuments()]);
        var before = await context.ReadEverywhereAsync();

        // Act
        var requeued = await context.FailedMessages(outbox).RequeueAllAsync();
        var requeuedAgain = await context.FailedMessages(outbox).RequeueAllAsync();

        // Assert
        requeued.Should().Be(2);
        requeuedAgain.Should().Be(0);
        var after = await context.ReadEverywhereAsync();
        after[outbox].Should().HaveSameCount(before[outbox])
                     .And.Contain(before[outbox].Where(d => d["State"] != (Int32)OutboxMessageState.Failed))
                     .And.NotContain(d => d["State"] == (Int32)OutboxMessageState.Failed);
        AssertOtherOutboxesUnchanged(outbox, before, after);
    }

    [Test]
    public async Task RequeueAsync_ConcurrentCalls_RequeuesTheMessageOnce()
    {
        // Arrange
        var document = CreateFailedDocument();
        await using var context = CreateContext();
        await context.Documents().InsertOneAsync(document);
        var failedMessages = context.FailedMessages();

        // Act
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => failedMessages.RequeueAsync(document["_id"].AsObjectId)));

        // Assert
        results.Should().ContainSingle(requeued => requeued);
    }

    [TestCaseSource(nameof(AllOutboxes))]
    public async Task RequeueAsync_FailedMessage_ResetsItToAMessageThatWasNeverClaimed(String outbox)
    {
        // Arrange: the same identifier exists in every outbox
        var document = CreateFailedDocument(d => d["NextAttemptUtc"] = CreatedUtc.AddYears(100));
        await using var context = CreateContext();
        await context.InsertEverywhereAsync(() => [document]);
        var before = await context.ReadEverywhereAsync();

        // Act
        var requeued = await context.FailedMessages(outbox).RequeueAsync(document["_id"].AsObjectId);

        // Assert
        requeued.Should().BeTrue();
        var after = await context.ReadEverywhereAsync();
        after[outbox].Should().ContainSingle()
                     .Which.ToDictionary().Should().BeEquivalentTo(CreateDocument(d => d["_id"] = document["_id"]).ToDictionary());
        AssertOtherOutboxesUnchanged(outbox, before, after);
    }

    [TestCaseSource(nameof(MessagesThatAreNotFailed))]
    public async Task RequeueAsync_MessageThatIsNotFailed_ReturnsFalseAndChangesNothing(BsonDocument message)
    {
        // Arrange
        await using var context = CreateContext();
        await context.Documents().InsertOneAsync(message);

        // Act
        var requeued = await context.FailedMessages().RequeueAsync(message["_id"].AsObjectId);
        var missingRequeued = await context.FailedMessages().RequeueAsync(ObjectId.GenerateNewId());

        // Assert
        requeued.Should().BeFalse();
        missingRequeued.Should().BeFalse();
        (await context.ReadAllAsync()).Should().Equal(message);
    }

    [Test]
    public async Task RequeueAsync_ProcessorWithFilter_PublishesOnlyTheMessageItSelects()
    {
        // Arrange: the service covers both messages, the processing filter selects one of them
        var selected = CreateFailedDocument(d => d["CorrelationId"] = "selected");
        var excluded = CreateFailedDocument(d => d["CorrelationId"] = "excluded");
        var publisher = new FailingPublisher(failures: 0);
        await using var context = CreateContext(publisher, configureOutbox: o => o.WithProcessingFilter(
                                                    Builders<OutboxMessage>.Filter.Eq(m => m.CorrelationId, "selected")));
        await context.RunConfiguratorsAsync();
        await context.Documents().InsertManyAsync([excluded, selected]);

        // Act
        var listed = await context.FailedMessages().ListAsync();
        var requeued = await context.FailedMessages().RequeueAllAsync();
        await context.Processor.StartAsync();
        await context.WaitForMessageAsync(d => d["State"] == (Int32)OutboxMessageState.Processed);
        await context.Processor.StopAsync();

        // Assert
        listed.Should().HaveCount(2);
        requeued.Should().Be(2);
        publisher.Calls.Should().Be(1);
        var messages = await context.ReadAllAsync();
        messages.Single(d => d["_id"] == selected["_id"])["State"].Should().Be((Int32)OutboxMessageState.Processed);
        messages.Single(d => d["_id"] == excluded["_id"])["State"].Should().Be((Int32)OutboxMessageState.Pending);
    }

    [Test]
    public async Task RequeueAsync_RunningProcessor_PublishesTheMessageWithItsFullRetryBudget()
    {
        // Arrange: with one retry, a message gets two attempts. Failures 1 and 2 fail it. After the requeue, attempt 1 fails as
        // well, so the message can only be published if the requeue restored the whole budget.
        var publisher = new FailingPublisher(failures: 3);
        await using var context = CreateContext(publisher);
        await context.RunConfiguratorsAsync();
        await context.Processor.StartAsync();
        await context.AddMessageAsync(new TestPayload
        {
            Name = "requeued"
        });
        var failed = await context.WaitForMessageAsync(d => d["State"] == (Int32)OutboxMessageState.Failed);

        // Act
        var requeued = await context.FailedMessages().RequeueAsync(failed["_id"].AsObjectId);
        var processed = await context.WaitForMessageAsync(d => d["State"] == (Int32)OutboxMessageState.Processed);
        await context.Processor.StopAsync();

        // Assert
        failed["AttemptCount"].ToInt64().Should().Be(2);
        failed["Error"].AsString.Should().Be("failure 2");
        requeued.Should().BeTrue();
        processed["_id"].Should().Be(failed["_id"]);
        processed["AttemptCount"].ToInt64().Should().Be(2);
        processed["CreatedUtc"].Should().Be(failed["CreatedUtc"]);
        processed.Contains("FailedUtc").Should().BeFalse();
        publisher.Calls.Should().Be(4);
    }

    [Test]
    public async Task UnacknowledgedWriteConcern_RequeueAndDelete_ThrowWithoutChangingAnything()
    {
        // Arrange
        var document = CreateFailedDocument();
        await using var context = CreateContext();
        await context.Documents().InsertOneAsync(document);
        await using var unacknowledged = CreateContext(configureClient: settings => settings.WriteConcern = WriteConcern.Unacknowledged,
                                                       databaseName: context.Database.DatabaseNamespace.DatabaseName);
        var failedMessages = unacknowledged.FailedMessages();
        var id = document["_id"].AsObjectId;

        // Act
        Func<Task>[] writes =
        [
            () => failedMessages.RequeueAsync(id),
            () => failedMessages.RequeueAllAsync(),
            () => failedMessages.DeleteAsync(id),
            () => failedMessages.DeleteAllAsync()
        ];

        // Assert
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<InvalidOperationException>()
                       .WithMessage($"*'Default'*'{OutboxOptions.DefaultCollectionName}'*unacknowledged write concern*");
        }

        (await context.ReadAllAsync()).Should().Equal(document);
    }

    /// <summary>
    /// The collection names of the default outbox and of two typed outboxes.
    /// </summary>
    public static IEnumerable<String> AllOutboxes() => [OutboxOptions.DefaultCollectionName, FirstCollectionName, SecondCollectionName];

    /// <summary>
    /// Documents that the service must not touch: every state of a message that is not failed.
    /// </summary>
    public static IEnumerable<TestCaseData> MessagesThatAreNotFailed()
    {
        yield return new TestCaseData(CreateDocument()).SetArgDisplayNames("pending");
        yield return new TestCaseData(CreateDocument(d =>
        {
            d["AttemptCount"] = 1L;
            d["Error"] = "publish failed";
            d["NextAttemptUtc"] = CreatedUtc.AddMinutes(1);
        })).SetArgDisplayNames("waiting for a retry");
        yield return new TestCaseData(CreateDocument(d =>
        {
            d["AttemptCount"] = 1L;
            d["IsLocked"] = true;
            d["LockedUtc"] = CreatedUtc;
            d["LockId"] = "lock";
        })).SetArgDisplayNames("being processed");
        yield return new TestCaseData(CreateDocument(d =>
        {
            d["AttemptCount"] = 1L;
            d["ProcessedUtc"] = CreatedUtc;
            d["State"] = (Int32)OutboxMessageState.Processed;
        })).SetArgDisplayNames("processed");
    }

    private static void AssertOtherOutboxesUnchanged(String outbox,
                                                     Dictionary<String, List<BsonDocument>> before,
                                                     Dictionary<String, List<BsonDocument>> after)
    {
        foreach (var other in AllOutboxes().Where(name => name != outbox))
        {
            after[other].Should().Equal(before[other]);
        }
    }

    /// <summary>
    /// Creates the document of a message that was added and never claimed.
    /// </summary>
    private static BsonDocument CreateDocument(Action<BsonDocument>? configure = null)
    {
        var document = new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "AttemptCount", 0L },
            { "CorrelationId", "correlation" },
            { "CreatedUtc", CreatedUtc },
            { "IsLocked", false },
            { "Payload", new BsonDocument("Name", "stored") },
            { "State", (Int32)OutboxMessageState.Pending },
            { "Type", "TestPayload" }
        };
        configure?.Invoke(document);
        return document;
    }

    private static BsonDocument CreateFailedDocument(Action<BsonDocument>? configure = null)
        => CreateDocument(d =>
        {
            d["AttemptCount"] = 3L;
            d["Error"] = "publish failed";
            d["FailedUtc"] = CreatedUtc.AddMinutes(5);
            d["State"] = (Int32)OutboxMessageState.Failed;
            configure?.Invoke(d);
        });

    private static List<BsonDocument> NotFailedDocuments()
        => MessagesThatAreNotFailed().Select(x => (BsonDocument)x.Arguments[0]!).ToList();

    private OutboxContext CreateContext(FailingPublisher? publisher = null,
                                        Action<OutboxBuilder>? configureOutbox = null,
                                        Action<MongoClientSettings>? configureClient = null,
                                        String? databaseName = null)
    {
        var services = new ServiceCollection();
        services.AddNUnitTestLogging();
        services.AddMongo(MongoUrl.Create(_container.GetConnectionString()),
                          databaseName ?? TestDatabases.NewName("OutboxFailedMessagesTest"),
                          options => options.ConfigureClientSettings = configureClient)
                .WithOutbox(Configure)
                .WithOutbox<FirstDestination>(o => Configure(o.WithCollectionName(FirstCollectionName)))
                .WithOutbox<SecondDestination>(o => Configure(o.WithCollectionName(SecondCollectionName)));
        return new OutboxContext(services.BuildServiceProvider());

        void Configure(OutboxBuilder outbox)
        {
            outbox.WithMessage<TestPayload>("TestPayload")
                  .WithPublisher(_ => publisher ?? new FailingPublisher(failures: 0), ServiceLifetime.Singleton)
                  .WithMaxRetries(1)
                  .WithPollingInterval(TimeSpan.FromMilliseconds(50))
                  .WithRetryBackoff(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            configureOutbox?.Invoke(outbox);
        }
    }

    private sealed class FirstDestination;

    private sealed class SecondDestination;

    /// <summary>
    /// Fails the given number of times with a numbered message and succeeds afterwards.
    /// </summary>
    private sealed class FailingPublisher : IOutboxPublisher
    {
        private readonly Int32 _failures;
        private Int32 _calls;

        public FailingPublisher(Int32 failures) => _failures = failures;

        public Int32 Calls => Volatile.Read(ref _calls);

        public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return call <= _failures ? Task.FromException(new InvalidOperationException($"failure {call}")) : Task.CompletedTask;
        }
    }

    private sealed class OutboxContext : IAsyncDisposable
    {
        private readonly IMongoHelper _helper;
        private readonly ServiceProvider _serviceProvider;

        public OutboxContext(ServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            _helper = serviceProvider.GetRequiredService<IMongoHelper>();
            Processor = serviceProvider.GetRequiredService<IOutboxProcessor>();
        }

        public IMongoDatabase Database => _helper.Database;

        public IOutboxProcessor Processor { get; }

        public async Task AddMessageAsync(TestPayload payload)
        {
            using var session = await _helper.Client.StartSessionAsync();
            session.StartTransaction();
            await _serviceProvider.GetRequiredService<IOutbox>().AddMessageAsync(session, payload);
            await session.CommitTransactionAsync();
        }

        public IMongoCollection<BsonDocument> Documents(String outbox = OutboxOptions.DefaultCollectionName)
            => Database.GetCollection<BsonDocument>(outbox);

        public IOutboxFailedMessages FailedMessages(String outbox = OutboxOptions.DefaultCollectionName)
            => outbox switch
            {
                FirstCollectionName => _serviceProvider.GetRequiredService<IOutboxFailedMessages<FirstDestination>>(),
                SecondCollectionName => _serviceProvider.GetRequiredService<IOutboxFailedMessages<SecondDestination>>(),
                _ => _serviceProvider.GetRequiredService<IOutboxFailedMessages>()
            };

        public async Task InsertEverywhereAsync(Func<List<BsonDocument>> createDocuments)
        {
            foreach (var outbox in AllOutboxes())
            {
                await Documents(outbox).InsertManyAsync(createDocuments.Invoke());
            }
        }

        public Task<List<BsonDocument>> ReadAllAsync(String outbox = OutboxOptions.DefaultCollectionName)
            => Documents(outbox).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

        public async Task<Dictionary<String, List<BsonDocument>>> ReadEverywhereAsync()
        {
            var documents = new Dictionary<String, List<BsonDocument>>();
            foreach (var outbox in AllOutboxes())
            {
                documents[outbox] = await ReadAllAsync(outbox);
            }

            return documents;
        }

        public Task RunConfiguratorsAsync() => _serviceProvider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();

        public async Task<BsonDocument> WaitForMessageAsync(Func<BsonDocument, Boolean> predicate)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (true)
            {
                var document = (await ReadAllAsync()).SingleOrDefault(predicate);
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
