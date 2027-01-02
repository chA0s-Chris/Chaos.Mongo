// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Servers;
using System.Diagnostics;

/// <summary>
/// Checks and creates the indexes of one GridFS bucket: <c>{ filename: 1, uploadDate: 1 }</c> on the files collection
/// and a unique <c>{ files_id: 1, n: 1 }</c> on the chunks collection. Never runs in a caller's session.
/// </summary>
/// <remarks>
/// Existing indexes are matched by their keys, compared numerically, not by their names, so indexes created by the
/// driver or by <c>mongofiles</c> count as present. Matching indexes that are non-unique or partial are kept; the
/// existing indexes are never dropped or recreated.
/// </remarks>
internal sealed class GridFSIndexes
{
    /// <summary>
    /// The time limit of index creation inside a caller's transaction. <c>createIndexes</c> on a collection the
    /// transaction has already used waits for the transaction to end, so it would otherwise wait for its own caller.
    /// </summary>
    internal static readonly TimeSpan TransactionIndexCreationTimeout = TimeSpan.FromSeconds(5);

    private const Int32 BadValueErrorCode = 2;
    private static readonly String[] ChunksIndexKeys = [GridFSWireFormat.ChunkFilesIdElement, GridFSWireFormat.ChunkNumberElement];
    private static readonly TimeSpan CursorCleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly String[] FilesIndexKeys = [GridFSWireFormat.FileFilenameElement, GridFSWireFormat.FileUploadDateElement];
    private const String HiddenOnHintPathElement = "gridFSHiddenOnHintPath";
    private const Int32 MaxTimeExpiredErrorCode = 50;
    private const Int32 NamespaceNotFoundErrorCode = 26;
    private const String UnconfirmedIndexElement = "gridFSUnconfirmed";
    private readonly String _bucketName;
    private readonly GridFSIndexCache _cache;
    private readonly IMongoCollection<BsonDocument> _chunks;
    private readonly String _databaseName;
    private readonly IMongoCollection<BsonDocument> _files;
    private readonly ILogger _logger;

    public GridFSIndexes(IMongoDatabase database,
                         String bucketName,
                         MongoCollectionSettings settings,
                         GridFSIndexCache cache,
                         ILogger logger)
    {
        _bucketName = bucketName;
        _cache = cache;
        _logger = logger;
        _databaseName = database.DatabaseNamespace.DatabaseName;

        var files = database.GetCollection<BsonDocument>($"{bucketName}{GridFSWireFormat.FilesCollectionSuffix}", settings);
        var writeConcern = files.Settings.WriteConcern.IsAcknowledged ? files.Settings.WriteConcern : WriteConcern.Acknowledged;
        // The emptiness check must see files that are not yet majority-committed, so it reads with the local read concern.
        _files = files.WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Local).WithWriteConcern(writeConcern);
        _chunks = database.GetCollection<BsonDocument>($"{bucketName}{GridFSWireFormat.ChunksCollectionSuffix}", settings)
                          .WithReadPreference(ReadPreference.Primary)
                          .WithWriteConcern(writeConcern);
    }

    /// <summary>
    /// Gets or sets a hook that runs during a check, after the indexes were listed. Only tests set it.
    /// </summary>
    internal Func<CancellationToken, Task>? CheckHook { get; set; }

    /// <summary>
    /// Creates the missing indexes regardless of the documents in the bucket and records the result in the cache. The
    /// result supersedes every lazy check that is still running, so an older observation cannot replace it.
    /// </summary>
    public async Task<GridFSIndexState> EnsureAsync(CancellationToken cancellationToken)
    {
        var generation = _cache.GetGeneration(_databaseName, _bucketName);
        var result = await CheckAsync(true, null, cancellationToken).ConfigureAwait(false);
        _cache.TryRecordAndSupersede(_databaseName, _bucketName, generation, result.State);
        return result.State;
    }

    /// <summary>
    /// Returns the cached state of the bucket, or checks its indexes when the cache has no valid entry. With automatic
    /// creation, missing indexes are created when the files collection is empty or the bucket is registered; a
    /// populated unregistered bucket only gets a warning. Without automatic creation, the indexes are only listed.
    /// </summary>
    /// <param name="automaticCreation">Whether automatic index creation is enabled for the bucket.</param>
    /// <param name="isRegistered">Whether the bucket is registered.</param>
    /// <param name="inTransaction">
    /// Whether the caller is in a transaction, which limits index creation to
    /// <see cref="TransactionIndexCreationTimeout"/>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// Inside a transaction, index creation did not finish within the time limit, for example because it waited for the
    /// caller's transaction.
    /// </exception>
    public async Task<GridFSIndexState> EnsureLazilyAsync(Boolean automaticCreation,
                                                          Boolean isRegistered,
                                                          Boolean inTransaction,
                                                          CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_cache.TryGet(_databaseName, _bucketName) is { } cached)
                return cached;

            var (generation, gate) = _cache.GetLazyCheckGate(_databaseName, _bucketName);
            var waitTime = inTransaction ? TransactionIndexCreationTimeout - Stopwatch.GetElapsedTime(started) : Timeout.InfiniteTimeSpan;
            if ((inTransaction && waitTime <= TimeSpan.Zero) || !await gate.WaitAsync(waitTime, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"The indexes for GridFS bucket '{_bucketName}' must exist before a transaction uses it. An index check is still running.");
            }

            try
            {
                if (_cache.GetGeneration(_databaseName, _bucketName) != generation)
                    continue;

                if (_cache.TryGet(_databaseName, _bucketName) is { } finished)
                    return finished;

                var result = await CheckCacheMissAsync(automaticCreation, isRegistered, inTransaction, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (_cache.ResolveLazyCheckResult(_databaseName, _bucketName, generation, result.State) is { } current)
                    return current;
            }
            finally
            {
                gate.Release();
            }
        }
    }

    // The managed list cursor routes getMore to its original router or connection. The raw build UUID path uses the
    // primary and is restricted to deployments where it does not need to pin a router or load-balanced connection.
    internal static Boolean NeedsReadinessHint(ClusterType clusterType, Boolean isStandalone, Boolean isStrict, String databaseName)
        => clusterType is ClusterType.Sharded or ClusterType.LoadBalanced
           || isStandalone
           || isStrict
           || String.Equals(databaseName, "local", StringComparison.Ordinal);

    internal static async Task<List<BsonDocument>> ReadChunkIndexCursorAsync(BsonDocument cursor,
                                                                             String collectionName,
                                                                             Func<BsonDocument, CancellationToken, Task<BsonDocument>> runCommand,
                                                                             ILogger logger,
                                                                             CancellationToken cancellationToken)
    {
        var cursorId = cursor["id"].AsInt64;
        var indexes = new List<BsonDocument>();
        try
        {
            var batchName = "firstBatch";
            while (true)
            {
                foreach (var item in cursor[batchName].AsBsonArray)
                {
                    var index = item.AsBsonDocument;
                    if (index.Contains("buildUUID"))
                        index = index["spec"].AsBsonDocument.Add(UnconfirmedIndexElement, true);

                    indexes.Add(index);
                }

                if (cursorId == 0)
                    return indexes;

                var getMore = new BsonDocument
                {
                    { "getMore", cursorId },
                    { "collection", collectionName }
                };
                var response = await runCommand.Invoke(getMore, cancellationToken).ConfigureAwait(false);
                cursor = response["cursor"].AsBsonDocument;
                cursorId = cursor["id"].AsInt64;
                batchName = "nextBatch";
            }
        }
        finally
        {
            if (cursorId != 0)
                await CloseIndexCursorAsync(cursorId, collectionName, runCommand, logger).ConfigureAwait(false);
        }
    }

    private static async Task CloseIndexCursorAsync(Int64 cursorId,
                                                    String collectionName,
                                                    Func<BsonDocument, CancellationToken, Task<BsonDocument>> runCommand,
                                                    ILogger logger)
    {
        using var cleanup = new CancellationTokenSource(CursorCleanupTimeout);
        var command = new BsonDocument
        {
            { "killCursors", collectionName },
            {
                "cursors", new BsonArray
                {
                    cursorId
                }
            }
        };
        try
        {
            await runCommand.Invoke(command, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Closing the GridFS index cursor {CursorId} for {CollectionName} failed.", cursorId, collectionName);
        }
    }

    /// <summary>
    /// Returns whether an index uses the simple collation. <c>listIndexes</c> shows a collation only when it is not simple.
    /// </summary>
    private static Boolean HasSimpleCollation(BsonDocument index)
        => !index.TryGetValue("collation", out var collation)
           || (collation is BsonDocument document && document.GetValue("locale", BsonNull.Value) is BsonString { Value: "simple" });

    /// <summary>
    /// Returns whether an index key value means ascending, comparing numerically, so <c>1</c>, <c>1L</c> and <c>1.0</c>
    /// match.
    /// </summary>
    private static Boolean IsAscending(BsonValue value)
        => value switch
        {
            BsonInt32 int32 => int32.Value == 1,
            BsonInt64 int64 => int64.Value == 1,
            BsonDouble @double => @double.Value is 1.0,
            BsonDecimal128 decimal128 => Decimal128.ToDouble(decimal128.Value) is 1.0,
            _ => false
        };

    private static Boolean IsMaxTimeExpired(MongoException exception)
        => exception switch
        {
            MongoExecutionTimeoutException timeout => timeout.Code == MaxTimeExpiredErrorCode,
            MongoCommandException command => command.Code == MaxTimeExpiredErrorCode,
            _ => false
        };

    private static Boolean IsUniqueAndNotPartial(BsonDocument index)
        => index.TryGetValue("unique", out var unique) && unique.ToBoolean() && !index.Contains("partialFilterExpression");

    private static async Task<List<BsonDocument>> ListIndexesAsync(IMongoCollection<BsonDocument> collection, CancellationToken cancellationToken)
    {
        using var cursor = await collection.Indexes.ListAsync(cancellationToken).ConfigureAwait(false);
        return await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Boolean MatchesKeys(BsonDocument index, String[] fields)
    {
        if (!index.TryGetValue("key", out var keyValue) || keyValue is not BsonDocument key || key.ElementCount != fields.Length)
            return false;

        for (var i = 0; i < fields.Length; i++)
        {
            var element = key.GetElement(i);
            if (!String.Equals(element.Name, fields[i], StringComparison.Ordinal) || !IsAscending(element.Value))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<CheckResult> CheckAsync(Boolean createMissing, TimeSpan? maxTime, CancellationToken cancellationToken)
    {
        var filesIndexes = await ListIndexesAsync(_files, cancellationToken).ConfigureAwait(false);
        var chunksIndexes = await ListChunksIndexesAsync(cancellationToken).ConfigureAwait(false);
        if (CheckHook is { } hook)
            await hook.Invoke(cancellationToken).ConfigureAwait(false);

        var hasFilesIndex = filesIndexes.Exists(index => MatchesKeys(index, FilesIndexKeys));
        if (createMissing && !hasFilesIndex)
        {
            var model = new CreateIndexModel<BsonDocument>(new BsonDocument
                                                           {
                                                               { GridFSWireFormat.FileFilenameElement, 1 },
                                                               { GridFSWireFormat.FileUploadDateElement, 1 }
                                                           },
                                                           new CreateIndexOptions
                                                           {
                                                               Name = GridFSWireFormat.FilesIndexName,
                                                               Collation = Collation.Simple
                                                           });
            await CreateIndexAsync(_files, model, maxTime, cancellationToken).ConfigureAwait(false);
            hasFilesIndex = true;
        }

        // Every matching chunks index is evaluated, so the result does not depend on which index was created first.
        var matchingChunksIndexes = chunksIndexes.FindAll(index => MatchesKeys(index, ChunksIndexKeys));
        Boolean hasUniqueChunksIndex;
        if (matchingChunksIndexes.Count == 0 && createMissing)
        {
            var model = new CreateIndexModel<BsonDocument>(new BsonDocument
                                                           {
                                                               { GridFSWireFormat.ChunkFilesIdElement, 1 },
                                                               { GridFSWireFormat.ChunkNumberElement, 1 }
                                                           },
                                                           new CreateIndexOptions
                                                           {
                                                               Name = GridFSWireFormat.ChunksIndexName,
                                                               Unique = true,
                                                               Collation = Collation.Simple
                                                           });
            await CreateIndexAsync(_chunks, model, maxTime, cancellationToken).ConfigureAwait(false);
            hasUniqueChunksIndex = true;
        }
        else
        {
            hasUniqueChunksIndex = matchingChunksIndexes.Exists(index => IsUniqueAndNotPartial(index)
                                                                         && !index.Contains(UnconfirmedIndexElement)
                                                                         && !index.Contains(HiddenOnHintPathElement));
        }

        if (!hasUniqueChunksIndex)
        {
            _logger.LogWarning("The chunks collection of GridFS bucket {BucketName} in database {DatabaseName} has no non-partial unique index on " +
                               "{{ files_id: 1, n: 1 }}. Aborted uploads with a caller-supplied ID cannot clean up their chunks, and uploads " +
                               "with a caller-supplied ID are rejected.",
                               _bucketName, _databaseName);
        }

        WarnIfOnlyCollated(filesIndexes, FilesIndexKeys, "files");
        WarnIfOnlyCollated(chunksIndexes, ChunksIndexKeys, "chunks");
        var state = new GridFSIndexState(hasUniqueChunksIndex)
        {
            HasPendingUniqueChunksIndex = !hasUniqueChunksIndex
                                          && matchingChunksIndexes.Exists(index => index.Contains(UnconfirmedIndexElement) && IsUniqueAndNotPartial(index))
        };
        return new CheckResult(state, !hasFilesIndex || (matchingChunksIndexes.Count == 0 && !hasUniqueChunksIndex));
    }

    private async Task<CheckResult> CheckCacheMissAsync(Boolean automaticCreation,
                                                        Boolean isRegistered,
                                                        Boolean inTransaction,
                                                        CancellationToken cancellationToken)
    {
        var createMissing = automaticCreation && (isRegistered || await IsFilesCollectionEmptyAsync(cancellationToken).ConfigureAwait(false));
        var result = await CheckAsync(createMissing, inTransaction ? TransactionIndexCreationTimeout : null, cancellationToken).ConfigureAwait(false);
        if (automaticCreation && !createMissing && result.IsIncomplete)
        {
            _logger.LogWarning("GridFS bucket {BucketName} in database {DatabaseName} is not registered and its files collection has documents, so its " +
                               "missing indexes were not created automatically. Create them with EnsureIndexesAsync, or register the bucket.",
                               _bucketName, _databaseName);
        }

        return result;
    }

    private async Task CreateIndexAsync(IMongoCollection<BsonDocument> collection,
                                        CreateIndexModel<BsonDocument> model,
                                        TimeSpan? maxTime,
                                        CancellationToken cancellationToken)
    {
        var options = new CreateOneIndexOptions
        {
            MaxTime = maxTime
        };
        try
        {
            await collection.Indexes.CreateOneAsync(model, options, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoException exception) when (maxTime is not null && IsMaxTimeExpired(exception))
        {
            throw new InvalidOperationException(
                $"The indexes of GridFS bucket '{_bucketName}' must exist before a transaction uses it: creating them did not finish within " +
                $"{TransactionIndexCreationTimeout.TotalSeconds:0} seconds, for example because the caller's transaction has already used the bucket " +
                "or the bucket holds many chunks. Create them with EnsureIndexesAsync before the transaction starts.",
                exception);
        }
    }

    /// <summary>
    /// Returns whether the files collection has no documents, reading from the primary with the local read concern.
    /// </summary>
    private async Task<Boolean> IsFilesCollectionEmptyAsync(CancellationToken cancellationToken)
        => !await _files.Find(FilterDefinition<BsonDocument>.Empty)
                        .Project(Builders<BsonDocument>.Projection.Include(GridFSWireFormat.IdElement))
                        .Limit(1)
                        .AnyAsync(cancellationToken)
                        .ConfigureAwait(false);

    /// <summary>
    /// Lists chunks indexes from the primary, including build UUIDs that distinguish pending indexes from completed ones.
    /// The driver's list options do not expose this command field.
    /// </summary>
    private async Task<List<BsonDocument>> ListChunksIndexesAsync(CancellationToken cancellationToken)
    {
        var database = _chunks.Database;
        var cluster = database.Client.Cluster.Description;
        if (NeedsReadinessHint(cluster.Type,
                               cluster.Servers.Any(server => server.Type == ServerType.Standalone),
                               database.Client.Settings.ServerApi is { Strict: true },
                               _databaseName))
            return await ListChunksIndexesWithHintsAsync(cancellationToken).ConfigureAwait(false);

        var collectionName = _chunks.CollectionNamespace.CollectionName;
        using var session = await database.Client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var list = new BsonDocument
        {
            { "listIndexes", collectionName },
            { "includeBuildUUIDs", true }
        };
        BsonDocument response;
        try
        {
            response = await RunCommandAsync(list, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoCommandException exception) when (exception.Code == NamespaceNotFoundErrorCode)
        {
            return [];
        }

        return await ReadChunkIndexCursorAsync(response["cursor"].AsBsonDocument, collectionName, RunCommandAsync, _logger, cancellationToken)
            .ConfigureAwait(false);

        Task<BsonDocument> RunCommandAsync(BsonDocument command, CancellationToken token)
            // Both the initial command and the cursor reader finish before this method disposes the session.
            // ReSharper disable once AccessToDisposedClosure
            => database.RunCommandAsync<BsonDocument>(session, command, ReadPreference.Primary, token);
    }

    /// <summary>
    /// Verifies index readiness with a hint on paths that use the driver's managed list cursor.
    /// Hidden indexes cannot be hinted and therefore cannot confirm uniqueness on this path.
    /// </summary>
    private async Task<List<BsonDocument>> ListChunksIndexesWithHintsAsync(CancellationToken cancellationToken)
    {
        var indexes = await ListIndexesAsync(_chunks, cancellationToken).ConfigureAwait(false);
        foreach (var index in indexes.Where(index => MatchesKeys(index, ChunksIndexKeys) && IsUniqueAndNotPartial(index)))
        {
            if (index.GetValue("hidden", false).ToBoolean())
            {
                index.Add(HiddenOnHintPathElement, true);
                continue;
            }

            var options = new FindOptions<BsonDocument>
            {
                Hint = index["name"],
                Limit = 1,
                Projection = new BsonDocument(GridFSWireFormat.IdElement, 1)
            };
            try
            {
                using var cursor = await _chunks.WithReadConcern(ReadConcern.Local)
                                                .FindAsync(FilterDefinition<BsonDocument>.Empty, options, cancellationToken)
                                                .ConfigureAwait(false);
            }
            catch (MongoCommandException exception) when (exception.Code == BadValueErrorCode)
            {
                // A build that has not committed cannot be used as a query hint.
                index.Add(UnconfirmedIndexElement, true);
            }
        }

        return indexes;
    }

    /// <summary>
    /// Logs a warning when an existing index has the given keys but none of those indexes uses the simple collation. The
    /// package's queries use the simple collation, so such an index cannot serve their string comparisons.
    /// </summary>
    private void WarnIfOnlyCollated(List<BsonDocument> indexes, String[] fields, String collection)
    {
        var matching = indexes.FindAll(index => MatchesKeys(index, fields));
        if (matching.Count == 0 || matching.Exists(HasSimpleCollation))
            return;

        _logger.LogWarning("The {Collection} collection of GridFS bucket {BucketName} in database {DatabaseName} has its {{ {Keys} }} index only with a " +
                           "non-simple collation. GridFS queries use the simple collation, so queries on string file names or IDs cannot use that " +
                           "index and scan the collection. Create the index with the simple collation.",
                           collection, _bucketName, _databaseName, String.Join(", ", fields.Select(field => $"{field}: 1")));
    }

    /// <summary>
    /// The result of an index check.
    /// </summary>
    /// <param name="State">The state to cache.</param>
    /// <param name="IsIncomplete">Whether a required index is still missing after the check.</param>
    private sealed record CheckResult(GridFSIndexState State, Boolean IsIncomplete);
}
