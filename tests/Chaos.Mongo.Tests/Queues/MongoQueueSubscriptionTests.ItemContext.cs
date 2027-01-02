// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Queues;

using Chaos.Mongo.Queues;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

public partial class MongoQueueSubscriptionTests
{
    private static readonly DateTime ItemCreatedUtc = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [TestCaseSource(nameof(ContextHandlerRegistrations))]
    public async Task ProcessQueueItemAsync_ContextHandler_ReceivesPayloadContextAndToken(Action<MongoQueueBuilder<TestPayload>> registerHandler)
    {
        // Arrange
        var collection = new FailureTrackingQueueItemCollection(ObjectId.GenerateNewId(), ItemCreatedUtc)
        {
            AttemptCount = 1
        };
        using var cancellation = new CancellationTokenSource();

        // Act
        var calls = await ProcessAsync(collection, maxRetries: 3, registerHandler, cancellation.Token);

        // Assert
        var call = calls.Should().ContainSingle().Subject;
        call.Payload.Should().BeSameAs(collection.Payload);
        call.CancellationToken.Should().Be(cancellation.Token);
        call.Context.Should().BeEquivalentTo(new MongoQueueItemContext
        {
            AttemptNumber = 2,
            CreatedUtc = ItemCreatedUtc,
            IsLastAttempt = false,
            ItemId = collection.QueueItemId
        });
    }

    [TestCaseSource(nameof(PayloadHandlerRegistrations))]
    public async Task ProcessQueueItemAsync_HandlerWithoutContext_ReceivesPayloadAndToken(Action<MongoQueueBuilder<TestPayload>> registerHandler)
    {
        // Arrange
        var collection = new FailureTrackingQueueItemCollection(ObjectId.GenerateNewId(), ItemCreatedUtc);
        using var cancellation = new CancellationTokenSource();

        // Act
        var calls = await ProcessAsync(collection, maxRetries: 3, registerHandler, cancellation.Token);

        // Assert
        var call = calls.Should().ContainSingle().Subject;
        call.Payload.Should().BeSameAs(collection.Payload);
        call.CancellationToken.Should().Be(cancellation.Token);
        call.Context.Should().BeNull();
    }

    [TestCase(0, 0L, true)]
    [TestCase(1, 0L, false)]
    [TestCase(1, 1L, true)]
    [TestCase(3, 2L, false)]
    [TestCase(3, 3L, true)]
    [TestCase(Int32.MaxValue, Int32.MaxValue - 1L, false)]
    [TestCase(Int32.MaxValue, (Int64)Int32.MaxValue, true)]
    [TestCase(null, 0L, false)]
    [TestCase(null, Int32.MaxValue + 1L, false)]
    public async Task ProcessQueueItemAsync_FailingContextHandler_LastAttemptFlagMatchesRetryDecision(Int32? maxRetries,
                                                                                                      Int64 previousAttempts,
                                                                                                      Boolean expectedLastAttempt)
    {
        // Arrange
        var collection = new FailureTrackingQueueItemCollection(ObjectId.GenerateNewId(), ItemCreatedUtc)
        {
            AttemptCount = previousAttempts
        };

        // Act
        var calls = await ProcessAsync(collection, maxRetries, queue => queue.WithPayloadHandler<FailingContextHandler>());

        // Assert
        var context = calls.Should().ContainSingle().Subject.Context;
        context.Should().NotBeNull();
        context.AttemptNumber.Should().Be(previousAttempts + 1);
        context.IsLastAttempt.Should().Be(expectedLastAttempt);
        collection.TerminalTransitionCount.Should().Be(expectedLastAttempt ? 1 : 0, "the flag must announce what happens when the attempt fails");
        collection.DeferredUtc.HasValue.Should().Be(!expectedLastAttempt);
    }

    private static IEnumerable<TestCaseData<Action<MongoQueueBuilder<TestPayload>>>> ContextHandlerRegistrations()
    {
        yield return CreateRegistration("type parameter", queue => queue.WithPayloadHandler<RecordingContextHandler>());
        yield return CreateRegistration("type", queue => queue.WithPayloadHandler(typeof(RecordingContextHandler)));
        yield return CreateRegistration("factory",
                                        queue => queue.WithPayloadHandler(sp => new RecordingContextHandler(sp.GetRequiredService<List<HandlerCall>>())));
        yield return CreateRegistration("contravariant factory",
                                        queue => queue.WithPayloadHandler(sp => new ContravariantContextHandler(sp.GetRequiredService<List<HandlerCall>>())));
    }

    private static TestCaseData<Action<MongoQueueBuilder<TestPayload>>> CreateRegistration(String name, Action<MongoQueueBuilder<TestPayload>> registerHandler)
        => new TestCaseData<Action<MongoQueueBuilder<TestPayload>>>(registerHandler).SetArgDisplayNames(name);

    private static IEnumerable<TestCaseData<Action<MongoQueueBuilder<TestPayload>>>> PayloadHandlerRegistrations()
    {
        yield return CreateRegistration("type parameter", queue => queue.WithPayloadHandler<RecordingPayloadHandler>());
        yield return CreateRegistration("type", queue => queue.WithPayloadHandler(typeof(RecordingPayloadHandler)));
        yield return CreateRegistration("factory",
                                        queue => queue.WithPayloadHandler(sp => new RecordingPayloadHandler(sp.GetRequiredService<List<HandlerCall>>())));
    }

    /// <summary>
    /// Registers the handler with the public builder, processes the item of <paramref name="collection"/> once, and
    /// returns the calls that reached the handler. The registration never connects to its server.
    /// </summary>
    private static async Task<IReadOnlyList<HandlerCall>> ProcessAsync(FailureTrackingQueueItemCollection collection,
                                                                       Int32? maxRetries,
                                                                       Action<MongoQueueBuilder<TestPayload>> registerHandler,
                                                                       CancellationToken cancellationToken = default)
    {
        var calls = new List<HandlerCall>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(calls);
        services.AddMongo(MongoUrl.Create("mongodb://localhost:27017"), "unused")
                .WithQueue<TestPayload>(queue =>
                {
                    registerHandler.Invoke(queue);
                    _ = maxRetries switch
                    {
                        null => queue,
                        0 => queue.WithNoRetry(),
                        _ => queue.WithMaxRetries(maxRetries.Value)
                    };
                });
        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        await using var sut = CreateSubscription(queueDefinition: serviceProvider.GetRequiredService<IMongoQueue<TestPayload>>().QueueDefinition,
                                                 payloadHandlerFactory: serviceProvider.GetRequiredService<IMongoQueuePayloadHandlerFactory>(),
                                                 serviceScopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>());
        var process = GetPrivateMethod("ProcessQueueItemAsync",
                                       [typeof(IMongoCollection<MongoQueueItem<TestPayload>>), typeof(ObjectId), typeof(CancellationToken)]);
        await (Task)process.Invoke(sut, [collection, collection.QueueItemId, cancellationToken])!;

        return calls;
    }

    /// <summary>
    /// Handles any payload type, so only the contravariance of the interface makes it a handler for the queue's type.
    /// </summary>
    private sealed class ContravariantContextHandler : IMongoQueueContextPayloadHandler<Object>
    {
        private readonly List<HandlerCall> _calls;

        public ContravariantContextHandler(List<HandlerCall> calls) => _calls = calls;

        public Task HandlePayloadAsync(Object payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            _calls.Add(new HandlerCall(payload, context, cancellationToken));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingContextHandler : IMongoQueueContextPayloadHandler<TestPayload>
    {
        private readonly List<HandlerCall> _calls;

        public FailingContextHandler(List<HandlerCall> calls) => _calls = calls;

        public Task HandlePayloadAsync(TestPayload payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            _calls.Add(new HandlerCall(payload, context, cancellationToken));
            return Task.FromException(new InvalidOperationException("handler failed"));
        }
    }

    /// <summary>
    /// What a handler received. The context is <c>null</c> when the method without a context was called.
    /// </summary>
    private sealed record HandlerCall(Object Payload, MongoQueueItemContext? Context, CancellationToken CancellationToken);

    private sealed class RecordingContextHandler : IMongoQueueContextPayloadHandler<TestPayload>
    {
        private readonly List<HandlerCall> _calls;

        public RecordingContextHandler(List<HandlerCall> calls) => _calls = calls;

        public Task HandlePayloadAsync(TestPayload payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            _calls.Add(new HandlerCall(payload, context, cancellationToken));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingPayloadHandler : IMongoQueuePayloadHandler<TestPayload>
    {
        private readonly List<HandlerCall> _calls;

        public RecordingPayloadHandler(List<HandlerCall> calls) => _calls = calls;

        public Task HandlePayloadAsync(TestPayload payload, CancellationToken cancellationToken = default)
        {
            _calls.Add(new HandlerCall(payload, null, cancellationToken));
            return Task.CompletedTask;
        }
    }
}
