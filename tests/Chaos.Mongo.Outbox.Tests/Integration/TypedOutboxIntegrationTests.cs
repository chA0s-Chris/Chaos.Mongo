// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using System.Collections.Concurrent;
using System.Diagnostics;
using Testcontainers.MongoDb;

[Category("Integration")]
public class TypedOutboxIntegrationTests
{
    private MongoDbContainer _container;

    [OneTimeSetUp]
    public async Task GetMongoDbContainer() => _container = await MongoDbTestContainer.StartContainerAsync();

    [Test]
    public async Task AddMessageAsync_DestinationRegistry_RejectsUnregisteredPayloadAndRequiresTransaction()
    {
        await using var provider = CreateServices().BuildServiceProvider();
        var helper = provider.GetRequiredService<IMongoHelper>();
        using var session = await helper.Client.StartSessionAsync();
        var first = provider.GetRequiredService<IOutbox<FirstDestination>>();
        var second = provider.GetRequiredService<IOutbox<SecondDestination>>();
        // The assertion below invokes the delegate before the session is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var noTransaction = () => first.AddMessageAsync(session, new AnotherTestPayload());
        await noTransaction.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active MongoDB transaction*");
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        session.StartTransaction();
        await first.AddMessageAsync(session, new AnotherTestPayload());
        // The assertion below invokes the delegate before the session is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var wrongDestination = () => second.AddMessageAsync(session, new AnotherTestPayload());
        await wrongDestination.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not registered*");
        await session.CommitTransactionAsync();
        (await helper.Database.GetCollection<OutboxMessage>("First").CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty)).Should().Be(1);
        (await helper.Database.GetCollection<OutboxMessage>("Second").CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty)).Should().Be(0);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AddMessageAsync_SharedTransaction_CommitsOrRollsBackEveryDestination(Boolean commit)
    {
        await using var provider = CreateServices().BuildServiceProvider();
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        var helper = provider.GetRequiredService<IMongoHelper>();
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        await provider.GetRequiredService<IOutbox<FirstDestination>>().AddMessageAsync(session, new TestPayload
        {
            Name = "Shared"
        }, "transaction");
        await provider.GetRequiredService<IOutbox<SecondDestination>>().AddMessageAsync(session, new TestPayload
        {
            Name = "Shared"
        }, "transaction");
        await provider.GetRequiredService<IOutbox>().AddMessageAsync(session, new TestPayload
        {
            Name = "Shared"
        }, "transaction");
        if (commit)
            await session.CommitTransactionAsync();
        else
            await session.AbortTransactionAsync();

        foreach (var name in new[]
                 {
                     "First",
                     "Second",
                     "Outbox"
                 })
        {
            var messages = await helper.Database.GetCollection<OutboxMessage>(name).Find(FilterDefinition<OutboxMessage>.Empty).ToListAsync();
            messages.Should().HaveCount(commit ? 1 : 0);
            if (commit)
            {
                messages[0].Type.Should().Be(name);
                messages[0].Payload["Name"].AsString.Should().Be("Shared");
                messages[0].CorrelationId.Should().Be("transaction");
                var document = await helper.Database.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
                document.Should().NotContain(e => e.Name == "OutboxIdentity");
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Processor_FactoryCreatedPublisher_ReceivesMessages(Boolean typed)
    {
        var sink = new TestOutboxPublisher();
        var invocations = 0;
        var mongoBuilder = new ServiceCollection()
                           .AddLogging()
                           .AddMongo(_container.GetConnectionString(), TestDatabases.NewName("TypedOutboxFactory"), o =>
                           {
                               o.RunConfiguratorsOnStartup = false;
                               o.ApplyMigrationsOnStartup = false;
                           });

        void ConfigureFactory(OutboxBuilder o) => o.WithMessage<TestPayload>("TestPayload")
                                                   .WithPollingInterval(TimeSpan.FromMilliseconds(50))
                                                   .WithPublisher(_ =>
                                                   {
                                                       Interlocked.Increment(ref invocations);
                                                       return sink;
                                                   }, ServiceLifetime.Scoped);

        if (typed)
            mongoBuilder.WithOutbox<FirstDestination>(ConfigureFactory);
        else
            mongoBuilder.WithOutbox(ConfigureFactory);

        await using var provider = mongoBuilder.Services.BuildServiceProvider();
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        var outbox = typed ? provider.GetRequiredService<IOutbox<FirstDestination>>() : provider.GetRequiredService<IOutbox>();
        var processor = typed
            ? provider.GetRequiredService<IOutboxProcessor<FirstDestination>>()
            : provider.GetRequiredService<IOutboxProcessor>();
        using (var session = await provider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync())
        {
            session.StartTransaction();
            await outbox.AddMessageAsync(session, new TestPayload
            {
                Name = "From factory"
            });
            await session.CommitTransactionAsync();
        }

        await processor.StartAsync();
        await WaitUntilAsync(() => Task.FromResult(!sink.PublishedMessages.IsEmpty));
        await processor.StopAsync();

        sink.PublishedMessages.Should().ContainSingle().Which.Type.Should().Be("TestPayload");
        invocations.Should().BePositive();
    }

    [Test]
    public async Task Processor_PublisherOnlyAsyncDisposable_DisposesWithoutThrowing()
    {
        var hub = new TypedPublicationHub();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(hub);
        services.AddMongo(_container.GetConnectionString(), TestDatabases.NewName("TypedOutboxAsyncOnly"), o =>
                {
                    o.RunConfiguratorsOnStartup = false;
                    o.ApplyMigrationsOnStartup = false;
                })
                .WithOutbox<FirstDestination>(o => o.WithCollectionName("First")
                                                    .WithMessage<TestPayload>("First")
                                                    .WithPublisher<TrackedAsyncOnlyPublisher>(ServiceLifetime.Scoped)
                                                    .WithPollingInterval(TimeSpan.FromMilliseconds(50)));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        using (var session = await provider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync())
        {
            session.StartTransaction();
            await provider.GetRequiredService<IOutbox<FirstDestination>>().AddMessageAsync(session, new TestPayload());
            await session.CommitTransactionAsync();
        }

        var processor = provider.GetRequiredService<IOutboxProcessor<FirstDestination>>();
        try
        {
            await processor.StartAsync();
            await WaitUntilAsync(() => Task.FromResult(hub.Publications.Count == 1));
        }
        finally
        {
            await processor.StopAsync();
        }

        await WaitUntilAsync(() => Task.FromResult(!hub.Disposed.IsEmpty));
        hub.Disposed.Should().ContainSingle();
    }

    [Test]
    public async Task RunConfiguratorsAsync_DifferentRetentionPolicies_CreatesIndependentIndexes()
    {
        await using var provider = CreateServices().BuildServiceProvider();
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        var database = provider.GetRequiredService<IMongoHelper>().Database;
        foreach (var (name, days) in new[]
                 {
                     ("First", 1),
                     ("Second", 2),
                     ("Outbox", 0)
                 })
        {
            var indexes = await (await database.GetCollection<OutboxMessage>(name).Indexes.ListAsync()).ToListAsync();
            indexes.Should().Contain(i => i["name"] == "IX_Outbox_Polling").And.Contain(i => i["name"] == "IX_Outbox_Failed");
            var ttl = indexes.Where(i => i.Contains("expireAfterSeconds")).ToArray();
            ttl.Should().HaveCount(days == 0 ? 0 : 2);
            foreach (var index in ttl)
                index["expireAfterSeconds"].ToDouble().Should().Be(TimeSpan.FromDays(days).TotalSeconds);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StartAsync_BlockedOrFailingDestination_OtherOutboxesProgressIndependently(Boolean fail)
    {
        var services = CreateServices();
        await using var provider = services.BuildServiceProvider();
        var hub = provider.GetRequiredService<TypedPublicationHub>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Handlers["First"] = async token =>
        {
            using var registration = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            if (fail)
                throw new InvalidOperationException("First destination unavailable");
            await release.Task.WaitAsync(token);
        };
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        await EnqueueAsync(provider);
        var first = provider.GetRequiredService<IOutboxProcessor<FirstDestination>>();
        var second = provider.GetRequiredService<IOutboxProcessor<SecondDestination>>();
        var original = provider.GetRequiredService<IOutboxProcessor>();
        await first.StartAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            hub.Publications.Should().NotContain(p => p.Destination != "First");
            await second.StartAsync();
            await original.StartAsync();
            await WaitUntilAsync(async () => await StateAsync(provider, "Second") == OutboxMessageState.Processed &&
                                             await StateAsync(provider, "Outbox") == OutboxMessageState.Processed);
            await second.StopAsync();
            canceled.Task.IsCompleted.Should().BeFalse("stopping Second must not cancel First");
            if (fail)
            {
                await WaitUntilAsync(async () => await StateAsync(provider, "First") == OutboxMessageState.Failed);
                var message = await Collection(provider, "First").Find(FilterDefinition<OutboxMessage>.Empty).SingleAsync();
                message.AttemptCount.Should().Be(1);
                message.Error.Should().Be("First destination unavailable");
            }
            else
            {
                (await StateAsync(provider, "First")).Should().Be(OutboxMessageState.Pending);
                release.TrySetResult();
                await WaitUntilAsync(async () => await StateAsync(provider, "First") == OutboxMessageState.Processed);
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first.StopAsync(), second.StopAsync(), original.StopAsync());
        }
    }

    [Test]
    public async Task StartAsync_DifferentFiltersAndRetryPolicies_KeepEligibilityAndFailuresIsolated()
    {
        await using var provider = CreateServices(filterSecond: true).BuildServiceProvider();
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        await EnqueueAsync(provider);
        var hub = provider.GetRequiredService<TypedPublicationHub>();
        hub.Handlers["First"] = _ => throw new InvalidOperationException("Failed");
        hub.Handlers["Outbox"] = _ => throw new InvalidOperationException("Retry");
        var first = provider.GetRequiredService<IOutboxProcessor<FirstDestination>>();
        var second = provider.GetRequiredService<IOutboxProcessor<SecondDestination>>();
        var original = provider.GetRequiredService<IOutboxProcessor>();
        try
        {
            await Task.WhenAll(first.StartAsync(), second.StartAsync(), original.StartAsync());
            await WaitUntilAsync(async () =>
            {
                if (await StateAsync(provider, "First") != OutboxMessageState.Failed)
                {
                    return false;
                }

                // AttemptCount is granted atomically at claim time, before PublishAsync runs, so waiting on it
                // alone could observe the Outbox claim before its own resolved failure is actually recorded. Wait
                // for the failure's own writes too: the error message set, the lock released, and the next
                // attempt scheduled.
                var outboxMessage = await Collection(provider, "Outbox").Find(FilterDefinition<OutboxMessage>.Empty).SingleAsync();

                return outboxMessage.AttemptCount == 1 &&
                       outboxMessage.Error is not null &&
                       !outboxMessage.IsLocked &&
                       outboxMessage.NextAttemptUtc is not null;
            });
            (await StateAsync(provider, "Second")).Should().Be(OutboxMessageState.Pending);
            var retry = await Collection(provider, "Outbox").Find(FilterDefinition<OutboxMessage>.Empty).SingleAsync();
            retry.State.Should().Be(OutboxMessageState.Pending);
            retry.NextAttemptUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(20));
            hub.Publications.Should().NotContain(p => p.Destination == "Second");
            // Only Second's filter excludes this correlation ID; changing eligibility lets its own processor proceed.
            await Collection(provider, "Second").UpdateOneAsync(FilterDefinition<OutboxMessage>.Empty,
                                                                Builders<OutboxMessage>.Update.Set(m => m.CorrelationId, "eligible"));
            await WaitUntilAsync(async () => await StateAsync(provider, "Second") == OutboxMessageState.Processed);
        }
        finally
        {
            await Task.WhenAll(first.StopAsync(), second.StopAsync(), original.StopAsync());
        }
    }

    [TestCase(ServiceLifetime.Transient)]
    [TestCase(ServiceLifetime.Scoped)]
    [TestCase(ServiceLifetime.Singleton)]
    public async Task StartAsync_SharedPublisherImplementation_ResolvesPerDestinationAndBatch(ServiceLifetime lifetime)
    {
        await using var provider = CreateServices(lifetime: lifetime).BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
        await provider.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        var hub = provider.GetRequiredService<TypedPublicationHub>();
        await EnqueueAsync(provider);
        var first = provider.GetRequiredService<IOutboxProcessor<FirstDestination>>();
        var second = provider.GetRequiredService<IOutboxProcessor<SecondDestination>>();
        var original = provider.GetRequiredService<IOutboxProcessor>();
        try
        {
            await Task.WhenAll(first.StartAsync(), second.StartAsync(), original.StartAsync());
            await WaitUntilAsync(() => Task.FromResult(hub.Publications.Count == 3));
            await EnqueueAsync(provider);
            await WaitUntilAsync(() => Task.FromResult(hub.Publications.Count == 6));
        }
        finally
        {
            await Task.WhenAll(first.StopAsync(), second.StopAsync(), original.StopAsync());
        }

        var publications = hub.Publications.ToArray();
        foreach (var destination in new[]
                 {
                     "First",
                     "Second",
                     "Outbox"
                 })
        {
            var own = publications.Where(p => p.Destination == destination).Select(p => p.PublisherId).ToArray();
            own.Should().HaveCount(2);
            own.Distinct().Should().HaveCount(destination == "First" && lifetime != ServiceLifetime.Singleton ? 2 : 1);
            publications.Where(p => p.Destination != destination).Should().NotContain(p => own.Contains(p.PublisherId));
        }

        if (lifetime != ServiceLifetime.Singleton)
            hub.Disposed.Should().Contain(publications.Where(p => p.Destination == "First").Select(p => p.PublisherId));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task StopAsync_DelayedPublisher_CancelsEveryProcessorBeforeWaiting(Boolean expireShutdown, Boolean blockCallback)
    {
        var services = CreateServices(true);
        using var host = new HostBuilder().ConfigureServices(s =>
        {
            foreach (var descriptor in services)
                s.Add(descriptor);
        }).Build();
        var hub = host.Services.GetRequiredService<TypedPublicationHub>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callbackRelease = new ManualResetEventSlim();
        hub.Handlers["First"] = async token =>
        {
            using var registration = token.Register(() =>
            {
                if (!blockCallback)
                    return;
                callbackEntered.TrySetResult();
                // Cancellation callbacks are synchronous; hold this one until the test releases it.
                // The finally block sets the event and awaits the host shutdown before the event is disposed.
                // ReSharper disable once AccessToDisposedClosure
                callbackRelease.Wait();
            });
            firstEntered.TrySetResult();
            await release.Task;
        };
        hub.Handlers["Second"] = async token =>
        {
            secondEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                // Signal from the handler itself: a token registration disposed by the handler's own
                // unwinding can be unregistered before it runs, which loses the signal.
                secondCanceled.TrySetResult();
                throw;
            }
        };
        await host.Services.GetRequiredService<IOutboxConfiguratorRunner>().RunConfiguratorsAsync();
        await EnqueueAsync(host.Services);
        await host.StartAsync();
        using var shutdown = new CancellationTokenSource();
        var stopping = Task.CompletedTask;
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(10));
            stopping = host.StopAsync(shutdown.Token);
            await secondCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (blockCallback)
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stopping.IsCompleted.Should().BeFalse("First's publisher is still held");
            if (expireShutdown)
            {
                shutdown.Cancel();
                await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            callbackRelease.Set();
            release.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            // Completion cleanup may outlive the host shutdown deadline.
            await WaitUntilAsync(async () => !(await Collection(host.Services, "First").Find(FilterDefinition<OutboxMessage>.Empty).SingleAsync()).IsLocked);
        }
    }

    private static IMongoCollection<OutboxMessage> Collection(IServiceProvider provider, String name)
        => provider.GetRequiredService<IMongoHelper>().Database.GetCollection<OutboxMessage>(name);

    private static void Configure(OutboxBuilder builder, String name, Boolean autoStart)
    {
        builder.WithCollectionName(name).WithMessage<TestPayload>(name)
               .WithPublisher<TrackedTypedPublisher>(ServiceLifetime.Singleton)
               .WithPollingInterval(TimeSpan.FromMilliseconds(50));
        if (autoStart)
            builder.WithAutoStartProcessor();
    }

    private static async Task EnqueueAsync(IServiceProvider provider)
    {
        using var session = await provider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        session.StartTransaction();
        await provider.GetRequiredService<IOutbox<FirstDestination>>().AddMessageAsync(session, new TestPayload());
        await provider.GetRequiredService<IOutbox<SecondDestination>>().AddMessageAsync(session, new TestPayload());
        await provider.GetRequiredService<IOutbox>().AddMessageAsync(session, new TestPayload());
        await session.CommitTransactionAsync();
    }

    private static async Task<OutboxMessageState> StateAsync(IServiceProvider provider, String name)
        => (await Collection(provider, name).Find(FilterDefinition<OutboxMessage>.Empty).SingleAsync()).State;

    private static async Task WaitUntilAsync(Func<Task<Boolean>> condition)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (await condition.Invoke())
                return;
            await Task.Delay(20);
        }

        throw new TimeoutException("Outbox state did not converge within ten seconds.");
    }

    private IServiceCollection CreateServices(Boolean autoStart = false, ServiceLifetime lifetime = ServiceLifetime.Singleton, Boolean filterSecond = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TypedPublicationHub>();
        services.AddMongo(_container.GetConnectionString(), TestDatabases.NewName("TypedOutbox"), o =>
                {
                    o.RunConfiguratorsOnStartup = false;
                    o.ApplyMigrationsOnStartup = false;
                })
                .WithOutbox<FirstDestination>(o =>
                {
                    Configure(o, "First", autoStart);
                    // MaxRetries = 0 means one total attempt under the unified meaning, so the single failure
                    // exercised by StartAsync_BlockedOrFailingDestination_OtherOutboxesProgressIndependently
                    // exhausts it immediately, matching this test's expectations.
                    o.WithMessage<AnotherTestPayload>().WithPublisher<TrackedTypedPublisher>(lifetime)
                     .WithRetentionPeriod(TimeSpan.FromDays(1)).WithExpireFailedMessages().WithBatchSize(1).WithMaxRetries(0)
                     .WithLockLeaseTime(TimeSpan.FromSeconds(20));
                })
                .WithOutbox<SecondDestination>(o =>
                {
                    Configure(o, "Second", autoStart);
                    o.WithRetentionPeriod(TimeSpan.FromDays(2)).WithExpireFailedMessages().WithBatchSize(3).WithLockLeaseTime(TimeSpan.FromSeconds(60));
                    if (filterSecond)
                        o.WithProcessingFilter(Builders<OutboxMessage>.Filter.Eq(m => m.CorrelationId, "eligible"));
                })
                .WithOutbox(o =>
                {
                    Configure(o, "Outbox", autoStart);
                    o.WithRetryBackoff(TimeSpan.FromMinutes(30), TimeSpan.FromHours(1));
                });
        return services;
    }
}

internal sealed class TypedPublicationHub
{
    public ConcurrentBag<Guid> Disposed { get; } = [];
    public ConcurrentDictionary<String, Func<CancellationToken, Task>> Handlers { get; } = new();
    public ConcurrentBag<(String Destination, Guid PublisherId)> Publications { get; } = [];
}

internal sealed class TrackedAsyncOnlyPublisher : IOutboxPublisher, IAsyncDisposable
{
    private readonly TypedPublicationHub _hub;
    private readonly Guid _id = Guid.NewGuid();

    public TrackedAsyncOnlyPublisher(TypedPublicationHub hub) => _hub = hub;

    public ValueTask DisposeAsync()
    {
        _hub.Disposed.Add(_id);
        return ValueTask.CompletedTask;
    }

    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        _hub.Publications.Add((message.Type, _id));
        if (_hub.Handlers.TryGetValue(message.Type, out var handler))
            await handler.Invoke(cancellationToken);
    }
}

internal sealed class TrackedTypedPublisher : IOutboxPublisher, IDisposable
{
    private readonly TypedPublicationHub _hub;
    private readonly Guid _id = Guid.NewGuid();

    public TrackedTypedPublisher(TypedPublicationHub hub) => _hub = hub;

    public void Dispose() => _hub.Disposed.Add(_id);

    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        _hub.Publications.Add((message.Type, _id));
        if (_hub.Handlers.TryGetValue(message.Type, out var handler))
            await handler.Invoke(cancellationToken);
    }
}
