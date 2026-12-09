// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Bson;
using MongoDB.Driver;

internal partial class GridFSBucket<TMetadata, TFileId>
{
    /// <summary>
    /// Validates the upload and opens its stream. Rejected input throws before any command is sent.
    /// </summary>
    internal Task<GridFSBucketUploadStream<TMetadata, TFileId>> OpenUploadStreamCoreAsync(TFileId id,
                                                                                          Boolean idGenerated,
                                                                                          String filename,
                                                                                          GridFSUploadOptions<TMetadata>? options,
                                                                                          IClientSessionHandle? session,
                                                                                          CancellationToken cancellationToken)
        => OpenUploadStreamCoreAsync(id, idGenerated, filename, options, session, null, cancellationToken);

    internal async Task<GridFSFile<TMetadata, TFileId>> UploadFromBytesCoreAsync(TFileId id,
                                                                                 Boolean idGenerated,
                                                                                 String filename,
                                                                                 ReadOnlyMemory<Byte> content,
                                                                                 GridFSUploadOptions<TMetadata>? options,
                                                                                 IClientSessionHandle? session,
                                                                                 CancellationToken cancellationToken)
    {
        await using var stream = await OpenUploadStreamCoreAsync(id, idGenerated, filename, options, session, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        return await stream.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<GridFSFile<TMetadata, TFileId>> UploadFromStreamCoreAsync(TFileId id,
                                                                                  Boolean idGenerated,
                                                                                  String filename,
                                                                                  Stream source,
                                                                                  GridFSUploadOptions<TMetadata>? options,
                                                                                  IClientSessionHandle? session,
                                                                                  CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        // The transaction is captured before any member of the source is used, so a source that ends it cannot make the
        // upload write outside it.
        var transaction = GridFSTransactionState.Capture(session);

        // Opening the stream validates the arguments without sending a command, so invalid arguments are reported before
        // the source is used.
        await using var stream = await OpenUploadStreamCoreAsync(id, idGenerated, filename, options, session, transaction, cancellationToken)
            .ConfigureAwait(false);

        if (!source.CanRead)
            throw new ArgumentException("The source of a GridFS upload must be readable.", nameof(source));

        // ExecuteInTransactionAsync runs its callback again after a transient error, so a retried upload must be able to
        // read the same content again.
        var inTransaction = transaction.InTransaction;
        if (inTransaction && !source.CanSeek)
        {
            throw new ArgumentException("Inside a transaction, the source of a GridFS upload must be seekable, so a retried transaction can read it again.",
                                        nameof(source));
        }

        var startPosition = inTransaction ? source.Position : 0;
        try
        {
            await stream.CopyFromAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (inTransaction)
                RestoreSourcePositionAfterFailure(source, startPosition, exception);

            throw;
        }

        // Restore the source before publishing the files document. A later write failure can reuse the restored source.
        if (inTransaction)
            RewindSource(source, startPosition);

        return await stream.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Boolean ContainsInvalidIdFields(BsonDocument document)
    {
        var firstField = 0;
        // MongoDB's embedded _id validator accepts a leading DBRef pair and its optional string $db.
        if (document.ElementCount >= 2 &&
            document.GetElement(0) is { Name: "$ref", Value.BsonType: BsonType.String } &&
            document.GetElement(1).Name == "$id")
        {
            firstField = document.ElementCount > 2 &&
                         document.GetElement(2) is { Name: "$db", Value.BsonType: BsonType.String }
                ? 3
                : 2;
        }

        for (var index = firstField; index < document.ElementCount; index++)
        {
            var element = document.GetElement(index);
            if (element.Name.StartsWith('$') || ContainsInvalidIdFields(element.Value))
                return true;
        }

        return false;
    }

    private static Boolean ContainsInvalidIdFields(BsonValue value)
        => value switch
        {
            BsonDocument document => ContainsInvalidIdFields(document),
            BsonArray array => array.Any(ContainsInvalidIdFields),
            BsonJavaScriptWithScope script => ContainsInvalidIdFields(script.Scope),
            _ => false
        };

    private static void RestoreSourcePositionAfterFailure(Stream source, Int64 startPosition, Exception operationError)
    {
        try
        {
            source.Position = startPosition;
        }
        catch (Exception rewindError)
        {
            throw new AggregateException("The GridFS operation failed and the source stream could not be rewound.", operationError, rewindError);
        }
    }

    private static void RewindSource(Stream source, Int64 startPosition)
    {
        try
        {
            source.Position = startPosition;
        }
        catch (MongoException exception) when (exception.HasErrorLabel("TransientTransactionError"))
        {
            // A transaction retry cannot reuse the source if restoring its position failed.
            throw new IOException("The GridFS source stream could not be rewound.", exception);
        }
    }

    private static void ValidateStoredFileId(BsonValue id)
    {
        if (id.BsonType is BsonType.Array or BsonType.RegularExpression or BsonType.Undefined)
            throw new ArgumentException($"A GridFS file ID cannot serialize to BSON {id.BsonType}.", nameof(id));

        // MongoDB rewrites a zero timestamp in files_id but preserves the same value in _id.
        if (id is BsonTimestamp { Value: 0 })
            throw new ArgumentException("A GridFS file ID cannot serialize to an all-zero BSON timestamp.", nameof(id));

        if (id is BsonDocument document && ContainsInvalidIdFields(document))
            throw new ArgumentException("A GridFS file ID contains a dollar-prefixed field that MongoDB disallows in _id.", nameof(id));
    }

    private Task<GridFSBucketUploadStream<TMetadata, TFileId>> OpenUploadStreamCoreAsync(TFileId id,
                                                                                         Boolean idGenerated,
                                                                                         String filename,
                                                                                         GridFSUploadOptions<TMetadata>? options,
                                                                                         IClientSessionHandle? session,
                                                                                         GridFSTransactionState? transaction,
                                                                                         CancellationToken cancellationToken)
    {
        if (id is null)
            throw new ArgumentNullException(nameof(id));

        ArgumentNullException.ThrowIfNull(filename);
        var capturedTransaction = transaction ?? GridFSTransactionState.Capture(session);
        var fileId = CaptureFileId(id);
        if (capturedTransaction.HasChanged(session))
            throw new InvalidOperationException($"The session's transaction state changed while capturing the file ID for GridFS bucket '{BucketName}'.");

        ValidateStoredFileId(fileId);
        var (chunkSizeBytes, metadata) = ValidateUploadOptions(options);
        if (capturedTransaction.HasChanged(session))
            throw new InvalidOperationException($"The session's transaction state changed while validating upload options for GridFS bucket '{BucketName}'.");

        EnsureAcknowledgedWriteConcern(session);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(new GridFSBucketUploadStream<TMetadata, TFileId>(this,
                                                                                fileId,
                                                                                idGenerated,
                                                                                filename,
                                                                                metadata,
                                                                                chunkSizeBytes,
                                                                                session,
                                                                                capturedTransaction));
    }

    /// <summary>
    /// Validates the options and captures the metadata to store before reading the source or sending commands.
    /// </summary>
    private (Int32 ChunkSizeBytes, BsonDocument? Metadata) ValidateUploadOptions(GridFSUploadOptions<TMetadata>? options)
    {
        var metadata = CaptureMetadata(options?.Metadata, nameof(options));
        if (options?.ChunkSizeBytes is not { } chunkSizeBytes)
            return (Context.Options.ChunkSizeBytes, metadata);

        GridFSWireFormat.ValidateChunkSize(chunkSizeBytes, nameof(options));
        return (chunkSizeBytes, metadata);
    }

    public async Task<GridFSUploadStream<TMetadata, TFileId>> OpenUploadStreamAsync(TFileId id,
                                                                                    String filename,
                                                                                    GridFSUploadOptions<TMetadata>? options = null,
                                                                                    IClientSessionHandle? session = null,
                                                                                    CancellationToken cancellationToken = default)
        => await OpenUploadStreamCoreAsync(id, false, filename, options, session, cancellationToken).ConfigureAwait(false);

    public Task<GridFSFile<TMetadata, TFileId>> UploadFromBytesAsync(TFileId id,
                                                                     String filename,
                                                                     ReadOnlyMemory<Byte> content,
                                                                     GridFSUploadOptions<TMetadata>? options = null,
                                                                     IClientSessionHandle? session = null,
                                                                     CancellationToken cancellationToken = default)
        => UploadFromBytesCoreAsync(id, false, filename, content, options, session, cancellationToken);

    public Task<GridFSFile<TMetadata, TFileId>> UploadFromStreamAsync(TFileId id,
                                                                      String filename,
                                                                      Stream source,
                                                                      GridFSUploadOptions<TMetadata>? options = null,
                                                                      IClientSessionHandle? session = null,
                                                                      CancellationToken cancellationToken = default)
        => UploadFromStreamCoreAsync(id, false, filename, source, options, session, cancellationToken);
}
