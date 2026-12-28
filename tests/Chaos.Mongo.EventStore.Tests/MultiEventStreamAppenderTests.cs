// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using Chaos.Mongo.EventStore.Tests.Integration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using NUnit.Framework;

/// <summary>
/// Covers what <see cref="IMultiEventStreamAppender"/> rejects without the database, and the use of its types in test
/// doubles. The Mongo helper of these tests throws <see cref="NotImplementedException"/> on every access.
/// </summary>
public class MultiEventStreamAppenderTests
{
    private IMultiEventStreamAppender _appender;
    private ServiceProvider _serviceProvider;

    [SetUp]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMongoHelper>(new UnusedMongoHelper());
        new MongoBuilder(services).WithEventStore<AccountAggregate>(es => es.WithEvent<AccountChangedEvent>("AccountChanged")
                                                                            .WithEvent<AccountReferencedEvent>("AccountReferenced")
                                                                            .WithCollectionPrefix("Accounts"));
        _serviceProvider = services.BuildServiceProvider();
        _appender = _serviceProvider.GetRequiredService<IMultiEventStreamAppender>();
    }

    [TearDown]
    public void TearDown() => _serviceProvider.Dispose();

    [Test]
    public void Add_EmptyEvents_ThrowsArgumentException()
    {
        var act = () => new MultiEventStreamAppendBatch().Add<AccountAggregate>([]);

        act.Should().Throw<ArgumentException>().WithMessage($"*'{typeof(AccountAggregate)}'*").WithParameterName("events");
    }

    [Test]
    public void Add_EventsContainNull_ThrowsArgumentException()
    {
        var aggregateId = Guid.NewGuid();

        var someNull = () => new MultiEventStreamAppendBatch().Add([null!, AccountChangedEvent.Create(aggregateId, 1)]);
        var onlyNull = () => new MultiEventStreamAppendBatch().Add<AccountAggregate>([null!]);

        someNull.Should().Throw<ArgumentException>()
                .WithMessage($"*'{typeof(AccountAggregate)}'*'{aggregateId}'*null*").WithParameterName("events");
        onlyNull.Should().Throw<ArgumentException>().WithMessage($"*'{typeof(AccountAggregate)}'*null*").WithParameterName("events");
    }

    [Test]
    public void Add_NullEvents_ThrowsArgumentNullException()
    {
        var act = () => new MultiEventStreamAppendBatch().Add<AccountAggregate>(null!);

        act.Should().Throw<ArgumentNullException>().WithMessage($"*'{typeof(AccountAggregate)}'*").WithParameterName("events");
    }

    [Test]
    public void Add_SourceChangesAfterwards_KeepsCopiedEvents()
    {
        List<Event<AccountAggregate>> source = [AccountChangedEvent.Create(Guid.NewGuid(), 1)];
        var batch = new MultiEventStreamAppendBatch();

        var returned = batch.Add(source, 4);
        source.Clear();

        returned.Should().BeSameAs(batch);
        var entry = batch.Entries.Should().ContainSingle().Which.Should().BeOfType<MultiEventStreamAppendEntry<AccountAggregate>>().Which;
        entry.Events.Should().ContainSingle().Which.AggregateId.Should().Be(entry.AggregateId);
        entry.AggregateType.Should().Be<AccountAggregate>();
        entry.ExpectedRevision.Should().Be(4);
    }

    [Test]
    public async Task AppendAsync_EmptyBatch_ThrowsArgumentException()
    {
        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch());

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("batch");
    }

    [Test]
    public async Task AppendAsync_InvalidEvents_ThrowsArgumentExceptionBeforeDatabaseAccess([Values] InvalidEvents invalidEvents)
    {
        var aggregateId = Guid.NewGuid();
        List<Event<AccountAggregate>> events = invalidEvents switch
        {
            InvalidEvents.DifferentAggregates => [AccountChangedEvent.Create(aggregateId, 1), AccountChangedEvent.Create(Guid.NewGuid(), 1)],
            InvalidEvents.MixedVersions => [AccountChangedEvent.Create(aggregateId, 1, 1), AccountChangedEvent.Create(aggregateId, 1)],
            InvalidEvents.NonSequentialVersions => [AccountChangedEvent.Create(aggregateId, 1, 1), AccountChangedEvent.Create(aggregateId, 1, 3)],
            InvalidEvents.VersionBelowOne => [AccountChangedEvent.Create(aggregateId, 1, -1)],
            InvalidEvents.UnregisteredType =>
            [
                new UnregisteredEvent
                {
                    AggregateId = aggregateId
                }
            ],
            _ =>
            [
                new PersonalDataErased<AccountAggregate>
                {
                    AggregateId = aggregateId
                }
            ]
        };
        var batch = new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(Guid.NewGuid(), 1)]).Add(events);

        var act = () => _appender.AppendAsync(batch);

        await act.Should().ThrowExactlyAsync<ArgumentException>()
                 .WithMessage($"*'{aggregateId}'*'{typeof(AccountAggregate)}'*").WithParameterName("batch");
    }

    [Test]
    public async Task AppendAsync_AggregateIdChangedAfterAdd_ThrowsArgumentException()
    {
        var @event = AccountChangedEvent.Create(Guid.NewGuid(), 1);
        var batch = new MultiEventStreamAppendBatch().Add([@event]);
        @event.AggregateId = Guid.NewGuid();

        var act = () => _appender.AppendAsync(batch);

        await act.Should().ThrowAsync<ArgumentException>()
                 .WithMessage($"*'{batch.Entries[0].AggregateId}'*'{@event.AggregateId}'*").WithParameterName("batch");
    }

    [Test]
    public async Task AppendAsync_NullBatch_ThrowsArgumentNullException()
    {
        var act = () => _appender.AppendAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("batch");
    }

    [Test]
    public async Task AppendAsync_StreamAddedTwice_ThrowsArgumentException()
    {
        var aggregateId = Guid.NewGuid();
        var batch = new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(aggregateId, 1)])
                                                     .Add([AccountChangedEvent.Create(aggregateId, 1)]);

        var act = () => _appender.AppendAsync(batch);

        await act.Should().ThrowAsync<ArgumentException>()
                 .WithMessage($"*'{aggregateId}'*'{typeof(AccountAggregate)}'*more than once*")
                 .WithParameterName("batch");
    }

    [Test]
    public async Task AppendAsync_UnregisteredAggregateType_ThrowsInvalidOperationException()
    {
        var batch = new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(Guid.NewGuid(), 1)])
                                                     .Add([ShipmentDispatchedEvent.Create(Guid.NewGuid(), 0)]);

        var act = () => _appender.AppendAsync(batch);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage($"*'{typeof(ShipmentAggregate)}'*");
    }

    [Test]
    public async Task AppendAsync_WithRecordingDouble_ExposesBatchAndReturnsChosenResult()
    {
        var accountId = Guid.NewGuid();
        var account = new AccountAggregate
        {
            Id = accountId
        };
        var recording = new RecordingAppender
        {
            Result = new MultiEventStreamAppendResult([account])
        };
        var change = AccountChangedEvent.Create(accountId, 1);

        var result = await recording.AppendAsync(new MultiEventStreamAppendBatch().Add([change], 3));

        result.Get<AccountAggregate>(accountId).Should().BeSameAs(account);
        var entry = recording.Batches.Single().Entries.OfType<MultiEventStreamAppendEntry<AccountAggregate>>().Single();
        entry.Events.Should().Equal(change);
        entry.ExpectedRevision.Should().Be(3);
    }

    [Test]
    public async Task AppendAsync_WithThrowingDouble_NamesChosenStream()
    {
        var accountId = Guid.NewGuid();
        var recording = new RecordingAppender
        {
            Failure = new MongoConcurrencyException("conflict")
            {
                AggregateType = typeof(AccountAggregate),
                AggregateId = accountId
            }
        };

        var act = () => recording.AppendAsync(new MultiEventStreamAppendBatch());

        var exception = (await act.Should().ThrowAsync<MongoEventStoreException>()).Which;
        exception.AggregateType.Should().Be<AccountAggregate>();
        exception.AggregateId.Should().Be(accountId);
    }

    [Test]
    public void Get_UnknownAggregate_ThrowsKeyNotFoundException()
    {
        var account = new AccountAggregate
        {
            Id = Guid.NewGuid()
        };
        var result = new MultiEventStreamAppendResult([account]);

        var unknownId = () => result.Get<AccountAggregate>(Guid.NewGuid());
        var otherType = () => result.Get<ShipmentAggregate>(account.Id);

        unknownId.Should().Throw<KeyNotFoundException>();
        otherType.Should().Throw<KeyNotFoundException>().WithMessage($"*'{account.Id}'*'{typeof(ShipmentAggregate)}'*");
    }

    [Test]
    public void MultiEventStreamAppendResult_InvalidAggregates_Throws()
    {
        var id = Guid.NewGuid();

        var nullSequence = () => new MultiEventStreamAppendResult(null!);
        var nullAggregate = () => new MultiEventStreamAppendResult([null!]);
        var duplicate = () => new MultiEventStreamAppendResult([
            new AccountAggregate
            {
                Id = id
            },
            new AccountAggregate
            {
                Id = id
            }
        ]);

        nullSequence.Should().Throw<ArgumentNullException>().WithParameterName("aggregates");
        nullAggregate.Should().ThrowExactly<ArgumentException>().WithParameterName("aggregates");
        duplicate.Should().ThrowExactly<ArgumentException>().WithMessage($"*'{id}'*more than once*").WithParameterName("aggregates");
    }

    [Test]
    public void MultiEventStreamAppendResult_SameIdForDifferentTypes_KeepsBoth()
    {
        var account = new AccountAggregate
        {
            Id = Guid.NewGuid()
        };
        var shipment = new ShipmentAggregate
        {
            Id = account.Id
        };

        var result = new MultiEventStreamAppendResult([account, shipment]);

        result.Get<AccountAggregate>(account.Id).Should().BeSameAs(account);
        result.Get<ShipmentAggregate>(account.Id).Should().BeSameAs(shipment);
    }

    /// <summary>
    /// The events that a single append rejects without reading the stream.
    /// </summary>
    public enum InvalidEvents
    {
        DifferentAggregates,
        MixedVersions,
        NonSequentialVersions,
        VersionBelowOne,
        UnregisteredType,
        ErasureEvent
    }

    private sealed class RecordingAppender : IMultiEventStreamAppender
    {
        public List<MultiEventStreamAppendBatch> Batches { get; } = [];
        public Exception? Failure { get; init; }
        public MultiEventStreamAppendResult Result { get; init; } = new([]);

        public Task<MultiEventStreamAppendResult> AppendAsync(
            MultiEventStreamAppendBatch batch,
            Func<IClientSessionHandle, MultiEventStreamAppendResult, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
            CancellationToken cancellationToken = default)
        {
            Batches.Add(batch);
            return Failure is null ? Task.FromResult(Result) : Task.FromException<MultiEventStreamAppendResult>(Failure);
        }
    }

    private sealed class UnregisteredEvent : Event<AccountAggregate>
    {
        public override void Execute(AccountAggregate aggregate) { }
    }

    private sealed class UnusedMongoHelper : IMongoHelper
    {
        public IMongoClient Client => throw new NotImplementedException();
        public IMongoDatabase Database => throw new NotImplementedException();

        public IMongoCollection<TDocument> GetCollection<TDocument>(MongoCollectionSettings? settings = null)
            => throw new NotImplementedException();

        public Task<IMongoLock?> TryAcquireLockAsync(String lockName, TimeSpan? leaseTime = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
