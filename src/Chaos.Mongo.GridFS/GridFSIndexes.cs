// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Servers;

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
    private const Int32 BadValueErrorCode = 2;
    private static readonly String[] ChunksIndexKeys = [GridFSWireFormat.ChunkFilesIdElement, GridFSWireFormat.ChunkNumberElement];
    private static readonly String[] FilesIndexKeys = [GridFSWireFormat.FileFilenameElement, GridFSWireFormat.FileUploadDateElement];
    private const String HiddenOnHintPathElement = "gridFSHiddenOnHintPath";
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

        var files = database.GetCollection<BsonDocument>(bucketName + GridFSWireFormat.FilesCollectionSuffix, settings);
        var writeConcern = files.Settings.WriteConcern.IsAcknowledged ? files.Settings.WriteConcern : WriteConcern.Acknowledged;
        _files = files.WithReadPreference(ReadPreference.Primary).WithWriteConcern(writeConcern);
        _chunks = database.GetCollection<BsonDocument>(bucketName + GridFSWireFormat.ChunksCollectionSuffix, settings)
                          .WithReadPreference(ReadPreference.Primary)
                          .WithWriteConcern(writeConcern);
    }

    /// <summary>
    /// Creates the missing indexes regardless of the documents in the bucket and records the result in the cache.
    /// </summary>
    public async Task<GridFSIndexState> EnsureAsync(CancellationToken cancellationToken)
    {
        var generation = _cache.GetGeneration(_databaseName, _bucketName);
        var state = await CheckAsync(true, cancellationToken).ConfigureAwait(false);
        _cache.TryRecord(_databaseName, _bucketName, generation, state);
        return state;
    }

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

    private async Task<GridFSIndexState> CheckAsync(Boolean createMissing, CancellationToken cancellationToken)
    {
        var filesIndexes = await ListIndexesAsync(_files, cancellationToken).ConfigureAwait(false);
        var chunksIndexes = await ListChunksIndexesAsync(cancellationToken).ConfigureAwait(false);

        if (createMissing && !filesIndexes.Exists(index => MatchesKeys(index, FilesIndexKeys)))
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
            await _files.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken).ConfigureAwait(false);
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
            await _chunks.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken).ConfigureAwait(false);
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
                               "{{ files_id: 1, n: 1 }}.",
                               _bucketName, _databaseName);
        }

        return new GridFSIndexState(hasUniqueChunksIndex)
        {
            HasPendingUniqueChunksIndex = !hasUniqueChunksIndex
                                          && matchingChunksIndexes.Exists(index => index.Contains(UnconfirmedIndexElement) && IsUniqueAndNotPartial(index))
        };
    }

    /// <summary>
    /// Lists chunks indexes from the primary, including build UUIDs that distinguish pending indexes from completed ones.
    /// The driver's list options do not expose this command field.
    /// </summary>
    private async Task<List<BsonDocument>> ListChunksIndexesAsync(CancellationToken cancellationToken)
    {
        var database = _chunks.Database;
        // Single-phase builds on standalone servers and in the local database have no build UUID.
        if (database.Client.Settings.ServerApi is { Strict: true }
            || database.Client.Cluster.Description.Servers.Any(server => server.Type == ServerType.Standalone)
            || String.Equals(_databaseName, "local", StringComparison.Ordinal))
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
            response = await database.RunCommandAsync<BsonDocument>(session, list, ReadPreference.Primary, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoCommandException exception) when (exception.Code == NamespaceNotFoundErrorCode)
        {
            return [];
        }

        var cursor = response["cursor"].AsBsonDocument;
        var indexes = new List<BsonDocument>();
        var batch = cursor["firstBatch"].AsBsonArray;
        while (true)
        {
            foreach (var item in batch)
            {
                var index = item.AsBsonDocument;
                if (index.Contains("buildUUID"))
                    index = index["spec"].AsBsonDocument.Add(UnconfirmedIndexElement, true);

                indexes.Add(index);
            }

            var cursorId = cursor["id"].AsInt64;
            if (cursorId == 0)
                return indexes;

            var getMore = new BsonDocument
            {
                { "getMore", cursorId },
                { "collection", collectionName }
            };
            response = await database.RunCommandAsync<BsonDocument>(session, getMore, ReadPreference.Primary, cancellationToken).ConfigureAwait(false);
            cursor = response["cursor"].AsBsonDocument;
            batch = cursor["nextBatch"].AsBsonArray;
        }
    }

    /// <summary>
    /// Verifies index readiness with a hint when build UUIDs are unavailable, including for single-phase builds
    /// and Stable API strict clients.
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
                using var cursor = await _chunks.FindAsync(FilterDefinition<BsonDocument>.Empty, options, cancellationToken).ConfigureAwait(false);
            }
            catch (MongoCommandException exception) when (exception.Code == BadValueErrorCode)
            {
                // A build that has not committed cannot be used as a query hint.
                index.Add(UnconfirmedIndexElement, true);
            }
        }

        return indexes;
    }
}
