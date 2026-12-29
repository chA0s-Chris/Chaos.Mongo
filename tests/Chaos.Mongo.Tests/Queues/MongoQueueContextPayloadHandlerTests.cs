// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests.Queues;

using Chaos.Mongo.Queues;
using FluentAssertions;
using MongoDB.Bson;
using NUnit.Framework;

public class MongoQueueContextPayloadHandlerTests
{
    [Test]
    public async Task HandlePayloadAsync_ContextCreatedByTest_HandlerReadsAllValues()
    {
        // Arrange: no container, subscription or database is involved.
        var handler = new ContextOnlyHandler();
        var context = new MongoQueueItemContext
        {
            AttemptNumber = 3,
            CreatedUtc = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            IsLastAttempt = true,
            ItemId = ObjectId.Parse("665b0f0e8f1b2c3d4e5f6071")
        };

        // Act
        await handler.HandlePayloadAsync("payload", context);

        // Assert
        handler.Handled.Should().Equal("payload 665b0f0e8f1b2c3d4e5f6071 3 True 2025-06-01T12:00:00.0000000Z");
    }

    [Test]
    public async Task HandlePayloadAsync_WithoutContextOnContextOnlyHandler_ThrowsNotSupportedExceptionNamingHandler()
    {
        // Arrange
        var handler = new ContextOnlyHandler();
        IMongoQueuePayloadHandler<String> payloadHandler = handler;

        // Act
        var act = () => payloadHandler.HandlePayloadAsync("payload");

        // Assert
        await act.Should().ThrowAsync<NotSupportedException>()
                 .WithMessage($"*{typeof(ContextOnlyHandler)}*{nameof(MongoQueueItemContext)}*");
        handler.Handled.Should().BeEmpty();
    }

    [Test]
    public async Task HandlePayloadAsync_WithoutContextOnHandlerImplementingBothMethods_CallsOwnImplementation()
    {
        // Arrange
        var handler = new BothMethodsHandler();
        IMongoQueuePayloadHandler<String> payloadHandler = handler;

        // Act
        await payloadHandler.HandlePayloadAsync("payload");

        // Assert
        handler.Handled.Should().Equal("payload");
    }

    [Test]
    public async Task HandlePayloadAsync_WithoutContextOnHandlerWithInheritedMethod_CallsInheritedImplementation()
    {
        // Arrange
        var handler = new InheritingHandler();
        IMongoQueuePayloadHandler<String> payloadHandler = handler;

        // Act
        await payloadHandler.HandlePayloadAsync("payload");

        // Assert
        handler.Handled.Should().Equal("payload");
    }

    private sealed class BothMethodsHandler : IMongoQueueContextPayloadHandler<String>
    {
        public List<String> Handled { get; } = [];

        public Task HandlePayloadAsync(String payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The method with the context must not be called.");

        public Task HandlePayloadAsync(String payload, CancellationToken cancellationToken = default)
        {
            Handled.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class ContextOnlyHandler : IMongoQueueContextPayloadHandler<String>
    {
        public List<String> Handled { get; } = [];

        public Task HandlePayloadAsync(String payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
        {
            Handled.Add($"{payload} {context.ItemId} {context.AttemptNumber} {context.IsLastAttempt} {context.CreatedUtc:O}");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A handler from before the context existed, which <see cref="InheritingHandler"/> extends.
    /// </summary>
    private class ExistingHandler : IMongoQueuePayloadHandler<String>
    {
        public List<String> Handled { get; } = [];

        public Task HandlePayloadAsync(String payload, CancellationToken cancellationToken = default)
        {
            Handled.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class InheritingHandler : ExistingHandler, IMongoQueueContextPayloadHandler<String>
    {
        public Task HandlePayloadAsync(String payload, MongoQueueItemContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The method with the context must not be called.");
    }
}
