// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using DriverGridFSBucket = MongoDB.Driver.GridFS.GridFSBucket;
using DriverGridFSBucketOptions = MongoDB.Driver.GridFS.GridFSBucketOptions;

[Category("Integration")]
public class GridFSUploadTransactionIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Upload_WithSession_UsesItForEveryWrite([Values] UploadMethod method, [Values] Boolean inTransaction)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadSession");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        recorder.Clear();

        using var session = await helper.Client.StartSessionAsync();
        if (inTransaction)
            session.StartTransaction();

        await GridFSUploads.UploadAsync(bucket, method, "a.bin", GridFSUploads.Content(20 * ChunkSize), session: session);
        if (inTransaction)
            await session.CommitTransactionAsync();

        var sessionId = session.ServerSession.Id;
        var writes = recorder.For("insert", "bucket.chunks").Concat(recorder.For("insert", "bucket.files")).ToList();
        writes.Should().HaveCount(3);
        writes.Should().OnlyContain(c => c.Command["lsid"].Equals(sessionId));
        if (inTransaction)
            writes.Should().OnlyContain(c => c.Command.Contains("txnNumber"));
    }

    [TestCase(UploadMethod.Bytes, false)]
    [TestCase(UploadMethod.Bytes, true)]
    [TestCase(UploadMethod.OpenStream, false)]
    [TestCase(UploadMethod.OpenStream, true)]
    public async Task Upload_MetadataSerializationAbortsTheTransaction_ReportsTheTransactionChangeAndSendsNoWrites(UploadMethod method,
                                                                                                                   Boolean unacknowledged)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadMetadataAborts");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString,
                                                                    databaseName,
                                                                    gridFS =>
                                                                    {
                                                                        if (unacknowledged)
                                                                        {
                                                                            gridFS.WithBucket<SingleSerializationMetadata>("bucket",
                                                                                bucket => bucket.WithWriteConcern(WriteConcern.Unacknowledged));
                                                                        }
                                                                    },
                                                                    recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<SingleSerializationMetadata>("bucket");
        await CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var metadata = new SingleSerializationMetadata("metadata")
        {
            // The serializer runs within the upload call, before this session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            OnSerialize = () => session.AbortTransaction()
        };
        var options = new GridFSUploadOptions<SingleSerializationMetadata>
        {
            Metadata = metadata
        };
        recorder.Clear();

        var act = session.Invoking(async s =>
        {
            if (method == UploadMethod.Bytes)
                await bucket.UploadFromBytesAsync("a.bin", new Byte[1], options, s);
            else
            {
                await using var stream = await bucket.OpenUploadStreamAsync("a.bin", options, s);
            }
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
        session.IsInTransaction.Should().BeFalse();
        recorder.Commands.Should().BeEmpty();
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task CompleteAsync_ClockThatAbortsTheTransaction_ThrowsAndStoresNothing()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadClockAborts");
        var clock = new CallbackTimeProvider();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)),
                                                                    configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        await using var upload = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        await upload.WriteAsync(GridFSUploads.Content(3 * ChunkSize));

        // The clock ends the transaction after the chunks are written and returns normally. The upload reads it before the
        // session is disposed.
        // ReSharper disable once AccessToDisposedClosure
        clock.Callback = () => session.AbortTransaction();

        await upload.Invoking(u => u.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task Upload_InAnAbortedTransaction_LeavesNoFilesDocumentAndNoChunks([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadAborted");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);

        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        await GridFSUploads.UploadAsync(bucket, method, "a.bin", GridFSUploads.Content(20 * ChunkSize), session: session);
        await session.AbortTransactionAsync();

        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_NonSeekableSourceInATransaction_ThrowsArgumentExceptionBeforeWriting()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadNonSeekable");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var source = new RecordingSourceStream(GridFSUploads.Content(10), false);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        recorder.Clear();

        var act = session.Invoking(s => bucket.UploadFromStreamAsync("a.bin", source, session: s));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("source");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task UploadFromStreamAsync_RetriedTransaction_StoresTheBytesAfterTheStartingPosition()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadRetry");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        var content = GridFSUploads.Content((3 * ChunkSize) + 10);
        await using var source = new MemoryStream(content);
        source.Position = 7;
        var positionsAfterUpload = new List<Int64>();
        var pass = 0;

        var file = await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            pass++;
            var uploaded = await bucket.UploadFromStreamAsync("a.bin", source, session: session, cancellationToken: token);
            positionsAfterUpload.Add(source.Position);
            if (pass < 3)
            {
                var exception = new MongoException("Simulated transient error.");
                exception.AddErrorLabel("TransientTransactionError");
                throw exception;
            }

            return uploaded;
        });

        pass.Should().Be(3);
        positionsAfterUpload.Should().Equal(7, 7, 7);
        (await DownloadAsync(helper.Database, file.Id)).Should().Equal(content[7..]);
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(1);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(4);
    }

    [Test]
    public async Task UploadFromStreamAsync_TransientRewindFailure_DoesNotRetryOrPublish()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadRewindNoRetry");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var rewind = new MongoException("Simulated transient rewind failure.");
        rewind.AddErrorLabel("TransientTransactionError");
        var source = new RecordingSourceStream(GridFSUploads.Content((20 * ChunkSize) + 5));
        var attempts = 0;
        source.AfterReadAction = _ => source.PositionSetterException = attempts == 1 ? rewind : null;

        var act = () => helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            attempts++;
            return await bucket.UploadFromStreamAsync("a.bin", source, session: session, cancellationToken: token);
        });

        var exception = (await act.Should().ThrowAsync<IOException>()).Which;
        exception.InnerException.Should().BeSameAs(rewind);
        attempts.Should().Be(1);
        source.Position.Should().Be(source.Length);
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_FailedWriteAndFailedRewind_PreservesBothErrors()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadWriteAndRewind");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await InsertOrphanedChunkAsync(bucket, helper.Database, id);
        var rewindError = new IOException("cannot rewind");
        var attempts = 0;
        recorder.Clear();

        var act = () => helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            attempts++;
            await using var source = new RecordingSourceStream(GridFSUploads.Content(16 * ChunkSize));
            source.PositionSetterException = rewindError;
            return await bucket.UploadFromStreamAsync(id, "a.bin", source, session: session, cancellationToken: token);
        });

        var errors = (await act.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions;
        errors.Should().HaveCount(2);
        errors[0].Should().BeAssignableTo<MongoBulkWriteException>();
        errors[1].Should().BeSameAs(rewindError);
        attempts.Should().Be(1);
        recorder.For("delete", "bucket.chunks").Should().BeEmpty();
    }

    [Test]
    public async Task UploadFromStreamAsync_SourceThatAbortsTheTransaction_ThrowsAndWritesNoChunksOutsideIt()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadSourceAborts");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(20 * ChunkSize))
        {
            // The transaction ends before the first batch of 16 chunks is full. The upload runs the action before the session
            // is disposed.
            // ReSharper disable once AccessToDisposedClosure
            AfterReadAction = position =>
            {
                if (position == 8 * ChunkSize)
                    session.AbortTransaction();
            }
        };

        var act = session.Invoking(s => bucket.UploadFromStreamAsync("a.bin", source, session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state of the session changed*");
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_SourceThatAbortsTheTransactionAndThrows_KeepsTheChunksOfACommittedFileWithTheSameId()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadSourceAbortsThrows");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(20 * ChunkSize);
        await bucket.UploadFromBytesAsync(id, "a.bin", content);
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        // The transaction deletes the file to store new content under its ID.
        await files.DeleteOneAsync(session, new BsonDocument("_id", id));
        await chunks.DeleteManyAsync(session, new BsonDocument("files_id", id));
        var source = new RecordingSourceStream(GridFSUploads.Content(40 * ChunkSize))
        {
            // The transaction ends after the first batch of 16 chunks was inserted, and the source then fails. The abort
            // restores the committed file. The upload runs the action before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            AfterReadAction = position =>
            {
                if (position != 20 * ChunkSize)
                    return;

                session.AbortTransaction();
                throw new IOException("source failed");
            }
        };

        var act = session.Invoking(s => bucket.UploadFromStreamAsync(id, "b.bin", source, session: s));

        await act.Should().ThrowAsync<IOException>().WithMessage("source failed");
        (await chunks.CountDocumentsAsync(new BsonDocument("files_id", id))).Should().Be(20);
        (await DownloadAsync(helper.Database, id)).Should().Equal(content);
    }

    [Test]
    public async Task UploadFromStreamAsync_SourcePositionThatAbortsTheTransaction_ThrowsAndStoresNothing()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadPositionAborts");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(20 * ChunkSize))
        {
            // The upload reads the position once, before it reads the source and before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            PositionGetterAction = () => session.AbortTransaction()
        };

        var act = session.Invoking(s => bucket.UploadFromStreamAsync("a.bin", source, session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state of the session changed*");
        source.BytesRead.Should().Be(0);
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_SourceCanReadThatAbortsTheTransaction_ThrowsAndStoresNothing()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadCanReadAborts");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(20 * ChunkSize))
        {
            // The upload reads CanRead once, before it reads the source and before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            CanReadGetterAction = () => session.AbortTransaction()
        };

        var act = session.Invoking(s => bucket.UploadFromStreamAsync("a.bin", source, session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state of the session changed*");
        source.BytesRead.Should().Be(0);
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_SourcePositionCannotBeRestored_StoresNothingAndKeepsTheTransactionUsable()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadPositionError");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        var source = new RecordingSourceStream(GridFSUploads.Content((20 * ChunkSize) + 5))
        {
            PositionSetterException = new IOException("cannot seek")
        };

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var upload = () => bucket.UploadFromStreamAsync("a.bin", source, session: session, cancellationToken: token);
            await upload.Should().ThrowAsync<IOException>().WithMessage("cannot seek");
        });

        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        await AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task UploadFromStreamAsync_InvalidOptionsAndSourcePositionThatCannotBeRestored_ThrowsTheValidationError()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadInvalidOptions");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(ChunkSize))
        {
            PositionSetterException = new IOException("cannot seek")
        };
        var options = new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = 0
        };

        var act = session.Invoking(s => bucket.UploadFromStreamAsync("a.bin", source, options, s));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        source.BytesRead.Should().Be(0);
    }

    [Test]
    public async Task Upload_FailedWrite_ReachesTheCallerUnchangedAndDeletesNoChunks([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadFailedWrite");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await InsertOrphanedChunkAsync(bucket, database, id);
        recorder.Clear();

        var act = () => GridFSUploads.UploadAsync(bucket, method, id, "a.bin", GridFSUploads.Content(20 * ChunkSize));

        (await act.Should().ThrowAsync<MongoBulkWriteException>()).Which.WriteErrors.Should().ContainSingle(e => e.Category == ServerErrorCategory.DuplicateKey);
        recorder.Commands.Should().NotContain(c => c.Name == "delete");
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(new BsonDocument("files_id", id))).Should().Be(1);
    }

    [Test]
    public async Task Upload_DuplicateIdInExecuteInTransactionAsync_SurfacesTheDuplicateKeyErrorWithoutRetrying([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadDuplicateTxn");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await InsertOrphanedChunkAsync(bucket, helper.Database, id);
        var passes = 0;

        var act = () => helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            passes++;
            await GridFSUploads.UploadAsync(bucket, method, id, "a.bin", GridFSUploads.Content(20 * ChunkSize), session: session, cancellationToken: token);
        });

        (await act.Should().ThrowAsync<MongoBulkWriteException>()).Which.WriteErrors.Should().ContainSingle(e => e.Category == ServerErrorCategory.DuplicateKey);
        passes.Should().Be(1);
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task Upload_InExecuteInTransactionAsync_CommitsTogetherWithAReferencingDocument([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadCommit");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await CreateCollectionsAsync(helper.Database);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        var content = GridFSUploads.Content((2 * ChunkSize) + 3);
        Int64 filesVisibleOutside = -1;

        var file = await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            var uploaded = await GridFSUploads.UploadAsync(bucket, method, "a.bin", content, session: session, cancellationToken: token);
            await documents.InsertOneAsync(session, new BsonDocument
            {
                { "_id", "invoice" },
                { "fileId", uploaded.Id }
            }, cancellationToken: token);
            filesVisibleOutside = await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty, cancellationToken: token);
            return uploaded;
        });

        filesVisibleOutside.Should().Be(0);
        var document = await documents.Find(new BsonDocument("_id", "invoice")).SingleAsync();
        document["fileId"].Should().Be(new BsonObjectId(file.Id));
        (await DownloadAsync(helper.Database, file.Id)).Should().Equal(content);
    }

    internal static async Task AssertEmptyAsync(IMongoDatabase database)
    {
        (await database.GetCollection<BsonDocument>("bucket.files").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    internal static async Task CreateCollectionsAsync(IMongoDatabase database)
    {
        await database.CreateCollectionAsync("bucket.files");
        await database.CreateCollectionAsync("bucket.chunks");
    }

    internal static Task<Byte[]> DownloadAsync(IMongoDatabase database, ObjectId id)
        => new DriverGridFSBucket(database, new DriverGridFSBucketOptions
        {
            BucketName = "bucket"
        }).DownloadAsBytesAsync(id);

    /// <summary>
    /// Creates the bucket's indexes and inserts an orphaned chunk 0 under <paramref name="id"/>, so the first chunk of
    /// an upload with that ID fails with a duplicate key.
    /// </summary>
    internal static async Task InsertOrphanedChunkAsync(IGridFSBucket<TestMetadata, ObjectId> bucket, IMongoDatabase database, ObjectId id)
    {
        await bucket.EnsureIndexesAsync();
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertOneAsync(new BsonDocument
        {
            { "files_id", id },
            { "n", 0 },
            { "data", new BsonBinaryData(new Byte[] { 1 }) }
        });
    }

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder);
}
