// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// Covers rebuilds in a protected store, and erasures that rebuild the same data.
/// </summary>
[Category("Integration")]
public class ProtectedRebuildIntegrationTests
{
    private const String MemoPath = "Memo";
    private readonly List<IAsyncDisposable> _contexts = [];
    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer() => _container = await MongoDbTestContainer.StartContainerAsync();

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
    public async Task ErasePersonalDataAsync_CheckpointsWithReorderedIdentifier_RemovesValuesFromEveryDocument([Values] Boolean besideOriginal)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 2);
        await DerivedDataRebuilderIntegrationTests.AddReorderedCheckpointAsync(GetCheckpoints(context), besideOriginal);

        await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        var checkpoints = await context.ReadRawCheckpointsAsync(aggregateId);
        checkpoints.Should().HaveCount(besideOriginal ? 2 : 1);
        checkpoints.SelectMany(c => c["State"]["Memos"].AsBsonArray).Should().OnlyContain(memo => memo.IsBsonNull);
    }

    [Test]
    public async Task ErasePersonalDataAsync_CollectionWithStrictSchema_ErasesValues()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 2);
        var elements = (await context.ReadRawReadModelAsync(aggregateId)).Names.ToList();
        await context.MongoHelper.Database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "collMod", context.Options.ReadModelCollectionName },
            {
                "validator", new BsonDocument("$jsonSchema", new BsonDocument
                {
                    { "additionalProperties", false },
                    { "properties", new BsonDocument(elements.Select(name => new BsonElement(name, new BsonDocument()))) }
                })
            }
        });

        await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        var readModel = await context.ReadRawReadModelAsync(aggregateId);
        readModel["Memos"].AsBsonArray.Should().OnlyContain(memo => memo.IsBsonNull);
        readModel["Version"].ToInt64().Should().Be(2);
        readModel.Names.Should().Equal(elements);
    }

    [Test]
    public async Task ErasePersonalDataAsync_CollectionWithValidatorOnElementOrder_ErasesValues()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 2);
        var elements = (await context.ReadRawReadModelAsync(aggregateId)).Names.ToList();
        var storedElements = new BsonDocument("$map", new BsonDocument
        {
            { "input", new BsonDocument("$objectToArray", "$$ROOT") },
            { "in", "$$this.k" }
        });
        await context.MongoHelper.Database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "collMod", context.Options.ReadModelCollectionName },
            {
                "validator", new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray
                {
                    storedElements,
                    new BsonArray(elements)
                }))
            }
        });

        await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        (await context.ReadRawReadModelAsync(aggregateId))["Memos"].AsBsonArray.Should().OnlyContain(memo => memo.IsBsonNull);
    }

    [Test]
    public async Task ErasePersonalDataAsync_CollectionWithValidatorOnVersion_ErasesValues()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 2);
        await context.MongoHelper.Database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "collMod", context.Options.ReadModelCollectionName },
            {
                "validator", new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray
                {
                    "$Version",
                    "$Revision"
                }))
            }
        });

        await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        (await context.ReadRawReadModelAsync(aggregateId))["Memos"].AsBsonArray.Should().OnlyContain(memo => memo.IsBsonNull);
    }

    [Test]
    public async Task ErasePersonalDataAsync_CreationTimeTakenFromErasedValue_RemovesIt()
    {
        var context = await RebuildStoreContext<TallyAggregate>.CreateAsync(_container,
                                                                            es => es.WithEvent<TallyCountedEvent>(
                                                                                        "TallyCounted",
                                                                                        e => e.WithPersonalData(x => x.StartedUtc))
                                                                                    .WithEvent<TallyViewedEvent>("TallyViewed")
                                                                                    .WithCollectionPrefix("Tallies")
                                                                                    .WithCheckpoints(1)
                                                                                    .WithIntegrityProtection());
        _contexts.Add(context);
        var aggregateId = Guid.NewGuid();
        var original = (await context.Store.AppendEventsAsync([
            new TallyCountedEvent
            {
                AggregateId = aggregateId
            }
        ])).CreatedUtc;
        var personal = new DateTime(1980, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        await context.Store.AppendEventsAsync(
        [
            new TallyCountedEvent
            {
                AggregateId = aggregateId,
                StartedUtc = personal
            }
        ]);
        var before = await context.Repository.GetAsync(aggregateId);

        await context.GetRequiredService<IPersonalDataEraser<TallyAggregate>>().ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        before.Should().NotBeNull();
        before.CreatedUtc.Should().Be(personal);
        var after = await context.Repository.GetAsync(aggregateId);
        after.Should().NotBeNull();
        after.CreatedUtc.Should().BeCloseTo(original, TimeSpan.FromMilliseconds(1));
        (await context.Checkpoints.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
            .Should().OnlyContain(c => c["State"]["CreatedUtc"].ToUniversalTime() != personal);
    }

    [Test]
    public async Task ErasePersonalDataAsync_ReadModelStoresOnlyIdentifier_ThrowsAndChangesNothing()
    {
        var context = await RebuildStoreContext<IdOnlyMemoAggregate>.CreateAsync(_container,
                                                                                 es => es.WithEvent<IdOnlyMemoRecordedEvent>(
                                                                                             "MemoRecorded",
                                                                                             e => e.WithPersonalData(x => x.Memo))
                                                                                         .WithCollectionPrefix("Memos")
                                                                                         .WithIntegrityProtection());
        _contexts.Add(context);
        var aggregateId = Guid.NewGuid();
        await context.Store.AppendEventsAsync([
            new IdOnlyMemoRecordedEvent
            {
                AggregateId = aggregateId,
                Memo = "monthly fee"
            }
        ]);
        (await context.ReadModels.Find(new BsonDocument()).SingleAsync()).ElementCount.Should().Be(1);
        var before = await context.ReadAllAsync();
        var eraser = context.GetRequiredService<IPersonalDataEraser<IdOnlyMemoAggregate>>();

        var act = () => eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        await act.Should().ThrowAsync<MongoEventStoreException>().WithMessage("*must store more than the identifier*");
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    public async Task ErasePersonalDataAsync_ReadModelRemovedDuringErasure_ThrowsAndChangesNothing()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 2);
        var checkpoints = await context.ReadRawCheckpointsAsync(aggregateId);
        ((MongoEventStore<LedgerAggregate>)context.Store).AfterReadModelRead = ct => GetReadModels(context).DeleteManyAsync(new BsonDocument(), ct);

        var act = () => context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        await act.Should().ThrowAsync<MongoEventStoreException>().WithMessage("*removed during the erasure*");
        (await context.CountEventsAsync(aggregateId)).Should().Be(2);
        (await context.FindEventAsync(aggregateId, 1))[MemoPath].AsString.Should().Be("monthly fee");
        (await context.ReadRawCheckpointsAsync(aggregateId)).Should().Equal(checkpoints);
        (await context.ReadModelExistsAsync(aggregateId)).Should().BeFalse();
    }

    [Test]
    public async Task ErasePersonalDataAsync_ReadModelRepairedDuringErasure_UsesRepairedValues()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1);
        var created = (await context.ReadRawReadModelAsync(aggregateId))["CreatedUtc"];
        await GetReadModels(context).UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("CreatedUtc", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        ((MongoEventStore<LedgerAggregate>)context.Store).AfterReadModelRead =
            ct => GetReadModels(context).UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("CreatedUtc", created), cancellationToken: ct);

        await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket"));

        (await context.ReadRawReadModelAsync(aggregateId))["CreatedUtc"].Should().Be(created);
    }

    [Test]
    public async Task RebuildAsync_CreationTimeStoredAsString_IsConsistentAfterwards()
    {
        var context = await RebuildStoreContext<StringDateAggregate>.CreateAsync(_container,
                                                                                 es => es.WithEvent<StringDateObservedEvent>("StringDateObserved")
                                                                                         .WithCollectionPrefix("StringDates")
                                                                                         .WithCheckpoints(1)
                                                                                         .WithIntegrityProtection());
        _contexts.Add(context);
        var aggregateId = Guid.NewGuid();
        await context.Store.AppendEventsAsync([
            new StringDateObservedEvent
            {
                AggregateId = aggregateId
            }
        ]);
        await context.Store.AppendEventsAsync([
            new StringDateObservedEvent
            {
                AggregateId = aggregateId
            }
        ]);
        await context.ReadModels.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("Observed", new BsonArray()));

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);
        var result = await context.GetRequiredService<DerivedDataVerifier<StringDateAggregate>>().VerifyAsync(aggregateId);

        aggregate.Should().NotBeNull();
        aggregate.Observed.Should().Equal(aggregate.CreatedUtc, aggregate.CreatedUtc);
        aggregate.CreatedUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        result.IsConsistent.Should().BeTrue();
    }

    [Test]
    public async Task RebuildAsync_DamagedDerivedData_IsConsistentAndChangesNoEvents([Values] Boolean erased)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 5);
        if (erased)
        {
            await context.Eraser.ErasePersonalDataAsync(aggregateId, new ErasureRequest("ticket", [2]));
        }

        var events = await context.Events.Find(new BsonDocument()).Sort(new BsonDocument("Version", 1)).ToListAsync();
        await GetReadModels(context).UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("Memos", new BsonArray()));
        await GetCheckpoints(context).UpdateOneAsync(new BsonDocument("_id.Version", 2),
                                                     Builders<BsonDocument>.Update.Set("State.Balance", 0).Set("Revision", 1L).Unset("_chainHash"));
        await GetCheckpoints(context).UpdateOneAsync(new BsonDocument("_id.Version", 4), Builders<BsonDocument>.Update.Set("_chainHash", new Byte[32]));
        var verifier = context.ServiceProvider.GetRequiredService<DerivedDataVerifier<LedgerAggregate>>();
        var damaged = await verifier.VerifyAsync(aggregateId);

        await context.ServiceProvider.GetRequiredService<IDerivedDataRebuilder<LedgerAggregate>>().RebuildAsync(aggregateId);

        damaged.ReadModel.Should().Be(ReadModelStatus.Differs);
        damaged.Checkpoints.Should().OnlyContain(c => !c.IsConsistent);
        var result = await verifier.VerifyAsync(aggregateId);
        result.IsConsistent.Should().BeTrue();
        result.Checkpoints.Should().HaveCount(2).And.OnlyContain(c => c.HashStatus == CheckpointHashStatus.Matches);
        (await context.Events.Find(new BsonDocument()).Sort(new BsonDocument("Version", 1)).ToListAsync()).Should().Equal(events);
        (await context.ReadRawReadModelAsync(aggregateId)).Contains("_rebuildId").Should().BeTrue();
    }

    [Test]
    public async Task VerifyAsync_ForeignElementInReadModel_StillDiffers()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1);
        await context.ServiceProvider.GetRequiredService<IDerivedDataRebuilder<LedgerAggregate>>().RebuildAsync(aggregateId);
        await GetReadModels(context).UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("_foreign", 1));

        var result = await context.ServiceProvider.GetRequiredService<DerivedDataVerifier<LedgerAggregate>>().VerifyAsync(aggregateId);

        result.ReadModel.Should().Be(ReadModelStatus.Differs);
    }

    private static async Task<Guid> AppendAsync(LedgerStoreContext context, Int32 eventCount)
    {
        var aggregateId = Guid.NewGuid();
        for (var version = 1; version <= eventCount; version++)
        {
            await context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(aggregateId, version)]);
        }

        return aggregateId;
    }

    private static IMongoCollection<BsonDocument> GetCheckpoints(LedgerStoreContext context)
        => context.MongoHelper.Database.GetCollection<BsonDocument>(context.Options.CheckpointCollectionName);

    private static IMongoCollection<BsonDocument> GetReadModels(LedgerStoreContext context)
        => context.MongoHelper.Database.GetCollection<BsonDocument>(context.Options.ReadModelCollectionName);

    private async Task<LedgerStoreContext> CreateContextAsync()
    {
        var context = await LedgerStoreContext.CreateAsync(_container, configureOptions: options => options.CheckpointInterval = 2, personalData: true);
        _contexts.Add(context);
        return context;
    }
}
