// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

/// <summary>
/// Defines a handler for processing queue payloads that also receives a <see cref="MongoQueueItemContext"/> with the
/// identifier of the queue item and the number of the attempt.
/// </summary>
/// <typeparam name="TPayload">The type of payload to handle.</typeparam>
/// <remarks>
/// Register it like any other <see cref="IMongoQueuePayloadHandler{TPayload}"/>. The subscription calls only the method
/// with the context. The method without a context is supplied by this interface and throws
/// <see cref="NotSupportedException"/> unless the handler implements it, so code that wraps such a handler must
/// implement this interface as well and pass the context on.
/// </remarks>
public interface IMongoQueueContextPayloadHandler<in TPayload> : IMongoQueuePayloadHandler<TPayload>
    where TPayload : class
{
    /// <summary>
    /// Handles the specified payload asynchronously.
    /// </summary>
    /// <param name="payload">The payload to process.</param>
    /// <param name="context">The queue item that contains the payload, and the current attempt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the payload has been processed.</returns>
    Task HandlePayloadAsync(TPayload payload, MongoQueueItemContext context, CancellationToken cancellationToken = default);

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always thrown, because the handler needs a context.</exception>
    Task IMongoQueuePayloadHandler<TPayload>.HandlePayloadAsync(TPayload payload, CancellationToken cancellationToken)
        => throw new NotSupportedException(
            $"The payload handler {GetType()} needs a {nameof(MongoQueueItemContext)}. " +
            $"Call the {nameof(HandlePayloadAsync)} method of {nameof(IMongoQueueContextPayloadHandler<>)} that accepts one.");
}
