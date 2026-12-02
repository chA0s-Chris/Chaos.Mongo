// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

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
    private static readonly String[] ChunksIndexKeys = [GridFSWireFormat.ChunkFilesIdElement, GridFSWireFormat.ChunkNumberElement];
    private static readonly String[] FilesIndexKeys = [GridFSWireFormat.FileFilenameElement, GridFSWireFormat.FileUploadDateElement];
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
        var chunksIndexes = await ListIndexesAsync(_chunks, cancellationToken).ConfigureAwait(false);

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
            hasUniqueChunksIndex = matchingChunksIndexes.Exists(IsUniqueAndNotPartial);
        }

        if (!hasUniqueChunksIndex)
        {
            _logger.LogWarning("The chunks collection of GridFS bucket {BucketName} in database {DatabaseName} has no non-partial unique index on " +
                               "{{ files_id: 1, n: 1 }}. Aborted uploads with a caller-supplied ID cannot clean up their chunks, and uploads " +
                               "with a caller-supplied ID are rejected.",
                               _bucketName, _databaseName);
        }

        return new GridFSIndexState(hasUniqueChunksIndex);
    }
}
