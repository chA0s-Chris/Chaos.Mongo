// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// Covers a rebuild that overlaps an append, an erasure or another rebuild. Hooks commit the competing write at the
/// point where it would be lost without a check.
/// </summary>
[Category("Integration")]
public class RebuildConcurrencyIntegrationTests
{
    private const String DefaultMemo = "monthly fee";
    private readonly List<IAsyncDisposable> _contexts = [];
    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
    {
        _container = await MongoDbTestContainer.StartContainerAsync();
        MongoEventStoreSerializationSetup.EnsureGuidSerializer();
        BsonClassMap.TryRegisterClassMap<StringIdMemoAggregate>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.MapIdMember(a => a.Id).SetSerializer(new GuidSerializer(BsonType.String));
        });
    }

    [TearDown]
    public async Task TearDown()
    {
        foreach (var context in _contexts)
        {
            await context.DisposeAsync();
        }

        _contexts.Clear();
    }

    [Test]
    public async Task AppendAsync_StreamRebuiltAfterItWasLoaded_RetriesOnlyWithoutExplicitVersions([Values] Boolean bulkWrite,
                                                                                                   [Values] Boolean explicitVersionInOtherStream)
    {
        var context = await CreateContextAsync(bulkWrite);
        var ledgerId = await context.AppendStreamAsync(1);
        var shipmentId = Guid.NewGuid();
        await CorruptReadModelAsync(context, ledgerId);
        var ledger = CreateAppend(context, ledgerId, LedgerStoreContext.CreateEntry(ledgerId, 0));
        var shipment = CreateAppend(context, shipmentId, ShipmentDispatchedEvent.Create(shipmentId, explicitVersionInOtherStream ? 1 : 0));
        var attempts = 0;
        ledger.AfterReadModelRead = ct => ++attempts == 1 ? RebuildAsync(context, ledgerId, ct) : Task.CompletedTask;

        // The other stream comes first, so its writes are rolled back.
        var act = () => new EventStreamAppendEngine(context.MongoHelper).AppendAsync([shipment, ledger], null, CancellationToken.None);

        if (explicitVersionInOtherStream)
        {
            var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>()).Which;
            exception.AggregateType.Should().Be<LedgerAggregate>();
            exception.AggregateId.Should().Be(ledgerId);
            attempts.Should().Be(1);
        }
        else
        {
            await act.Should().NotThrowAsync();
            attempts.Should().Be(2);
        }

        var expectedMemos = explicitVersionInOtherStream ? new[] { DefaultMemo } : [DefaultMemo, DefaultMemo];
        (await ReadLedgerAsync(context, ledgerId)).Memos.Should().Equal(expectedMemos);
        (await context.CountEventsAsync(ledgerId)).Should().Be(expectedMemos.Length);
        var shipments = context.ServiceProvider.GetRequiredService<IAggregateRepository<ShipmentAggregate>>();
        (await shipments.GetAsync(shipmentId) is null).Should().Be(explicitVersionInOtherStream);
    }

    [Test]
    public async Task AppendEventsAsync_ObservationalEventDuringRebuild_AppendsWithoutRetry()
    {
        var context = await CreateContextAsync();
        var aggregateId = await context.AppendStreamAsync(1);
        await CorruptReadModelAsync(context, aggregateId);
        var attempts = 0;
        GetStore(context).AfterReadModelRead = ct =>
        {
            attempts++;
            return RebuildAsync(context, aggregateId, ct);
        };

        await context.Store.AppendEventsAsync([LedgerStoreContext.CreateAudit(aggregateId, 0)]);

        attempts.Should().Be(1);
        (await ReadLedgerAsync(context, aggregateId)).Memos.Should().Equal(DefaultMemo);
        (await context.CountEventsAsync(aggregateId)).Should().Be(2);
    }

    [Test]
    public async Task AppendEventsAsync_ReadModelRemovedAfterItWasLoaded_RollsBack([Values] Boolean bulkWrite)
    {
        var context = await CreateContextAsync(bulkWrite);
        var aggregateId = await context.AppendStreamAsync(1);
        GetStore(context).AfterReadModelRead = ct => GetReadModels(context).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty, ct);

        var act = () => context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(aggregateId, 2)]);

        await act.Should().ThrowAsync<MongoConcurrencyException>();
        (await context.CountEventsAsync(aggregateId)).Should().Be(1);
        (await context.ReadModelExistsAsync(aggregateId)).Should().BeFalse();
    }

    [Test]
    public async Task AppendEventsAsync_RebuiltAfterReadModelWasLoaded_LosesNoChange([Values] Boolean bulkWrite,
                                                                                     [Values] Boolean explicitVersion,
                                                                                     [Values] Boolean rebuiltBefore)
    {
        var context = await CreateContextAsync(bulkWrite);
        var aggregateId = await context.AppendStreamAsync(1);
        if (rebuiltBefore)
        {
            await RebuildAsync(context, aggregateId);
        }

        await CorruptReadModelAsync(context, aggregateId);
        var attempts = 0;
        GetStore(context).AfterReadModelRead = ct => ++attempts == 1 ? RebuildAsync(context, aggregateId, ct) : Task.CompletedTask;

        var act = () => context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(aggregateId, explicitVersion ? 2 : 0, memo: "appended")]);

        if (explicitVersion)
        {
            AssertNamesStream((await act.Should().ThrowAsync<MongoConcurrencyException>()).Which, aggregateId);
            (await ReadLedgerAsync(context, aggregateId)).Memos.Should().Equal(DefaultMemo);
            (await context.CountEventsAsync(aggregateId)).Should().Be(1);
            (await context.ReadRawCheckpointsAsync(aggregateId)).Should().BeEmpty();

            // Repeating the append starts from the rebuilt state.
            (await act.Invoke()).Memos.Should().Equal(DefaultMemo, "appended");
        }
        else
        {
            (await act.Invoke()).Memos.Should().Equal(DefaultMemo, "appended");
            attempts.Should().Be(2);
        }

        (await ReadLedgerAsync(context, aggregateId)).Memos.Should().Equal(DefaultMemo, "appended");
        await AssertConsistentAsync(context, aggregateId, 1);
    }

    [Test]
    public async Task AppendEventsAsync_RebuiltInEveryAttempt_ThrowsWhenRetriesAreUsedUp()
    {
        var context = await CreateContextAsync();
        var aggregateId = await context.AppendStreamAsync(1);
        var attempts = 0;
        GetStore(context).AfterReadModelRead = ct =>
        {
            attempts++;
            return RebuildAsync(context, aggregateId, ct);
        };

        var act = () => context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(aggregateId, 0)]);

        AssertNamesStream((await act.Should().ThrowAsync<MongoConcurrencyException>()).Which, aggregateId);
        attempts.Should().Be(context.Options.MaxAppendRetries + 1);
        (await context.CountEventsAsync(aggregateId)).Should().Be(1);
    }

    [Test]
    public async Task RebuildAsync_AppendCreatesCheckpointAfterEventsWereRead_RepeatsWithBoth()
    {
        var context = await CreateContextAsync();
        var aggregateId = await context.AppendStreamAsync(3);
        await CorruptReadModelAsync(context, aggregateId);
        var rebuilder = GetRebuilder(context);
        var attempts = 0;
        rebuilder.EventsReplayed = async ct =>
        {
            if (++attempts == 1)
            {
                // The checkpoint at version 4 copies the wrong state, because the rebuild has not committed yet.
                await context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(aggregateId, 4)], cancellationToken: ct);
            }
        };

        var aggregate = await rebuilder.RebuildAsync(aggregateId);

        attempts.Should().Be(2);
        aggregate.Should().NotBeNull();
        aggregate.Version.Should().Be(4);
        (await ReadLedgerAsync(context, aggregateId)).Memos.Should().Equal(DefaultMemo, DefaultMemo, DefaultMemo, DefaultMemo);
        await AssertConsistentAsync(context, aggregateId, 2);
    }

    [Test]
    public Task RebuildAsync_ErasureWithoutChangeOfReadModelAfterEventsWereRead_DoesNotRestoreErasedValues([Values] Boolean stringId)
        => stringId
            ? AssertErasureIsKeptAsync<StringIdMemoAggregate, StringIdMemoRecordedEvent>(BsonType.String)
            : AssertErasureIsKeptAsync<MemoAggregate, MemoRecordedEvent>(BsonType.Binary);

    [Test]
    public async Task RebuildAsync_OtherRebuildRestoresSameReadModel_RepeatsAndSucceeds()
    {
        var context = await CreateContextAsync();
        var aggregateId = await context.AppendStreamAsync(3);
        await GetReadModels(context).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await GetCheckpoints(context).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        var rebuilder = GetRebuilder(context);
        var attempts = 0;
        rebuilder.EventsReplayed = ct => ++attempts == 1
            ? new DerivedDataRebuilder<LedgerAggregate>(context.MongoHelper,
                                                        context.Options,
                                                        NullLogger<DerivedDataRebuilder<LedgerAggregate>>.Instance).RebuildAsync(aggregateId, ct)
            : Task.CompletedTask;

        await rebuilder.RebuildAsync(aggregateId);

        attempts.Should().Be(2);
        await AssertConsistentAsync(context, aggregateId, 0);
    }

    private static async Task AssertConsistentAsync(LedgerStoreContext context, Guid aggregateId, Int32 checkpointCount)
    {
        var result = await context.ServiceProvider.GetRequiredService<DerivedDataVerifier<LedgerAggregate>>().VerifyAsync(aggregateId);
        result.IsConsistent.Should().BeTrue();
        result.Checkpoints.Should().HaveCount(checkpointCount);
    }

    private static void AssertNamesStream(MongoEventStoreException exception, Guid aggregateId)
    {
        exception.AggregateType.Should().Be<LedgerAggregate>();
        exception.AggregateId.Should().Be(aggregateId);
    }

    private static Task CorruptReadModelAsync(LedgerStoreContext context, Guid aggregateId)
        => GetReadModels(context).UpdateOneAsync(new BsonDocument("_id", new BsonBinaryData(aggregateId, GuidRepresentation.Standard)),
                                                 Builders<BsonDocument>.Update.Set("Memos.0", "wrong"));

    private static EventStreamAppend<TAggregate> CreateAppend<TAggregate>(LedgerStoreContext context, Guid aggregateId, Event<TAggregate> @event)
        where TAggregate : class, IAggregate, new()
    {
        var options = context.ServiceProvider.GetRequiredService<MongoEventStoreOptions<TAggregate>>();
        return new EventStreamAppend<TAggregate>(context.MongoHelper,
                                                 options,
                                                 new EventStreamSealer<TAggregate>(context.MongoHelper, options),
                                                 aggregateId,
                                                 [@event],
                                                 null);
    }

    private static IMongoCollection<BsonDocument> GetCheckpoints(LedgerStoreContext context)
        => context.MongoHelper.Database.GetCollection<BsonDocument>(context.Options.CheckpointCollectionName);

    private static IMongoCollection<BsonDocument> GetReadModels(LedgerStoreContext context)
        => context.MongoHelper.Database.GetCollection<BsonDocument>(context.Options.ReadModelCollectionName);

    private static DerivedDataRebuilder<LedgerAggregate> GetRebuilder(LedgerStoreContext context)
        => (DerivedDataRebuilder<LedgerAggregate>)context.ServiceProvider.GetRequiredService<IDerivedDataRebuilder<LedgerAggregate>>();

    private static MongoEventStore<LedgerAggregate> GetStore(LedgerStoreContext context)
        => (MongoEventStore<LedgerAggregate>)context.Store;

    private static async Task<LedgerAggregate> ReadLedgerAsync(LedgerStoreContext context, Guid aggregateId)
        => await context.Repository.GetAsync(aggregateId) ?? throw new InvalidOperationException($"The ledger '{aggregateId}' does not exist.");

    private static Task RebuildAsync(LedgerStoreContext context, Guid aggregateId, CancellationToken cancellationToken = default)
        => GetRebuilder(context).RebuildAsync(aggregateId, cancellationToken);

    private async Task<LedgerStoreContext> CreateContextAsync(Boolean bulkWrite = false)
    {
        var context = await LedgerStoreContext.CreateAsync(_container,
                                                           bulkWrite: bulkWrite,
                                                           configureOptions: options => options.CheckpointInterval = 2,
                                                           configureMongo: LedgerStoreContext.AddShipmentStore);
        _contexts.Add(context);
        return context;
    }

    private async Task AssertErasureIsKeptAsync<TAggregate, TEvent>(BsonType storedIdType)
        where TAggregate : class, IMemoAggregate, new()
        where TEvent : MemoRecordedEvent<TAggregate>, new()
    {
        var context = await RebuildStoreContext<TAggregate>.CreateAsync(_container,
                                                                        es => es.WithEvent<TEvent>(
                                                                                    "MemoRecorded",
                                                                                    e => e.WithPersonalData(x => x.Memo))
                                                                                .WithCollectionPrefix("Memos")
                                                                                .WithIntegrityProtection());
        _contexts.Add(context);
        var aggregateId = Guid.NewGuid();
        await context.Store.AppendEventsAsync(
        [
            new TEvent
            {
                AggregateId = aggregateId,
                Memo = DefaultMemo
            }
        ]);

        // The stored read model already equals the one the erasure writes, so only a forced write conflicts.
        await context.ReadModels.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("Memos.0", BsonNull.Value));
        var before = await context.ReadModels.Find(new BsonDocument()).SingleAsync();
        before["_id"].BsonType.Should().Be(storedIdType);
        new TAggregate().ToBsonDocument().Names.First().Should().Be("_id", "MongoDB would otherwise count an identical replacement as a change");
        BsonDocument? afterErasure = null;
        var rebuilder = context.Rebuilder;
        var attempts = 0;
        rebuilder.EventsReplayed = async ct =>
        {
            if (++attempts == 1)
            {
                await context.GetRequiredService<IPersonalDataEraser<TAggregate>>()
                             .ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"), ct);
                afterErasure = await context.ReadModels.Find(new BsonDocument()).SingleAsync(ct);
            }
        };

        var aggregate = await rebuilder.RebuildAsync(aggregateId);

        before.Equals(afterErasure).Should().BeTrue();
        attempts.Should().Be(2);
        aggregate.Should().NotBeNull();
        aggregate.Memos.Should().Equal([null]);
        (await context.ReadModels.Find(new BsonDocument()).SingleAsync())["Memos"].AsBsonArray.Should().OnlyContain(memo => memo.IsBsonNull);
    }
}
