// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Queues;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// Manages the dead-lettered items of a queue directly in its collection.
/// </summary>
/// <typeparam name="TPayload">The type of payload stored in the queue.</typeparam>
internal sealed class MongoQueueDeadLetters<TPayload> : IMongoQueueDeadLetters<TPayload>
    where TPayload : class
{
    private readonly ILogger<MongoQueueDeadLetters<TPayload>> _logger;
    private readonly IMongoHelper _mongoHelper;

    /// <summary>
    /// Initializes a new instance of the <see cref="MongoQueueDeadLetters{TPayload}"/> class.
    /// </summary>
    /// <param name="mongoHelper">The MongoDB helper for database operations.</param>
    /// <param name="queueDefinition">The queue configuration with the resolved collection name.</param>
    /// <param name="logger">The logger for diagnostic information.</param>
    /// <exception cref="ArgumentNullException">Thrown when any parameter is null.</exception>
    public MongoQueueDeadLetters(IMongoHelper mongoHelper,
                                 MongoQueueDefinition queueDefinition,
                                 ILogger<MongoQueueDeadLetters<TPayload>> logger)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(queueDefinition);
        ArgumentNullException.ThrowIfNull(logger);
        _mongoHelper = mongoHelper;
        QueueDefinition = queueDefinition;
        _logger = logger;
    }

    /// <inheritdoc/>
    public MongoQueueDefinition QueueDefinition { get; }

    /// <summary>
    /// Creates the filter that matches dead-lettered items. A terminal item never holds a lock, so the lock conditions
    /// exclude nothing. They fix every key of the processing index that precedes <c>_id</c>, which lets the server read
    /// the items in <c>_id</c> order from the index instead of sorting all of them.
    /// </summary>
    private static FilterDefinition<MongoQueueItem<TPayload>> CreateDeadLetterFilter()
    {
        var filterBuilder = Builders<MongoQueueItem<TPayload>>.Filter;
        return filterBuilder.Eq(x => x.IsClosed, true) &
               filterBuilder.Eq(x => x.IsLocked, false) &
               filterBuilder.Eq(x => x.LockedUtc, null) &
               filterBuilder.Eq(x => x.IsTerminal, true);
    }

    private static FilterDefinition<MongoQueueItem<TPayload>> CreateDeadLetterFilter(ObjectId id)
        => CreateDeadLetterFilter() & Builders<MongoQueueItem<TPayload>>.Filter.Eq(x => x.Id, id);

    /// <summary>
    /// Creates the update that turns a dead-lettered item into one that was never attempted. The lock fields need no
    /// change, because <see cref="CreateDeadLetterFilter()"/> only matches items without a lock. An instance running 1.0
    /// ignores <see cref="MongoQueueItem.NextAttemptUtc"/>, so an item it made terminal can still have one.
    /// </summary>
    private static UpdateDefinition<MongoQueueItem<TPayload>> CreateRequeueUpdate()
        => Builders<MongoQueueItem<TPayload>>.Update
                                             .Set(x => x.AttemptCount, 0)
                                             .Set(x => x.IsClosed, false)
                                             .Set(x => x.IsTerminal, false)
                                             .Unset(x => x.ClosedUtc)
                                             .Unset(x => x.DeferredUtc)
                                             .Unset(x => x.Error)
                                             .Unset(x => x.NextAttemptUtc);

    private IMongoCollection<MongoQueueItem<TPayload>> GetCollection()
        => _mongoHelper.Database.GetCollection<MongoQueueItem<TPayload>>(QueueDefinition.CollectionName);

    /// <summary>
    /// Gets the collection for a write whose outcome is reported to the caller, which an unacknowledged write cannot do.
    /// </summary>
    private IMongoCollection<MongoQueueItem<TPayload>> GetCollectionForReportedWrite()
    {
        var collection = GetCollection();
        if (!collection.Settings.WriteConcern.IsAcknowledged)
        {
            throw new InvalidOperationException(
                $"The queue collection '{QueueDefinition.CollectionName}' uses an unacknowledged write concern. Requeueing and deleting dead-lettered items need an acknowledged write concern.");
        }

        return collection;
    }

    /// <inheritdoc/>
    public Task<Int64> CountAsync(CancellationToken cancellationToken = default)
        => GetCollection().CountDocumentsAsync(CreateDeadLetterFilter(), cancellationToken: cancellationToken);

    /// <inheritdoc/>
    public async Task<Int64> DeleteAllAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().DeleteManyAsync(CreateDeadLetterFilter(), cancellationToken);

        _logger.LogInformation("Deleted {DeletedCount} dead-lettered items with payload {PayloadType} from queue {CollectionName}",
                               result.DeletedCount,
                               typeof(TPayload).FullName,
                               QueueDefinition.CollectionName);
        return result.DeletedCount;
    }

    /// <inheritdoc/>
    public async Task<Boolean> DeleteAsync(ObjectId id, CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().DeleteOneAsync(CreateDeadLetterFilter(id), cancellationToken);
        if (result.DeletedCount == 0)
        {
            return false;
        }

        _logger.LogInformation("Deleted dead-lettered queue item {QueueItemId} with payload {PayloadType} from queue {CollectionName}",
                               id,
                               typeof(TPayload).FullName,
                               QueueDefinition.CollectionName);
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MongoQueueItem>> ListAsync(ObjectId? afterId = null, Int32 limit = 100, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var filter = CreateDeadLetterFilter();
        if (afterId.HasValue)
        {
            filter &= Builders<MongoQueueItem<TPayload>>.Filter.Gt(x => x.Id, afterId.Value);
        }

        return await GetCollection().Find(filter)
                                    .Sort(Builders<MongoQueueItem<TPayload>>.Sort.Ascending(x => x.Id))
                                    .Limit(limit)
                                    .Project<MongoQueueItem>(Builders<MongoQueueItem<TPayload>>.Projection.Exclude(x => x.Payload))
                                    .ToListAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<Int64> RequeueAllAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().UpdateManyAsync(CreateDeadLetterFilter(), CreateRequeueUpdate(), cancellationToken: cancellationToken);

        _logger.LogInformation("Requeued {RequeuedCount} dead-lettered items with payload {PayloadType} in queue {CollectionName}",
                               result.ModifiedCount,
                               typeof(TPayload).FullName,
                               QueueDefinition.CollectionName);
        return result.ModifiedCount;
    }

    /// <inheritdoc/>
    public async Task<Boolean> RequeueAsync(ObjectId id, CancellationToken cancellationToken = default)
    {
        var result = await GetCollectionForReportedWrite().UpdateOneAsync(CreateDeadLetterFilter(id), CreateRequeueUpdate(), cancellationToken: cancellationToken);
        if (result.ModifiedCount == 0)
        {
            return false;
        }

        _logger.LogInformation("Requeued dead-lettered queue item {QueueItemId} with payload {PayloadType} in queue {CollectionName}",
                               id,
                               typeof(TPayload).FullName,
                               QueueDefinition.CollectionName);
        return true;
    }

    /// <inheritdoc/>
    public async Task<MongoQueueItem<TPayload>?> GetAsync(ObjectId id, CancellationToken cancellationToken = default)
        => await GetCollection().Find(CreateDeadLetterFilter(id)).FirstOrDefaultAsync(cancellationToken);
}
