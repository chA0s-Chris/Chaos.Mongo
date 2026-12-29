// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using NUnit.Framework;
using System.Collections.Concurrent;
using Testcontainers.MongoDb;

/// <summary>
/// Covers the rebuild of all aggregates of a store. <see cref="DerivedDataRebuilderIntegrationTests"/> covers how one
/// aggregate is rebuilt.
/// </summary>
[Category("Integration")]
public class StoreRebuildIntegrationTests
{
    private readonly List<IAsyncDisposable> _contexts = [];
    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer()
    {
        _container = await MongoDbTestContainer.StartContainerAsync();
        RebuildMappings.Register();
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
    public async Task FindNextAsync_NoServerAvailable_Throws()
    {
        var context = await CreateContextAsync();
        using var client = new MongoClient("mongodb://localhost:1/?serverSelectionTimeoutMS=200");
        var streamIds = new StoredStreamIds<TallyAggregate>(client.GetDatabase("unreachable"), context.Options.EventsCollectionName);

        var act = () => streamIds.FindNextAsync(null, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Test]
    public async Task FindNextAsync_ReadPreferenceSecondary_ReadsFromPrimary()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, CreateId(1));
        var commands = new ConcurrentQueue<BsonDocument>();
        var settings = MongoClientSettings.FromConnectionString(_container.GetConnectionString());
        settings.ReadPreference = ReadPreference.Secondary;
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.CommandName == "find")
            {
                commands.Enqueue(e.Command.DeepClone().AsBsonDocument);
            }
        });
        using var client = new MongoClient(settings);
        var streamIds = new StoredStreamIds<TallyAggregate>(client.GetDatabase(context.Database.DatabaseNamespace.DatabaseName),
                                                            context.Options.EventsCollectionName);

        var stored = await streamIds.FindNextAsync(null, CancellationToken.None);

        stored.Should().NotBeNull();
        streamIds.TryRead(stored, out var aggregateId).Should().BeTrue();
        aggregateId.Should().Be(CreateId(1));

        // The server never sees "primary" on a direct connection, where the driver sends "primaryPreferred" instead.
        var command = commands.Should().ContainSingle().Which;
        command.GetValue("$readPreference", new BsonDocument("mode", "primary"))["mode"].AsString.Should().StartWith("primary");
    }

    [Test]
    public async Task RebuildAllAsync_CancelledByCallerDuringRebuild_EndsRunAndKeepsData()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, CreateId(1));
        await CorruptAsync(context);
        var before = await context.ReadAllAsync();
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        context.Rebuilder.EventsReplayed = CancelRebuild(cancellation);

        var act = () => context.Rebuilder.RebuildAllAsync(cancellationToken: cancellationToken).ToListAsync().AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    public async Task RebuildAllAsync_CancelledRun_ContinuesAfterLastReportedAggregate()
    {
        var context = await CreateContextAsync();
        Guid[] ids = [CreateId(1), CreateId(2), CreateId(3)];
        foreach (var id in ids)
        {
            await AppendAsync(context, id);
        }

        await CorruptAsync(context);
        var reported = new List<Guid>();
        var act = () => RebuildUntilFirstResultAsync(context, reported);
        await act.Should().ThrowAsync<OperationCanceledException>();
        reported.Should().Equal(ids[0]);
        (await ReadTotalsAsync(context)).Should().Equal(30, 999, 999);

        var results = await context.Rebuilder.RebuildAllAsync(reported[^1]).ToListAsync();

        results.Select(r => r.AggregateId).Should().Equal(ids[1], ids[2]);
        results.Should().OnlyContain(r => r.Succeeded);
        (await ReadTotalsAsync(context)).Should().Equal(30, 30, 30);
    }

    [Test]
    public async Task RebuildAllAsync_CancellationNotRequestedByCaller_ReportsItAndContinues()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, CreateId(1));
        await AppendAsync(context, CreateId(2));
        var rebuilds = 0;
        context.Rebuilder.EventsReplayed = _ => ++rebuilds == 1 ? throw new OperationCanceledException() : Task.CompletedTask;

        var results = await context.Rebuilder.RebuildAllAsync().ToListAsync();

        results.Select(r => r.Succeeded).Should().Equal(false, true);
        results[0].Error.Should().BeOfType<OperationCanceledException>();
    }

    [Test]
    public async Task RebuildAllAsync_EmptyIdGiven_StartsAfterIt()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, Guid.Empty);
        await AppendAsync(context, CreateId(1));

        var all = await context.Rebuilder.RebuildAllAsync().ToListAsync();
        var remaining = await context.Rebuilder.RebuildAllAsync(Guid.Empty).ToListAsync();

        all.Select(r => r.AggregateId).Should().Equal(Guid.Empty, CreateId(1));
        remaining.Select(r => r.AggregateId).Should().Equal(CreateId(1));
    }

    [Test]
    public async Task RebuildAllAsync_EmptyStore_ReportsNothing()
    {
        var context = await CreateContextAsync();

        (await context.Rebuilder.RebuildAllAsync().ToListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task RebuildAllAsync_ErrorOfWholeStore_EndsRunAndKeepsData()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, CreateId(1));
        await AppendAsync(context, CreateId(2));
        await CorruptAsync(context);
        var before = await context.ReadAllAsync();
        var rebuilds = 0;
        context.Rebuilder.EventsReplayed = _ =>
        {
            rebuilds++;
            throw new TimeoutException("no server");
        };

        var act = () => context.Rebuilder.RebuildAllAsync().ToListAsync().AsTask();

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("no server");
        rebuilds.Should().Be(1);
        context.Logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message.Should().Contain(CreateId(1).ToString());
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    [Test]
    public async Task RebuildAllAsync_FailingAggregate_ReportsErrorKeepsItsDataAndContinues([Values("validation", "application", null)] String? failure)
    {
        var context = await CreateContextAsync();
        Guid[] ids = [CreateId(1), CreateId(2), CreateId(3)];
        foreach (var id in ids)
        {
            await AppendAsync(context, id);
        }

        await CorruptAsync(context);
        var secondEvent = new BsonDocument
        {
            { "AggregateId", Stored(ids[1]) },
            { "Version", 2L }
        };
        if (failure is null)
        {
            await context.Events.DeleteOneAsync(secondEvent);
        }
        else
        {
            await context.Events.UpdateOneAsync(secondEvent, Builders<BsonDocument>.Update.Set("Failure", failure));
        }

        var before = await ReadDerivedDataAsync(context, ids[1]);

        var results = await context.Rebuilder.RebuildAllAsync().ToListAsync();

        results.Select(r => r.AggregateId).Should().Equal(ids);
        results.Select(r => r.Succeeded).Should().Equal(true, false, true);
        results[0].Error.Should().BeNull();
        if (failure == "application")
        {
            results[1].Error.Should().BeOfType<TimeoutException>().Which.Message.Should().Be(failure);
        }
        else
        {
            results[1].Error.Should().BeAssignableTo<MongoEventStoreException>().Which.AggregateId.Should().Be(ids[1]);
        }

        (await ReadDerivedDataAsync(context, ids[1])).Should().Equal(before).And.HaveCount(2);
        (await ReadTotalsAsync(context)).Should().Equal(30, 999, 30);
    }

    [Test]
    public async Task RebuildAllAsync_ForeignAggregateIds_SkipsThemAndLogsThoseOfSameType()
    {
        var context = await CreateContextAsync();
        await AppendAsync(context, CreateId(1));
        await AppendAsync(context, CreateId(3));
        await InsertForeignEventsAsync(context,
                                       new BsonBinaryData(CreateId(2), GuidRepresentation.JavaLegacy),
                                       new BsonBinaryData([1, 2, 3]),
                                       new BsonArray
                                       {
                                           Stored(CreateId(2))
                                       },
                                       CreateId(2).ToString(),
                                       BsonNull.Value);
        await InsertEventWithShortIdAsync(context);

        var results = await context.Rebuilder.RebuildAllAsync().ToListAsync();

        results.Select(r => r.AggregateId).Should().BeEquivalentTo([CreateId(1), CreateId(3)]);
        results.Should().OnlyContain(r => r.Succeeded);
        context.Logger.Entries.Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Warning && e.Message.Contains("Tallies_Events"));
        context.Logger.Entries.Should().ContainSingle(e => e.Message.Contains($"Binary 0x0F00000004{new String('0', 30)}"));
    }

    [Test]
    public async Task RebuildAllAsync_MappingWithStringIds_VisitsAllInStoredOrder()
    {
        var context = await RebuildStoreContext<StringIdAggregate>.CreateAsync(_container,
                                                                               es => es.WithEvent<StringIdCountedEvent>("StringIdCounted")
                                                                                       .WithCollectionPrefix("Mapped"));
        _contexts.Add(context);
        Guid[] ids = [CreateId(1), CreateId(2), CreateId(3)];
        foreach (var id in ids)
        {
            await context.Store.AppendEventsAsync([
                new StringIdCountedEvent
                {
                    AggregateId = id
                }
            ]);
        }

        await context.ReadModels.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await InsertForeignEventsAsync(context,
                                       "not an identifier",
                                       CreateId(2).ToString("B"),
                                       new BsonArray
                                       {
                                           CreateId(9).ToString()
                                       },
                                       Stored(ids[1]));

        var all = await context.Rebuilder.RebuildAllAsync().ToListAsync();
        var remaining = await context.Rebuilder.RebuildAllAsync(ids[0]).ToListAsync();

        all.Should().OnlyContain(r => r.Succeeded);
        all.Select(r => r.AggregateId).Should().Equal(ids);
        remaining.Select(r => r.AggregateId).Should().Equal(ids[1], ids[2]);
        (await context.ReadModels.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
        context.Logger.Entries.Where(e => e.Message.Contains("not an identifier")).Should().HaveCount(2);
    }

    [Test]
    public async Task RebuildAllAsync_SeveralAggregates_ReportsEachOnceItIsRebuilt()
    {
        var context = await CreateContextAsync();
        Guid[] ids = [CreateId(1), CreateId(2), CreateId(3)];
        foreach (var id in ids)
        {
            await AppendAsync(context, id);
        }

        await CorruptAsync(context);
        await context.ReadModels.DeleteOneAsync(new BsonDocument("_id", Stored(ids[1])));
        await context.ReadModels.InsertOneAsync(new BsonDocument("_id", Stored(CreateId(4))));
        var rebuilt = new List<Int64>();

        await foreach (var result in context.Rebuilder.RebuildAllAsync())
        {
            result.Error.Should().BeNull();
            result.Succeeded.Should().BeTrue();
            result.AggregateId.Should().Be(ids[rebuilt.Count]);
            rebuilt.Add(await context.ReadModels.CountDocumentsAsync(new BsonDocument("_rebuildId", new BsonDocument("$exists", true))));
        }

        rebuilt.Should().Equal(1, 2, 3);
        foreach (var id in ids)
        {
            var aggregate = await context.Repository.GetAsync(id);
            aggregate.Should().NotBeNull();
            aggregate.Total.Should().Be(30);
        }

        (await context.Checkpoints.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(c => c["State"]["Total"].ToInt64() == 30);
        (await context.ReadModels.Find(new BsonDocument("_id", Stored(CreateId(4)))).SingleAsync()).ElementCount.Should().Be(1);
    }

    [Test]
    public async Task RebuildAllAsync_UnsuitableMapping_ThrowsAndKeepsData()
    {
        var context = await RebuildStoreContext<StrictAggregate>.CreateAsync(_container,
                                                                             es => es.WithEvent<StrictCountedEvent>("StrictCounted")
                                                                                     .WithCollectionPrefix("Mapped"));
        _contexts.Add(context);
        await context.Store.AppendEventsAsync([
            new StrictCountedEvent
            {
                AggregateId = CreateId(1)
            }
        ]);
        var before = await context.ReadAllAsync();

        var act = () => context.Rebuilder.RebuildAllAsync().ToListAsync().AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await context.ReadAllAsync()).Should().Equal(before);
    }

    private static async Task AppendAsync(RebuildStoreContext<TallyAggregate> context, Guid aggregateId)
    {
        foreach (var amount in new[]
                 {
                     1,
                     2
                 })
        {
            await context.Store.AppendEventsAsync([
                new TallyCountedEvent
                {
                    AggregateId = aggregateId,
                    Amount = amount
                }
            ]);
        }
    }

    private static Func<CancellationToken, Task> CancelRebuild(CancellationTokenSource cancellation)
        => async ct =>
        {
            await cancellation.CancelAsync();
            ct.ThrowIfCancellationRequested();
        };

    private static async Task CorruptAsync(RebuildStoreContext<TallyAggregate> context)
    {
        await context.ReadModels.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("Total", 999L));
        await context.Checkpoints.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("State.Total", 999L));
    }

    private static Guid CreateId(Byte number) => new($"{number:x2}000000-0000-7000-8000-000000000000");

    /// <summary>
    /// Inserts an event whose UUID has only 15 bytes. The driver throws when it reads the value, and MongoDB sorts it before
    /// every valid UUID.
    /// </summary>
    private static Task InsertEventWithShortIdAsync(RebuildStoreContext<TallyAggregate> context)
    {
        Byte[] fields =
        [
            0x05, .. "AggregateId"u8, 0x00, .. BitConverter.GetBytes(15), 0x04, .. new Byte[15],
            0x12, .. "Version"u8, 0x00, .. BitConverter.GetBytes(1L)
        ];
        return context.Database.GetCollection<RawBsonDocument>(context.Options.EventsCollectionName)
                      .InsertOneAsync(new RawBsonDocument([.. BitConverter.GetBytes(fields.Length + 5), .. fields, 0x00]));
    }

    private static Task InsertForeignEventsAsync<TAggregate>(RebuildStoreContext<TAggregate> context, params BsonValue[] aggregateIds)
        where TAggregate : class, IAggregate, new()
        => context.Events.InsertManyAsync(aggregateIds.Select(id => new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "AggregateId", id },
            { "Version", 1L }
        }));

    private static async Task<List<BsonDocument>> ReadDerivedDataAsync(RebuildStoreContext<TallyAggregate> context, Guid aggregateId)
        => (await context.ReadDerivedDataAsync())
           .Where(d => d["_id"] == Stored(aggregateId) || (d["_id"] is BsonDocument id && id["AggregateId"] == Stored(aggregateId)))
           .ToList();

    private static async Task<List<Int64>> ReadTotalsAsync(RebuildStoreContext<TallyAggregate> context)
        => (await context.ReadModels.Find(FilterDefinition<BsonDocument>.Empty).Sort(new BsonDocument("_id", 1)).ToListAsync())
           .Select(d => d["Total"].ToInt64())
           .ToList();

    /// <summary>
    /// Cancels the run through the token of the enumeration once the first aggregate was reported.
    /// </summary>
    private static async Task RebuildUntilFirstResultAsync(RebuildStoreContext<TallyAggregate> context, List<Guid> reported)
    {
        using var cancellation = new CancellationTokenSource();
        await foreach (var result in context.Rebuilder.RebuildAllAsync().WithCancellation(cancellation.Token))
        {
            reported.Add(result.AggregateId);
            await cancellation.CancelAsync();
        }
    }

    private static BsonBinaryData Stored(Guid aggregateId) => new(aggregateId, GuidRepresentation.Standard);

    private async Task<RebuildStoreContext<TallyAggregate>> CreateContextAsync()
    {
        var context = await RebuildStoreContext<TallyAggregate>.CreateAsync(_container,
                                                                            es => es.WithEvent<TallyCountedEvent>("TallyCounted")
                                                                                    .WithEvent<TallyViewedEvent>("TallyViewed")
                                                                                    .WithCollectionPrefix("Tallies")
                                                                                    .WithCheckpoints(2));
        _contexts.Add(context);
        return context;
    }
}
