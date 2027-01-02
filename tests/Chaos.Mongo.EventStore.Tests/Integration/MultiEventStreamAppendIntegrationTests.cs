// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using NUnit.Framework;
using System.Collections.Concurrent;
using Testcontainers.MongoDb;

/// <summary>
/// Covers appends to several streams through <see cref="IMultiEventStreamAppender"/>. The stores differ in their
/// settings: ledgers are protected and have a checkpoint every second revision, shipments are protected, and accounts
/// have a checkpoint for every revision and use the bulk write where the server supports it.
/// </summary>
[Category("Integration")]
public class MultiEventStreamAppendIntegrationTests
{
    private const String CallbackCollectionName = "CallbackWrites";

    private readonly ConcurrentQueue<BsonDocument> _commands = new();
    private MultiEventStreamAppender _appender;
    private MongoDbContainer _container;
    private LedgerStoreContext _context;
    private String _databaseName;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer() => _container = await MongoDbTestContainer.StartContainerAsync();

    [SetUp]
    public async Task Setup()
    {
        _databaseName = TestDatabases.NewName("MultiStreamTestDb");
        _context = await CreateContextAsync();
        _appender = (MultiEventStreamAppender)_context.ServiceProvider.GetRequiredService<IMultiEventStreamAppender>();
        _commands.Clear();
    }

    [TearDown]
    public async Task TearDown() => await _context.DisposeAsync();

    [Test]
    public async Task AppendAsync_AnyStreamWithExplicitVersions_ConflictFailsWithoutRetry()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var accountId = await CreateAccountAsync(100);
        var entry = LedgerStoreContext.CreateEntry(ledgerId, 0);
        var change = AccountChangedEvent.Create(accountId, -10, 2);
        var attempts = CompeteInLedger(ledgerId, Int32.MaxValue);

        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([entry]).Add([change]));

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>()).Which;
        AssertNamesStream<LedgerAggregate>(exception, ledgerId);
        attempts.Invoke().Should().Be(1);
        entry.Version.Should().Be(0);
        change.Version.Should().Be(2);
        (await CountAccountEventsAsync(accountId)).Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_CallbackAbortsTransaction_ReturnsResultWithoutPersisting()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var result = await _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(first, 1)]).Add([AccountChangedEvent.Create(second, 2)]),
            (session, _, _, ct) => session.AbortTransactionAsync(ct));

        result.Get<AccountAggregate>(first).Balance.Should().Be(1);
        result.Get<AccountAggregate>(second).Balance.Should().Be(2);
        (await CountAccountEventsAsync(first)).Should().Be(0);
        (await CountAccountEventsAsync(second)).Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_CallbackThrowsEventStoreException_PropagatesItUnchangedWithoutRetry()
    {
        var expected = new MongoConcurrencyException("thrown by the callback");
        var calls = 0;

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(Guid.NewGuid(), 1)]),
            (_, _, _, _) =>
            {
                calls++;
                throw expected;
            });

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>()).Which;
        exception.Should().BeSameAs(expected);
        exception.AggregateType.Should().BeNull();
        exception.AggregateId.Should().BeNull();
        calls.Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_CallbackThrowsTransientTransactionError_RepeatsTransactionAndCommitsOnce()
    {
        var ledgerId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var calls = 0;

        await _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([AccountChangedEvent.Create(accountId, 5)]),
            async (session, result, helper, ct) =>
            {
                result.Get<LedgerAggregate>(ledgerId).EntryCount.Should().Be(1);
                result.Get<AccountAggregate>(accountId).Balance.Should().Be(5);
                await helper.Database.GetCollection<BsonDocument>(CallbackCollectionName)
                            .InsertOneAsync(session, new BsonDocument("Written", true), cancellationToken: ct);
                calls++;
                if (calls == 1)
                {
                    var transient = new MongoException("transient");
                    transient.AddErrorLabel("TransientTransactionError");
                    throw transient;
                }
            });

        calls.Should().Be(2);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(1);
        (await CountAccountEventsAsync(accountId)).Should().Be(1);
        (await CountCallbackWritesAsync()).Should().Be(1);
        await AssertIntactAsync<LedgerAggregate>(ledgerId);
    }

    [Test]
    public async Task AppendAsync_ConcurrentBatchesWithOverlappingStreams_LoseNoUpdate()
    {
        const Int32 batches = 12;
        await using var context = await CreateContextAsync(accountRetries: 1000);
        var scopeFactory = context.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var first = await CreateAccountAsync(1000);
        var second = await CreateAccountAsync(1000);

        // Half of the batches write the streams in the opposite order.
        await Task.WhenAll(Enumerable.Range(0, batches).Select(async index =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var debit = AccountChangedEvent.Create(first, -1);
            var credit = AccountChangedEvent.Create(second, 1);
            var batch = new MultiEventStreamAppendBatch();
            _ = index % 2 == 0 ? batch.Add([debit]).Add([credit]) : batch.Add([credit]).Add([debit]);
            await scope.ServiceProvider.GetRequiredService<IMultiEventStreamAppender>().AppendAsync(batch);
        }));

        var debited = await GetAccountAsync(first);
        var credited = await GetAccountAsync(second);
        debited.Balance.Should().Be(1000 - batches);
        credited.Balance.Should().Be(1000 + batches);
        debited.Version.Should().Be(1 + batches);
        credited.Version.Should().Be(1 + batches);
        (await CountAccountEventsAsync(first)).Should().Be(1 + batches);
        (await CountAccountEventsAsync(second)).Should().Be(1 + batches);
    }

    [Test]
    public async Task AppendAsync_ConflictInOneStream_ReloadsAndRetriesAllStreams()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var accountId = await CreateAccountAsync(100);
        var executions = 0;
        var change = AccountChangedEvent.Create(accountId, -10);
        change.OnExecute = () => executions++;
        var attempts = 0;
        _appender.AfterStreamHeadRead = async (stream, ct) =>
        {
            // The ledger is the last stream, so both heads have been read at this point.
            if (stream.AggregateId != ledgerId)
            {
                return;
            }

            attempts++;
            if (attempts == 1)
            {
                // An observational event leaves the revision unchanged, so only the insert detects this conflict.
                await Accounts.AppendEventsAsync([Reference(accountId)], cancellationToken: ct);
            }
            else if (attempts == 2)
            {
                await _context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(ledgerId, 0)], cancellationToken: ct);
            }
        };

        var result = await _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([change]).Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]));

        attempts.Should().Be(3);
        executions.Should().Be(3);
        change.Version.Should().Be(3);
        result.Get<AccountAggregate>(accountId).Balance.Should().Be(90);

        // The ledger had no expected revision: its concurrent change is neither an error nor lost.
        result.Get<LedgerAggregate>(ledgerId).EntryCount.Should().Be(3);
        (await _context.Repository.GetAsync(ledgerId))!.EntryCount.Should().Be(3);
        (await GetAccountAsync(accountId)).Balance.Should().Be(90);
        await AssertIntactAsync<LedgerAggregate>(ledgerId);
    }

    [Test]
    public async Task AppendAsync_ConflictingConcurrencyIndex_NamesOnlyAggregateType()
    {
        var accountEvents = _context.MongoHelper.Database.GetCollection<BsonDocument>(AccountOptions.EventsCollectionName);
        await accountEvents.Indexes.DropOneAsync(IndexNames.AggregateIdWithVersionUnique);
        await accountEvents.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                                                       Builders<BsonDocument>.IndexKeys.Ascending("CreatedUtc"),
                                                       new CreateIndexOptions
                                                       {
                                                           Name = IndexNames.AggregateIdWithVersionUnique
                                                       }));
        var ledgerId = Guid.NewGuid();

        // Index verification is cached per client, so a fresh context is needed to verify again.
        await using var context = await CreateContextAsync(runConfigurators: false);
        var appender = context.ServiceProvider.GetRequiredService<IMultiEventStreamAppender>();
        var act = () => appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([AccountChangedEvent.Create(Guid.NewGuid(), 1)]));

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyIndexMissingException>()).Which;
        exception.AggregateType.Should().Be<AccountAggregate>();
        exception.AggregateId.Should().BeNull();
        (await _context.CountEventsAsync(ledgerId)).Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_DifferentRetryLimits_UsesLowest()
    {
        await using var context = await CreateContextAsync(accountRetries: 1);
        _appender = (MultiEventStreamAppender)context.ServiceProvider.GetRequiredService<IMultiEventStreamAppender>();
        var ledgerId = await _context.AppendStreamAsync(1);
        var accountId = await CreateAccountAsync(100);
        var attempts = CompeteInLedger(ledgerId, Int32.MaxValue);
        var entry = LedgerStoreContext.CreateEntry(ledgerId, 0);
        var change = AccountChangedEvent.Create(accountId, 1);

        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([entry]).Add([change]));

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>().WithMessage("*after 1 retries*")).Which;
        AssertNamesStream<LedgerAggregate>(exception, ledgerId);
        attempts.Invoke().Should().Be(2);
        entry.Version.Should().Be(0);
        change.Version.Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_ExecuteRejectsReloadedState_ThrowsAndPersistsNothing()
    {
        var accountId = await CreateAccountAsync(100);
        var ledgerId = Guid.NewGuid();
        CompeteInAccount(accountId, -50);

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([AccountChangedEvent.Create(accountId, -80)]));

        AssertNamesStream<AccountAggregate>((await act.Should().ThrowAsync<MongoEventValidationException>()).Which, accountId);
        (await GetAccountAsync(accountId)).Balance.Should().Be(50);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_ExecuteThrowsOtherException_PropagatesItUnchanged()
    {
        var expected = new ArgumentException("thrown by the event");
        var change = AccountChangedEvent.Create(Guid.NewGuid(), 1);
        change.OnExecute = () => throw expected;

        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([change]));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Should().BeSameAs(expected);
        expected.Message.Should().Be("thrown by the event");
        change.Version.Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_ExpectedRevisionOfOtherStreamStaleAfterRetry_ThrowsForThatStream()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var accountId = await CreateAccountAsync(100);
        var attempts = 0;
        _appender.AfterStreamHeadRead = async (stream, ct) =>
        {
            if (stream.AggregateId != accountId)
            {
                return;
            }

            // The account is read first: its conflict forces the retry, in which the ledger has a new revision.
            if (++attempts == 1)
            {
                await Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, 1)], cancellationToken: ct);
            }
            else
            {
                await _context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(ledgerId, 0)], cancellationToken: ct);
            }
        };

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(accountId, 1)]).Add([LedgerStoreContext.CreateEntry(ledgerId, 0)], 1));

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>().WithMessage("*expected aggregate*")).Which;
        AssertNamesStream<LedgerAggregate>(exception, ledgerId);
        attempts.Should().Be(2);
        (await CountAccountEventsAsync(accountId)).Should().Be(2);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(2);
    }

    [Test]
    public async Task AppendAsync_ExpectedRevisionStaleAfterRetry_ThrowsForThatStream()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var accountId = await CreateAccountAsync(100);
        CompeteInAccount(accountId, 1);

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)], 1).Add([AccountChangedEvent.Create(accountId, 1)], 1));

        var exception = (await act.Should().ThrowAsync<MongoConcurrencyException>().WithMessage("*expected aggregate*")).Which;
        AssertNamesStream<AccountAggregate>(exception, accountId);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_FailureAfterFirstStreamWasWritten_LeavesNothingBehind([Values] Boolean failInCallback)
    {
        // An event stored before protection was enabled is sealed within the append.
        Guid ledgerId;
        await using (var unprotected = await LedgerStoreContext.CreateAsync(_container, false, databaseName: _databaseName))
        {
            ledgerId = await unprotected.AppendStreamAsync(1);
        }

        var ledgerEvent = await _context.ReadRawEventAsync(ledgerId, 1);
        var ledgerReadModel = await _context.ReadRawReadModelAsync(ledgerId);
        var existingAccountId = await CreateAccountAsync(1);
        var storedEvent = await Accounts.GetEventStreamAsync(existingAccountId).FirstAsync();
        var accountId = Guid.NewGuid();
        var entry = LedgerStoreContext.CreateEntry(ledgerId, 0);
        var change = AccountChangedEvent.Create(accountId, 1, 1);
        if (!failInCallback)
        {
            // A stored ID at a fresh explicit position is only detected by the insert.
            change.Id = storedEvent.Id;
        }

        var sealedInTransaction = false;
        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([entry]).Add([change]),
            async (session, _, helper, ct) =>
            {
                await helper.Database.GetCollection<BsonDocument>(CallbackCollectionName)
                            .InsertOneAsync(session, new BsonDocument("Written", true), cancellationToken: ct);
                sealedInTransaction = await _context.Events
                                                    .Find(session, Builders<BsonDocument>.Filter.Exists(EventIntegrityChain.ElementName))
                                                    .CountDocumentsAsync(ct) == 2;
                throw new InvalidOperationException("The callback failed.");
            });

        if (failInCallback)
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The callback failed.");
            sealedInTransaction.Should().BeTrue();
        }
        else
        {
            AssertNamesStream<AccountAggregate>((await act.Should().ThrowAsync<MongoDuplicateEventException>()).Which, accountId);
        }

        (await _context.CountEventsAsync(ledgerId)).Should().Be(1);
        (await _context.ReadRawEventAsync(ledgerId, 1)).Should().Equal(ledgerEvent);
        (await _context.ReadRawReadModelAsync(ledgerId)).Should().BeEquivalentTo(ledgerReadModel);
        (await _context.ReadRawCheckpointsAsync(ledgerId)).Should().BeEmpty();
        (await CountAccountEventsAsync(accountId)).Should().Be(0);
        (await CountAccountCheckpointsAsync(accountId)).Should().Be(0);
        (await AccountRepository.GetAsync(accountId)).Should().BeNull();
        (await CountCallbackWritesAsync()).Should().Be(0);
        entry.Version.Should().Be(0);
        change.Version.Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_GuardedAggregateChanges_ThrowsAndPersistsNothing([Values] Boolean explicitVersions)
    {
        var guardedId = await CreateAccountAsync(100);
        var ledgerId = Guid.NewGuid();
        CompeteInAccount(guardedId, 1);
        var guard = Reference(guardedId);
        guard.Version = explicitVersions ? 2 : 0;

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([guard], 1));

        AssertNamesStream<AccountAggregate>((await act.Should().ThrowAsync<MongoConcurrencyException>()).Which, guardedId);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(0);
        (await CountAccountEventsAsync(guardedId)).Should().Be(2);
    }

    [Test]
    public async Task AppendAsync_GuardedAggregateUnchanged_AddsOnlyTheObservationalEvent()
    {
        var guardedId = await CreateAccountAsync(100);
        var ledgerId = Guid.NewGuid();

        await _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([Reference(guardedId)], 1));

        (await _context.CountEventsAsync(ledgerId)).Should().Be(1);
        (await CountAccountEventsAsync(guardedId)).Should().Be(2);
        (await CountAccountCheckpointsAsync(guardedId)).Should().Be(1);
        var guarded = await GetAccountAsync(guardedId);
        guarded.Version.Should().Be(1);
        guarded.Revision.Should().Be(1);
        guarded.Balance.Should().Be(100);
    }

    [Test]
    public async Task AppendAsync_InvalidStream_RejectsBatchWithoutRetry([Values] InvalidStream invalidStream)
    {
        var ledgerId = Guid.NewGuid();
        var accountId = await CreateAccountAsync(100);
        var stored = await Accounts.GetEventStreamAsync(accountId).FirstAsync();
        var attempts = 0;
        _appender.AfterStreamHeadRead = (stream, _) =>
        {
            attempts += stream.AggregateId == ledgerId ? 1 : 0;
            return Task.CompletedTask;
        };
        var change = invalidStream switch
        {
            InvalidStream.StaleVersion => AccountChangedEvent.Create(accountId, 1, 1),
            InvalidStream.VersionGap => AccountChangedEvent.Create(accountId, 1, 3),
            InvalidStream.FailedValidation => AccountChangedEvent.Create(accountId, -101),
            _ => AccountChangedEvent.Create(accountId, 1)
        };
        if (invalidStream == InvalidStream.DuplicateEventId)
        {
            change.Id = stored.Id;
        }

        Int64? expectedRevision = invalidStream == InvalidStream.StaleRevision ? 7 : null;
        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]).Add([change], expectedRevision));

        var exception = (await act.Should().ThrowAsync<Exception>()).Which;

        exception.Should().BeOfType(invalidStream switch
        {
            InvalidStream.StaleVersion or InvalidStream.StaleRevision => typeof(MongoConcurrencyException),
            InvalidStream.DuplicateEventId => typeof(MongoDuplicateEventException),
            InvalidStream.FailedValidation => typeof(MongoEventValidationException),
            _ => typeof(ArgumentException)
        });
        if (exception is MongoEventStoreException eventStoreException)
        {
            AssertNamesStream<AccountAggregate>(eventStoreException, accountId);
        }
        else
        {
            exception.Message.Should().Contain(accountId.ToString()).And.Contain(typeof(AccountAggregate).ToString());
            exception.Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be("batch");
        }

        attempts.Should().Be(1);
        (await _context.CountEventsAsync(ledgerId)).Should().Be(0);
        (await CountAccountEventsAsync(accountId)).Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_MalformedChainInOneStream_NamesThatStream()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        await _context.Events.UpdateOneAsync(EventDocumentFields<LedgerAggregate>.ForVersion<BsonDocument>(ledgerId, 1),
                                             Builders<BsonDocument>.Update.Set(EventIntegrityChain.ElementName, "malformed"));
        var accountId = Guid.NewGuid();

        var act = () => _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(accountId, 1)]).Add([LedgerStoreContext.CreateEntry(ledgerId, 0)]));

        var exception = (await act.Should().ThrowAsync<MongoEventStoreException>().WithMessage("*malformed*")).Which;
        AssertNamesStream<LedgerAggregate>(exception, ledgerId);
        (await CountAccountEventsAsync(accountId)).Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_MixedStoreSettings_AppliesSettingsOfEachStore()
    {
        var ledgerId = await _context.AppendStreamAsync(1);
        var shipmentId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        _commands.Clear();

        await _appender.AppendAsync(new MultiEventStreamAppendBatch()
                                    .Add<LedgerAggregate>([LedgerStoreContext.CreateEntry(ledgerId, 0), LedgerStoreContext.CreateAudit(ledgerId, 0)])
                                    .Add([ShipmentDispatchedEvent.Create(shipmentId, 0)])
                                    .Add<AccountAggregate>([AccountChangedEvent.Create(accountId, 5), Reference(accountId)]));

        var commands = _commands.ToList();
        (await _context.ReadRawCheckpointsAsync(ledgerId)).Should().ContainSingle();
        (await CountAccountCheckpointsAsync(accountId)).Should().Be(1);
        (await CountAccountEventsAsync(accountId)).Should().Be(2);
        await AssertIntactAsync<LedgerAggregate>(ledgerId);
        await AssertIntactAsync<ShipmentAggregate>(shipmentId);
        await AssertAnchorCandidatesAsync((nameof(LedgerAggregate), ledgerId, 3), (nameof(ShipmentAggregate), shipmentId, 1));

        var inserts = commands.Where(c => c.GetElement(0).Name == "insert").ToList();
        inserts.Select(c => c["insert"].AsString).Should().Contain([_context.Options.EventsCollectionName, "Shipments_Events"]);
        if (MongoDbTestImages.SupportsBulkWriteOptimization)
        {
            var bulkWrite = commands.Should().ContainSingle(c => c.GetElement(0).Name == "bulkWrite").Which;
            bulkWrite["nsInfo"].AsBsonArray.Select(n => n["ns"].AsString)
                               .Should().Contain($"{_databaseName}.{AccountOptions.EventsCollectionName}")
                               .And.OnlyContain(n => n.StartsWith($"{_databaseName}.Accounts"));
            inserts.Append(bulkWrite).Select(c => (c["lsid"], c["txnNumber"])).Distinct().Should().ContainSingle();
        }
    }

    [Test]
    public async Task AppendAsync_ReadModelStoredAsSubtype_ReturnsItForTheStreamType()
    {
        var accountId = await CreateAccountAsync(100);
        await _context.MongoHelper.Database
                      .GetCollection<AccountAggregate>(AccountOptions.ReadModelCollectionName)
                      .ReplaceOneAsync(a => a.Id == accountId,
                                       new SavingsAccountAggregate
                                       {
                                           Id = accountId,
                                           Balance = 100,
                                           Revision = 1,
                                           Version = 1
                                       });

        var result = await _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([AccountChangedEvent.Create(accountId, 1)]));

        result.Get<AccountAggregate>(accountId).Should().BeOfType<SavingsAccountAggregate>().Which.Balance.Should().Be(101);
    }

    [Test]
    public async Task AppendAsync_RepeatedBatchWithStaleRevision_ThrowsMongoDuplicateEventExceptionWithoutExecuting()
    {
        var firstId = await CreateAccountAsync(100);
        var secondId = await CreateAccountAsync(100);
        var stored = await Accounts.GetEventStreamAsync(secondId).FirstAsync();
        var executions = 0;
        var first = AccountChangedEvent.Create(firstId, 1);
        var second = AccountChangedEvent.Create(secondId, 1);
        second.Id = stored.Id;
        first.OnExecute = second.OnExecute = () => executions++;

        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([first], 0).Add([second]));

        AssertNamesStream<AccountAggregate>((await act.Should().ThrowAsync<MongoDuplicateEventException>()).Which, secondId);
        executions.Should().Be(0);
        first.Version.Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_SameEventIdInDifferentStores_Appends()
    {
        var ledgerId = Guid.NewGuid();
        var change = AccountChangedEvent.Create(Guid.NewGuid(), 1);

        await _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([change]).Add([LedgerStoreContext.CreateEntry(ledgerId, 0, change.Id)]));

        (await _context.CountEventsAsync(ledgerId)).Should().Be(1);
        (await CountAccountEventsAsync(change.AggregateId)).Should().Be(1);
    }

    [Test]
    public async Task AppendAsync_SameEventIdInTwoStreamsOfOneStore_ThrowsMongoDuplicateEventException()
    {
        var first = AccountChangedEvent.Create(Guid.NewGuid(), 1);
        var second = AccountChangedEvent.Create(Guid.NewGuid(), 1);
        second.Id = first.Id;

        var act = () => _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([first]).Add([second]));

        AssertNamesStream<AccountAggregate>((await act.Should().ThrowAsync<MongoDuplicateEventException>()).Which, second.AggregateId);
        (await CountAccountEventsAsync(first.AggregateId)).Should().Be(0);
    }

    [Test]
    public async Task AppendAsync_StreamsOfDifferentStoresWithSameId_AppendsToAll()
    {
        var id = Guid.NewGuid();

        var result = await _appender.AppendAsync(
            new MultiEventStreamAppendBatch().Add([LedgerStoreContext.CreateEntry(id, 0)], 0).Add([AccountChangedEvent.Create(id, 5, 1)]));

        result.Get<LedgerAggregate>(id).EntryCount.Should().Be(1);
        result.Get<AccountAggregate>(id).Balance.Should().Be(5);
        (await _context.Repository.GetAsync(id))!.EntryCount.Should().Be(1);
        (await GetAccountAsync(id)).Balance.Should().Be(5);
    }

    [Test]
    public async Task AppendAsync_StreamsOfSameStore_AppendsToAll()
    {
        var debitedId = await CreateAccountAsync(100);
        var creditedId = Guid.NewGuid();
        var debit = AccountChangedEvent.Create(debitedId, -30);
        var credit = AccountChangedEvent.Create(creditedId, 30);

        var result = await _appender.AppendAsync(new MultiEventStreamAppendBatch().Add([debit], 1).Add([credit]));

        debit.Version.Should().Be(2);
        credit.Version.Should().Be(1);
        result.Get<AccountAggregate>(debitedId).Balance.Should().Be(70);
        result.Get<AccountAggregate>(creditedId).Balance.Should().Be(30);
        (await GetAccountAsync(debitedId)).Balance.Should().Be(70);
        (await GetAccountAsync(creditedId)).Balance.Should().Be(30);
        (await CountAccountEventsAsync(debitedId)).Should().Be(2);
        (await CountAccountEventsAsync(creditedId)).Should().Be(1);
    }

    [Test]
    public async Task AppendEventsAsync_FailedAppend_NamesStream()
    {
        var accountId = await CreateAccountAsync(100);

        var overdraw = () => Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, -101)]);
        var gap = () => Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, 1, 5)]);
        var empty = () => Accounts.AppendEventsAsync([]);
        var missing = () => Accounts.AppendEventsAsync(null!);
        var someNull = () => Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, 1), null!]);
        var onlyNull = () => Accounts.AppendEventsAsync([null!]);
        var forgedAfterNull = () => Accounts.AppendEventsAsync([
            null!,
            new PersonalDataErased<AccountAggregate>
            {
                AggregateId = accountId
            }
        ]);

        AssertNamesStream<AccountAggregate>((await overdraw.Should().ThrowAsync<MongoEventValidationException>()).Which, accountId);
        await gap.Should().ThrowAsync<ArgumentException>().WithMessage($"*'{accountId}'*'{typeof(AccountAggregate)}'*").WithParameterName("events");
        await empty.Should().ThrowAsync<ArgumentException>().WithMessage($"*'{typeof(AccountAggregate)}'*").WithParameterName("events");
        await missing.Should().ThrowAsync<ArgumentNullException>().WithMessage($"*'{typeof(AccountAggregate)}'*").WithParameterName("events");
        await someNull.Should().ThrowAsync<ArgumentException>().WithMessage($"*not be null*'{accountId}'*'{typeof(AccountAggregate)}'*").WithParameterName("events");
        await onlyNull.Should().ThrowAsync<ArgumentException>().WithMessage($"*not be null*'{typeof(AccountAggregate)}'*").WithParameterName("events");
        await forgedAfterNull.Should().ThrowAsync<ArgumentException>().WithMessage($"*'{accountId}'*'{typeof(AccountAggregate)}'*").WithParameterName("events");
    }

    private MongoEventStoreOptions<AccountAggregate> AccountOptions
        => _context.ServiceProvider.GetRequiredService<MongoEventStoreOptions<AccountAggregate>>();

    private IAggregateRepository<AccountAggregate> AccountRepository
        => _context.ServiceProvider.GetRequiredService<IAggregateRepository<AccountAggregate>>();

    private IEventStore<AccountAggregate> Accounts
        => _context.ServiceProvider.GetRequiredService<IEventStore<AccountAggregate>>();

    private static void AssertNamesStream<TAggregate>(MongoEventStoreException exception, Guid aggregateId)
    {
        exception.AggregateType.Should().Be<TAggregate>();
        exception.AggregateId.Should().Be(aggregateId);
    }

    private static AccountReferencedEvent Reference(Guid accountId)
        => new()
        {
            Id = Guid.NewGuid(),
            AggregateId = accountId
        };

    private async Task AssertAnchorCandidatesAsync(params (String AggregateType, Guid AggregateId, Int64 Version)[] expected)
    {
        var consumer = _context.CreateConsumer();
        var candidates = new List<AnchorCandidate>();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!expected.All(e => candidates.Any(c => (c.AggregateType, c.AggregateId, c.Version) == e)))
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The expected candidates were not delivered within the timeout.");
            }

            candidates.AddRange((await consumer.ConsumeBatchAsync(100)).Candidates);
        }
    }

    private async Task AssertIntactAsync<TAggregate>(Guid aggregateId)
        where TAggregate : class, IAggregate, new()
    {
        var verifier = _context.ServiceProvider.GetRequiredService<EventStreamVerifier<TAggregate>>();
        (await verifier.VerifyStreamAsync(aggregateId)).IsIntact.Should().BeTrue();
    }

    /// <summary>
    /// Changes the account once, between the reads of its stream head and its read model.
    /// </summary>
    private void CompeteInAccount(Guid accountId, Int64 amount)
        => _appender.AfterStreamHeadRead = async (stream, ct) =>
        {
            if (stream.AggregateId == accountId)
            {
                _appender.AfterStreamHeadRead = null;
                await Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, amount)], cancellationToken: ct);
            }
        };

    /// <summary>
    /// Changes the ledger in each of the first attempts, and returns how many attempts read the ledger.
    /// </summary>
    private Func<Int32> CompeteInLedger(Guid ledgerId, Int32 times)
    {
        var attempts = 0;
        _appender.AfterStreamHeadRead = async (stream, ct) =>
        {
            if (stream.AggregateId == ledgerId && ++attempts <= times)
            {
                await _context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(ledgerId, 0)], cancellationToken: ct);
            }
        };
        return () => attempts;
    }

    private Task<Int64> CountAccountCheckpointsAsync(Guid accountId)
        => _context.MongoHelper.Database
                   .GetCollection<BsonDocument>(AccountOptions.CheckpointCollectionName)
                   .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id.AggregateId", new BsonBinaryData(accountId, GuidRepresentation.Standard)));

    private Task<Int64> CountAccountEventsAsync(Guid accountId)
        => _context.MongoHelper.Database
                   .GetCollection<BsonDocument>(AccountOptions.EventsCollectionName)
                   .CountDocumentsAsync(EventDocumentFields<AccountAggregate>.ForAggregate<BsonDocument>(accountId));

    private Task<Int64> CountCallbackWritesAsync()
        => _context.MongoHelper.Database
                   .GetCollection<BsonDocument>(CallbackCollectionName)
                   .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);

    private async Task<Guid> CreateAccountAsync(Int64 balance)
    {
        var accountId = Guid.NewGuid();
        await Accounts.AppendEventsAsync([AccountChangedEvent.Create(accountId, balance)]);
        return accountId;
    }

    private Task<LedgerStoreContext> CreateContextAsync(Int32 accountRetries = 3, Boolean runConfigurators = true)
        => LedgerStoreContext.CreateAsync(_container,
                                          databaseName: _databaseName,
                                          configureOptions: options => options.CheckpointInterval = 2,
                                          anchorCandidates: true,
                                          runConfigurators: runConfigurators,
                                          configureMongo: builder =>
                                          {
                                              LedgerStoreContext.AddShipmentStore(builder);
                                              builder.WithEventStore<AccountAggregate>(es =>
                                              {
                                                  es.WithEvent<AccountChangedEvent>("AccountChanged")
                                                    .WithEvent<AccountReferencedEvent>("AccountReferenced")
                                                    .WithCollectionPrefix("Accounts")
                                                    .WithCheckpoints(1)
                                                    .WithMaxAppendRetries(accountRetries);
                                                  if (MongoDbTestImages.SupportsBulkWriteOptimization)
                                                  {
                                                      es.WithBulkWriteOptimization();
                                                  }
                                              });
                                              builder.Services.Configure<MongoOptions>(options => options.ConfigureClientSettings = RecordCommands);
                                          });

    private async Task<AccountAggregate> GetAccountAsync(Guid accountId)
        => await AccountRepository.GetAsync(accountId) ?? throw new InvalidOperationException($"The account '{accountId}' does not exist.");

    private void RecordCommands(MongoClientSettings settings)
        => settings.ClusterConfigurator = builder =>
            builder.Subscribe<CommandStartedEvent>(e => _commands.Enqueue(e.Command.DeepClone().AsBsonDocument));

    /// <summary>
    /// The defects of one stream that reject a whole batch.
    /// </summary>
    public enum InvalidStream
    {
        StaleVersion,
        VersionGap,
        StaleRevision,
        DuplicateEventId,
        FailedValidation
    }
}
