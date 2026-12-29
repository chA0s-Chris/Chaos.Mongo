// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.TestSupport;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// Covers the rebuild of one aggregate in an unprotected store. <see cref="ProtectedRebuildIntegrationTests"/> covers
/// protected stores, and <see cref="RebuildConcurrencyIntegrationTests"/> covers concurrent writes.
/// </summary>
[Category("Integration")]
public class DerivedDataRebuilderIntegrationTests
{
    private static readonly DateTime CreatedUtc = new(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private readonly List<IAsyncDisposable> _contexts = [];
    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
    {
        _container = await MongoDbTestContainer.StartContainerAsync();
        RegisterMappings();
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
    public async Task AppendEventsAsync_AggregateStoresOwnMarkerElement_KeepsIt([Values] Boolean bulkWrite)
    {
        var context = await CreateMappedContextAsync<OwnMarkerAggregate, OwnMarkerCountedEvent>(bulkWrite);
        var aggregateId = Guid.NewGuid();

        for (var count = 0; count < 2; count++)
        {
            await context.Store.AppendEventsAsync([
                new OwnMarkerCountedEvent
                {
                    AggregateId = aggregateId
                }
            ]);
        }

        var readModel = await context.ReadModels.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        readModel["_rebuildId"].AsString.Should().Be("own");
        readModel["Count"].ToInt64().Should().Be(2);
    }

    [Test]
    public async Task AppendEventsAsync_AfterRebuild_AppendsAndRemovesMarker([Values] Boolean bulkWrite)
    {
        var context = await CreateContextAsync(bulkWrite: bulkWrite);
        var aggregateId = await AppendAsync(context, 1, 2, 3);
        await context.Rebuilder.RebuildAsync(aggregateId);
        var marked = await ReadReadModelAsync(context);

        var aggregate = await context.Store.AppendEventsAsync([Count(aggregateId, 4)]);

        marked["_rebuildId"].AsBsonBinaryData.SubType.Should().Be(BsonBinarySubType.UuidStandard);
        aggregate.Total.Should().Be(100);
        var readModel = await ReadReadModelAsync(context);
        readModel.Contains("_rebuildId").Should().BeFalse();
        readModel["Total"].ToInt64().Should().Be(100);
        (await context.Checkpoints.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
            .Should().OnlyContain(c => !c["State"].AsBsonDocument.Contains("_rebuildId")).And.HaveCount(2);
    }

    [Test]
    public async Task RebuildAsync_AggregateWithEmptyId_RebuildsIt()
    {
        var context = await CreateContextAsync();
        await context.Store.AppendEventsAsync([Count(Guid.Empty, 1)]);
        await context.ReadModels.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);

        var aggregate = await context.Rebuilder.RebuildAsync(Guid.Empty);

        Proven(aggregate).Total.Should().Be(10);
        Proven(await context.Repository.GetAsync(Guid.Empty)).Total.Should().Be(10);
    }

    [Test]
    public async Task RebuildAsync_ChangedExecute_ReplacesReadModelAndExistingCheckpoints([Values] Boolean checkpointsEnabled)
    {
        var databaseName = TestDatabases.NewName("RebuildTestDb");
        var old = await RebuildStoreContext<OldTallyAggregate>.CreateAsync(_container,
                                                                           es => es.WithEvent<OldTallyCountedEvent>("TallyCounted")
                                                                                   .WithEvent<OldTallyViewedEvent>("TallyViewed")
                                                                                   .WithCollectionPrefix("Tallies")
                                                                                   .WithCheckpoints(2),
                                                                           databaseName);
        _contexts.Add(old);
        var aggregateId = Guid.NewGuid();
        await old.Store.AppendEventsAsync([OldCount(aggregateId, 1)]);
        await old.Store.AppendEventsAsync([
            OldCount(aggregateId, 2), new OldTallyViewedEvent
            {
                AggregateId = aggregateId
            }
        ]);
        await old.Store.AppendEventsAsync([OldCount(aggregateId, 3)]);
        await old.Store.AppendEventsAsync([OldCount(aggregateId, 4)]);
        await old.Store.AppendEventsAsync([OldCount(aggregateId, 5)]);
        var created = Proven(await old.Repository.GetAsync(aggregateId)).CreatedUtc;
        var context = await CreateContextAsync(databaseName, checkpointsEnabled: checkpointsEnabled);
        var eventsBefore = await context.Events.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        var expected = new TallyAggregate
        {
            Id = aggregateId,
            CreatedUtc = created,
            Revision = 5,
            Version = 6,
            Total = 150
        };
        aggregate.Should().BeEquivalentTo(expected);
        (await context.Repository.GetAsync(aggregateId)).Should().BeEquivalentTo(expected);
        var checkpoints = await ReadCheckpointsAsync(context);
        checkpoints.Select(c => (c["_id"]["Version"].ToInt64(), c["Revision"].ToInt64(), c["State"]["Total"].ToInt64()))
                   .Should().Equal((2, 2, 30), (5, 4, 100));
        checkpoints.Should().OnlyContain(c => c["State"]["CreatedUtc"].ToUniversalTime() == created);
        (await context.Events.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).Should().Equal(eventsBefore);
    }

    [Test]
    public async Task RebuildAsync_CheckpointsWithReorderedIdentifier_RebuildsEveryDocument([Values] Boolean besideOriginal)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2);
        await AddReorderedCheckpointAsync(context.Checkpoints, besideOriginal);
        await context.Checkpoints.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("State.Total", 999L));

        await context.Rebuilder.RebuildAsync(aggregateId);

        (await ReadCheckpointsAsync(context)).Select(c => c["State"]["Total"].ToInt64()).Should().HaveCount(besideOriginal ? 2 : 1).And.OnlyContain(t => t == 30);
    }

    [Test]
    public async Task RebuildAsync_ClientPrefersSecondaries_ReadsFromPrimary()
    {
        var context = await CreateContextAsync(readPreference: ReadPreference.SecondaryPreferred);
        var aggregateId = await AppendAsync(context, 1);

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(aggregate).Total.Should().Be(10);
    }

    [Test]
    [TestCase(CreationTimeSource.ReadModel)]
    [TestCase(CreationTimeSource.EarliestCheckpoint)]
    [TestCase(CreationTimeSource.LaterCheckpoint)]
    [TestCase(CreationTimeSource.FirstEvent)]
    public async Task RebuildAsync_CreationTimes_UsesFirstReadableSourceForAllDerivedData(CreationTimeSource source)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3, 4);
        await context.Events.UpdateOneAsync(new BsonDocument("Version", 1), Builders<BsonDocument>.Update.Set("CreatedUtc", CreatedUtc.AddDays(4)));
        await SetCreatedUtcAsync(context.ReadModels, new BsonDocument(), "CreatedUtc", CreatedUtc.AddDays(1), source == CreationTimeSource.ReadModel);
        await SetCreatedUtcAsync(context.Checkpoints,
                                 new BsonDocument("_id.Version", 2),
                                 "State.CreatedUtc",
                                 CreatedUtc.AddDays(2),
                                 source <= CreationTimeSource.EarliestCheckpoint);
        await SetCreatedUtcAsync(context.Checkpoints,
                                 new BsonDocument("_id.Version", 4),
                                 "State.CreatedUtc",
                                 CreatedUtc.AddDays(3),
                                 source <= CreationTimeSource.LaterCheckpoint);

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        var expected = CreatedUtc.AddDays((Int32)source);
        Proven(aggregate).CreatedUtc.Should().Be(expected);
        (await ReadReadModelAsync(context))["CreatedUtc"].ToUniversalTime().Should().Be(expected);
        (await ReadCheckpointsAsync(context)).Select(c => c["State"]["CreatedUtc"].ToUniversalTime()).Should().Equal(expected, expected);
    }

    [Test]
    public async Task RebuildAsync_ExecuteAssignsCreationTime_StoresItLikeOtherState()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2);
        var original = Proven(await context.Repository.GetAsync(aggregateId)).CreatedUtc;
        await context.Store.AppendEventsAsync(
        [
            new TallyCountedEvent
            {
                AggregateId = aggregateId,
                StartedUtc = CreatedUtc
            }
        ]);
        await context.ReadModels.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("CreatedUtc", original));

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(aggregate).CreatedUtc.Should().Be(CreatedUtc);
        Proven(await context.Repository.GetAsync(aggregateId)).CreatedUtc.Should().Be(CreatedUtc);
        (await ReadCheckpointsAsync(context)).Should().ContainSingle().Which["State"]["CreatedUtc"].ToUniversalTime().Should().Be(original);
    }

    [Test]
    public async Task RebuildAsync_ExecuteThrows_PropagatesAndChangesNothing([Values("validation", "application")] String failure)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3);
        await context.Checkpoints.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("State.Total", 999L));
        await context.Events.UpdateOneAsync(new BsonDocument("Version", 3), Builders<BsonDocument>.Update.Set("Failure", failure));
        var before = await context.ReadAllAsync();

        var act = () => context.Rebuilder.RebuildAsync(aggregateId);

        if (failure == "validation")
        {
            AssertNamesStream((await act.Should().ThrowAsync<MongoEventValidationException>()).Which, aggregateId);
        }
        else
        {
            await act.Should().ThrowAsync<TimeoutException>().WithMessage(failure);
        }

        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    [TestCase(Defect.GapInEvents, "*version 3*has revision 3 instead of 2*")]
    [TestCase(Defect.FirstEventMissing, "*version 2*has revision 2 instead of 1*")]
    [TestCase(Defect.OnlyObservationalEvents, "*no event that changes state*")]
    [TestCase(Defect.OnlyEventAtVersionZero, "*event at version 0*versions start at 1*")]
    [TestCase(Defect.ExtraEventAtVersionZero, "*event at version 0*versions start at 1*")]
    [TestCase(Defect.LastStateChangeMissing, "*last event records revision 4*ends at revision 3*")]
    [TestCase(Defect.ReadModelWithoutEvents, "*no events, but a read model or checkpoint exists*")]
    [TestCase(Defect.CheckpointWithoutEvents, "*no events, but a read model or checkpoint exists*")]
    [TestCase(Defect.CheckpointAtObservationalEvent, "*checkpoint at version 5*no state-changing event*")]
    [TestCase(Defect.CheckpointAfterLastEvent, "*checkpoint at version 9*no state-changing event*")]
    [TestCase(Defect.CheckpointBetweenEvents, "*checkpoint at version 0*no state-changing event*")]
    [TestCase(Defect.CheckpointWithUnreadableVersion, "*checkpoint*no readable version*")]
    [TestCase(Defect.ReadModelVersionAhead, "*version 7 and revision 4*ends at version 4 and revision 4*")]
    [TestCase(Defect.ReadModelRevisionAhead, "*version 4 and revision 7*ends at version 4 and revision 4*")]
    public async Task RebuildAsync_IncompleteStream_ThrowsAndChangesNothing(Defect defect, String message)
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3, 4);
        await context.Store.AppendEventsAsync([
            new TallyViewedEvent
            {
                AggregateId = aggregateId
            }
        ]);
        await DamageAsync(context, defect);
        var before = await context.ReadAllAsync();

        var act = () => context.Rebuilder.RebuildAsync(aggregateId);

        AssertNamesStream((await act.Should().ThrowAsync<MongoEventStoreException>().WithMessage(message)).Which, aggregateId);
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    public async Task RebuildAsync_LegacyStream_StoresRevisions()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3);
        await context.Events.UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Unset("Revision"));
        await context.ReadModels.UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Unset("Revision").Set("Total", 999L));
        await context.Checkpoints.UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Unset("Revision").Unset("State.Revision"));
        await context.Store.AppendEventsAsync([
            new TallyViewedEvent
            {
                AggregateId = aggregateId
            }
        ]);

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(aggregate).Total.Should().Be(60);
        (await ReadReadModelAsync(context))["Revision"].ToInt64().Should().Be(3);
        var checkpoint = (await ReadCheckpointsAsync(context)).Should().ContainSingle().Which;
        checkpoint["Revision"].ToInt64().Should().Be(2);
        checkpoint["State"]["Revision"].ToInt64().Should().Be(2);
    }

    [Test]
    public async Task RebuildAsync_MappingWithStringIdsAndOtherElementNames_FindsAndReplacesStoredData()
    {
        var context = await CreateMappedContextAsync<StringIdAggregate, StringIdCountedEvent>();
        var aggregateId = Guid.NewGuid();
        for (var count = 0; count < 2; count++)
        {
            await context.Store.AppendEventsAsync([
                new StringIdCountedEvent
                {
                    AggregateId = aggregateId
                }
            ]);
        }

        await context.ReadModels.UpdateOneAsync(new BsonDocument("_id", aggregateId.ToString()),
                                                Builders<BsonDocument>.Update.Set("created", CreatedUtc).Set("Count", 999L));
        await context.Checkpoints.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("State.Count", 999L));

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(aggregate).CreatedUtc.Should().Be(CreatedUtc);
        var readModel = await context.ReadModels.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        readModel["_id"].AsString.Should().Be(aggregateId.ToString());
        readModel["Count"].ToInt64().Should().Be(2);
        readModel["created"].ToUniversalTime().Should().Be(CreatedUtc);
        var checkpoint = await context.Checkpoints.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        checkpoint["State"]["Count"].ToInt64().Should().Be(2);
        Proven(await context.Store.AppendEventsAsync([
            new StringIdCountedEvent
            {
                AggregateId = aggregateId
            }
        ])).Count.Should().Be(3);
    }

    [Test]
    public async Task RebuildAsync_MissingReadModel_RestoresItSoAppendsWorkAgain()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3);
        await context.ReadModels.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        var append = () => context.Store.AppendEventsAsync([Count(aggregateId, 4)]);
        await append.Should().ThrowAsync<MongoEventStoreException>();

        var aggregate = await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(aggregate).Total.Should().Be(60);
        (await append()).Total.Should().Be(100);
    }

    [Test]
    public async Task RebuildAsync_StoredChainHashOfUnsealedEvent_RemovesIt()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2);
        await context.Checkpoints.UpdateOneAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("_chainHash", new Byte[32]));

        await context.Rebuilder.RebuildAsync(aggregateId);

        (await ReadCheckpointsAsync(context)).Should().ContainSingle().Which.Contains("_chainHash").Should().BeFalse();
    }

    [Test]
    public async Task RebuildAsync_UnknownAggregate_ReturnsNullAndWritesNothing()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, 1);
        var before = await context.ReadAllAsync();

        var aggregate = await context.Rebuilder.RebuildAsync(Guid.NewGuid());

        aggregate.Should().BeNull();
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    public async Task RebuildAsync_UnreadableStates_ReplacesThem()
    {
        var context = await CreateContextAsync();
        var aggregateId = await AppendAsync(context, 1, 2, 3, 4);
        await context.ReadModels.UpdateOneAsync(new BsonDocument(),
                                                Builders<BsonDocument>.Update.Set("Total", "not a number").Set("Version", "unknown").Unset("Revision"));
        await context.Checkpoints.UpdateOneAsync(new BsonDocument("_id.Version", 2), Builders<BsonDocument>.Update.Set("State", "not a document"));
        await context.Checkpoints.UpdateOneAsync(new BsonDocument("_id.Version", 4), Builders<BsonDocument>.Update.Unset("State"));

        await context.Rebuilder.RebuildAsync(aggregateId);

        Proven(await context.Repository.GetAsync(aggregateId)).Total.Should().Be(100);
        Proven(await context.Repository.GetAtVersionAsync(aggregateId, 2)).Total.Should().Be(30);
        (await ReadCheckpointsAsync(context)).Select(c => c["State"]["Total"].ToInt64()).Should().Equal(30, 100);
    }

    [Test]
    public Task RebuildAsync_UnsuitableMapping_CapturingClassMap_ThrowsAndChangesNothing()
        => AssertUnsuitableAsync<CapturingAggregate, CapturingCountedEvent>("*collects unknown elements in the member Extra*");

    [Test]
    public Task RebuildAsync_UnsuitableMapping_CustomSerializer_ThrowsAndChangesNothing()
        => AssertUnsuitableAsync<CustomSerializerAggregate, CustomSerializerCountedEvent>("*custom serializer*");

    [Test]
    public Task RebuildAsync_UnsuitableMapping_OwnMarkerElement_ThrowsAndChangesNothing()
        => AssertUnsuitableAsync<OwnMarkerAggregate, OwnMarkerCountedEvent>("*stores the member Marker as '_rebuildId'*");

    [Test]
    public Task RebuildAsync_UnsuitableMapping_StrictClassMap_ThrowsAndChangesNothing()
        => AssertUnsuitableAsync<StrictAggregate, StrictCountedEvent>("*does not ignore unknown elements*");

    /// <summary>
    /// Stores the only checkpoint again with the fields of its identifier in the other order.
    /// </summary>
    internal static async Task AddReorderedCheckpointAsync(IMongoCollection<BsonDocument> checkpoints, Boolean besideOriginal)
    {
        var original = await checkpoints.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        var reordered = original.DeepClone().AsBsonDocument;
        reordered["_id"] = new BsonDocument(original["_id"].AsBsonDocument.Reverse());
        if (!besideOriginal)
        {
            await checkpoints.DeleteOneAsync(new BsonDocument("_id", original["_id"]));
        }

        await checkpoints.InsertOneAsync(reordered);
    }

    private static async Task<Guid> AppendAsync(RebuildStoreContext<TallyAggregate> context, params Int64[] amounts)
    {
        var aggregateId = Guid.NewGuid();
        foreach (var amount in amounts)
        {
            await context.Store.AppendEventsAsync([Count(aggregateId, amount)]);
        }

        return aggregateId;
    }

    private static void AssertNamesStream(MongoEventStoreException exception, Guid aggregateId)
    {
        exception.AggregateType.Should().Be<TallyAggregate>();
        exception.AggregateId.Should().Be(aggregateId);
    }

    private static TallyCountedEvent Count(Guid aggregateId, Int64 amount)
        => new()
        {
            AggregateId = aggregateId,
            Amount = amount
        };

    private static async Task DamageAsync(RebuildStoreContext<TallyAggregate> context, Defect defect)
    {
        var all = FilterDefinition<BsonDocument>.Empty;
        var update = Builders<BsonDocument>.Update;
        switch (defect)
        {
            case Defect.GapInEvents:
                await context.Events.DeleteOneAsync(new BsonDocument("Version", 2));
                break;
            case Defect.FirstEventMissing:
                await context.Events.DeleteOneAsync(new BsonDocument("Version", 1));
                break;
            case Defect.OnlyObservationalEvents:
                await context.Events.DeleteManyAsync(new BsonDocument("Version", new BsonDocument("$lt", 5)));
                await context.Checkpoints.DeleteManyAsync(all);
                break;
            case Defect.OnlyEventAtVersionZero:
                await context.Events.DeleteManyAsync(new BsonDocument("Version", new BsonDocument("$gt", 1)));
                await context.Events.UpdateOneAsync(all, update.Set("Version", 0L));
                await context.Checkpoints.DeleteManyAsync(all);
                await context.ReadModels.DeleteManyAsync(all);
                break;
            case Defect.ExtraEventAtVersionZero:
                var extra = await context.Events.Find(new BsonDocument("Version", 1)).SingleAsync();
                extra["_id"] = new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard);
                extra["Version"] = 0L;
                extra["Revision"] = 0L;
                await context.Events.InsertOneAsync(extra);
                break;
            case Defect.LastStateChangeMissing:
                await context.Events.DeleteOneAsync(new BsonDocument("Version", 4));
                await context.Checkpoints.DeleteManyAsync(all);
                await context.ReadModels.DeleteManyAsync(all);
                break;
            case Defect.ReadModelWithoutEvents:
                await context.Events.DeleteManyAsync(all);
                await context.Checkpoints.DeleteManyAsync(all);
                break;
            case Defect.CheckpointWithoutEvents:
                await context.Events.DeleteManyAsync(all);
                await context.ReadModels.DeleteManyAsync(all);
                break;
            case Defect.CheckpointAtObservationalEvent:
                await MoveLastCheckpointAsync(context, 5L);
                break;
            case Defect.CheckpointAfterLastEvent:
                await MoveLastCheckpointAsync(context, 9L);
                break;
            case Defect.CheckpointBetweenEvents:
                await MoveLastCheckpointAsync(context, 0L);
                break;
            case Defect.CheckpointWithUnreadableVersion:
                await MoveLastCheckpointAsync(context, "four");
                break;
            case Defect.ReadModelVersionAhead:
                await context.ReadModels.UpdateOneAsync(all, update.Set("Version", 7L));
                break;
            case Defect.ReadModelRevisionAhead:
                await context.ReadModels.UpdateOneAsync(all, update.Set("Revision", 7L));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect), defect, null);
        }
    }

    private static async Task MoveLastCheckpointAsync(RebuildStoreContext<TallyAggregate> context, BsonValue version)
    {
        var checkpoint = (await ReadCheckpointsAsync(context))[^1];
        await context.Checkpoints.DeleteOneAsync(new BsonDocument("_id", checkpoint["_id"]));
        checkpoint["_id"]["Version"] = version;
        await context.Checkpoints.InsertOneAsync(checkpoint);
    }

    private static OldTallyCountedEvent OldCount(Guid aggregateId, Int64 amount)
        => new()
        {
            AggregateId = aggregateId,
            Amount = amount
        };

    private static TAggregate Proven<TAggregate>(TAggregate? aggregate)
        where TAggregate : class
    {
        aggregate.Should().NotBeNull();
        return aggregate;
    }

    private static Task<List<BsonDocument>> ReadCheckpointsAsync(RebuildStoreContext<TallyAggregate> context)
        => context.Checkpoints.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id.Version", 1)).ToListAsync();

    private static Task<BsonDocument> ReadReadModelAsync(RebuildStoreContext<TallyAggregate> context)
        => context.ReadModels.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();

    /// <summary>
    /// Registers the class maps of the aggregates with a mapping of their own. Class maps are process-wide, and no other
    /// fixture uses these types.
    /// </summary>
    private static void RegisterMappings()
    {
        // Building a class map makes the driver cache its default Guid serializer for the whole process, so the one of the
        // event store must be registered first.
        MongoEventStoreSerializationSetup.EnsureGuidSerializer();
        var guidAsString = new GuidSerializer(BsonType.String);
        RegisterAggregate<StringIdAggregate>(true, cm =>
        {
            cm.MapIdMember(a => a.Id).SetSerializer(guidAsString);
            cm.GetMemberMap(a => a.CreatedUtc).SetElementName("created");
            cm.GetMemberMap(a => a.Revision).SetElementName("rev");
            cm.GetMemberMap(a => a.Version).SetElementName("ver");
        });
        BsonClassMap.TryRegisterClassMap<Event<StringIdAggregate>>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.SetIsRootClass(true);
            cm.MapIdMember(e => e.Id).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
            cm.GetMemberMap(e => e.AggregateId).SetSerializer(guidAsString);
        });

        BsonClassMap.TryRegisterClassMap<MappedAggregate>(cm =>
        {
            cm.AutoMap();
            cm.MapIdMember(a => a.Id).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
        });
        RegisterAggregate<StrictAggregate>(false);
        RegisterAggregate<CapturingAggregate>(false);
        RegisterAggregate<OwnMarkerAggregate>(true);
        RegisterAggregate<CustomSerializerAggregate>(true);
        BsonSerializer.TryRegisterSerializer(new CustomAggregateSerializer());
    }

    private static void RegisterAggregate<TAggregate>(Boolean ignoreExtraElements, Action<BsonClassMap<TAggregate>>? configure = null)
        where TAggregate : ICountingAggregate
        => BsonClassMap.TryRegisterClassMap<TAggregate>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(ignoreExtraElements);
            configure?.Invoke(cm);
        });

    private static Task SetCreatedUtcAsync(IMongoCollection<BsonDocument> collection, BsonDocument filter, String field, DateTime value, Boolean readable)
        => collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Set(field, readable ? (BsonValue)value : "unreadable"));

    private async Task AssertUnsuitableAsync<TAggregate, TEvent>(String message)
        where TAggregate : class, ICountingAggregate, new()
        where TEvent : MappedCountedEvent<TAggregate>, new()
    {
        var context = await CreateMappedContextAsync<TAggregate, TEvent>();
        var aggregateId = Guid.NewGuid();
        await context.Store.AppendEventsAsync([
            new TEvent
            {
                AggregateId = aggregateId
            }
        ]);
        await context.Store.AppendEventsAsync([
            new TEvent
            {
                AggregateId = aggregateId
            }
        ]);
        var before = await context.ReadAllAsync();

        var act = () => context.Rebuilder.RebuildAsync(aggregateId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        (await context.ReadAllAsync()).Should().Equal(before);
        Proven(await context.Repository.GetAsync(aggregateId)).Count.Should().Be(2);
    }

    private async Task<RebuildStoreContext<TallyAggregate>> CreateContextAsync(String? databaseName = null,
                                                                               Boolean checkpointsEnabled = true,
                                                                               Boolean bulkWrite = false,
                                                                               ReadPreference? readPreference = null)
    {
        var context = await RebuildStoreContext<TallyAggregate>.CreateAsync(_container,
                                                                            es =>
                                                                            {
                                                                                es.WithEvent<TallyCountedEvent>("TallyCounted")
                                                                                  .WithEvent<TallyViewedEvent>("TallyViewed")
                                                                                  .WithCollectionPrefix("Tallies");
                                                                                if (checkpointsEnabled)
                                                                                {
                                                                                    es.WithCheckpoints(2);
                                                                                }
                                                                            },
                                                                            databaseName,
                                                                            bulkWrite,
                                                                            readPreference);
        _contexts.Add(context);
        return context;
    }

    private async Task<RebuildStoreContext<TAggregate>> CreateMappedContextAsync<TAggregate, TEvent>(Boolean bulkWrite = false)
        where TAggregate : class, ICountingAggregate, new()
        where TEvent : MappedCountedEvent<TAggregate>
    {
        var context = await RebuildStoreContext<TAggregate>.CreateAsync(_container,
                                                                        es => es.WithEvent<TEvent>(typeof(TEvent).Name)
                                                                                .WithCollectionPrefix("Mapped")
                                                                                .WithCheckpoints(2),
                                                                        bulkWrite: bulkWrite);
        _contexts.Add(context);
        return context;
    }

    public enum CreationTimeSource
    {
        ReadModel = 1,
        EarliestCheckpoint = 2,
        LaterCheckpoint = 3,
        FirstEvent = 4
    }

    /// <summary>
    /// The ways in which stored data shows that events are missing.
    /// </summary>
    public enum Defect
    {
        GapInEvents,
        FirstEventMissing,
        OnlyObservationalEvents,
        OnlyEventAtVersionZero,
        ExtraEventAtVersionZero,
        LastStateChangeMissing,
        ReadModelWithoutEvents,
        CheckpointWithoutEvents,
        CheckpointAtObservationalEvent,
        CheckpointAfterLastEvent,
        CheckpointBetweenEvents,
        CheckpointWithUnreadableVersion,
        ReadModelVersionAhead,
        ReadModelRevisionAhead
    }
}
