// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

public enum StreamClosing
{
    Complete,
    Abort,
    Dispose
}

[Category("Integration")]
public class GridFSUploadStreamStateIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task WriteAsync_FailedWrite_FaultsTheStreamAndDisposeDeletesNothing()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamFaulted");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await GridFSUploadTransactionIntegrationTests.InsertOrphanedChunkAsync(bucket, database, id);
        var stream = await bucket.OpenUploadStreamAsync(id, "a.bin");
        recorder.Clear();

        var act = () => stream.WriteAsync(GridFSUploads.Content(16 * ChunkSize)).AsTask();

        await act.Should().ThrowAsync<MongoBulkWriteException>();
        stream.CanWrite.Should().BeFalse();
        await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*faulted*");
        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*faulted*");
        await stream.AbortAsync();
        await stream.DisposeAsync();
        recorder.For("insert", "bucket.chunks").Should().ContainSingle();
        recorder.Commands.Should().NotContain(c => c.Name == "delete");
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(new BsonDocument("files_id", id))).Should().Be(1);
    }

    [Test]
    public async Task UploadStream_MutatingTheCallerOrExposedId_PreservesTheCapturedFileId([Values] Boolean throughProperty,
                                                                                           [Values] Boolean complete)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadMutableId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        await bucket.EnsureIndexesAsync();
        var existingId = new BsonDocument("name", "existing");
        await bucket.UploadFromBytesAsync(existingId, "existing.bin", new Byte[] { 42 });
        var id = new BsonDocument("name", "new");
        var capturedId = id.DeepClone().AsBsonDocument;
        await using var upload = await bucket.OpenUploadStreamAsync(id, "new.bin",
                                                                    new GridFSUploadOptions<TestMetadata>
                                                                    {
                                                                        ChunkSizeBytes = ChunkSize
                                                                    });
        await upload.WriteAsync(GridFSUploads.Content(16 * ChunkSize));

        (throughProperty ? upload.Id : id)["name"] = "existing";
        if (complete)
        {
            await upload.WriteAsync(new Byte[1]);
            (await upload.CompleteAsync()).Id.Equals(capturedId).Should().BeTrue();
        }
        else
        {
            await upload.AbortAsync();
        }

        var existingChunk = await chunks.Find(new BsonDocument("files_id", existingId)).SingleAsync();
        existingChunk["data"].AsBsonBinaryData.Bytes.Should().Equal(42);
        (await chunks.CountDocumentsAsync(new BsonDocument("files_id", capturedId))).Should().Be(complete ? 17 : 0);
    }

    [Test]
    public async Task CompleteAsync_MutatingTheReturnedBinaryId_LeavesTheStreamAndStoredIdsUnchanged()
    {
        var databaseName = TestDatabases.NewName("GridFSCompletedUploadId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonBinaryData>("bucket");
        await bucket.EnsureIndexesAsync();
        var id = new BsonBinaryData(new Byte[] { 1 });
        await using var stream = await bucket.OpenUploadStreamAsync(id, "binary-id.bin");
        await stream.WriteAsync(new Byte[1]);
        var file = await stream.CompleteAsync();

        file.Id.Bytes[0] = 2;

        stream.Id.Should().Be(id);
        var storedFile = await database.GetCollection<BsonDocument>("bucket.files").Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        storedFile["_id"].Should().Be(id);
        var storedChunk = await database.GetCollection<BsonDocument>("bucket.chunks").Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        storedChunk["files_id"].Should().Be(id);
    }

    [Test]
    public async Task AbortAsync_FaultedUpload_ChecksTheBoundTransactionWithoutDeletingChunks([Values] Boolean endTransaction)
    {
        var databaseName = TestDatabases.NewName("GridFSFaultedAbort");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await GridFSUploadTransactionIntegrationTests.InsertOrphanedChunkAsync(bucket, helper.Database, id);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        await using (var stream = await bucket.OpenUploadStreamAsync(id, "faulted.bin", session: session))
        {
            await stream.Invoking(s => s.WriteAsync(GridFSUploads.Content(16 * ChunkSize)).AsTask())
                        .Should().ThrowAsync<MongoBulkWriteException>();
            if (endTransaction)
                await session.AbortTransactionAsync();
            recorder.Clear();

            if (endTransaction)
            {
                await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
            }
            else
            {
                await stream.AbortAsync();
            }
        }

        recorder.Commands.Should().BeEmpty();
        if (!endTransaction)
            await session.AbortTransactionAsync();
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(new BsonDocument("files_id", id))).Should().Be(1);
    }

    [Test]
    public async Task WriteAsync_CancelledWhileInFlight_FaultsTheStreamAndDisposeDeletesNothing()
    {
        const String pauseInsert = "hangAfterCollectionInserts";
        var databaseName = TestDatabases.NewName("GridFSStreamInFlight");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var cancellation = new CancellationTokenSource();
        await using (var stream = await bucket.OpenUploadStreamAsync("a.bin"))
        {
            var content = GridFSUploads.Content(16 * ChunkSize);
            var admin = helper.Client.GetDatabase("admin");
            var currentInsert = new BsonDocument
            {
                { "currentOp", 1 },
                { "active", true },
                { "command.$db", databaseName },
                { "command.insert", "bucket.chunks" }
            };
            var pause = await admin.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "configureFailPoint", pauseInsert },
                { "mode", "alwaysOn" },
                { "data", new BsonDocument("collectionNS", $"{databaseName}.bucket.chunks") }
            });
            recorder.Clear();

            var write = stream.WriteAsync(content, cancellation.Token).AsTask();
            try
            {
                await admin.RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "waitForFailPoint", pauseInsert },
                    { "timesEntered", pause["count"].ToInt64() + 1 },
                    { "maxTimeMS", 15_000 }
                });
                var active = await admin.RunCommandAsync<BsonDocument>(currentInsert);
                active["inprog"].AsBsonArray.Should().ContainSingle();

                cancellation.Cancel();
                var act = () => write.WaitAsync(TimeSpan.FromSeconds(15));
                await act.Should().ThrowAsync<OperationCanceledException>();
            }
            finally
            {
                await admin.RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "configureFailPoint", pauseInsert },
                    { "mode", "off" }
                });

                // A cancelled client task does not tell us when MongoDB has finished processing the insert.
                try
                {
                    await write.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally
                {
                    await WaitForChunkInsertToFinishAsync(admin, currentInsert);
                }
            }

            await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*faulted*");
        }

        recorder.Commands.Should().NotContain(c => c.Name == "delete");
    }

    [Test]
    public async Task AbortAsync_BsonNullFileId_DeletesOnlyChunksWithAnExactReference()
    {
        var databaseName = TestDatabases.NewName("GridFSAbortNullId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var id = BsonNull.Value;
        var missing = GridFSUploads.ChunkWithoutExactReference(id, 20, missingFileId: true);
        var array = GridFSUploads.ChunkWithoutExactReference(id, 21, missingFileId: false);
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.InsertManyAsync([missing, array]);
        await bucket.EnsureIndexesAsync();
        await using var stream = await bucket.OpenUploadStreamAsync(id, "abort.bin", new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = 1
        });
        await stream.WriteAsync(new Byte[17]);

        await stream.AbortAsync();

        var remaining = await chunks.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        remaining.Select(chunk => chunk["_id"]).Should().BeEquivalentTo(new[]
        {
            missing["_id"],
            array["_id"]
        });
    }

    [Test]
    public async Task AbortAsync_GeneratedIdWithANonUniqueChunksIndex_DeletesTheChunks([Values] Boolean dispose)
    {
        var databaseName = TestDatabases.NewName("GridFSStreamAbortGenerated");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument
        {
            { "files_id", 1 },
            { "n", 1 }
        }));
        await bucket.EnsureIndexesAsync();
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(false));
        var stream = await bucket.OpenUploadStreamAsync("a.bin");
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        recorder.Clear();

        if (dispose)
            await stream.DisposeAsync();
        else
            await stream.AbortAsync();

        AssertCleanUpCommand(recorder, new BsonObjectId(stream.Id));
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
        (await database.GetCollection<BsonDocument>("bucket.files").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task AbortAsync_CallerIdWithAConfirmedUniqueChunksIndex_DeletesTheChunksInTheSession([Values] Boolean inTransaction)
    {
        var databaseName = TestDatabases.NewName("GridFSStreamAbortUnique");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var id = ObjectId.GenerateNewId();
        using var session = await helper.Client.StartSessionAsync();
        if (inTransaction)
            session.StartTransaction();

        var stream = await bucket.OpenUploadStreamAsync(id, "a.bin", session: session);
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        recorder.Clear();
        await stream.AbortAsync();
        if (inTransaction)
            await session.CommitTransactionAsync();

        AssertCleanUpCommand(recorder, new BsonObjectId(id)).Command["lsid"].Should().Be(session.ServerSession.Id);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task AbortAsync_CallerIdAfterTheIndexCacheWasInvalidated_KeepsTheChunksAndLogsAWarning()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamAbortUnconfirmed");
        var recorder = new CommandRecorder();
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder,
                                                                    services => services.AddSingleton<ILogger<GridFSBucketProvider>>(logger));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var stream = await bucket.OpenUploadStreamAsync(ObjectId.GenerateNewId(), "a.bin");
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        serviceProvider.GetRequiredService<GridFSIndexCache>().Invalidate(databaseName, "bucket");
        recorder.Clear();

        await stream.AbortAsync();

        recorder.Commands.Should().BeEmpty();
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(16);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("leaves orphaned chunks"));
    }

    [Test]
    public async Task CompleteAsync_CancellationSeenBeforeADriverCall_AbortsAndDeletesTheChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamCancelled");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var stream = await bucket.OpenUploadStreamAsync("a.bin");
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        recorder.Clear();

        var act = () => stream.CompleteAsync(new CancellationToken(true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertCleanUpCommand(recorder, new BsonObjectId(stream.Id));
        recorder.Commands.Should().NotContain(c => c.Name == "insert");
        await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*aborted*");
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task CompleteAsync_ClockThrowsAfterAPartialChunk_AbortsAndRejectsFurtherWrites()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadClockFailure");
        var recorder = new CommandRecorder();
        var clock = new CallbackTimeProvider();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(4)),
                                                                    recorder, services => services.AddSingleton<TimeProvider>(clock));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await using var stream = await bucket.OpenUploadStreamAsync("clock.bin");
        await stream.WriteAsync(new Byte[2]);
        var failure = new IOException("The upload clock failed.");
        clock.Callback = () =>
        {
            clock.Callback = null;
            throw failure;
        };

        (await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        stream.CanWrite.Should().BeFalse();
        await stream.Invoking(s => s.WriteAsync(new Byte[2]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*aborted*");
        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*aborted*");
        recorder.For("insert", "bucket.chunks").Should().ContainSingle();
        recorder.For("insert", "bucket.files").Should().BeEmpty();
        AssertCleanUpCommand(recorder, new BsonObjectId(stream.Id));
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(database);
    }

    [Test]
    public async Task CompleteAsync_CancellationDuringTheClockCallback_AbortsAndDeletesTheChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadClockCancellation");
        var recorder = new CommandRecorder();
        var clock = new CallbackTimeProvider();
        using var cancellation = new CancellationTokenSource();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)),
                                                                    recorder, services => services.AddSingleton<TimeProvider>(clock));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await using var stream = await bucket.OpenUploadStreamAsync("clock.bin");
        await stream.WriteAsync(GridFSUploads.Content(16 * ChunkSize));
        recorder.For("insert", "bucket.chunks").Should().ContainSingle();
        recorder.Clear();
        clock.Callback = cancellation.Cancel;
        var cancellationToken = cancellation.Token;

        await stream.Invoking(s => s.CompleteAsync(cancellationToken)).Should().ThrowAsync<OperationCanceledException>();

        recorder.For("insert", "bucket.files").Should().BeEmpty();
        AssertCleanUpCommand(recorder, new BsonObjectId(stream.Id));
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(database);
    }

    [Test]
    public async Task WriteAsync_CancelledTokenForLessThanAChunk_AbortsAndDeletesTheChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamWriteCancelled");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var stream = await bucket.OpenUploadStreamAsync("a.bin");
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        recorder.Clear();

        var act = () => stream.WriteAsync(new Byte[1], new CancellationToken(true)).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertCleanUpCommand(recorder, new BsonObjectId(stream.Id));
        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*aborted*");
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task UploadFromStreamAsync_SourceError_AbortsAndRaisesTheSourceError()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamSourceError");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var source = new RecordingSourceStream(GridFSUploads.Content(17 * ChunkSize), false)
        {
            EndOfContentException = new IOException("source failed")
        };

        var act = () => bucket.UploadFromStreamAsync("a.bin", source);

        await act.Should().ThrowAsync<IOException>().WithMessage("source failed");
        recorder.For("delete", "bucket.chunks").Should().ContainSingle();
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task WriteAsync_ExistingFileWithTheSameId_LeavesItByteIdentical()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamExisting");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content((17 * ChunkSize) + 5);
        await bucket.UploadFromBytesAsync(id, "original.bin", content);

        var act = async () =>
        {
            await using var stream = await bucket.OpenUploadStreamAsync(id, "second.bin");
            await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        };

        (await act.Should().ThrowAsync<MongoBulkWriteException>()).Which.WriteErrors.Should().Contain(e => e.Category == ServerErrorCategory.DuplicateKey);
        (await GridFSUploadTransactionIntegrationTests.DownloadAsync(database, id)).Should().Equal(content);
        (await bucket.Files.Find(f => f.Id == id).SingleAsync()).Filename.Should().Be("original.bin");
    }

    [Test]
    public async Task WriteAsync_AfterTheStreamIsClosed_Throws([Values] StreamClosing closing)
    {
        var databaseName = TestDatabases.NewName("GridFSStreamClosed");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var stream = await bucket.OpenUploadStreamAsync("a.bin");
        await stream.WriteAsync(GridFSUploads.Content(10));

        switch (closing)
        {
            case StreamClosing.Complete:
                await stream.CompleteAsync();
                break;
            case StreamClosing.Abort:
                await stream.AbortAsync();
                break;
            default:
                await stream.DisposeAsync();
                break;
        }

        stream.CanWrite.Should().BeFalse();
        if (closing == StreamClosing.Dispose)
        {
            await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<ObjectDisposedException>();
            await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<ObjectDisposedException>();
            await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<ObjectDisposedException>();
        }
        else
        {
            await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>();
            await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>();
            await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<InvalidOperationException>();
        }

        await stream.DisposeAsync();
        var expectedFiles = closing == StreamClosing.Complete ? 1 : 0;
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(expectedFiles);
    }

    [Test]
    public async Task CompleteAsync_AfterTheBoundTransactionWasAborted_ThrowsAndStoresNoFilesDocument()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamTxnAborted");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        await session.AbortTransactionAsync();
        recorder.Clear();

        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        await stream.DisposeAsync();

        recorder.Commands.Should().BeEmpty();
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task CompleteAsync_AfterATransactionStartedOnTheSession_ThrowsAndStoresNoFilesDocument()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamTxnStarted");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        await stream.WriteAsync(GridFSUploads.Content(10));
        session.StartTransaction();
        recorder.Clear();

        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        await stream.DisposeAsync();
        await session.CommitTransactionAsync();

        recorder.Commands.Should().NotContain(c => c.Name == "insert" || c.Name == "delete");
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task CompleteAsync_AfterAnInterveningTransactionAborted_SendsNoWrites([Values] Boolean observeBeforeAbort)
    {
        var databaseName = TestDatabases.NewName("GridFSStreamTxnIntervened");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        await using (var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session))
        {
            await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));

            session.StartTransaction();
            if (observeBeforeAbort)
                await stream.Invoking(s => s.WriteAsync(new Byte[1]).AsTask()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
            await session.AbortTransactionAsync();

            if (observeBeforeAbort)
            {
                // An ordinary command clears the completed transaction from the driver. The stream must stay invalid.
                await chunks.CountDocumentsAsync(session, FilterDefinition<BsonDocument>.Empty);
                session.WrappedCoreSession.CurrentTransaction.Should().BeNull();
            }

            recorder.Clear();
            await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
            await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        }

        recorder.Commands.Should().BeEmpty();
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(16);
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task CompleteAsync_AfterRetryableWritesOnAnIdleSession_StoresTheFile()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamRetryableWrites");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        await session.AbortTransactionAsync();
        await using var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        var content = GridFSUploads.Content(17 * ChunkSize);

        await stream.WriteAsync(content);
        var file = await stream.CompleteAsync();

        recorder.For("insert", "bucket.chunks").Should().OnlyContain(c => c.Command.Contains("txnNumber") && !c.Command.Contains("autocommit"));
        (await GridFSUploadTransactionIntegrationTests.DownloadAsync(helper.Database, file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task CompleteAsync_InASecondTransactionOnTheSession_Throws()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamTxnSecond");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        await stream.WriteAsync(GridFSUploads.Content(10));
        await session.AbortTransactionAsync();
        session.StartTransaction();

        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*");
        await stream.DisposeAsync();
        await session.CommitTransactionAsync();

        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task DisposeAsync_AfterTheSessionWasDisposed_KeepsTheChunksAndLogsAWarning()
    {
        var databaseName = TestDatabases.NewName("GridFSStreamSessionDisposed");
        var recorder = new CommandRecorder();
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder,
                                                                    services => services.AddSingleton<ILogger<GridFSBucketProvider>>(logger));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var session = await helper.Client.StartSessionAsync();
        var stream = await bucket.OpenUploadStreamAsync("a.bin", session: session);
        await stream.WriteAsync(GridFSUploads.Content(17 * ChunkSize));
        session.Dispose();
        recorder.Clear();

        await stream.Invoking(s => s.DisposeAsync().AsTask()).Should().NotThrowAsync();

        recorder.Commands.Should().BeEmpty();
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(16);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("transaction state of the session changed"));
    }

    private static RecordedCommand AssertCleanUpCommand(CommandRecorder recorder, BsonValue id)
    {
        var delete = recorder.For("delete", "bucket.chunks").Should().ContainSingle().Subject;
        var statement = delete.Command["deletes"].AsBsonArray.Should().ContainSingle().Subject.AsBsonDocument;
        var query = statement["q"].AsBsonDocument;
        query["files_id"]["$eq"].Should().Be(id);
        query["files_id"]["$exists"].AsBoolean.Should().BeTrue();
        query["$expr"]["$eq"].AsBsonArray.Should().Equal("$files_id", new BsonDocument("$literal", id));
        statement["collation"].Should().Be(new BsonDocument("locale", "simple"));
        statement["limit"].ToInt32().Should().Be(0);
        return delete;
    }

    private static async Task WaitForChunkInsertToFinishAsync(IMongoDatabase admin, BsonDocument currentInsert)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await admin.RunCommandAsync<BsonDocument>(currentInsert, cancellationToken: timeout.Token);
            if (result["inprog"].AsBsonArray.Count == 0)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder);
}
