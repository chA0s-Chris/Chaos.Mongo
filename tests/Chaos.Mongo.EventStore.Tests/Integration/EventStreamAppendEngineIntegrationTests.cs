// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using NUnit.Framework;
using Testcontainers.MongoDb;

/// <summary>
/// Covers how the append engine coordinates two streams of different stores in one transaction. The behavior of a
/// single stream is covered through <see cref="IEventStore{TAggregate}"/>.
/// </summary>
[Category("Integration")]
public class EventStreamAppendEngineIntegrationTests
{
    private MongoDbContainer _container;
    private LedgerStoreContext _context;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer() => _container = await MongoDbTestContainer.StartContainerAsync();

    [SetUp]
    public async Task Setup() => _context = await LedgerStoreContext.CreateAsync(_container, configureMongo: LedgerStoreContext.AddShipmentStore);

    [TearDown]
    public async Task TearDown() => await _context.DisposeAsync();

    [Test]
    public async Task AppendAsync_ConflictInSecondStream_ReloadsAndRetriesBothStreams()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var shipmentId = Guid.NewGuid();
        var shipmentStore = _context.ServiceProvider.GetRequiredService<IEventStore<ShipmentAggregate>>();
        await shipmentStore.AppendEventsAsync([ShipmentDispatchedEvent.Create(shipmentId, 0)]);

        var ledger = CreateAppend(ledgerId, LedgerStoreContext.CreateEntry(ledgerId, 0));
        var shipment = CreateAppend(shipmentId, ShipmentDispatchedEvent.Create(shipmentId, 0));
        var ledgerReads = 0;
        var shipmentReads = 0;
        ledger.AfterStreamHeadRead = _ =>
        {
            ledgerReads++;
            return Task.CompletedTask;
        };
        shipment.AfterStreamHeadRead = async ct =>
        {
            shipmentReads++;
            if (shipmentReads == 1)
            {
                await shipmentStore.AppendEventsAsync([ShipmentDispatchedEvent.Create(shipmentId, 0)], cancellationToken: ct);
            }
        };

        await new EventStreamAppendEngine(_context.MongoHelper).AppendAsync([ledger, shipment], null, CancellationToken.None);

        ledgerReads.Should().Be(2);
        shipmentReads.Should().Be(2);
        ledger.Aggregate.EntryCount.Should().Be(2);
        shipment.Aggregate.DispatchCount.Should().Be(3);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(2);
        (await CountShipmentEventsAsync(shipmentId)).Should().Be(3);
    }

    [Test]
    public async Task AppendAsync_WriteFailureInSecondStream_RollsBackFirstStream()
    {
        var ledgerId = Guid.NewGuid();
        var storedShipment = ShipmentDispatchedEvent.Create(Guid.NewGuid(), 0);
        await _context.ServiceProvider.GetRequiredService<IEventStore<ShipmentAggregate>>().AppendEventsAsync([storedShipment]);

        // A stored ID at a fresh explicit position is only detected by the insert, after the first stream was written.
        var shipmentId = Guid.NewGuid();
        var duplicate = ShipmentDispatchedEvent.Create(shipmentId, 1);
        duplicate.Id = storedShipment.Id;
        var ledger = CreateAppend(ledgerId, LedgerStoreContext.CreateEntry(ledgerId, 1));
        var shipment = CreateAppend(shipmentId, duplicate);

        var act = () => new EventStreamAppendEngine(_context.MongoHelper).AppendAsync([ledger, shipment], null, CancellationToken.None);

        await act.Should().ThrowAsync<MongoDuplicateEventException>();
        (await _context.CountEventsAsync(ledgerId)).Should().Be(0);
        (await _context.ReadModelExistsAsync(ledgerId)).Should().BeFalse();
        (await CountShipmentEventsAsync(shipmentId)).Should().Be(0);
    }

    private Task<Int64> CountShipmentEventsAsync(Guid aggregateId)
        => _context.MongoHelper.Database
                   .GetCollection<BsonDocument>(_context.ServiceProvider.GetRequiredService<MongoEventStoreOptions<ShipmentAggregate>>().EventsCollectionName)
                   .CountDocumentsAsync(EventDocumentFields<ShipmentAggregate>.ForAggregate<BsonDocument>(aggregateId));

    private EventStreamAppend<TAggregate> CreateAppend<TAggregate>(Guid aggregateId, Event<TAggregate> @event)
        where TAggregate : class, IAggregate, new()
    {
        var options = _context.ServiceProvider.GetRequiredService<MongoEventStoreOptions<TAggregate>>();
        return new EventStreamAppend<TAggregate>(_context.MongoHelper,
                                                 options,
                                                 new EventStreamSealer<TAggregate>(_context.MongoHelper, options),
                                                 aggregateId,
                                                 [@event],
                                                 null);
    }
}
