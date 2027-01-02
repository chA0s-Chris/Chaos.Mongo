// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.EventStore.Integrity;
using Chaos.Mongo.EventStore.Tests.Integrity;
using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Testcontainers.MongoDb;

/// <summary>
/// The operational surface of anchoring: module-level configuration, the hosted run, the completion hook, the delay
/// alert and the sealing-anchor lookup.
/// </summary>
// Not parallel: AnchoringMetricsCollector listens to the process-wide integrity meter, so measurements of fixtures
// running at the same time would end up in this fixture's assertions.
[NonParallelizable]
[Category("Integration")]
public class IntegrityAnchoringIntegrationTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);

    private readonly List<LedgerStoreContext> _contexts = [];
    private readonly List<TestTimestampAuthority> _testAuthorities = [];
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

        foreach (var testAuthority in _testAuthorities)
        {
            testAuthority.Dispose();
        }

        _contexts.Clear();
        _testAuthorities.Clear();
    }

    [Test]
    public async Task FindAsync_AnchorAwaitingTimestamps_ReturnsNoneUntilItCompletes()
    {
        var testAuthority = CreateTestAuthority();
        testAuthority.Mode = TestTimestampAuthorityMode.HttpFailure;
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var lookup = context.ServiceProvider.GetRequiredService<SealingAnchorLookup>();
        var stream = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, result => Task.FromResult(result.Outcome == AnchoringRunOutcome.AwaitingTimestamps));

        var whileAwaiting = await lookup.FindAsync(nameof(LedgerAggregate), stream, 1);
        testAuthority.Mode = TestTimestampAuthorityMode.Valid;
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, stream));
        var afterCompletion = await lookup.FindAsync(nameof(LedgerAggregate), stream, 1);

        whileAwaiting.Should().BeNull();
        afterCompletion.Should().NotBeNull();
    }

    [Test]
    public async Task FindAsync_AppendedEvents_ReturnsFirstCompletedAnchorCoveringTheVersion()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var lookup = context.ServiceProvider.GetRequiredService<SealingAnchorLookup>();
        var stream = await context.AppendStreamAsync(3);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, stream, 3));

        var forFirst = await lookup.FindAsync(nameof(LedgerAggregate), stream, 1);
        var forHead = await lookup.FindAsync(nameof(LedgerAggregate), stream, 3);
        var unanchored = await lookup.FindAsync(nameof(LedgerAggregate), stream, 4);
        await context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(stream, 4)]);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, stream, 4));
        var forAppended = await lookup.FindAsync(nameof(LedgerAggregate), stream, 4);
        var forFirstAfterwards = await lookup.FindAsync(nameof(LedgerAggregate), stream, 1);

        forFirst!.Leaf.Version.Should().Be(3);
        forFirst.Anchor.Status.Should().Be(AnchorStatus.Completed);
        forHead!.Anchor.Id.Should().Be(forFirst.Anchor.Id);
        unanchored.Should().BeNull();
        forAppended!.Leaf.Version.Should().Be(4);
        forAppended.Anchor.Sequence.Should().BeGreaterThan(forFirst.Anchor.Sequence);
        forFirstAfterwards!.Anchor.Id.Should().Be(forFirst.Anchor.Id);
        MerkleTree.VerifyInclusion(MerkleTree.HashLeaf(AnchorEncoding.EncodeLeaf(new AnchorCandidate(forAppended.Leaf.AggregateType,
                                                                                                     forAppended.Leaf.AggregateId,
                                                                                                     forAppended.Leaf.Version,
                                                                                                     forAppended.Leaf.Hash,
                                                                                                     default))),
                                   forAppended.Leaf.Index,
                                   forAppended.Anchor.LeafCount,
                                   forAppended.Leaf.Proof,
                                   forAppended.Anchor.MerkleRoot)
                  .Should().BeTrue();
    }

    [Test]
    public async Task FindAsync_RetroactivelySealedEvents_ReturnsTheSealingAnchor()
    {
        var databaseName = TestDatabases.NewName("IntegrityTestDb");
        var unprotected = await LedgerStoreContext.CreateAsync(_container, false, databaseName: databaseName);
        _contexts.Add(unprotected);
        var stream = await unprotected.AppendStreamAsync(4);
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()), databaseName);
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var lookup = context.ServiceProvider.GetRequiredService<SealingAnchorLookup>();

        var beforeSealing = await lookup.FindAsync(nameof(LedgerAggregate), stream, 2);
        await context.Sweep.RunPassAsync();
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, stream, 4));
        var afterSealing = await lookup.FindAsync(nameof(LedgerAggregate), stream, 2);

        beforeSealing.Should().BeNull();
        afterSealing!.Leaf.Version.Should().Be(4);
        afterSealing.Leaf.Hash.Should().Equal(LedgerStoreContext.ReadIntegrity(await context.FindEventAsync(stream, 4)).Hash);
    }

    [Test]
    public async Task FindAsync_TwoAggregateTypesSharingOneIdentifier_ResolvesEachTypesOwnAnchorInIsolation()
    {
        // Format v1 keys leaves only by AggregateId within the leaf document (plan §3), so two different aggregate
        // types can share one AggregateId. The shipment side is anchored first, in a strictly earlier run, so a
        // lookup that dropped the AggregateType filter (SealingAnchorLookup.FindAsync's own, through
        // AnchorStore.StreamLeavesFilter) would silently resolve the ledger side's lookup to the shipment's
        // earlier, wrong-but-plausible anchor instead of its own, later one, rather than failing loudly.
        var testAuthority = CreateTestAuthority();
        var context = await LedgerStoreContext.CreateAsync(_container,
                                                           configureMongo: mongo =>
                                                           {
                                                               LedgerStoreContext.AddShipmentStore(mongo);
                                                               mongo.WithIntegrityAnchoring(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
                                                           });
        _contexts.Add(context);
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var lookup = context.ServiceProvider.GetRequiredService<SealingAnchorLookup>();
        var sharedId = Guid.NewGuid();

        await context.ServiceProvider.GetRequiredService<IEventStore<ShipmentAggregate>>()
                     .AppendEventsAsync([ShipmentDispatchedEvent.Create(sharedId, 1)]);
        await RunUntilAsync(run, _ => IsAggregateAnchoredAsync(store, nameof(ShipmentAggregate), sharedId));

        await context.Store.AppendEventsAsync([LedgerStoreContext.CreateEntry(sharedId, 1)]);
        await RunUntilAsync(run, _ => IsAggregateAnchoredAsync(store, nameof(LedgerAggregate), sharedId));

        var ledgerSealing = await lookup.FindAsync(nameof(LedgerAggregate), sharedId, 1);
        var shipmentSealing = await lookup.FindAsync(nameof(ShipmentAggregate), sharedId, 1);

        ledgerSealing.Should().NotBeNull();
        shipmentSealing.Should().NotBeNull();
        shipmentSealing.Anchor.Sequence.Should().BeLessThan(ledgerSealing.Anchor.Sequence,
                                                            "the shipment side is anchored strictly earlier, so an isolation bug would surface as the ledger lookup wrongly returning it");
        ledgerSealing.Anchor.Id.Should().NotBe(shipmentSealing.Anchor.Id);
        ledgerSealing.Leaf.AggregateType.Should().Be(nameof(LedgerAggregate));
        shipmentSealing.Leaf.AggregateType.Should().Be(nameof(ShipmentAggregate));
        ledgerSealing.Leaf.Hash.Should().Equal(LedgerStoreContext.ReadIntegrity(await context.FindEventAsync(sharedId, 1)).Hash,
                                               "the ledger lookup must resolve its own leaf's hash, not the shipment side's");
        shipmentSealing.Leaf.Hash.Should().NotEqual(ledgerSealing.Leaf.Hash);
    }

    [Test]
    public async Task NotifyAsync_AnchorNotifiedByAnotherInstanceMeanwhile_KeepsTheFirstNotificationTime()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var options = context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>();
        var scopeFactory = context.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var store = GetStore(context);
        var stream = await context.AppendStreamAsync(1);
        await RunUntilAsync(context.ServiceProvider.GetRequiredService<AnchoringRun>(), _ => IsAnchoredAsync(store, stream));
        var firstTime = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var laterTime = new FakeTimeProvider(firstTime.GetUtcNow().AddHours(1));
        var otherInstance = new AnchorCompletionNotifier(context.MongoHelper,
                                                         options,
                                                         scopeFactory,
                                                         (_, _, _) => Task.CompletedTask,
                                                         firstTime,
                                                         NullLogger<AnchorCompletionNotifier>.Instance);
        var notifier = new AnchorCompletionNotifier(context.MongoHelper,
                                                    options,
                                                    scopeFactory,
                                                    async (_, _, ct) => await otherInstance.NotifyAsync(_ => Task.FromResult(true), ct),
                                                    laterTime,
                                                    NullLogger<AnchorCompletionNotifier>.Instance);

        // While this instance's hook runs, the other instance notifies the same anchor and marks it first.
        var completed = await notifier.NotifyAsync(_ => Task.FromResult(true), CancellationToken.None);

        completed.Should().BeTrue();
        var anchor = await store.Anchors.Find(new BsonDocument(AnchorStore.SequenceField, 1)).SingleAsync();
        anchor["Notified"].AsBoolean.Should().BeTrue();
        anchor["NotifiedUtc"].ToUniversalTime().Should().Be(firstTime.GetUtcNow().UtcDateTime);
    }

    [Test]
    public async Task NotifyAsync_CallbackOnTheHookTokenThrowsWhenTheExtensionThrows_StillCancelsTheHookAndReportsBothFailures()
    {
        var (context, store) = await CreateContextWithCompletedAnchorAsync();
        var logger = new RecordingLogger<AnchorCompletionNotifier>();
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = CreateNotifier(context, ThrowingCallbackHook(registered), logger);
        var lockChecks = 0;

        // The check before the hook succeeds; the first extension while the hook runs throws, but only once the hook has
        // registered its callback, however long resolving the evidence takes.
        var completed = await notifier.NotifyAsync(async _ =>
                                                   {
                                                       if (Interlocked.Increment(ref lockChecks) == 1)
                                                       {
                                                           return true;
                                                       }

                                                       await registered.Task.WaitAsync(Generous);
                                                       throw new InvalidOperationException("extension failed");
                                                   },
                                                   CancellationToken.None);

        completed.Should().BeFalse();
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(1);
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle(entry => entry.Exception is InvalidOperationException && entry.Exception.Message == "extension failed")
                .Which.Message.Should().Contain("could not be extended while a completion hook was running");
        warnings.Should().ContainSingle(entry => entry.Exception is AggregateException)
                .Which.Exception!.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("callback failed");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NotifyAsync_CallbackOnTheHookTokenThrowsWhenTheExtensionIsRefused_StillCancelsTheHookAndDoesNotBlameTheExtension(
        Boolean loggerFailsOnTheCallbackWarning)
    {
        var (context, store) = await CreateContextWithCompletedAnchorAsync();
        var logger = CreateCallbackWarningLogger(loggerFailsOnTheCallbackWarning);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = CreateNotifier(context, ThrowingCallbackHook(registered), logger);
        var lockChecks = 0;

        // The check before the hook succeeds; the first extension while the hook runs is refused, but only once the hook
        // has registered its callback, however long resolving the evidence takes.
        var completed = await notifier.NotifyAsync(async _ =>
                                                   {
                                                       if (Interlocked.Increment(ref lockChecks) == 1)
                                                       {
                                                           return true;
                                                       }

                                                       await registered.Task.WaitAsync(Generous);
                                                       return false;
                                                   },
                                                   CancellationToken.None);

        completed.Should().BeFalse();
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(1);
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        var callbackFailure = warnings.Should().ContainSingle(entry => entry.Exception is AggregateException).Subject;
        callbackFailure.Exception!.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("callback failed");
        callbackFailure.Message.Should().NotContain("could not be extended while a completion hook was running",
                                                    "the callback's failure is not an extension failure");
        warnings.Should().NotContain(entry => entry.Message.Contains("could not be extended while a completion hook was running"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NotifyAsync_LeaseCheckIsRefusedWhileJoinedAfterTheHookReturned_LogsTheCallbackFailureAndMarksTheAnchorNotified(
        Boolean checkThrows)
    {
        var (context, store) = await CreateContextWithCompletedAnchorAsync();
        var logger = new RecordingLogger<AnchorCompletionNotifier>();
        var leaseCheckRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLeaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The hook registers a throwing callback and returns normally, but only once the lease check is in flight.
        var notifier = CreateNotifier(context,
                                      async (_, _, token) =>
                                      {
                                          token.Register(() => throw new InvalidOperationException("callback failed"));
                                          await leaseCheckRunning.Task.WaitAsync(Generous);
                                      },
                                      logger);
        var lockChecks = 0;
        Task<Boolean> notify;

        try
        {
            notify = notifier.NotifyAsync(async _ =>
            {
                if (Interlocked.Increment(ref lockChecks) != 2)
                {
                    return true;
                }

                // The lease check that is running when the hook returns. It outlives the hook and is then refused.
                leaseCheckRunning.TrySetResult();
                await releaseLeaseCheck.Task;
                return checkThrows ? throw new InvalidOperationException("extension failed") : false;
            }, CancellationToken.None);

            await leaseCheckRunning.Task.WaitAsync(Generous);

            // The hook has returned, and the notifier has not decided yet: it joins the lease check.
            (await Task.WhenAny(notify, Task.Delay(TimeSpan.FromMilliseconds(300))) == notify).Should().BeFalse("the lease check has not ended");
        }
        finally
        {
            releaseLeaseCheck.TrySetResult();
        }

        // Losing the lock after the hook returned does not undo the hook's work, and the failing callback does not either.
        (await notify.WaitAsync(Generous)).Should().BeTrue("the hook returned normally before the lock was lost");
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None)).Should().BeNull("the anchor is marked notified");
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle(entry => entry.Exception is AggregateException)
                .Which.Exception!.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("callback failed");
        warnings.Should().NotContain(entry => entry.Message.Contains("was cancelled because the anchoring lock could not be extended"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NotifyAsync_CallbackOnTheLeaseCheckTokenThrowsAfterTheHookReturned_KeepsTheHooksOutcomeAndAwaitsTheLeaseCheck(
        Boolean loggerFailsOnTheCallbackWarning)
    {
        var (context, store) = await CreateContextWithCompletedAnchorAsync();
        var logger = CreateCallbackWarningLogger(loggerFailsOnTheCallbackWarning);
        var leaseCheckRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLeaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = CreateNotifier(context,
                                      async (_, _, _) => await leaseCheckRunning.Task.WaitAsync(Generous),
                                      logger);
        var lockChecks = 0;

        // The first check precedes the hook; the second is the lease check, which registers a throwing callback on the
        // token that is cancelled once the hook has returned and then stays busy until the test releases it.
        Task<Boolean> notify;
        try
        {
            notify = notifier.NotifyAsync(async token =>
            {
                if (Interlocked.Increment(ref lockChecks) != 2)
                {
                    return true;
                }

                token.Register(() => throw new InvalidOperationException("callback failed"));
                leaseCheckRunning.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    // The hook has returned.
                }

                await releaseLeaseCheck.Task;
                return true;
            }, CancellationToken.None);

            await leaseCheckRunning.Task.WaitAsync(Generous);
            await WaitUntilAsync(() => Task.FromResult(logger.Entries.Any(entry => entry.Exception is AggregateException)), Generous);

            // The callback has thrown and the hook has returned, yet the notifier still joins the lease check.
            (await Task.WhenAny(notify, Task.Delay(TimeSpan.FromMilliseconds(200))) == notify).Should().BeFalse("the lease check has not ended");
        }
        finally
        {
            releaseLeaseCheck.TrySetResult();
        }

        (await notify.WaitAsync(Generous)).Should().BeTrue("the hook returned normally");
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None)).Should().BeNull("the anchor is marked notified");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception is AggregateException)
              .Which.Exception!.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("callback failed");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NotifyAsync_CallbackOnTheLeaseCheckTokenThrowsWhenTheCallerCancels_KeepsTheCancellationAndTheAnchorUnnotified(
        Boolean loggerFailsOnTheCallbackWarning)
    {
        var (context, store) = await CreateContextWithCompletedAnchorAsync();
        var logger = CreateCallbackWarningLogger(loggerFailsOnTheCallbackWarning);
        var hookRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseCheckRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = CreateNotifier(context,
                                      async (_, _, token) =>
                                      {
                                          hookRunning.TrySetResult();
                                          await Task.Delay(Timeout.InfiniteTimeSpan, token);
                                      },
                                      logger);
        using var caller = new CancellationTokenSource();
        var lockChecks = 0;

        var notify = notifier.NotifyAsync(async token =>
        {
            if (Interlocked.Increment(ref lockChecks) != 2)
            {
                return true;
            }

            token.Register(() => throw new InvalidOperationException("callback failed"));
            leaseCheckRunning.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                // The hook has ended.
            }

            return true;
        }, caller.Token);
        await Task.WhenAll(hookRunning.Task, leaseCheckRunning.Task).WaitAsync(Generous);

        await caller.CancelAsync();

        // The caller's cancellation, not the failing callback on the lease check's token, decides the outcome.
        await notify.Invoking(task => task.WaitAsync(Generous)).Should().ThrowAsync<OperationCanceledException>();
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(1);
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Exception is AggregateException);
    }

    [Test]
    public async Task NotifyAsync_EvidenceMissing_KeepsTheAnchorUnnotifiedUntilItCanBeResolved()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var options = context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>();
        var store = GetStore(context);
        var evidence = new AnchorEvidenceStore(context.MongoHelper, options);
        var stream = await context.AppendStreamAsync(1);
        await RunUntilAsync(context.ServiceProvider.GetRequiredService<AnchoringRun>(), _ => IsAnchoredAsync(store, stream));
        await evidence.Evidence.DeleteOneAsync(new BsonDocument("_id", new BsonBinaryData(SHA256.HashData(testAuthority.Crl))));
        var notified = new List<CompletedAnchor>();
        var logger = new CapturingLogger<AnchorCompletionNotifier>();
        var notifier = new AnchorCompletionNotifier(context.MongoHelper,
                                                    options,
                                                    context.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                                                    (_, anchor, _) =>
                                                    {
                                                        notified.Add(anchor);
                                                        return Task.CompletedTask;
                                                    },
                                                    TimeProvider.System,
                                                    logger);

        var whileMissing = await notifier.NotifyAsync(_ => Task.FromResult(true), CancellationToken.None);
        var unnotified = await store.FindFirstUnnotifiedAsync(CancellationToken.None);
        await evidence.StoreAsync(testAuthority.Crl, CancellationToken.None);
        var afterRestoring = await notifier.NotifyAsync(_ => Task.FromResult(true), CancellationToken.None);

        whileMissing.Should().BeFalse();
        unnotified.Should().NotBeNull();
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("cannot be resolved"));
        afterRestoring.Should().BeTrue();
        notified.Should().ContainSingle().Which.Timestamps.Should().ContainSingle()
                .Which.CertificateRevocationLists.Should().ContainSingle()
                .Which.Should().Equal(testAuthority.Crl);
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task NotifyAsync_LockLostAfterHookReturned_MarksTheAnchorNotifiedAndStops()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var first = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, first));
        var second = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, second));
        var extensionInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new List<Int64>();
        var notifier = new AnchorCompletionNotifier(context.MongoHelper,
                                                    context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>(),
                                                    context.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                                                    async (_, anchor, _) =>
                                                    {
                                                        await extensionInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                                                        notified.Add(anchor.Sequence);
                                                    },
                                                    TimeProvider.System,
                                                    NullLogger<AnchorCompletionNotifier>.Instance)
        {
            LeaseCheckInterval = TimeSpan.FromMilliseconds(50)
        };
        var lockChecks = 0;

        // The check before the hook succeeds. The first extension starts while the hook runs and is refused only after
        // the hook returned, while the notifier waits for it; every later check fails too.
        var completed = await notifier.NotifyAsync(async ct =>
                                                   {
                                                       if (++lockChecks == 1)
                                                       {
                                                           return true;
                                                       }

                                                       if (lockChecks == 2)
                                                       {
                                                           var hookReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                                           await using var registration = ct.Register(() => hookReturned.TrySetResult());
                                                           extensionInFlight.TrySetResult();
                                                           await hookReturned.Task;
                                                       }

                                                       return false;
                                                   },
                                                   CancellationToken.None);

        completed.Should().BeFalse();
        lockChecks.Should().Be(3);
        notified.Should().Equal(1);
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(2);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NotifyAsync_LockLostDuringHook_CancelsTheHookAndKeepsTheAnchorUnnotified(Boolean hookSwallowsCancellation)
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var stream = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, stream));
        var hookCancelled = new TaskCompletionSource<Boolean>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifier = new AnchorCompletionNotifier(context.MongoHelper,
                                                    context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>(),
                                                    context.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                                                    async (_, _, ct) =>
                                                    {
                                                        try
                                                        {
                                                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                                                        }
                                                        catch (OperationCanceledException)
                                                        {
                                                            hookCancelled.TrySetResult(ct.IsCancellationRequested);
                                                            if (!hookSwallowsCancellation)
                                                            {
                                                                throw;
                                                            }
                                                        }
                                                    },
                                                    TimeProvider.System,
                                                    NullLogger<AnchorCompletionNotifier>.Instance)
        {
            LeaseCheckInterval = TimeSpan.FromMilliseconds(50)
        };
        var lockChecks = 0;

        // The check before the hook succeeds; the first extension while the hook runs fails.
        var completed = await notifier.NotifyAsync(_ => Task.FromResult(++lockChecks == 1), CancellationToken.None);

        completed.Should().BeFalse();
        (await hookCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(1);
    }

    [Test]
    public async Task NotifyAsync_LockLost_StopsBeforeTheNextAnchor()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var first = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, first));
        var second = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, second));
        var notified = new List<Int64>();
        var notifier = new AnchorCompletionNotifier(context.MongoHelper,
                                                    context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>(),
                                                    context.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                                                    (_, anchor, _) =>
                                                    {
                                                        notified.Add(anchor.Sequence);
                                                        return Task.CompletedTask;
                                                    },
                                                    TimeProvider.System,
                                                    NullLogger<AnchorCompletionNotifier>.Instance);
        var lockChecks = 0;

        var completed = await notifier.NotifyAsync(_ => Task.FromResult(++lockChecks == 1), CancellationToken.None);

        completed.Should().BeFalse();
        notified.Should().Equal(1);
        (await store.FindFirstUnnotifiedAsync(CancellationToken.None))!.Sequence.Should().Be(2);
    }

    [Test]
    public async Task RunAsync_CompletedAnchors_NotifiesHookInOrderAtLeastOnceWithoutBlockingAnchoring()
    {
        var notified = new List<Int64>();
        var attempts = new List<Int64>();
        var leafCounts = new List<(Int32 Streamed, Int32 Expected)>();
        var blockSecond = new StrongBox<Boolean>(false);
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority())
                                                                     .OnAnchorCompleted(async (services, anchor, ct) =>
                                                                     {
                                                                         attempts.Add(anchor.Sequence);
                                                                         if (blockSecond.Value && anchor.Sequence == 2)
                                                                         {
                                                                             throw new InvalidOperationException("The hook is unavailable.");
                                                                         }

                                                                         var streamed = 0;
                                                                         await foreach (var _ in services.GetRequiredService<IAnchorLeafReader>()
                                                                                                         .ReadLeavesAsync(anchor.Id, ct))
                                                                         {
                                                                             streamed++;
                                                                         }

                                                                         leafCounts.Add((streamed, anchor.LeafCount));
                                                                         notified.Add(anchor.Sequence);
                                                                     }));
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var first = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, first));

        blockSecond.Value = true;
        var second = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, second));
        var attemptsBeforeRun = attempts.Count(sequence => sequence == 2);
        await run.RunAsync();
        var attemptsPerRun = attempts.Count(sequence => sequence == 2) - attemptsBeforeRun;
        var third = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, third));
        var notifiedWhileBlocked = notified.ToList();

        blockSecond.Value = false;
        await run.RunAsync();

        notifiedWhileBlocked.Should().Equal(1);
        notified.Should().Equal(1, 2, 3);
        attempts.Count(sequence => sequence == 2).Should().BeGreaterThan(1);
        attemptsPerRun.Should().Be(1, "a failing hook is attempted once per run and retried on the next run");
        leafCounts.Should().OnlyContain(count => count.Streamed == count.Expected);
        (await store.Anchors.CountDocumentsAsync(new BsonDocument("Notified", false))).Should().Be(0);
    }

    [Test]
    public async Task RunAsync_CompletionHook_RunsEachCallInItsOwnScope()
    {
        var probes = new List<ScopedProbe>();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority())
                                                                     .OnAnchorCompleted((services, _, _) =>
                                                                     {
                                                                         probes.Add(services.GetRequiredService<ScopedProbe>());
                                                                         return Task.CompletedTask;
                                                                     }),
                                               configureServices: services => services.AddScoped<ScopedProbe>());
        var store = GetStore(context);
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        var first = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, first));
        var second = await context.AppendStreamAsync(1);
        await RunUntilAsync(run, _ => IsAnchoredAsync(store, second));

        probes.Should().HaveCount(2);
        probes[0].Should().NotBeSameAs(probes[1]);
        probes.Should().OnlyContain(probe => probe.IsDisposed);
    }

    [Test]
    public async Task RunOnceAsync_EveryCandidateMalformed_RecordsNoDelayMeasurement()
    {
        using var metrics = new AnchoringMetricsCollector();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var malformed = await context.AppendStreamAsync(1);
        await context.Events.UpdateOneAsync(EventDocumentFields<LedgerAggregate>.ForAggregate<BsonDocument>(malformed),
                                            Builders<BsonDocument>.Update.Set("AggregateId", "malformed"));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();

        var result = await service.RunOnceAsync(CancellationToken.None);

        result.Should().NotBeNull();
        result.Outcome.Should().Be(AnchoringRunOutcome.NoCandidates);
        result.OldestCandidateUtc.Should().BeNull();
        metrics.Measurements.Should().NotContain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelay);
    }

    [Test]
    public async Task RunOnceAsync_FailingRunWhileAnchorAwaitsTimestamps_StillReportsTheDelay()
    {
        using var metrics = new AnchoringMetricsCollector();
        var testAuthority = CreateTestAuthority();
        testAuthority.Mode = TestTimestampAuthorityMode.HttpFailure;
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority())
                                                                     .WithDelayThreshold(TimeSpan.FromMilliseconds(1)));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);
        await WaitUntilAsync(async () => (await service.RunOnceAsync(CancellationToken.None))?.Outcome == AnchoringRunOutcome.AwaitingTimestamps);
        context.ServiceProvider.GetRequiredService<AnchoringRun>().PhaseCompleted = (_, _) => throw new InvalidOperationException("The run failed.");
        var exceededBefore = metrics.Measurements.Count(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelayExceeded);

        var result = await service.RunOnceAsync(CancellationToken.None);

        result.Should().BeNull();
        metrics.Measurements.Count(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelayExceeded)
               .Should().Be(exceededBefore + 1);
    }

    [Test]
    public async Task RunOnceAsync_FailingRunWithUnconfirmedTimestamp_StillReportsTheConfirmationDelay()
    {
        using var metrics = new AnchoringMetricsCollector();
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()), timeProvider: timeProvider);
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);
        await WaitUntilAsync(async () => (await service.RunOnceAsync(CancellationToken.None))?.Outcome == AnchoringRunOutcome.Completed);
        timeProvider.Advance(TimeSpan.FromHours(73));
        context.ServiceProvider.GetRequiredService<AnchoringRun>().PhaseCompleted = (phase, _) =>
            phase == AnchoringPhase.CandidatesRead ? throw new InvalidOperationException("The run failed.") : Task.CompletedTask;
        await context.AppendStreamAsync(1);

        var reported = false;
        await WaitUntilAsync(async () =>
        {
            var before = CountExceeded();
            if (await service.RunOnceAsync(CancellationToken.None) is not null)
            {
                return false;
            }

            reported = CountExceeded() > before;
            return true;
        });

        reported.Should().BeTrue();

        Int32 CountExceeded() => metrics.Measurements.Count(measurement => measurement.Instrument == IntegrityMetrics.Instruments.RevocationConfirmationDelayExceeded);
    }

    [Test]
    public async Task RunOnceAsync_FailingRun_LogsErrorForTheNextRunToRetry()
    {
        var logger = new CapturingLogger<IntegrityAnchoringService>();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()),
                                               configureServices: services => services.AddSingleton<ILogger<IntegrityAnchoringService>>(logger));
        var run = context.ServiceProvider.GetRequiredService<AnchoringRun>();
        run.PhaseCompleted = (_, _) => throw new InvalidOperationException("The run failed.");
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);

        // A run that reads candidates reaches the failing phase callback; a failed run returns no result.
        await WaitUntilAsync(async () => await service.RunOnceAsync(CancellationToken.None) is null);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("anchoring run failed"));
    }

    [Test]
    public async Task RunOnceAsync_FirstRunFailsAfterReadingCandidates_ReportsTheDelay()
    {
        using var metrics = new AnchoringMetricsCollector();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority())
                                                                     .WithDelayThreshold(TimeSpan.FromMilliseconds(1)));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        context.ServiceProvider.GetRequiredService<AnchoringRun>().PhaseCompleted = (phase, _) =>
            phase == AnchoringPhase.CandidatesRead ? throw new InvalidOperationException("The run failed.") : Task.CompletedTask;
        await context.AppendStreamAsync(1);

        // Runs before the change stream delivers the candidate read nothing and report nothing.
        await WaitUntilAsync(async () =>
        {
            await service.RunOnceAsync(CancellationToken.None);
            return metrics.Measurements.Any(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelayExceeded);
        });

        (await GetStore(context).Anchors.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0, "the run fails before its commit point");
    }

    [Test]
    public async Task RunOnceAsync_MalformedCandidateBetweenWellFormedOnes_ReportsDelayFromTheOldestReadableCandidate()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();

        // Completes the (empty) recovery scan and hands over to the live change stream, so the three streams below
        // are each read with their own commit time instead of the scan's single snapshot time.
        (await service.RunOnceAsync(CancellationToken.None))!.Outcome.Should().Be(AnchoringRunOutcome.NoCandidates);

        await context.AppendStreamAsync(1);

        // Cluster-time commit timestamps have a resolution of one second, so later streams are committed in later
        // seconds to sort as strictly newer than the oldest one, with the malformed stream committed in between.
        var malformedSecond = await context.WaitForNextServerSecondAsync();
        var malformed = await context.AppendStreamAsync(1);

        // The live change stream only reports an update whose changed fields include _integrity, so the malformed
        // aggregate identifier is delivered through a replace instead of a plain field update.
        var malformedEvent = await context.Events.Find(EventDocumentFields<LedgerAggregate>.ForAggregate<BsonDocument>(malformed)).SingleAsync();
        malformedEvent["AggregateId"] = "malformed";
        await context.Events.ReplaceOneAsync(new BsonDocument("_id", malformedEvent["_id"]), malformedEvent);
        var newerSecond = await context.WaitForNextServerSecondAsync();
        await context.AppendStreamAsync(1);
        using var metrics = new AnchoringMetricsCollector();

        var result = await service.RunOnceAsync(CancellationToken.None);

        // Only the older and the newer stream are valid candidates, the malformed one between them is excluded. The
        // malformed and the newer stream were committed at malformedSecond or later, so reporting either of their
        // commit times instead, or no delay at all, would fail these comparisons.
        result.Should().NotBeNull();
        result.OldestCandidateUtc.Should().NotBeNull().And.BeBefore(malformedSecond);
        var oldest = result.OldestCandidateUtc.GetValueOrDefault();
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelay &&
                                                             measurement.Value >= (newerSecond - oldest).TotalSeconds);
    }

    [Test]
    public async Task RunOnceAsync_OldestCandidateAboveThreshold_ReportsDelayThroughLogAndMetric()
    {
        var logger = new CapturingLogger<IntegrityAnchoringService>();
        using var metrics = new AnchoringMetricsCollector();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority())
                                                                     .WithDelayThreshold(TimeSpan.FromMilliseconds(1)),
                                               configureServices: services => services.AddSingleton<ILogger<IntegrityAnchoringService>>(logger));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);

        await WaitUntilAsync(async () => (await service.RunOnceAsync(CancellationToken.None))?.OldestCandidateUtc is not null);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("above the anchor delay threshold"));
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelayExceeded &&
                                                             measurement.Value > 0);
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelay);
    }

    [Test]
    public async Task RunOnceAsync_OldestCandidateBelowThreshold_RecordsDelayWithoutAlert()
    {
        var logger = new CapturingLogger<IntegrityAnchoringService>();
        using var metrics = new AnchoringMetricsCollector();
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()),
                                               configureServices: services => services.AddSingleton<ILogger<IntegrityAnchoringService>>(logger));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);

        await WaitUntilAsync(async () => (await service.RunOnceAsync(CancellationToken.None))?.OldestCandidateUtc is not null);

        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelay);
        metrics.Measurements.Should().NotContain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.AnchorDelayExceeded);
    }

    [Test]
    public async Task RunOnceAsync_UnconfirmedTimestamp_RecordsTheConfirmationDelayAndAlertsAboveTheThreshold()
    {
        var logger = new CapturingLogger<IntegrityAnchoringService>();
        using var metrics = new AnchoringMetricsCollector();
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()),
                                               timeProvider: timeProvider,
                                               configureServices: services => services.AddSingleton<ILogger<IntegrityAnchoringService>>(logger));
        var service = context.ServiceProvider.GetRequiredService<IntegrityAnchoringService>();
        await context.AppendStreamAsync(1);

        await WaitUntilAsync(async () => (await service.RunOnceAsync(CancellationToken.None))?.Outcome == AnchoringRunOutcome.Completed);

        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.RevocationConfirmationDelay);
        metrics.Measurements.Should().NotContain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.RevocationConfirmationDelayExceeded);
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);

        // The CRL the authority serves stays issued too early, so the token remains unconfirmed.
        timeProvider.Advance(TimeSpan.FromHours(73));
        await service.RunOnceAsync(CancellationToken.None);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("above the revocation confirmation delay threshold"));
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.RevocationConfirmationDelayExceeded);
        metrics.Measurements.Should().Contain(measurement => measurement.Instrument == IntegrityMetrics.Instruments.RevocationConfirmationDelay &&
                                                             measurement.Value > TimeSpan.FromHours(72).TotalSeconds);
    }

    [Test]
    public async Task StartedAsync_AfterStartup_RunsAtTheConfiguredInterval()
    {
        var interval = TimeSpan.FromMinutes(10);
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()).WithInterval(interval),
                                               timeProvider: timeProvider,
                                               configureServices: services => services.AddLogging());
        var store = GetStore(context);
        var stateCollection = context.MongoHelper.Database.GetCollection<BsonDocument>(
            context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>().ChangeStreamStateCollectionName);
        var hostedService = context.ServiceProvider.GetServices<IHostedService>().OfType<IntegrityAnchoringHostedService>().Single();

        await hostedService.StartAsync(CancellationToken.None);
        await hostedService.StartedAsync(CancellationToken.None);
        try
        {
            // The run at startup acknowledges the empty recovery scan of the new database.
            await WaitUntilAsync(async () => await stateCollection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty) > 0);
            var stream = await context.AppendStreamAsync(1);
            await Task.Delay(TimeSpan.FromSeconds(1));
            var anchoredBeforeInterval = await IsAnchoredAsync(store, stream);

            // Advancing only after a run had time to finish keeps the clock from expiring that run's lock lease.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!await IsAnchoredAsync(store, stream))
            {
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail("The hosted run did not anchor the stream within the timeout.");
                }

                timeProvider.Advance(interval);
                await WaitUntilAsync(() => IsAnchoredAsync(store, stream), TimeSpan.FromSeconds(3), false);
            }

            anchoredBeforeInterval.Should().BeFalse();
        }
        finally
        {
            await hostedService.StoppingAsync(CancellationToken.None);
            await hostedService.StopAsync(CancellationToken.None);
            await hostedService.StoppedAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// A hook that registers a throwing callback on its token, reports that through <paramref name="registered"/>, and
    /// runs until the token is cancelled.
    /// </summary>
    private static Func<IServiceProvider, CompletedAnchor, CancellationToken, Task> ThrowingCallbackHook(TaskCompletionSource registered)
        => async (_, _, token) =>
        {
            token.Register(() => throw new InvalidOperationException("callback failed"));
            registered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                // The notifier cancelled the hook, as the test intends.
            }
        };

    /// <summary>
    /// Creates a logger that, when asked to, fails while recording the warning about a failing cancellation callback,
    /// as a faulty logging provider would.
    /// </summary>
    private static RecordingLogger<AnchorCompletionNotifier> CreateCallbackWarningLogger(Boolean failsOnTheCallbackWarning)
        => failsOnTheCallbackWarning
            ? new RecordingLogger<AnchorCompletionNotifier>
            {
                OnLog = entry =>
                {
                    if (entry.Message.StartsWith("A cancellation callback failed", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("logger failed");
                    }
                }
            }
            : new RecordingLogger<AnchorCompletionNotifier>();

    private static AnchorStore GetStore(LedgerStoreContext context)
        => new(context.MongoHelper, context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>());

    /// <summary>
    /// Like <see cref="IsAnchoredAsync"/>, but matched by <paramref name="aggregateType"/> too: used to force two
    /// different aggregate types sharing one <see cref="AnchorLeaf.AggregateId"/> to be anchored in two strictly
    /// separate, ordered runs.
    /// </summary>
    private static async Task<Boolean> IsAggregateAnchoredAsync(AnchorStore store, String aggregateType, Guid stream, Int64 version = 1)
    {
        var anchors = (await store.Anchors.Find(new BsonDocument(AnchorStore.StatusField, nameof(AnchorStatus.Completed))).ToListAsync())
            .Select(AnchorStore.ReadAnchor);
        foreach (var anchor in anchors)
        {
            var leaves = await store.ReadLeavesAsync(anchor.Id, CancellationToken.None);
            if (leaves.Any(leaf => leaf.AggregateType == aggregateType && leaf.AggregateId == stream && leaf.Version >= version))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<Boolean> IsAnchoredAsync(AnchorStore store, Guid stream, Int64 version = 1)
    {
        var anchors = (await store.Anchors.Find(new BsonDocument(AnchorStore.StatusField, nameof(AnchorStatus.Completed))).ToListAsync())
            .Select(AnchorStore.ReadAnchor);
        foreach (var anchor in anchors)
        {
            var leaves = await store.ReadLeavesAsync(anchor.Id, CancellationToken.None);
            if (leaves.Any(leaf => leaf.AggregateId == stream && leaf.Version >= version))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task RunUntilAsync(AnchoringRun run, Func<AnchoringRunResult, Task<Boolean>> isDone)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await isDone.Invoke(await run.RunAsync()))
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The expected anchoring state was not reached within the timeout.");
            }

            await Task.Delay(50);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<Boolean>> condition, TimeSpan? timeout = null, Boolean failOnTimeout = true)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (!await condition.Invoke())
        {
            if (DateTime.UtcNow > deadline)
            {
                if (failOnTimeout)
                {
                    Assert.Fail("The expected state was not reached within the timeout.");
                }

                return;
            }

            await Task.Delay(100);
        }
    }

    private static AnchorCompletionNotifier CreateNotifier(LedgerStoreContext context,
                                                           Func<IServiceProvider, CompletedAnchor, CancellationToken, Task> hook,
                                                           ILogger<AnchorCompletionNotifier> logger)
        => new(context.MongoHelper,
               context.ServiceProvider.GetRequiredService<IntegrityAnchoringOptions>(),
               context.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
               hook,
               TimeProvider.System,
               logger)
        {
            LeaseCheckInterval = TimeSpan.FromMilliseconds(50)
        };

    private async Task<(LedgerStoreContext Context, AnchorStore Store)> CreateContextWithCompletedAnchorAsync()
    {
        var testAuthority = CreateTestAuthority();
        var context = await CreateContextAsync(anchoring => anchoring.WithTimestampAuthority(_ => testAuthority.CreateAuthority()));
        var store = GetStore(context);
        var stream = await context.AppendStreamAsync(1);
        await RunUntilAsync(context.ServiceProvider.GetRequiredService<AnchoringRun>(), _ => IsAnchoredAsync(store, stream));
        return (context, store);
    }

    private async Task<LedgerStoreContext> CreateContextAsync(Action<IntegrityAnchoringBuilder> configure,
                                                              String? databaseName = null,
                                                              TimeProvider? timeProvider = null,
                                                              Action<IServiceCollection>? configureServices = null)
    {
        var context = await LedgerStoreContext.CreateAsync(_container,
                                                           databaseName: databaseName,
                                                           timeProvider: timeProvider,
                                                           configureMongo: mongo =>
                                                           {
                                                               configureServices?.Invoke(mongo.Services);
                                                               mongo.WithIntegrityAnchoring(configure);
                                                           });
        _contexts.Add(context);
        return context;
    }

    private TestTimestampAuthority CreateTestAuthority()
    {
        var testAuthority = new TestTimestampAuthority();
        _testAuthorities.Add(testAuthority);
        return testAuthority;
    }
}
