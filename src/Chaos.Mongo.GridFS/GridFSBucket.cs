// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// The GridFS bucket implementation on top of <see cref="IMongoCollection{TDocument}"/>.
/// </summary>
internal partial class GridFSBucket<TMetadata, TFileId> : IGridFSBucket<TMetadata, TFileId>
    where TMetadata : class
    where TFileId : notnull
{
    private readonly GridFSIndexes _indexes;

    public GridFSBucket(GridFSBucketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        GridFSSerializationSetup.RegisterClassMaps<TMetadata, TFileId>();

        Context = context;
        var options = context.Options;
        var settings = options.CreateCollectionSettings();
        BucketName = options.BucketName;
        Files = context.Database.GetCollection<GridFSFile<TMetadata, TFileId>>($"{options.BucketName}{GridFSWireFormat.FilesCollectionSuffix}", settings);
        Chunks = context.Database.GetCollection<GridFSChunk<TFileId>>($"{options.BucketName}{GridFSWireFormat.ChunksCollectionSuffix}", settings);
        var insertSettings = settings.Clone();
        insertSettings.AssignIdOnInsert = false;
        FilesForInsert = context.Database.GetCollection<BsonDocument>($"{options.BucketName}{GridFSWireFormat.FilesCollectionSuffix}", insertSettings);
        DatabaseName = context.Database.DatabaseNamespace.DatabaseName;
        FilesOnPrimary = Files.WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Local);
        FilesRaw = context.Database.GetCollection<BsonDocument>($"{options.BucketName}{GridFSWireFormat.FilesCollectionSuffix}", settings);
        ChunksRaw = context.Database.GetCollection<BsonDocument>($"{options.BucketName}{GridFSWireFormat.ChunksCollectionSuffix}", settings);

        var fileClassMap = BsonClassMap.LookupClassMap(typeof(GridFSFile<TMetadata, TFileId>));
        IdSerializer = fileClassMap.IdMemberMap.GetSerializer();
        MetadataSerializer = fileClassMap.GetMemberMap(nameof(GridFSFile<TMetadata, TFileId>.Metadata)).GetSerializer();
        _indexes = new GridFSIndexes(context.Database, options.BucketName, settings, context.IndexCache, context.Logger);
    }

    public String BucketName { get; }

    public IMongoCollection<GridFSFile<TMetadata, TFileId>> Files { get; }

    /// <summary>
    /// Gets or sets a hook that runs between two chunk batches of a download. Only tests set it.
    /// </summary>
    internal Func<CancellationToken, Task>? BetweenDownloadBatchesHook { get; set; }

    internal IMongoCollection<GridFSChunk<TFileId>> Chunks { get; }

    /// <summary>
    /// Gets the chunks collection with raw documents, so downloads can validate chunks before converting them.
    /// </summary>
    internal IMongoCollection<BsonDocument> ChunksRaw { get; }

    internal GridFSBucketContext Context { get; }

    internal String DatabaseName { get; }

    /// <summary>
    /// Gets the files collection for inserts, which writes the ID as given, even when it holds a default value.
    /// </summary>
    internal IMongoCollection<BsonDocument> FilesForInsert { get; }

    /// <summary>
    /// Gets the files collection with a primary read preference and the local read concern, for reads that must see the
    /// latest acknowledged writes, even on a bucket with a majority read concern. Inside a transaction, the
    /// transaction's read concern applies instead.
    /// </summary>
    internal IMongoCollection<GridFSFile<TMetadata, TFileId>> FilesOnPrimary { get; }

    /// <summary>
    /// Gets the files collection with raw documents, so downloads can validate files documents before converting them.
    /// </summary>
    internal IMongoCollection<BsonDocument> FilesRaw { get; }

    /// <summary>
    /// Gets the serializer of the file ID, which <c>_id</c> and <c>files_id</c> share.
    /// </summary>
    internal IBsonSerializer IdSerializer { get; }

    /// <summary>
    /// Gets or sets a hook that runs during an index check, after the indexes were listed. Only tests set it.
    /// </summary>
    internal Func<CancellationToken, Task>? IndexCheckHook
    {
        get => _indexes.CheckHook;
        set => _indexes.CheckHook = value;
    }

    private IBsonSerializer MetadataSerializer { get; }

    // A BSON deep clone still shares the byte arrays inside binary values.
    internal static BsonValue CopySerializedId(BsonValue id)
        => id is BsonDocument or BsonArray or BsonBinaryData or BsonJavaScriptWithScope
            ? BsonSerializer.Deserialize<BsonDocument>(new BsonDocument("value", id).ToBson())["value"]
            : id;

    // Retain indexed equality while requiring the whole stored reference. Query equality also matches array elements
    // and treats a missing field as null when the operand is BSON null.
    internal static BsonDocument CreateChunkFileIdFilter(BsonValue id)
        => new()
        {
            {
                GridFSWireFormat.ChunkFilesIdElement, new BsonDocument
                {
                    { "$eq", id },
                    { "$exists", true }
                }
            },
            {
                "$expr", new BsonDocument("$eq", new BsonArray
                {
                    $"${GridFSWireFormat.ChunkFilesIdElement}",
                    new BsonDocument("$literal", id)
                })
            }
        };

    internal static FilterDefinition<TDocument> CreateSerializedIdFilter<TDocument>(String elementName, BsonValue id)
        => new BsonDocumentFilterDefinition<TDocument>(elementName == GridFSWireFormat.ChunkFilesIdElement
                                                           ? CreateChunkFileIdFilter(id)
                                                           : new BsonDocument(elementName, new BsonDocument("$eq", id)));

    internal BsonValue CaptureFileId(TFileId id) => CopySerializedId(SerializeValue(IdSerializer, id));

    /// <summary>
    /// Creates a filter on <paramref name="elementName"/> that matches <paramref name="id"/> with <c>$eq</c>, so an ID
    /// such as a regular expression is compared as a value and never as a query operator.
    /// </summary>
    internal FilterDefinition<TDocument> CreateIdFilter<TDocument>(String elementName, TFileId id)
        => CreateSerializedIdFilter<TDocument>(elementName, SerializeValue(IdSerializer, id));

    /// <summary>
    /// Throws when a write outside a transaction would use an unacknowledged write concern, because duplicate-key and
    /// not-found outcomes cannot be reported without acknowledgement. Inside a transaction the transaction's write
    /// concern applies, which is always acknowledged.
    /// </summary>
    internal void EnsureAcknowledgedWriteConcern(IClientSessionHandle? session)
    {
        if (session?.IsInTransaction == true || Chunks.Settings.WriteConcern.IsAcknowledged)
            return;

        throw new InvalidOperationException(
            $"The GridFS bucket '{BucketName}' uses an unacknowledged write concern. GridFS writes outside a transaction need an acknowledged write concern.");
    }

    /// <summary>
    /// Runs the lazy index check of the bucket, outside <paramref name="session"/>, unless the cache already has a valid
    /// entry.
    /// </summary>
    internal Task<GridFSIndexState> EnsureIndexesLazilyAsync(IClientSessionHandle? session, CancellationToken cancellationToken)
        => _indexes.EnsureLazilyAsync(Context.GridFSOptions.IsAutomaticIndexCreationEnabled(Context.Options),
                                      Context.Options.IsRegistered,
                                      session?.IsInTransaction == true,
                                      cancellationToken);

    /// <summary>
    /// Returns whether a files document with <paramref name="id"/> exists, reading from the primary with the local read
    /// concern, or in the caller's transaction.
    /// </summary>
    internal Task<Boolean> FileExistsAsync(TFileId id, IClientSessionHandle? session, CancellationToken cancellationToken)
        => FileExistsBySerializedIdAsync(CaptureFileId(id), session, cancellationToken);

    internal async Task<Boolean> FileExistsBySerializedIdAsync(BsonValue id, IClientSessionHandle? session, CancellationToken cancellationToken)
    {
        var filter = CreateSerializedIdFilter<GridFSFile<TMetadata, TFileId>>(GridFSWireFormat.IdElement, id);
        var options = new FindOptions
        {
            Collation = Collation.Simple
        };
        var projection = Builders<GridFSFile<TMetadata, TFileId>>.Projection.Include(GridFSWireFormat.IdElement);
        var find = session is null ? FilesOnPrimary.Find(filter, options) : FilesOnPrimary.Find(session, filter, options);
        return await find.Project(projection).Limit(1).AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    internal TFileId ReadCapturedFileId(BsonValue id)
    {
        using var reader = new BsonDocumentReader(new BsonDocument("value", CopySerializedId(id)));
        reader.ReadStartDocument();
        reader.ReadName();
        return (TFileId)IdSerializer.Deserialize(BsonDeserializationContext.CreateRoot(reader));
    }

    private static BsonValue SerializeValue(IBsonSerializer serializer, Object value)
    {
        var wrapper = new BsonDocument();
        using (var writer = new BsonDocumentWriter(wrapper))
        {
            writer.WriteStartDocument();
            writer.WriteName("value");
            serializer.Serialize(BsonSerializationContext.CreateRoot(writer), value);
            writer.WriteEndDocument();
        }

        return wrapper["value"];
    }

    private BsonDocument? CaptureMetadata(TMetadata? metadata, String parameterName)
    {
        if (metadata is null)
            return null;

        if (SerializeValue(MetadataSerializer, metadata) is not BsonDocument document)
            throw new ArgumentException($"The metadata of a GridFS file must serialize to a BSON document, but '{metadata.GetType().FullName}' does not.", parameterName);

        // The BSON writer may retain arrays supplied by a serializer. Keep a private copy through the write.
        return BsonSerializer.Deserialize<BsonDocument>(document.ToBson());
    }

    public Task EnsureIndexesAsync(CancellationToken cancellationToken = default) => _indexes.EnsureAsync(cancellationToken);
}

/// <summary>
/// The GridFS bucket implementation for files with <see cref="ObjectId"/> IDs.
/// </summary>
internal sealed class GridFSBucket<TMetadata> : GridFSBucket<TMetadata, ObjectId>, IGridFSBucket<TMetadata>
    where TMetadata : class
{
    public GridFSBucket(GridFSBucketContext context)
        : base(context) { }

    public async Task<GridFSUploadStream<TMetadata, ObjectId>> OpenUploadStreamAsync(String filename,
                                                                                     GridFSUploadOptions<TMetadata>? options = null,
                                                                                     IClientSessionHandle? session = null,
                                                                                     CancellationToken cancellationToken = default)
        => await OpenUploadStreamCoreAsync(ObjectId.GenerateNewId(), true, filename, options, session, cancellationToken).ConfigureAwait(false);

    public Task<GridFSFile<TMetadata, ObjectId>> UploadFromBytesAsync(String filename,
                                                                      ReadOnlyMemory<Byte> content,
                                                                      GridFSUploadOptions<TMetadata>? options = null,
                                                                      IClientSessionHandle? session = null,
                                                                      CancellationToken cancellationToken = default)
        => UploadFromBytesCoreAsync(ObjectId.GenerateNewId(), true, filename, content, options, session, cancellationToken);

    public Task<GridFSFile<TMetadata, ObjectId>> UploadFromStreamAsync(String filename,
                                                                       Stream source,
                                                                       GridFSUploadOptions<TMetadata>? options = null,
                                                                       IClientSessionHandle? session = null,
                                                                       CancellationToken cancellationToken = default)
        => UploadFromStreamCoreAsync(ObjectId.GenerateNewId(), true, filename, source, options, session, cancellationToken);
}

/// <summary>
/// The dependencies of one bucket.
/// </summary>
internal sealed record GridFSBucketContext(
    GridFSBucketOptions Options,
    GridFSOptions GridFSOptions,
    IMongoDatabase Database,
    GridFSIndexCache IndexCache,
    TimeProvider TimeProvider,
    ILogger Logger);
