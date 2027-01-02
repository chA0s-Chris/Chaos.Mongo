// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using NUnit.Framework;

public enum ManagementOperation
{
    Delete,
    Rename,
    DeleteOrphanedChunks,
    Drop
}

[Category("Integration")]
public class GridFSManagementIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task RenameAndDelete_DocumentIdWithValidDbRef_ManageTheStoredFile([Values] Boolean withDatabase)
    {
        var databaseName = TestDatabases.NewName("GridFSManageDbRef");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var id = new BsonDocument("$ref", "items").Add("$id", 1);
        if (withDatabase)
            id.Add("$db", databaseName);

        var content = GridFSUploads.Content(10);
        await bucket.UploadFromBytesAsync(id, "original.bin", content);

        var duplicate = () => bucket.UploadFromBytesAsync(id, "duplicate.bin", new Byte[] { 2 });
        await duplicate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already has a file*");
        (await bucket.DeleteOrphanedChunksAsync(id)).Should().Be(0);
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);

        await bucket.RenameAsync(id, "renamed.bin");

        (await bucket.DownloadAsBytesByNameAsync("renamed.bin")).Should().Equal(content);
        await bucket.DeleteAsync(id);

        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, BsonDocument>>.Empty)).Should().Be(0);
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task ManagementOperation_UndefinedId_ThrowsArgumentExceptionBeforeAnyCommand(
        [Values(ManagementOperation.Delete, ManagementOperation.Rename, ManagementOperation.DeleteOrphanedChunks)]
        ManagementOperation operation)
    {
        var databaseName = TestDatabases.NewName("GridFSManageUndefined");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        BsonValue id = BsonUndefined.Value;

        Func<Task> act = operation switch
        {
            ManagementOperation.Delete => () => bucket.DeleteAsync(id),
            ManagementOperation.Rename => () => bucket.RenameAsync(id, "other.bin"),
            _ => () => bucket.DeleteOrphanedChunksAsync(id)
        };

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("id");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Delete_IdChangesAfterTheFilesCommand_DeletesOnlyTheCapturedIdsChunks([Values] Boolean orphaned)
    {
        var databaseName = TestDatabases.NewName("GridFSMutableManagementId");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var id = new BsonDocument("name", "target");
        var capturedId = new BsonDocument("name", "target");
        var otherId = new BsonDocument("name", "other");
        await bucket.UploadFromBytesAsync(id, "target.bin", new Byte[] { 1 });
        await bucket.UploadFromBytesAsync(otherId, "other.bin", new Byte[] { 2 });
        if (orphaned)
            await database.GetCollection<BsonDocument>("bucket.files").DeleteOneAsync(new BsonDocument("_id", capturedId));

        var firstCommand = orphaned ? "find" : "delete";
        recorder.CommandStarted += command =>
        {
            if (command.Name == firstCommand && command.Command[firstCommand] == "bucket.files")
                id["name"] = "other";
        };

        if (orphaned)
            (await bucket.DeleteOrphanedChunksAsync(id)).Should().Be(1);
        else
            await bucket.DeleteAsync(id);

        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        (await chunks.CountDocumentsAsync(new BsonDocument("files_id", capturedId))).Should().Be(0);
        (await bucket.DownloadAsBytesAsync(otherId)).Should().Equal(2);
    }

    [Test]
    public async Task Delete_BsonNullFileId_PreservesChunksWithoutAnExactReference([Values] Boolean orphaned)
    {
        var databaseName = TestDatabases.NewName("GridFSDeleteNullId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var id = BsonNull.Value;
        if (!orphaned)
            await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 1, 1));
        var missing = GridFSUploads.ChunkWithoutExactReference(id, 1, missingFileId: true);
        var array = GridFSUploads.ChunkWithoutExactReference(id, 2, missingFileId: false);
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.InsertManyAsync([GridFSDownloadIntegrationTests.Chunk(id, 0, [1]), missing, array]);

        if (orphaned)
            (await bucket.DeleteOrphanedChunksAsync(id)).Should().Be(1);
        else
            await bucket.DeleteAsync(id);

        var remaining = await chunks.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        remaining.Select(chunk => chunk["_id"]).Should().BeEquivalentTo(new[]
        {
            missing["_id"],
            array["_id"]
        });
    }

    [Test]
    public async Task DeleteAsync_ExistingFile_RemovesTheFilesDocumentAndAllItsChunks([Values] Boolean withSession)
    {
        var databaseName = TestDatabases.NewName("GridFSDelete");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        var other = await bucket.UploadFromBytesAsync("b.bin", GridFSUploads.Content(2 * ChunkSize));
        using var session = withSession ? await helper.Client.StartSessionAsync() : null;

        await bucket.DeleteAsync(file.Id, session);

        (await bucket.Files.CountDocumentsAsync(f => f.Id == file.Id)).Should().Be(0);
        (await ChunkCountAsync(helper.Database, file.Id)).Should().Be(0);
        (await ChunkCountAsync(helper.Database, other.Id)).Should().Be(2);
    }

    [Test]
    public async Task DeleteAsync_UnknownId_ThrowsWithoutDeletingAnyChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSDeleteUnknown");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await InsertChunksAsync(database, id, 2);
        recorder.Clear();

        var act = () => bucket.DeleteAsync(id);

        await act.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage($"*no file with the ID {id}*");
        recorder.For("delete", "bucket.chunks").Should().BeEmpty();
        (await ChunkCountAsync(database, id)).Should().Be(2);
    }

    [Test]
    public async Task RenameAsync_ExistingFile_ChangesTheFilename([Values] Boolean withSession)
    {
        var databaseName = TestDatabases.NewName("GridFSRename");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(10);
        var file = await bucket.UploadFromBytesAsync("old.bin", content);
        using var session = withSession ? await helper.Client.StartSessionAsync() : null;

        await bucket.RenameAsync(file.Id, "new.bin", session);

        (await bucket.Files.Find(f => f.Id == file.Id).SingleAsync()).Filename.Should().Be("new.bin");
        (await bucket.DownloadAsBytesByNameAsync("new.bin")).Should().Equal(content);
    }

    [Test]
    public async Task RenameAsync_UnknownId_ThrowsGridFSFileNotFoundException()
    {
        var databaseName = TestDatabases.NewName("GridFSRenameUnknown");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();

        var act = () => bucket.RenameAsync(id, "new.bin");

        await act.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage($"*no file with the ID {id}*");
    }

    [Test]
    public async Task DeleteAndRename_RegularExpressionIdMatchingAStringId_ThrowAndLeaveTheFileUnchanged([Values] Boolean delete)
    {
        var databaseName = TestDatabases.NewName("GridFSManagementRegex");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("values");
        var content = GridFSUploads.Content(3 * ChunkSize);
        await bucket.UploadFromBytesAsync(new BsonString("abc"), "a.bin", content, new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = ChunkSize
        });
        var pattern = new BsonRegularExpression("^a");

        var act = () => delete ? bucket.DeleteAsync(pattern) : bucket.RenameAsync(pattern, "renamed.bin");

        await act.Should().ThrowAsync<GridFSFileNotFoundException>();
        (await bucket.DownloadAsBytesByNameAsync("a.bin")).Should().Equal(content);
        (await database.GetCollection<BsonDocument>("values.chunks").CountDocumentsAsync(new BsonDocument("files_id", "abc"))).Should().Be(3);
    }

    [Test]
    public async Task DeleteAsync_CaseInsensitiveDefaultCollation_LeavesTheChunksOfAnIdThatDiffersOnlyInCase()
    {
        var databaseName = TestDatabases.NewName("GridFSDeleteCollation");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var collation = new Collation("en", strength: CollationStrength.Secondary);
        await database.CreateCollectionAsync("strings.chunks", new CreateCollectionOptions
        {
            Collation = collation
        });
        foreach (var id in new[]
                 {
                     "File",
                     "file"
                 })
        {
            await database.GetCollection<BsonDocument>("strings.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 8, 4));
            await database.GetCollection<BsonDocument>("strings.chunks").InsertManyAsync([
                GridFSDownloadIntegrationTests.Chunk(id, 0, [1, 2, 3, 4]), GridFSDownloadIntegrationTests.Chunk(id, 1, [5, 6, 7, 8])
            ]);
        }

        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, String>("strings");

        await bucket.DeleteAsync("File");

        var remainingFiles = await database.GetCollection<BsonDocument>("strings.files").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        remainingFiles.Should().ContainSingle().Which["_id"].Should().Be(new BsonString("file"));
        var remainingChunks = await database.GetCollection<BsonDocument>("strings.chunks").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        remainingChunks.Should().HaveCount(2).And.OnlyContain(c => c["files_id"] == "file");
        (await bucket.DownloadAsBytesAsync("file")).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
    }

    [Test]
    public async Task DeleteOrphanedChunksAsync_NoFilesDocument_DeletesTheChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSOrphans");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        var otherId = ObjectId.GenerateNewId();
        await InsertChunksAsync(database, id, 3);
        await InsertChunksAsync(database, otherId, 1);

        var deleted = await bucket.DeleteOrphanedChunksAsync(id);

        deleted.Should().Be(3);
        (await ChunkCountAsync(database, id)).Should().Be(0);
        (await ChunkCountAsync(database, otherId)).Should().Be(1);
    }

    [Test]
    public async Task DeleteOrphanedChunksAsync_FilesDocumentExists_DeletesNothing([Values] Boolean uncommittedInTheTransaction)
    {
        var databaseName = TestDatabases.NewName("GridFSOrphansExisting");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        using var session = await helper.Client.StartSessionAsync();
        if (uncommittedInTheTransaction)
            session.StartTransaction();

        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize), session: session);

        (await bucket.DeleteOrphanedChunksAsync(file.Id, session)).Should().Be(0);
        if (uncommittedInTheTransaction)
            await session.CommitTransactionAsync();

        (await ChunkCountAsync(helper.Database, file.Id)).Should().Be(3);
    }

    [Test]
    public async Task DeleteOrphanedChunksAsync_SecondaryReadPreference_ChecksForTheFilesDocumentOnThePrimary()
    {
        var databaseName = TestDatabases.NewName("GridFSOrphansPrimary");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)
                                                                                                                  .WithReadPreference(ReadPreference.SecondaryPreferred)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));
        recorder.Clear();

        await bucket.Files.Find(f => f.Id == file.Id).AnyAsync();
        (await bucket.DeleteOrphanedChunksAsync(file.Id)).Should().Be(0);

        var finds = recorder.For("find", "bucket.files");
        finds.Should().HaveCount(2);
        finds[0].Command["$readPreference"].Should().Be(new BsonDocument("mode", "secondaryPreferred"), "the bucket reads from a secondary");
        finds[1].Command.Contains("$readPreference").Should().BeFalse("the orphan check reads from the primary");
    }

    [Test]
    public async Task ManagementOperations_BucketWithoutIndexes_CreateNoIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSManagementNoIndexes");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 4, 4));
        await InsertChunksAsync(database, id, 1);
        await InsertChunksAsync(database, ObjectId.GenerateNewId(), 1);

        (await bucket.DownloadAsBytesAsync(id)).Should().HaveCount(4);
        await bucket.RenameAsync(id, "renamed.bin");
        await bucket.DeleteOrphanedChunksAsync(ObjectId.GenerateNewId());
        await bucket.DeleteAsync(id);

        recorder.Commands.Should().NotContain(c => c.Name == "createIndexes" || c.Name == "listIndexes");
        var indexes = await (await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.ListAsync()).ToListAsync();
        indexes.Should().ContainSingle();
    }

    [Test]
    public async Task DropAsync_Bucket_DropsTheFilesAndThenTheChunksCollectionWithTheEffectiveWriteConcern([Values] Boolean withSession)
    {
        var databaseName = TestDatabases.NewName("GridFSDrop");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>(
                                                                        "bucket", b => b.WithWriteConcern(new WriteConcern(1, journal: true))),
                                                                    recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));
        using var session = withSession ? await helper.Client.StartSessionAsync() : null;
        recorder.Clear();

        await bucket.DropAsync(session);

        var drops = recorder.Commands.Where(c => c.Name == "drop").ToList();
        drops.Select(c => c.Command["drop"].AsString).Should().Equal("bucket.files", "bucket.chunks");
        drops.Should().OnlyContain(c => c.Command["writeConcern"] == new BsonDocument
        {
            { "w", 1 },
            { "j", true }
        });
        if (session is not null)
        {
            var sessionId = session.ServerSession.Id;
            drops.Should().OnlyContain(c => c.Command["lsid"].Equals(sessionId));
        }

        var collections = await (await helper.Database.ListCollectionNamesAsync()).ToListAsync();
        collections.Should().NotContain(["bucket.files", "bucket.chunks"]);
    }

    [Test]
    public async Task DropAsync_SessionInATransaction_ThrowsBeforeDroppingAnything()
    {
        var databaseName = TestDatabases.NewName("GridFSDropTxn");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        recorder.Clear();

        var act = session.Invoking(s => bucket.DropAsync(s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be dropped inside a transaction*");
        recorder.Commands.Should().BeEmpty();
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(1);
    }

    [Test]
    public async Task DropAsync_SucceededOrFailed_TheNextUploadChecksTheIndexesAgain([Values] Boolean dropFails)
    {
        var databaseName = TestDatabases.NewName("GridFSDropRecheck");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));

        var drop = () => bucket.DropAsync(cancellationToken: new CancellationToken(dropFails));
        if (dropFails)
            await drop.Should().ThrowAsync<OperationCanceledException>();
        else
            await drop.Invoke();

        recorder.Clear();
        await bucket.UploadFromBytesAsync("b.bin", GridFSUploads.Content(10));

        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public async Task DropAsync_OverlappingAnIndexCheck_TheNextUploadChecksTheIndexesAgain()
    {
        var databaseName = TestDatabases.NewName("GridFSDropOverlap");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var cache = serviceProvider.GetRequiredService<GridFSIndexCache>();
        var checkPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).IndexCheckHook = async _ =>
        {
            if (Interlocked.Increment(ref checks) > 1)
                return;

            checkPaused.SetResult();
            await resumeCheck.Task;
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var upload = bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10), cancellationToken: timeout.Token);
        try
        {
            var first = await Task.WhenAny(checkPaused.Task, upload).WaitAsync(timeout.Token);
            if (first == upload)
            {
                await upload;
                Assert.Fail("The upload completed without pausing its index check.");
            }

            await bucket.DropAsync(cancellationToken: timeout.Token);
        }
        finally
        {
            resumeCheck.TrySetResult();
            await upload.WaitAsync(TimeSpan.FromSeconds(15));
        }

        cache.TryGet(databaseName, "bucket").Should().BeNull();
        recorder.Clear();
        await bucket.UploadFromBytesAsync("b.bin", GridFSUploads.Content(10));
        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
        cache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public async Task ManagementOperation_UnacknowledgedWriteConcern_ThrowsBeforeTheFirstChange([Values] ManagementOperation operation)
    {
        var databaseName = TestDatabases.NewName("GridFSManagementUnack");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithWriteConcern(WriteConcern.Unacknowledged)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();

        var act = operation switch
        {
            ManagementOperation.Delete => () => bucket.DeleteAsync(id),
            ManagementOperation.Rename => () => bucket.RenameAsync(id, "new.bin"),
            ManagementOperation.DeleteOrphanedChunks => () => bucket.DeleteOrphanedChunksAsync(id),
            _ => new Func<Task>(() => bucket.DropAsync())
        };

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unacknowledged write concern*");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task DeleteAsync_InsideAnAbortedTransaction_LeavesTheFileReadable()
    {
        var databaseName = TestDatabases.NewName("GridFSDeleteAborted");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        await bucket.DeleteAsync(file.Id, session);
        await session.AbortTransactionAsync();

        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [TestCase(ManagementOperation.Delete)]
    [TestCase(ManagementOperation.Rename)]
    [TestCase(ManagementOperation.DeleteOrphanedChunks)]
    public async Task ManagementOperation_IdSerializationEndsTheTransaction_SendsNoCommands(ManagementOperation operation)
    {
        var databaseName = TestDatabases.NewName("GridFSManageIdAbort");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, ManagementCallbackId>("bucket");
        var originalId = new ManagementCallbackId
        {
            Value = "id"
        };
        await bucket.UploadFromBytesAsync(originalId, "original.bin", new Byte[] { 1 });
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        if (operation == ManagementOperation.DeleteOrphanedChunks)
            await files.DeleteOneAsync(FilterDefinition<BsonDocument>.Empty);

        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var id = new ManagementCallbackId
        {
            Value = originalId.Value,
            // The serializer invokes this getter within the operation, before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            OnSerialize = () => session.AbortTransaction()
        };
        recorder.Clear();

        var act = session.Invoking(s => operation switch
        {
            ManagementOperation.Delete => bucket.DeleteAsync(id, s),
            ManagementOperation.Rename => bucket.RenameAsync(id, "changed.bin", s),
            _ => bucket.DeleteOrphanedChunksAsync(id, s)
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
        session.IsInTransaction.Should().BeFalse();
        recorder.Commands.Should().BeEmpty();
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        if (operation != ManagementOperation.DeleteOrphanedChunks)
        {
            (await bucket.DownloadAsBytesAsync(originalId)).Should().Equal(1);
            var file = await files.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
            file["filename"].AsString.Should().Be("original.bin");
        }
    }

    private static Task<Int64> ChunkCountAsync(IMongoDatabase database, ObjectId id)
        => database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(new BsonDocument("files_id", id));

    private static Task InsertChunksAsync(IMongoDatabase database, ObjectId id, Int32 count)
        => database.GetCollection<BsonDocument>("bucket.chunks")
                   .InsertManyAsync(Enumerable.Range(0, count).Select(n => GridFSDownloadIntegrationTests.Chunk(id, n, [1, 2, 3, 4])));

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder);
}

public sealed class ManagementCallbackId
{
    private String _value = String.Empty;

    [BsonIgnore]
    public Action? OnSerialize { get; init; }

    public String Value
    {
        get
        {
            OnSerialize?.Invoke();
            return _value;
        }

        init => _value = value;
    }
}
