// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using System.Text;

/// <summary>
/// Tests <see cref="IOutbox.AddMessagesAsync{TPayload}"/> of the built-in outboxes. The fixture runs once for the default
/// outbox and once for a typed one, because a typed outbox that doesn't forward the method would silently insert the
/// messages one by one.
/// </summary>
[Category("Integration")]
[TestFixture(false)]
[TestFixture(true)]
public class OutboxAddMessagesIntegrationTests
{
    private const String CollectionName = "OutboxMessages";

    // BSON dates have millisecond precision, so the clock starts at a full second and advances by one with every read.
    private static readonly DateTimeOffset Now = new(2026, 5, 4, 3, 2, 1, TimeSpan.Zero);

    private readonly Boolean _useTypedOutbox;
    private IMongoHelper _mongoHelper;
    private IOutbox _outbox;
    private CommandRecorder _recorder;
    private ServiceProvider _serviceProvider;
    private IClientSessionHandle _session;
    private FakeTimeProvider _timeProvider;

    public OutboxAddMessagesIntegrationTests(Boolean useTypedOutbox) => _useTypedOutbox = useTypedOutbox;

    [SetUp]
    public async Task Setup()
    {
        _recorder = new CommandRecorder();
        _timeProvider = new FakeTimeProvider(Now)
        {
            AutoAdvanceAmount = TimeSpan.FromSeconds(1)
        };

        _serviceProvider = await CreateServiceProviderAsync(_recorder.Attach);
        _mongoHelper = _serviceProvider.GetRequiredService<IMongoHelper>();
        _outbox = GetOutbox(_serviceProvider);
        _session = await _mongoHelper.Client.StartSessionAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        _session.Dispose();
        await _serviceProvider.DisposeAsync();
    }

    [Test]
    public async Task AddMessageAsync_PayloadFailsToSerialize_ThrowsWithoutReadingTheClock()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessageAsync(_session, new UnreadablePayload(isUnreadable: true));

        await act.Should().ThrowAsync<BsonSerializationException>();
        _timeProvider.GetUtcNow().Should().Be(Now);
    }

    [Test]
    public async Task AddMessagesAsync_CanceledToken_ThrowsWithoutInsert()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, CreatePayloads(2), cancellationToken: new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_EmptyPayloads_CompletesWithoutInsert()
    {
        _session.StartTransaction();

        await _outbox.AddMessagesAsync<TestPayload>(_session, []);

        await _session.CommitTransactionAsync();
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_EmptyPayloadsOfUnregisteredType_ThrowsInvalidOperationException()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync<AnotherTestPayload>(_session, []);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not registered*");
    }

    [Test]
    public async Task AddMessagesAsync_EmptyPayloadsWithoutTransaction_ThrowsInvalidOperationException()
    {
        var act = () => _outbox.AddMessagesAsync<TestPayload>(_session, []);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active MongoDB transaction*");
    }

    [Test]
    public async Task AddMessagesAsync_InsertRejectedByServer_ThrowsMongoBulkWriteException()
    {
        await _mongoHelper.Database.CreateCollectionAsync(CollectionName, new CreateCollectionOptions<BsonDocument>
        {
            Validator = Builders<BsonDocument>.Filter.Lt("Payload.Value", 1)
        });
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, CreatePayloads(2));

        await act.Should().ThrowAsync<MongoBulkWriteException>();
    }

    [Test]
    public async Task AddMessagesAsync_LazyPayloads_EnumeratesThemOnce()
    {
        var enumerations = 0;

        IEnumerable<TestPayload> EnumeratePayloads()
        {
            enumerations++;
            foreach (var payload in CreatePayloads(3))
                yield return payload;
        }

        _session.StartTransaction();

        await _outbox.AddMessagesAsync(_session, EnumeratePayloads());

        await _session.CommitTransactionAsync();
        enumerations.Should().Be(1);
        (await GetStoredDocumentsAsync()).Should().HaveCount(3);
    }

    [Test]
    public async Task AddMessagesAsync_LenientWriteEncodingOfClient_StoresPayloadWithInvalidString()
    {
        var lenientEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        await using var serviceProvider = await CreateServiceProviderAsync(settings => settings.WriteEncoding = lenientEncoding);
        var mongoHelper = serviceProvider.GetRequiredService<IMongoHelper>();
        using var session = await mongoHelper.Client.StartSessionAsync();
        session.StartTransaction();

        await GetOutbox(serviceProvider).AddMessagesAsync(session, [
            new BinaryPayload
            {
                Name = "\uD800"
            }
        ]);

        await session.CommitTransactionAsync();
        var document = await mongoHelper.Database.GetCollection<BsonDocument>(CollectionName)
                                        .Find(FilterDefinition<BsonDocument>.Empty)
                                        .SingleAsync();
        document["Payload"]["Name"].AsString.Should().Be("\uFFFD");
    }

    [Test]
    public async Task AddMessagesAsync_NullPayloadAfterValidOne_ThrowsWithoutInsert()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, [new TestPayload(), null!]);

        (await act.Should().ThrowExactlyAsync<ArgumentException>()).WithParameterName("payloads").WithMessage("*index 1*");
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_NullPayloads_ThrowsArgumentNullException()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync<TestPayload>(_session, null!);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("payloads");
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_NullSession_ThrowsArgumentNullException()
    {
        var act = () => _outbox.AddMessagesAsync(null!, CreatePayloads(2));

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("session");
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_PayloadCannotBeEncodedInSecondCommand_ThrowsWithoutInsert()
    {
        // An unpaired surrogate fits into a BsonDocument, but cannot be encoded as UTF-8.
        var payloads = CreatePayloadsFillingOneCommand().Append(new BinaryPayload
        {
            Name = "\uD800"
        });
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, payloads);

        await act.Should().ThrowAsync<BsonSerializationException>();
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_PayloadExceedsDocumentSizeInSecondCommand_ThrowsWithoutInsert()
    {
        var payloads = CreatePayloadsFillingOneCommand().Append(new BinaryPayload
        {
            Data = new Byte[17 * 1024 * 1024]
        });
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, payloads);

        await act.Should().ThrowAsync<BsonSerializationException>();
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_PayloadFailsToSerializeAfterValidOne_ThrowsWithoutInsert()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, [new UnreadablePayload(), new UnreadablePayload(isUnreadable: true)]);

        await act.Should().ThrowAsync<BsonSerializationException>();
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_SeveralPayloads_SendsOneInsertWithAllMessagesInOrder()
    {
        _session.StartTransaction();

        await _outbox.AddMessagesAsync(_session, CreatePayloads(5));

        await _session.CommitTransactionAsync();
        GetInserts().Should().ContainSingle()
                    .Which.Command["documents"].AsBsonArray.Select(document => document["Payload"]["Value"].AsInt32)
                    .Should().Equal(1, 2, 3, 4, 5);
        (await GetStoredDocumentsAsync()).Select(document => document["Payload"]["Value"].AsInt32).Should().Equal(1, 2, 3, 4, 5);
    }

    [TestCase(null)]
    [TestCase("corr-1")]
    public async Task AddMessagesAsync_SeveralPayloads_StoresSameDocumentsAsAddMessageAsync(String? correlationId)
    {
        var payloads = CreatePayloads(3);
        _session.StartTransaction();
        foreach (var payload in payloads)
            await _outbox.AddMessageAsync(_session, payload, correlationId);
        await _session.CommitTransactionAsync();
        var expectedDocuments = await GetStoredDocumentsAsync();
        await _mongoHelper.Database.GetCollection<BsonDocument>(CollectionName).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);

        var createdUtc = Now.AddHours(1);
        _timeProvider.SetUtcNow(createdUtc);
        _session.StartTransaction();
        await _outbox.AddMessagesAsync(_session, payloads, correlationId);
        await _session.CommitTransactionAsync();
        var documents = await GetStoredDocumentsAsync();

        documents.Should().HaveCount(3);
        documents.Select(document => document["_id"].AsObjectId).Should().OnlyHaveUniqueItems().And.NotContain(ObjectId.Empty);
        documents.Select(document => document["CreatedUtc"]).Should().AllBeEquivalentTo(new BsonDateTime(createdUtc.UtcDateTime));

        // These two are the only elements that may differ.
        foreach (var document in documents.Concat(expectedDocuments))
        {
            document.Remove("_id");
            document.Remove("CreatedUtc");
        }

        documents.Should().Equal(expectedDocuments);
    }

    [Test]
    public async Task AddMessagesAsync_TransactionAborted_StoresNoMessage()
    {
        _session.StartTransaction();
        await _outbox.AddMessagesAsync(_session, CreatePayloads(3));

        await _session.AbortTransactionAsync();

        (await GetStoredDocumentsAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_TransactionCommitted_StoresMessagesOnlyAfterCommit()
    {
        _session.StartTransaction();
        await _outbox.AddMessagesAsync(_session, CreatePayloads(3));
        var documentsBeforeCommit = await GetStoredDocumentsAsync();

        await _session.CommitTransactionAsync();

        documentsBeforeCommit.Should().BeEmpty();
        (await GetStoredDocumentsAsync()).Should().HaveCount(3);
    }

    [Test]
    public async Task AddMessagesAsync_UnregisteredPayloadType_ThrowsWithoutInsert()
    {
        _session.StartTransaction();

        var act = () => _outbox.AddMessagesAsync(_session, [new AnotherTestPayload()]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not registered*");
        GetInserts().Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_WithoutTransaction_ThrowsWithoutInsert()
    {
        var act = () => _outbox.AddMessagesAsync(_session, CreatePayloads(2));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active MongoDB transaction*");
        GetInserts().Should().BeEmpty();
    }

    private static void ConfigureOutbox(OutboxBuilder builder)
        => builder.WithCollectionName(CollectionName)
                  .WithPublisher<TestOutboxPublisher>(ServiceLifetime.Singleton)
                  .WithMessage<TestPayload>("TestPayload")
                  .WithMessage<UnreadablePayload>("UnreadablePayload")
                  .WithMessage<BinaryPayload>("BinaryPayload");

    private static TestPayload[] CreatePayloads(Int32 count)
        => Enumerable.Range(1, count)
                     .Select(value => new TestPayload
                     {
                         Name = $"Payload {value}",
                         Value = value
                     })
                     .ToArray();

    /// <summary>
    /// Creates payloads that together exceed the 48 MB of one write command, so that the driver sends a payload following
    /// them in a second command.
    /// </summary>
    private static IEnumerable<BinaryPayload> CreatePayloadsFillingOneCommand()
        => Enumerable.Repeat(new BinaryPayload
        {
            Data = new Byte[15 * 1024 * 1024]
        }, 4);

    private async Task<ServiceProvider> CreateServiceProviderAsync(Action<MongoClientSettings> configureClientSettings)
    {
        var connectionString = await MongoDbTestContainer.GetConnectionStringAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_timeProvider);
        var builder = services.AddMongo(connectionString, TestDatabases.NewName("OutboxAddMessages"), options =>
        {
            options.RunConfiguratorsOnStartup = false;
            options.ConfigureClientSettings = configureClientSettings;
        });
        _ = _useTypedOutbox ? builder.WithOutbox<Destination>(ConfigureOutbox) : builder.WithOutbox(ConfigureOutbox);

        return services.BuildServiceProvider();
    }

    private IReadOnlyList<RecordedCommand> GetInserts() => _recorder.For("insert", CollectionName);

    private IOutbox GetOutbox(IServiceProvider serviceProvider)
        => _useTypedOutbox
            ? serviceProvider.GetRequiredService<IOutbox<Destination>>()
            : serviceProvider.GetRequiredService<IOutbox>();

    /// <summary>
    /// Reads the committed messages in the order of their IDs.
    /// </summary>
    private Task<List<BsonDocument>> GetStoredDocumentsAsync()
        => _mongoHelper.Database.GetCollection<BsonDocument>(CollectionName)
                       .Find(FilterDefinition<BsonDocument>.Empty)
                       .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                       .ToListAsync();

    private abstract class Destination;

    public sealed class BinaryPayload
    {
        public Byte[] Data { get; set; } = [];

        public String Name { get; set; } = String.Empty;
    }

    /// <summary>
    /// A payload whose serialization fails on demand.
    /// </summary>
    public sealed class UnreadablePayload
    {
        private readonly Boolean _isUnreadable;

        public UnreadablePayload(Boolean isUnreadable = false) => _isUnreadable = isUnreadable;

        public String Name
        {
            get => _isUnreadable ? throw new NotSupportedException("The payload cannot be read.") : field;
            set;
        } = String.Empty;
    }
}
