// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using NUnit.Framework;
using System.IO.Compression;

public enum ReplaceMethod
{
    Bytes,
    Stream
}

[Category("Integration")]
public class GridFSReplaceIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Replace_SessionNotInATransaction_ThrowsBeforeAnyCommand([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceNoTxn");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        using var session = await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        var source = new RecordingSourceStream(GridFSUploads.Content(10));

        var act = session.Invoking(s => Replace(bucket, method, s, ObjectId.GenerateNewId(), source, null));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a session in a transaction*");
        var nullSession = () => Replace(bucket, method, null!, ObjectId.GenerateNewId(), source, null);
        (await nullSession.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("session");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Replace_UnsupportedBsonId_ThrowsArgumentExceptionBeforeAnyCommand(
        [Values] ReplaceMethod method,
        [Values(BsonType.Array, BsonType.RegularExpression, BsonType.Undefined, BsonType.Document, BsonType.Timestamp)]
        BsonType type)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceInvalidId");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("values");
        using var session = await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        session.StartTransaction();
        var content = GridFSUploads.Content(10);
        var source = new RecordingSourceStream(content);
        BsonValue id = type switch
        {
            BsonType.Array => new BsonArray
            {
                "first",
                "second"
            },
            BsonType.RegularExpression => new BsonRegularExpression("name"),
            BsonType.Timestamp => new BsonTimestamp(0, 0),
            BsonType.Document => new BsonDocument("nested", new BsonArray
            {
                new BsonDocument("$invalid", 1)
            }),
            _ => BsonUndefined.Value
        };

        var act = session.Invoking(s => method == ReplaceMethod.Stream
                                       ? bucket.ReplaceFromStreamAsync(s, id, source)
                                       : bucket.ReplaceFromBytesAsync(s, id, content));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("id");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
        await session.AbortTransactionAsync();
    }

    [Test]
    public async Task Replace_DocumentIdWithValidDbRef_ReplacesTheOriginalFile()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceDbRef");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("values");
        var id = new BsonDocument("$ref", "items").Add("$id", 1).Add("$db", databaseName);
        await bucket.UploadFromBytesAsync(id, "original.bin", new Byte[] { 1 });

        var file = await helper.ExecuteInTransactionAsync((_, session, token) =>
                                                              bucket.ReplaceFromBytesAsync(session, id, new Byte[] { 2 }, cancellationToken: token));

        file.Id.Equals(id).Should().BeTrue();
        (await bucket.DownloadAsBytesAsync(id)).Should().Equal(2);
    }

    [Test]
    public async Task Replace_InvalidInput_ThrowsBeforeReadingTheSourceOrSendingAnyCommand([Values] ReplaceMethod method,
                                                                                           [Values("metadata", "chunkSize", "id")]
                                                                                           String invalid)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceInvalid");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        using var session = await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(10));
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        Func<Task> act = invalid switch
        {
            "metadata" => session.Invoking(s => Replace(provider.GetBucket<ScalarMetadata>("scalar"), method, s, ObjectId.GenerateNewId(), source,
                                                        new GridFSUploadOptions<ScalarMetadata>
                                                        {
                                                            Metadata = new ScalarMetadata()
                                                        })),
            "chunkSize" => session.Invoking(s => Replace(provider.GetBucket<TestMetadata>("bucket"), method, s, ObjectId.GenerateNewId(), source,
                                                         new GridFSUploadOptions<TestMetadata>
                                                         {
                                                             ChunkSizeBytes = 0
                                                         })),
            _ => session.Invoking(s => Replace(provider.GetBucket<TestMetadata, String>("strings"), method, s, null!, source, null))
        };

        var exception = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        exception.ParamName.Should().Be(invalid == "id" ? "id" : "options");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task ReplaceFromStreamAsync_NullNonSeekableOrNonReadableSource_ThrowsBeforeAnyCommand(
        [Values("null", "nonSeekable", "nonReadable")]
        String kind)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSource");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        using var session = await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        session.StartTransaction();
        var source = kind switch
        {
            "null" => null,
            "nonSeekable" => new RecordingSourceStream(GridFSUploads.Content(10), false),
            _ => (Stream)new GZipStream(Stream.Null, CompressionMode.Compress)
        };

        var act = session.Invoking(s => bucket.ReplaceFromStreamAsync(s, ObjectId.GenerateNewId(), source!));

        var exception = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        exception.ParamName.Should().Be("source");
        if (kind == "nonReadable")
            exception.Message.Should().Contain("must be readable");

        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Replace_UnknownId_ThrowsGridFSFileNotFoundException([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceUnknown");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        using var session = await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync();
        session.StartTransaction();
        var id = ObjectId.GenerateNewId();

        using var source = new RecordingSourceStream(GridFSUploads.Content(10));
        source.PositionSetterException = new IOException("The source position cannot be restored.");

        // The assertion awaits replacement before the source is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = session.Invoking(s => Replace(bucket, method, s, id, source, null));

        await act.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage($"*no file with the ID {id}*");
        source.BytesRead.Should().Be(0);
        await session.AbortTransactionAsync();
    }

    [Test]
    public async Task ReplaceFromBytesAsync_BsonNullFileId_PreservesChunksWithoutAnExactReference()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceNullId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var id = BsonNull.Value;
        await bucket.UploadFromBytesAsync(id, "null.bin", new Byte[] { 1 });
        var missing = GridFSUploads.ChunkWithoutExactReference(id, 1, missingFileId: true);
        var array = GridFSUploads.ChunkWithoutExactReference(id, 2, missingFileId: false);
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.InsertManyAsync([missing, array]);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        await bucket.ReplaceFromBytesAsync(session, id, new Byte[] { 42 });
        await session.CommitTransactionAsync();

        (await bucket.DownloadAsBytesAsync(id)).Should().Equal(42);
        var unrelated = await chunks.Find(new BsonDocument("_id", new BsonDocument("$in", new BsonArray
        {
            missing["_id"],
            array["_id"]
        }))).ToListAsync();
        unrelated.Select(chunk => chunk["_id"]).Should().BeEquivalentTo(new[]
        {
            missing["_id"],
            array["_id"]
        });
    }

    [Test]
    public async Task Replace_CommittedWithADifferentChunkCount_StoresTheNewContent([Values] ReplaceMethod method, [Values] Boolean withOptions)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceCommitted");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var original = await bucket.UploadFromBytesAsync("report.pdf", GridFSUploads.Content(3 * ChunkSize), new GridFSUploadOptions<TestMetadata>
        {
            Metadata = new TestMetadata
            {
                Customer = "first"
            }
        });
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        await files.UpdateOneAsync(new BsonDocument("_id", original.Id), new BsonDocument("$set", new BsonDocument
        {
            { "contentType", "application/pdf" },
            { "md5", "d41d8cd98f00b204e9800998ecf8427e" }
        }));
        var content = GridFSUploads.Content((5 * ChunkSize) + 3);
        var options = withOptions
            ? new GridFSUploadOptions<TestMetadata>
            {
                ChunkSizeBytes = 512,
                Metadata = new TestMetadata
                {
                    Customer = "second"
                }
            }
            : null;

        var replaced = await helper.ExecuteInTransactionAsync((_, session, _) => Replace(bucket, method, session, original.Id, new MemoryStream(content), options));

        using var newSession = await helper.Client.StartSessionAsync();
        (await bucket.DownloadAsBytesAsync(original.Id, session: newSession)).Should().Equal(content);
        var stored = await bucket.Files.Find(newSession, f => f.Id == original.Id).SingleAsync();
        stored.Should().BeEquivalentTo(replaced);
        stored.Filename.Should().Be("report.pdf");
        stored.Length.Should().Be(content.Length);
        var expectedChunkSize = withOptions ? 512 : ChunkSize;
        stored.ChunkSizeBytes.Should().Be(expectedChunkSize);
        stored.Metadata!.Customer.Should().Be(withOptions ? "second" : "first");
        stored.UploadDateUtc.Should().BeAfter(original.UploadDateUtc);
        var raw = await files.Find(new BsonDocument("_id", original.Id)).SingleAsync();
        raw["contentType"].Should().Be(new BsonString("application/pdf"));
        raw.Contains("md5").Should().BeFalse();
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        (await chunks.CountDocumentsAsync(new BsonDocument("files_id", original.Id))).Should().Be((content.Length + expectedChunkSize - 1) / expectedChunkSize);
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be((content.Length + expectedChunkSize - 1) / expectedChunkSize);
    }

    [Test]
    public async Task Replace_InAnAbortedTransaction_LeavesThePreviousContentReadable([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceAborted");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        await Replace(bucket, method, session, file.Id, new MemoryStream(GridFSUploads.Content(20 * ChunkSize)), null);
        await session.AbortTransactionAsync();

        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_RetriedTransaction_StoresTheBytesAfterTheStartingPosition()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceRetry");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(ChunkSize));
        var content = GridFSUploads.Content((3 * ChunkSize) + 10);
        await using var source = new MemoryStream(content);
        source.Position = 9;
        var positions = new List<Int64>();
        var pass = 0;

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            pass++;
            await bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: token);
            positions.Add(source.Position);
            if (pass < 3)
            {
                var exception = new MongoException("Simulated transient error.");
                exception.AddErrorLabel("TransientTransactionError");
                throw exception;
            }
        });

        positions.Should().Equal(9, 9, 9);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content[9..]);
    }

    [Test]
    public async Task Replace_FirstPerServiceProvider_RunsTheLazyIndexCheck()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceLazy");
        ObjectId id;
        await using (var first = CreateServices(databaseName))
            id = (await first.GetRequiredService<IGridFSBucket<TestMetadata>>().UploadFromBytesAsync("a.bin", GridFSUploads.Content(10))).Id;

        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();

        await helper.ExecuteInTransactionAsync((_, session, _) => bucket.ReplaceFromBytesAsync(session, id, GridFSUploads.Content(20)));
        var listIndexesAfterFirst = recorder.Commands.Count(c => c.Name == "listIndexes");
        await helper.ExecuteInTransactionAsync((_, session, _) => bucket.ReplaceFromBytesAsync(session, id, GridFSUploads.Content(30)));

        listIndexesAfterFirst.Should().Be(2);
        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceFailureWhileStaging_KeepsThePreviousContentAndTheTransactionUsable()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSourceError");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        var source = new RecordingSourceStream(GridFSUploads.Content(20 * ChunkSize))
        {
            EndOfContentException = new IOException("source failed")
        };

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: token);
            await replace.Should().ThrowAsync<IOException>().WithMessage("source failed");
        });

        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceFailureWhileStaging_PreservesAnArrayValuedReference()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceStagingReference");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        var malformedId = ObjectId.GenerateNewId();
        var stagedFilter = new BsonDocument("files_id", new BsonDocument("$ne", file.Id));
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        using var source = new RecordingSourceStream(GridFSUploads.Content(16 * ChunkSize));
        source.EndOfContentAction = () =>
        {
            // Replacement reads the source before the session is disposed.
            // ReSharper disable AccessToDisposedClosure
            var staged = chunks.Find(session, stagedFilter).Limit(1).First();
            var malformed = GridFSDownloadIntegrationTests.Chunk(new BsonArray
            {
                staged["files_id"]
            }, 99, [42]);
            malformed["_id"] = malformedId;
            chunks.InsertOne(session, malformed);
            // ReSharper restore AccessToDisposedClosure
            throw new IOException("source failed");
        };

        // The assertion awaits replacement before the source is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = session.Invoking(s => bucket.ReplaceFromStreamAsync(s, file.Id, source));

        await act.Should().ThrowAsync<IOException>().WithMessage("source failed");
        await session.CommitTransactionAsync();
        var remaining = await chunks.Find(stagedFilter).ToListAsync();
        remaining.Should().ContainSingle().Which["_id"].Should().Be(new BsonObjectId(malformedId));
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_CancelledWhenTheSourceEndsOnABatchBoundary_KeepsThePreviousContentAndTheTransactionUsable(
        [Values(0, 16)] Int32 chunkCount)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceLateCancel");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        using var cancellation = new CancellationTokenSource();
        var cancelled = cancellation.Token;
        var source = new RecordingSourceStream(GridFSUploads.Content(chunkCount * ChunkSize))
        {
            EndOfContentAction = cancellation.Cancel
        };

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: cancelled);
            await replace.Should().ThrowAsync<OperationCanceledException>();
        });

        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceThatAbortsTheTransaction_ThrowsAndKeepsThePreviousContent([Values(4, 16)] Int32 chunkCount)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSourceAborts");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(chunkCount * ChunkSize))
        {
            // The replace reads the source before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            EndOfContentAction = () => session.AbortTransaction()
        };

        var act = session.Invoking(s => bucket.ReplaceFromStreamAsync(s, file.Id, source));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*previous content was deleted*");
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourcePositionThatAbortsTheTransaction_ThrowsAndKeepsThePreviousContent()
    {
        var databaseName = TestDatabases.NewName("GridFSReplacePositionAborts");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(4 * ChunkSize))
        {
            // The replace reads the position before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            PositionGetterAction = () => session.AbortTransaction()
        };

        var act = session.Invoking(s => bucket.ReplaceFromStreamAsync(s, file.Id, source));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*previous content was deleted*");
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourcePositionCannotBeRestored_KeepsThePreviousContentAndTheTransactionUsable()
    {
        var databaseName = TestDatabases.NewName("GridFSReplacePositionError");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        var source = new RecordingSourceStream(GridFSUploads.Content((20 * ChunkSize) + 5))
        {
            PositionSetterException = new IOException("cannot seek")
        };

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: token);
            await replace.Should().ThrowAsync<IOException>().WithMessage("cannot seek");
        });

        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task Replace_FailedDriverCallWhileStaging_IsRethrownUnchangedWithoutCleanUp([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceStagingFault");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        var failure = new MongoException("Simulated driver failure.");
        failure.AddErrorLabel("SimulatedLabel");
        var inserts = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).ReplaceHook = (step, _) =>
            step == GridFSReplaceStep.StagingInsert && inserts++ == 1 ? Task.FromException(failure) : Task.CompletedTask;
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        recorder.Clear();

        var act = session.Invoking(s => Replace(bucket, method, s, file.Id, new MemoryStream(GridFSUploads.Content(40 * ChunkSize)), null));

        var thrown = (await act.Should().ThrowAsync<MongoException>()).Which;
        thrown.Should().BeSameAs(failure);
        thrown.HasErrorLabel("SimulatedLabel").Should().BeTrue();
        recorder.Commands.Should().NotContain(c => c.Name == "delete");
        recorder.For("insert", "bucket.chunks").Should().ContainSingle();
        await session.AbortTransactionAsync();
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceChangesTheCallerId_ReplacesOnlyTheMatchedFile([Values] Boolean changeBeforeRead)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceMutableId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var id = new BsonDocument("name", "target");
        var capturedId = new BsonDocument("name", "target");
        var otherId = new BsonDocument("name", "other");
        await bucket.UploadFromBytesAsync(id, "target.bin", new Byte[] { 1 });
        await bucket.UploadFromBytesAsync(otherId, "other.bin", new Byte[] { 2 });
        var replacement = new Byte[]
        {
            3,
            4
        };

        var replaced = await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await using var source = new RecordingSourceStream(replacement);
            if (changeBeforeRead)
                source.PositionGetterAction = () => id["name"] = "other";
            else
                source.AfterReadAction = _ => id["name"] = "other";
            return await bucket.ReplaceFromStreamAsync(session, id, source, cancellationToken: token);
        });

        replaced.Id.Equals(capturedId).Should().BeTrue();
        (await bucket.DownloadAsBytesAsync(capturedId)).Should().Equal(replacement);
        (await bucket.DownloadAsBytesAsync(otherId)).Should().Equal(2);
    }

    [Test]
    public async Task Replace_SerializerCallbackOnARepeatedIdSerialization_SerializesOnlyForLookup()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceIdSerializer");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, GridFSCallbackId>("bucket");
        var id = new GridFSCallbackId("target");
        await bucket.UploadFromBytesAsync(id, "target.bin", new Byte[] { 1 });
        var serializations = 0;
        var replacement = new Byte[]
        {
            2,
            3
        };

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            id.OnSerialize = () =>
            {
                if (++serializations > 1)
                    session.AbortTransaction();
            };
            try
            {
                return await bucket.ReplaceFromBytesAsync(session, id, replacement, cancellationToken: token);
            }
            finally
            {
                id.OnSerialize = null;
            }
        });

        serializations.Should().Be(1);
        (await bucket.DownloadAsBytesAsync(id)).Should().Equal(replacement);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_TransientRewindFailure_DoesNotRetryOrReplace()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceRewindNoRetry");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("target.bin", new Byte[] { 1 });
        var rewind = new MongoException("Simulated transient rewind failure.");
        rewind.AddErrorLabel("TransientTransactionError");
        var source = new RecordingSourceStream(GridFSUploads.Content((20 * ChunkSize) + 5));
        var attempts = 0;
        source.AfterReadAction = _ => source.PositionSetterException = attempts == 1 ? rewind : null;

        var act = () => helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            attempts++;
            return await bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: token);
        });

        var exception = (await act.Should().ThrowAsync<IOException>()).Which;
        exception.InnerException.Should().BeSameAs(rewind);
        attempts.Should().Be(1);
        source.Position.Should().Be(source.Length);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(1);
        var database = helper.Database;
        (await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_TransientStagingFailureAndFailedRewind_PreservesBothErrorsWithoutRetry()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceStageAndRewind");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("target.bin", new Byte[] { 1 });
        var failure = new MongoException("Simulated staging failure.");
        failure.AddErrorLabel("TransientTransactionError");
        var rewind = new IOException("cannot rewind");
        var inserts = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).ReplaceHook = (step, _) =>
            step == GridFSReplaceStep.StagingInsert && inserts++ == 1 ? Task.FromException(failure) : Task.CompletedTask;
        var attempts = 0;
        recorder.Clear();

        var act = () => helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            attempts++;
            await using var source = new RecordingSourceStream(GridFSUploads.Content(40 * ChunkSize));
            source.PositionSetterException = rewind;
            return await bucket.ReplaceFromStreamAsync(session, file.Id, source, cancellationToken: token);
        });

        var errors = (await act.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions;
        errors.Should().HaveCount(2);
        errors[0].Should().BeSameAs(failure);
        errors[1].Should().BeSameAs(rewind);
        attempts.Should().Be(1);
        recorder.For("delete", "bucket.chunks").Should().BeEmpty();
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(1);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceThatDeletesTheFile_ThrowsGridFSFileNotFoundExceptionAndKeepsThePreviousContent()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSourceDeletes");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(4 * ChunkSize))
        {
            // The replace reads the source before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            EndOfContentAction = () => files.DeleteOne(session, new BsonDocument("_id", file.Id))
        };

        var act = session.Invoking(s => bucket.ReplaceFromStreamAsync(s, file.Id, source));

        await act.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage("*was deleted during the replace*");
        session.IsInTransaction.Should().BeFalse();
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromBytesAsync_StagedChunkMissingOrMalformed_ThrowsAndKeepsThePreviousContent([Values] Boolean arrayReference)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceStagedDeleted");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).ReplaceHook = async (step, _) =>
        {
            if (step != GridFSReplaceStep.AfterOldChunksDeleted)
                return;

            // The replace runs the hook before the session is disposed.
            // ReSharper disable AccessToDisposedClosure
            if (arrayReference)
            {
                var chunkZero = new BsonDocument("n", 0);
                var staged = await chunks.Find(session, chunkZero).SingleAsync();
                var idFilter = new BsonDocument("_id", staged["_id"]);
                var update = Builders<BsonDocument>.Update.Set("files_id", new BsonArray
                {
                    staged["files_id"]
                });
                await chunks.UpdateOneAsync(session, idFilter, update);
            }
            else
            {
                await chunks.DeleteManyAsync(session, FilterDefinition<BsonDocument>.Empty);
            }
            // ReSharper restore AccessToDisposedClosure
        };

        var act = session.Invoking(s => bucket.ReplaceFromBytesAsync(s, file.Id, GridFSUploads.Content(4 * ChunkSize)));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*staged chunk*could not be found before it was moved*");
        session.IsInTransaction.Should().BeFalse();
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task Replace_FailureInTheDestructivePhaseThatTheCallerCatches_CommitsNothing([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceDestructive");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).ReplaceHook = (step, _) =>
            step == GridFSReplaceStep.AfterOldChunksDeleted ? Task.FromException(new InvalidOperationException("destructive failure")) : Task.CompletedTask;
        var stillInTransaction = true;

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => Replace(bucket, method, session, file.Id, new MemoryStream(GridFSUploads.Content(5 * ChunkSize)), null);
            await replace.Should().ThrowAsync<InvalidOperationException>().WithMessage("destructive failure");
            stillInTransaction = session.IsInTransaction;
        });

        stillInTransaction.Should().BeFalse();
        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task Replace_ClockFailureAfterStagingThatTheCallerCatches_CommitsNothing([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceClockFailure");
        var clock = new FailingTimeProvider();
        await using var serviceProvider = CreateServices(databaseName, configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        clock.Fails = true;
        var stillInTransaction = true;

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => Replace(bucket, method, session, file.Id, new MemoryStream(GridFSUploads.Content(5 * ChunkSize)), null);
            await replace.Should().ThrowAsync<InvalidOperationException>().WithMessage("clock failed");
            stillInTransaction = session.IsInTransaction;
        });

        stillInTransaction.Should().BeFalse();
        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(0);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task Replace_ClockThatStartsAnotherTransaction_ThrowsAndLeavesThatTransactionToTheCaller([Values] ReplaceMethod method,
                                                                                                          [Values] Boolean commitStaging)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceClockRestarts");
        var clock = new CallbackTimeProvider();
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder, services => services.AddSingleton<TimeProvider>(clock));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        await helper.Database.CreateCollectionAsync("others");
        var others = helper.Database.GetCollection<BsonDocument>("others");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        // After staging, the clock ends the transaction, starts another one and writes in it. The replace reads the clock
        // before the session is disposed.
        clock.Callback = () =>
        {
            clock.Callback = null;
            // ReSharper disable AccessToDisposedClosure
            if (commitStaging)
                session.CommitTransaction();
            else
                session.AbortTransaction();
            session.StartTransaction();
            others.InsertOne(session, new BsonDocument("_id", 1));
            // ReSharper restore AccessToDisposedClosure
        };

        var act = session.Invoking(s => Replace(bucket, method, s, file.Id, new MemoryStream(GridFSUploads.Content(5 * ChunkSize)), null));

        recorder.Clear();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*");
        session.IsInTransaction.Should().BeTrue();
        await session.CommitTransactionAsync();
        recorder.For("delete", "bucket.chunks").Should().BeEmpty();
        (await others.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty))
            .Should().Be(commitStaging ? 8 : 3);
    }

    [Test]
    public async Task Replace_InATransactionOnASecondaryPreferredBucket_ReplacesTheContent()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSecPref");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)
                                                                                                                  .WithReadPreference(ReadPreference.SecondaryPreferred)));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        var content = GridFSUploads.Content(5 * ChunkSize);

        // A transaction reads with its own read preference, which is the primary, and not with the bucket's.
        await helper.ExecuteInTransactionAsync((_, session, token) => bucket.ReplaceFromBytesAsync(session, file.Id, content, cancellationToken: token));

        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task Replace_ClockThatAbortsTheTransaction_ThrowsAndKeepsThePreviousContent([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceClockAborts");
        var clock = new CallbackTimeProvider();
        await using var serviceProvider = CreateServices(databaseName, configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(3 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        // The clock ends the transaction after staging and returns normally. The replace reads it before the session is
        // disposed.
        // ReSharper disable once AccessToDisposedClosure
        clock.Callback = () => session.AbortTransaction();

        var act = session.Invoking(s => Replace(bucket, method, s, file.Id, new MemoryStream(GridFSUploads.Content(5 * ChunkSize)), null));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*previous content was deleted*");
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(3);
    }

    [Test]
    public async Task ReplaceFromStreamAsync_SourceThatRenamesTheFile_ReturnsTheStoredFile()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceSourceRenames");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var source = new RecordingSourceStream(GridFSUploads.Content(4 * ChunkSize))
        {
            // The replace reads the source before the session is disposed.
            // ReSharper disable once AccessToDisposedClosure
            EndOfContentAction = () => files.UpdateOne(session, new BsonDocument("_id", file.Id), new BsonDocument("$set", new BsonDocument("filename", "b.bin")))
        };

        var replaced = await bucket.ReplaceFromStreamAsync(session, file.Id, source);
        await session.CommitTransactionAsync();

        replaced.Filename.Should().Be("b.bin");
        var stored = await bucket.Files.Find(f => f.Id == file.Id).SingleAsync();
        replaced.Should().BeEquivalentTo(stored);
    }

    [Test]
    public async Task Replace_StoredMetadataThatCannotBeReadAndTheCallerCatches_WritesNothingAndKeepsTheTransactionUsable([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceUnreadable");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        await SetUnreadableMetadataAsync(helper, file.Id);
        var files = helper.Database.GetCollection<BsonDocument>("bucket.files");
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        var filesBefore = await files.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        var chunksBefore = await chunks.Find(FilterDefinition<BsonDocument>.Empty).SortBy(c => c["n"]).ToListAsync();
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");

        await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            await documents.InsertOneAsync(session, new BsonDocument("_id", "other"), cancellationToken: token);
            var replace = () => Replace(bucket, method, session, file.Id, new MemoryStream(GridFSUploads.Content(5 * ChunkSize)), null);
            await replace.Should().ThrowAsync<FormatException>();
        });

        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await files.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).Should().Equal(filesBefore);
        (await chunks.Find(FilterDefinition<BsonDocument>.Empty).SortBy(c => c["n"]).ToListAsync()).Should().Equal(chunksBefore);
    }

    [Test]
    public async Task Replace_StoredFieldsThatItOverwritesCannotBeRead_StoresTheNewContent([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceRepair");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        await helper.Database.GetCollection<BsonDocument>("bucket.files").UpdateOneAsync(new BsonDocument("_id", file.Id), new BsonDocument("$set", new BsonDocument
        {
            { "length", "unreadable" },
            { "chunkSize", "unreadable" },
            { "uploadDate", "unreadable" }
        }));
        var content = GridFSUploads.Content((2 * ChunkSize) + 1);

        var replaced = await helper.ExecuteInTransactionAsync((_, session, _) => Replace(bucket, method, session, file.Id, new MemoryStream(content), null));

        replaced.Length.Should().Be(content.Length);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task Replace_ManyChunks_MovesEachChunkWithItsOwnUpdateCommand()
    {
        var databaseName = TestDatabases.NewName("GridFSReplacePerChunk");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        var content = GridFSUploads.Content(5);
        var options = new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = 1
        };
        recorder.Clear();

        await helper.ExecuteInTransactionAsync((_, session, token) => bucket.ReplaceFromBytesAsync(session, file.Id, content, options, token));

        // A sharded chunks collection allows only one shard key change per command when the chunk moves to another shard.
        recorder.For("update", "bucket.chunks").Should().HaveCount(5).And.OnlyContain(c => c.Command["updates"].AsBsonArray.Count == 1 &&
                                                                                           c.Command["updates"][0]["collation"]["locale"] == "simple");
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task Replace_NewMetadataForStoredMetadataThatCannotBeRead_StoresTheNewContentAndMetadata([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceUnreadableNew");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize));
        await SetUnreadableMetadataAsync(helper, file.Id);
        var content = GridFSUploads.Content(5 * ChunkSize);
        var options = new GridFSUploadOptions<TestMetadata>
        {
            Metadata = new TestMetadata
            {
                Revision = 2
            }
        };

        var replaced = await helper.ExecuteInTransactionAsync((_, session, _) => Replace(bucket, method, session, file.Id, new MemoryStream(content), options));

        replaced.Metadata!.Revision.Should().Be(2);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        (await bucket.Files.Find(f => f.Id == file.Id).SingleAsync()).Metadata!.Revision.Should().Be(2);
    }

    [Test]
    public async Task Replace_MetadataSerializationStartsAnotherTransaction_SendsNoCommandsAndLeavesItUsable([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceMetadataTxn");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<SingleSerializationMetadata>("bucket");
        await bucket.EnsureIndexesAsync();
        var oldContent = new Byte[] { 1 };
        var original = await bucket.UploadFromBytesAsync("metadata.bin", oldContent);
        await helper.Database.CreateCollectionAsync("other");
        var other = helper.Database.GetCollection<BsonDocument>("other");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var metadata = new SingleSerializationMetadata("replacement")
        {
            // The serializer runs within the replace call, before this session is disposed.
            // ReSharper disable AccessToDisposedClosure
            OnSerialize = () =>
            {
                session.AbortTransaction();
                session.StartTransaction();
            }
            // ReSharper restore AccessToDisposedClosure
        };
        var options = new GridFSUploadOptions<SingleSerializationMetadata>
        {
            Metadata = metadata
        };
        recorder.Clear();

        var act = session.Invoking(async s =>
        {
            await using var source = new MemoryStream(new Byte[] { 2 });
            await Replace(bucket, method, s, original.Id, source, options);
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*");
        recorder.Commands.Should().BeEmpty();
        session.IsInTransaction.Should().BeTrue();
        await other.InsertOneAsync(session, new BsonDocument("_id", 1));
        await session.CommitTransactionAsync();
        (await other.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        (await bucket.DownloadAsBytesAsync(original.Id)).Should().Equal(oldContent);
    }

    [Test]
    public async Task Replace_ResultDeserializationEndsTheTransaction_SendsNoDestructiveWrites([Values] ReplaceMethod method, [Values] Boolean commitStaging)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceResultTxn");
        var recorder = new CommandRecorder();
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder,
                                                                    configureServices: services => services.AddSingleton<ILogger<GridFSBucketProvider>>(logger));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<ReplaceMetadataReadCallback>("bucket");
        await bucket.EnsureIndexesAsync();
        var oldContent = new Byte[] { 1 };
        var original = await bucket.UploadFromBytesAsync("metadata.bin", oldContent);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var options = new GridFSUploadOptions<ReplaceMetadataReadCallback>
        {
            Metadata = new ReplaceMetadataReadCallback()
        };
        var deserializations = 0;
        ReplaceMetadataReadCallbackSerializer.Callback.Value = () =>
        {
            // The first deserialization validates the type before staging. The second builds the final result.
            if (++deserializations != 2)
                return;

            // Replacement invokes the callback before the session is disposed. The test clears it in finally.
            // ReSharper disable AccessToDisposedClosure
            if (commitStaging)
                session.CommitTransaction();
            else
                session.AbortTransaction();
            // ReSharper restore AccessToDisposedClosure
        };
        recorder.Clear();

        try
        {
            var act = session.Invoking(async s =>
            {
                await using var source = new MemoryStream(new Byte[] { 2 });
                await Replace(bucket, method, s, original.Id, source, options);
            });

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction ended or changed*");
        }
        finally
        {
            ReplaceMetadataReadCallbackSerializer.Callback.Value = null;
        }

        deserializations.Should().Be(2);
        session.IsInTransaction.Should().BeFalse();
        var stagedInsert = recorder.For("insert", "bucket.chunks").Should().ContainSingle().Subject;
        var stagingId = stagedInsert.Command["documents"][0]["files_id"].AsObjectId;
        recorder.Commands.Should().NotContain(command => command.Name == "delete" || command.Name == "update" || command.Name == "findAndModify");
        logger.Entries.Should().ContainSingle(entry => entry.Message.Contains("changed after writing staged chunks") &&
                                                       entry.Message.Contains(stagingId.ToString()));
        (await helper.Database.GetCollection<BsonDocument>("bucket.chunks")
                     .CountDocumentsAsync(new BsonDocument("files_id", stagingId))).Should().Be(commitStaging ? 1 : 0);
        (await bucket.DownloadAsBytesAsync(original.Id)).Should().Equal(oldContent);
    }

    [Test]
    public async Task Replace_MetadataThatWouldSerializeDifferentlyAgain_StoresTheValidatedDocument([Values] ReplaceMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceMetadataSnapshot");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<SingleSerializationMetadata>("bucket");
        await bucket.EnsureIndexesAsync();
        var original = await bucket.UploadFromBytesAsync("metadata.bin", new Byte[1]);
        var metadata = new SingleSerializationMetadata("replacement");
        var options = new GridFSUploadOptions<SingleSerializationMetadata>
        {
            Metadata = metadata
        };
        var file = await helper.ExecuteInTransactionAsync(async (_, session, _) =>
        {
            await using var source = new MemoryStream(new Byte[1]);
            return await Replace(bucket, method, session, original.Id, source, options);
        });

        metadata.SerializationCount.Should().Be(1);
        file.Metadata!.Value.Should().Be("replacement");
        var stored = await helper.Database.GetCollection<BsonDocument>("bucket.files").Find(new BsonDocument("_id", original.Id)).SingleAsync();
        stored["metadata"].Should().Be(new BsonDocument("value", "replacement"));
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReplaceCommitsWhileReadingTheFinalChunk_DetectsTheChangeBeforeFinishing()
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceBufferedChunk");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("buffered.bin", new Byte[]
        {
            1,
            2,
            3
        });
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        (await stream.ReadAsync(new Byte[1])).Should().Be(1);

        await helper.ExecuteInTransactionAsync((_, session, token) =>
                                                   bucket.ReplaceFromBytesAsync(session, file.Id, new Byte[]
                                                   {
                                                       4,
                                                       5,
                                                       6
                                                   }, cancellationToken: token));

        await stream.Invoking(s => s.ReadAsync(new Byte[2].AsMemory()).AsTask()).Should().ThrowAsync<GridFSFileChangedException>();
    }

    [Test]
    public async Task Download_OverlappingACommittedReplace_ThrowsGridFSFileChangedException([Values] DownloadMethod method, [Values] Boolean sameLength)
    {
        var databaseName = TestDatabases.NewName("GridFSReplaceOverlap");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero));
        await using var serviceProvider = CreateServices(databaseName, configureServices: services => services.AddSingleton<TimeProvider>(timeProvider));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var length = 40 * ChunkSize;
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(length));
        var replacement = new Byte[sameLength ? length : length + (7 * ChunkSize)];
        var replaces = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).BetweenDownloadBatchesHook = async _ =>
        {
            if (replaces++ == 0)
                await helper.ExecuteInTransactionAsync((_, session, token) => bucket.ReplaceFromBytesAsync(session, file.Id, replacement, cancellationToken: token));
        };

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, file.Id);

        await act.Should().ThrowAsync<GridFSFileChangedException>();
        replaces.Should().BeGreaterThan(0);
        (await bucket.Files.Find(f => f.Id == file.Id).SingleAsync()).UploadDateUtc.Should().Be(file.UploadDateUtc.AddMilliseconds(1));
    }

    private static Task<GridFSFile<TMetadata, ObjectId>> Replace<TMetadata>(IGridFSBucket<TMetadata, ObjectId> bucket,
                                                                            ReplaceMethod method,
                                                                            IClientSessionHandle session,
                                                                            ObjectId id,
                                                                            Stream source,
                                                                            GridFSUploadOptions<TMetadata>? options)
        where TMetadata : class
        => method == ReplaceMethod.Stream
            ? bucket.ReplaceFromStreamAsync(session, id, source, options)
            : ReplaceFromBytesAsync(bucket, session, id, source, options);

    private static Task<GridFSFile<TMetadata, String>> Replace<TMetadata>(IGridFSBucket<TMetadata, String> bucket,
                                                                          ReplaceMethod method,
                                                                          IClientSessionHandle session,
                                                                          String id,
                                                                          Stream source,
                                                                          GridFSUploadOptions<TMetadata>? options)
        where TMetadata : class
        => method == ReplaceMethod.Stream
            ? bucket.ReplaceFromStreamAsync(session, id, source, options)
            : bucket.ReplaceFromBytesAsync(session, id, new Byte[10], options);

    private static Task<GridFSFile<TMetadata, ObjectId>> ReplaceFromBytesAsync<TMetadata>(IGridFSBucket<TMetadata, ObjectId> bucket,
                                                                                          IClientSessionHandle session,
                                                                                          ObjectId id,
                                                                                          Stream source,
                                                                                          GridFSUploadOptions<TMetadata>? options)
        where TMetadata : class
        => bucket.ReplaceFromBytesAsync(session, id, source is MemoryStream memory ? memory.ToArray() : new Byte[10], options);

    private static Task SetUnreadableMetadataAsync(IMongoHelper helper, ObjectId id)
        => helper.Database.GetCollection<BsonDocument>("bucket.files")
                 .UpdateOneAsync(new BsonDocument("_id", id), new BsonDocument("$set", new BsonDocument("metadata.Revision", "not a number")));

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null, Action<IServiceCollection>? configureServices = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder, configureServices);

    /// <summary>
    /// A clock that throws once <see cref="Fails"/> is set, to fail a replace right after staging.
    /// </summary>
    private sealed class FailingTimeProvider : TimeProvider
    {
        public Boolean Fails { get; set; }

        public override DateTimeOffset GetUtcNow() => Fails ? throw new InvalidOperationException("clock failed") : base.GetUtcNow();
    }
}

[BsonSerializer(typeof(GridFSCallbackIdSerializer))]
public sealed class GridFSCallbackId
{
    public GridFSCallbackId(String value) => Value = value;

    public Action? OnSerialize { get; set; }

    public String Value { get; }
}

public sealed class GridFSCallbackIdSerializer : SerializerBase<GridFSCallbackId>
{
    public override GridFSCallbackId Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        => new(context.Reader.ReadString());

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, GridFSCallbackId value)
    {
        value.OnSerialize?.Invoke();
        context.Writer.WriteString(value.Value);
    }
}

[BsonSerializer(typeof(ReplaceMetadataReadCallbackSerializer))]
public sealed class ReplaceMetadataReadCallback;

public sealed class ReplaceMetadataReadCallbackSerializer : SerializerBase<ReplaceMetadataReadCallback>
{
    public static AsyncLocal<Action?> Callback { get; } = new();

    public override ReplaceMetadataReadCallback Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        _ = BsonDocumentSerializer.Instance.Deserialize(context);
        Callback.Value?.Invoke();
        return new ReplaceMetadataReadCallback();
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, ReplaceMetadataReadCallback value)
        => BsonDocumentSerializer.Instance.Serialize(context, new BsonDocument());
}
