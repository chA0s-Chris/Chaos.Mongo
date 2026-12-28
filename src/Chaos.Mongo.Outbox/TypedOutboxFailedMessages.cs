// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using MongoDB.Bson;

internal sealed class TypedOutboxFailedMessages<TOutbox> : IOutboxFailedMessages<TOutbox>
{
    private readonly OutboxFailedMessages _failedMessages;

    public TypedOutboxFailedMessages(OutboxFailedMessages failedMessages) => _failedMessages = failedMessages;

    public Task<Int64> CountAsync(CancellationToken cancellationToken = default) => _failedMessages.CountAsync(cancellationToken);

    public Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default) => _failedMessages.DeleteAllAsync(cancellationToken);

    public Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default) => _failedMessages.DeleteAsync(id, cancellationToken);

    public Task<IReadOnlyList<OutboxMessage>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default)
        => _failedMessages.ListAsync(afterId, limit, cancellationToken);

    public Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default) => _failedMessages.RequeueAllAsync(cancellationToken);

    public Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default) => _failedMessages.RequeueAsync(id, cancellationToken);
}
