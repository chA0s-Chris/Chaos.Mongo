// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// Manages the failed messages of an outbox directly in its collection.
/// </summary>
internal sealed class OutboxFailedMessages : IOutboxFailedMessages
{
    private readonly ILogger<OutboxFailedMessages> _logger;
    private readonly IMongoHelper _mongoHelper;
    private readonly OutboxOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxFailedMessages"/> class.
    /// </summary>
    /// <param name="mongoHelper">The MongoDB helper for database operations.</param>
    /// <param name="options">The outbox configuration options.</param>
    /// <param name="logger">The logger for diagnostic information.</param>
    /// <exception cref="ArgumentNullException">Thrown when any parameter is null.</exception>
    public OutboxFailedMessages(IMongoHelper mongoHelper, OutboxOptions options, ILogger<OutboxFailedMessages> logger)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _mongoHelper = mongoHelper;
        _options = options;
        _logger = logger;
    }

    private static FilterDefinition<OutboxMessage> CreateFailedFilter()
        => Builders<OutboxMessage>.Filter.Eq(m => m.State, OutboxMessageState.Failed);

    private static FilterDefinition<OutboxMessage> CreateFailedFilter(ObjectId id)
        => CreateFailedFilter() & Builders<OutboxMessage>.Filter.Eq(m => m.Id, id);

    /// <summary>
    /// Creates the update that turns a failed message into one that was never claimed. The lock fields need no change,
    /// because the update that fails a message also releases its lock.
    /// </summary>
    private static UpdateDefinition<OutboxMessage> CreateRequeueUpdate()
        => Builders<OutboxMessage>.Update
                                  .Set(m => m.State, OutboxMessageState.Pending)
                                  .Set(m => m.AttemptCount, 0)
                                  .Unset(m => m.Error)
                                  .Unset(m => m.FailedUtc)
                                  .Unset(m => m.NextAttemptUtc);

    private IMongoCollection<OutboxMessage> GetCollection()
        => _mongoHelper.Database.GetCollection<OutboxMessage>(_options.CollectionName);

    /// <summary>
    /// Gets the collection for a write whose outcome is reported to the caller, which an unacknowledged write cannot do.
    /// </summary>
    private IMongoCollection<OutboxMessage> GetCollectionForReportedWrite()
    {
        var collection = GetCollection();
        if (!collection.Settings.WriteConcern.IsAcknowledged)
        {
            throw new InvalidOperationException(
                $"Outbox '{_options.Identity}' (collection '{_options.CollectionName}') uses an unacknowledged write concern. Requeueing and deleting failed messages need an acknowledged write concern.");
        }

        return collection;
    }

    /// <inheritdoc/>
    public Task<Int64> CountAsync(CancellationToken cancellationToken = default)
        => GetCollection().CountDocumentsAsync(CreateFailedFilter(), cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public async Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().DeleteManyAsync(CreateFailedFilter(), cancellationToken);

        _logger.LogInformation("Deleted {DeletedCount} failed messages from outbox {OutboxIdentity} in collection {CollectionName}",
                               result.DeletedCount,
                               _options.Identity,
                               _options.CollectionName);
        return result.DeletedCount;
    }

    /// <inheritdoc/>
    public async Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().DeleteOneAsync(CreateFailedFilter(id), cancellationToken);
        if (result.DeletedCount == 0)
        {
            return false;
        }

        _logger.LogInformation("Deleted failed message {MessageId} from outbox {OutboxIdentity} in collection {CollectionName}",
                               id,
                               _options.Identity,
                               _options.CollectionName);
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OutboxMessage>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var filter = CreateFailedFilter();
        if (afterId.HasValue)
        {
            filter &= Builders<OutboxMessage>.Filter.Gt(m => m.Id, afterId.Value);
        }

        return await GetCollection().Find(filter)
                                    .Sort(Builders<OutboxMessage>.Sort.Ascending(m => m.Id))
                                    .Limit(limit)
                                    .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().UpdateManyAsync(CreateFailedFilter(), CreateRequeueUpdate(), cancellationToken: cancellationToken);

        _logger.LogInformation("Requeued {RequeuedCount} failed messages of outbox {OutboxIdentity} in collection {CollectionName}",
                               result.ModifiedCount,
                               _options.Identity,
                               _options.CollectionName);
        return result.ModifiedCount;
    }

    /// <inheritdoc/>
    public async Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().UpdateOneAsync(CreateFailedFilter(id), CreateRequeueUpdate(), cancellationToken: cancellationToken);
        if (result.ModifiedCount == 0)
        {
            return false;
        }

        _logger.LogInformation("Requeued failed message {MessageId} of outbox {OutboxIdentity} in collection {CollectionName}",
                               id,
                               _options.Identity,
                               _options.CollectionName);
        return true;
    }
}
