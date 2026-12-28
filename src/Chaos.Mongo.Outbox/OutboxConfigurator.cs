// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

using Chaos.Mongo.Configuration;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// Creates required indexes on the outbox collection at startup.
/// </summary>
/// <remarks>
/// A successful run is remembered for the lifetime of this instance, so later calls return without repeating index work.
/// Failed or canceled runs are not remembered and may be retried. Concurrent callers wait for the run in progress.
/// </remarks>
internal sealed class OutboxConfigurator : IMongoConfigurator
{
    private const String FailedIndexName = "IX_Outbox_Failed";
    private const String FailedTtlIndexName = "IX_Outbox_FailedUtc_TTL";
    private const String ProcessedTtlIndexName = "IX_Outbox_ProcessedUtc_TTL";
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private readonly OutboxOptions _options;
    private Boolean _initialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="OutboxConfigurator"/> class.
    /// </summary>
    /// <param name="options">The outbox configuration options.</param>
    public OutboxConfigurator(OutboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    internal OutboxOptions Options => _options;

    private async Task CreateIndexesAsync(IMongoHelper helper, CancellationToken cancellationToken)
    {
        var collection = helper.Database.GetCollection<OutboxMessage>(_options.CollectionName);

        // Primary polling index: { NextAttemptUtc, LockedUtc, _id } with partial filter State == Pending
        var pollingIndex = new CreateIndexModel<OutboxMessage>(
            Builders<OutboxMessage>.IndexKeys
                                   .Ascending(m => m.NextAttemptUtc)
                                   .Ascending(m => m.LockedUtc)
                                   .Ascending(m => m.Id),
            new CreateIndexOptions<OutboxMessage>
            {
                Name = "IX_Outbox_Polling",
                PartialFilterExpression = Builders<OutboxMessage>.Filter.Eq(m => m.State, OutboxMessageState.Pending)
            });

        await collection.Indexes.CreateOneOrUpdateAsync(pollingIndex, cancellationToken: cancellationToken);

        // Index for managing failed messages: { State, _id } with partial filter State == Failed. MongoDB rejects a partial
        // index on _id alone, so State leads the key.
        var failedIndex = new CreateIndexModel<OutboxMessage>(
            Builders<OutboxMessage>.IndexKeys
                                   .Ascending(m => m.State)
                                   .Ascending(m => m.Id),
            new CreateIndexOptions<OutboxMessage>
            {
                Name = FailedIndexName,
                PartialFilterExpression = Builders<OutboxMessage>.Filter.Eq(m => m.State, OutboxMessageState.Failed)
            });

        await collection.Indexes.CreateOneOrUpdateAsync(failedIndex, cancellationToken: cancellationToken);

        // TTL indexes for processed and failed messages (only if retention period is configured)
        if (_options.RetentionPeriod.HasValue)
        {
            var processedTtlIndex = new CreateIndexModel<OutboxMessage>(
                Builders<OutboxMessage>.IndexKeys.Ascending(m => m.ProcessedUtc),
                new CreateIndexOptions<OutboxMessage>
                {
                    Name = ProcessedTtlIndexName,
                    ExpireAfter = _options.RetentionPeriod.Value,
                    PartialFilterExpression = Builders<OutboxMessage>.Filter.Eq(m => m.State, OutboxMessageState.Processed) &
                                              Builders<OutboxMessage>.Filter.Exists(m => m.ProcessedUtc) &
                                              Builders<OutboxMessage>.Filter.Type(m => m.ProcessedUtc, BsonType.DateTime)
                });

            await collection.Indexes.CreateOneOrUpdateAsync(processedTtlIndex, cancellationToken: cancellationToken);

            if (_options.ExpireFailedMessages)
            {
                var failedTtlIndex = new CreateIndexModel<OutboxMessage>(
                    Builders<OutboxMessage>.IndexKeys.Ascending(m => m.FailedUtc),
                    new CreateIndexOptions<OutboxMessage>
                    {
                        Name = FailedTtlIndexName,
                        ExpireAfter = _options.RetentionPeriod.Value,
                        PartialFilterExpression = Builders<OutboxMessage>.Filter.Eq(m => m.State, OutboxMessageState.Failed) &
                                                  Builders<OutboxMessage>.Filter.Exists(m => m.FailedUtc) &
                                                  Builders<OutboxMessage>.Filter.Type(m => m.FailedUtc, BsonType.DateTime)
                    });

                await collection.Indexes.CreateOneOrUpdateAsync(failedTtlIndex, cancellationToken: cancellationToken);
            }
            else
            {
                await collection.Indexes.DropOneIfExistsAsync(FailedTtlIndexName, cancellationToken);
            }
        }
        else
        {
            await collection.Indexes.DropOneIfExistsAsync(ProcessedTtlIndexName, cancellationToken);
            await collection.Indexes.DropOneIfExistsAsync(FailedTtlIndexName, cancellationToken);
        }
    }

    /// <inheritdoc/>
    public async Task ConfigureAsync(IMongoHelper helper, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(helper);
        await _initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;

            await CreateIndexesAsync(helper, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }
}
