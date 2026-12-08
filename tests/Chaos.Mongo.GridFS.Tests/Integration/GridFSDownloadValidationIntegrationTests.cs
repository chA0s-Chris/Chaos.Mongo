// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

public enum Corruption
{
    MissingLength,
    FractionalLength,
    NegativeLength,
    StringLength,
    FractionalDecimal128Length,
    Decimal128LengthAboveInt64,
    MissingChunkSize,
    NaNDecimal128ChunkSize,
    Decimal128ChunkSizeAboveInt64,
    FractionalChunkSize,
    ZeroChunkSize,
    ChunkSizeAboveInt32,
    TooManyChunks,
    StringData,
    MissingChunk,
    ExtraChunk,
    DuplicateChunk,
    StringChunkNumber,
    ShortChunk,
    LongLastChunk
}

public enum ChangedField
{
    UploadDate,
    Length,
    ChunkSize
}

[Category("Integration")]
public class GridFSDownloadValidationIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Download_CorruptFile_ThrowsGridFSCorruptFileException([Values] DownloadMethod method, [Values] Corruption corruption)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadCorrupt");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(10);
        var files = GridFSDownloadIntegrationTests.FilesDocument(id, 10, 4);
        var chunks = new List<BsonDocument>
        {
            GridFSDownloadIntegrationTests.Chunk(id, 0, content[..4]),
            GridFSDownloadIntegrationTests.Chunk(id, 1, content[4..8]),
            GridFSDownloadIntegrationTests.Chunk(id, 2, content[8..])
        };
        Corrupt(files, chunks, corruption, id);
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(files);
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync(chunks);

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, id);

        await act.Should().ThrowAsync<GridFSCorruptFileException>().WithMessage($"The GridFS file {id} in bucket 'bucket' is corrupt: {ExpectedReason(corruption)}.");
    }

    [Test]
    public async Task OpenDownloadStreamAsync_Stream_IsReadOnlySeekableAndExposesTheFile()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadStreamMembers");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(3 * ChunkSize), new GridFSUploadOptions<TestMetadata>
        {
            Metadata = new TestMetadata
            {
                Customer = "c"
            }
        });

        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);

        stream.File.Should().BeEquivalentTo(file);
        stream.CanRead.Should().BeTrue();
        stream.CanSeek.Should().BeTrue();
        stream.CanWrite.Should().BeFalse();
        stream.Length.Should().Be(3 * ChunkSize);
        stream.Invoking(s => s.Read(new Byte[1], 0, 1)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Read(new Byte[1].AsSpan())).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.ReadByte()).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Write([1], 0, 1)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.SetLength(1)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Seek(-1, SeekOrigin.Begin)).Should().Throw<IOException>();
        stream.Invoking(s => s.Position = -1).Should().Throw<ArgumentOutOfRangeException>();
        stream.Invoking(s => s.Flush()).Should().NotThrow();
        await stream.Invoking(s => s.FlushAsync()).Should().NotThrowAsync();
        stream.Seek(10, SeekOrigin.Begin).Should().Be(10);
        stream.Position.Should().Be(10);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadWithACancelledTokenFromTheCachedChunk_ThrowsAndKeepsThePosition()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadStreamCancelled");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(2 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        await AssertReadAsync(stream, content, 10);

        var act = stream.Invoking(s => s.ReadAsync(new Byte[10], new CancellationToken(true)).AsTask());

        await act.Should().ThrowAsync<OperationCanceledException>();
        stream.Position.Should().Be(10);
        await AssertReadAsync(stream, content, 10);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadsAfterSeeks_ReturnTheCorrectBytes()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadStreamSeek");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content((40 * ChunkSize) + 17);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);

        await AssertReadAsync(stream, content, 1500);
        stream.Seek((30 * ChunkSize) + 3, SeekOrigin.Begin);
        await AssertReadAsync(stream, content, 2000);
        stream.Seek(-2500, SeekOrigin.Current);
        await AssertReadAsync(stream, content, 700);
        stream.Seek(-10, SeekOrigin.End);
        await AssertReadAsync(stream, content, 100);
        stream.Position = 5;
        (await GridFSDownloads.ReadToEndAsync(stream)).Should().Equal(content[5..]);
        stream.Seek(10, SeekOrigin.End);
        (await stream.ReadAsync(new Byte[10])).Should().Be(0);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_SeekPastAMissingChunk_ReadsLaterChunksAndThrowsThroughTheMissingOne()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadStreamMissing");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content((5 * ChunkSize) + 9);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        await serviceProvider.GetRequiredService<IMongoHelper>().Database.GetCollection<BsonDocument>("bucket.chunks")
                             .DeleteOneAsync(new BsonDocument
                             {
                                 { "files_id", file.Id },
                                 { "n", 2 }
                             });
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);

        stream.Seek(3 * ChunkSize, SeekOrigin.Begin);
        (await GridFSDownloads.ReadToEndAsync(stream)).Should().Equal(content[(3 * ChunkSize)..]);
        stream.Seek(ChunkSize, SeekOrigin.Begin);
        var act = stream.Invoking(GridFSDownloads.ReadToEndAsync);

        await act.Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*chunk 2 is missing*");
    }

    [Test]
    public async Task Download_FileChangedBetweenChunkBatches_ThrowsGridFSFileChangedException([Values] DownloadMethod method, [Values] ChangedField field)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadChanged");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(40 * ChunkSize));
        var update = field switch
        {
            ChangedField.UploadDate => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.UploadDateUtc, file.UploadDateUtc.AddSeconds(1)),
            ChangedField.Length => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.Length, file.Length + 1),
            _ => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.ChunkSizeBytes, ChunkSize + 1)
        };
        var changes = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).BetweenDownloadBatchesHook = async token =>
        {
            if (changes++ == 0)
                await bucket.Files.UpdateOneAsync(f => f.Id == file.Id, update, cancellationToken: token);
        };

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, file.Id);

        await act.Should().ThrowAsync<GridFSFileChangedException>().WithMessage($"*{file.Id}*was changed or deleted while it was read*");
        changes.Should().BeGreaterThan(0);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadAgainAfterAnExtraChunk_ThrowsAgain()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryExtra");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content((2 * ChunkSize) + 5));
        await serviceProvider.GetRequiredService<IMongoHelper>().Database.GetCollection<BsonDocument>("bucket.chunks")
                             .InsertOneAsync(GridFSDownloadIntegrationTests.Chunk(file.Id, 3, [1]));
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);

        await stream.Invoking(GridFSDownloads.ReadToEndAsync).Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*extra chunk 3*");
        var readAgain = stream.Invoking(s => s.ReadAsync(new Byte[ChunkSize]).AsTask());

        await readAgain.Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*extra chunk 3*");
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadAgainAtADuplicateChunk_ThrowsAgainUntilASeek([Values(0, 1)] Int32 duplicate)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryDuplicate");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(10);
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 10, 4));
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync([
            GridFSDownloadIntegrationTests.Chunk(id, 0, content[..4]),
            GridFSDownloadIntegrationTests.Chunk(id, 1, content[4..8]),
            GridFSDownloadIntegrationTests.Chunk(id, 2, content[8..]),
            GridFSDownloadIntegrationTests.Chunk(id, duplicate, content[(4 * duplicate)..(4 * (duplicate + 1))])
        ]);
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        for (var chunk = 0; chunk <= duplicate; chunk++)
            (await stream.ReadAsync(new Byte[4])).Should().Be(4);

        var expectedMessage = $"*chunk {duplicate} is out of order where chunk {duplicate + 1} was expected*";
        await stream.Invoking(s => s.ReadAsync(new Byte[4]).AsTask()).Should().ThrowAsync<GridFSCorruptFileException>().WithMessage(expectedMessage);
        await stream.Invoking(s => s.ReadAsync(new Byte[4]).AsTask()).Should().ThrowAsync<GridFSCorruptFileException>().WithMessage(expectedMessage);

        stream.Seek(0, SeekOrigin.Begin);
        var buffer = new Byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);
        buffer.Should().Equal(content[..4]);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadAfterAFailedBatchFetch_ReopensTheCursorAtTheNextChunk()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryFetch");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(40 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var fetches = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).BetweenDownloadBatchesHook = _ =>
            fetches++ == 0 ? Task.FromException(new TimeoutException("fetch failed")) : Task.CompletedTask;
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        var received = new List<Byte>();

        await stream.Invoking(s => ReadIntoAsync(s, received)).Should().ThrowAsync<TimeoutException>().WithMessage("fetch failed");
        recorder.Clear();
        await ReadIntoAsync(stream, received);
        received.Should().Equal(content);
        recorder.For("find", "bucket.chunks").Should().ContainSingle()
                .Which.Command["filter"]["n"].Should().Be(new BsonDocument("$not", new BsonDocument("$lt", 15L)));
    }

    [Test]
    public async Task OpenDownloadStreamAsync_DuplicateChunkWhereAFailedBatchFetchResumes_ThrowsGridFSCorruptFileException()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryDuplicate");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(40 * ChunkSize);
        var chunks = Enumerable.Range(0, 40)
                               .Select(n => GridFSDownloadIntegrationTests.Chunk(id, n, content[(n * ChunkSize)..((n + 1) * ChunkSize)]))
                               .ToList();

        // The first batch holds 16 chunks and ends with one copy of chunk 15; the other copy starts the next batch.
        chunks.Add(GridFSDownloadIntegrationTests.Chunk(id, 15, content[(15 * ChunkSize)..(16 * ChunkSize)]));
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, content.Length, ChunkSize));
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync(chunks);
        var fetches = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).BetweenDownloadBatchesHook = _ =>
            fetches++ == 0 ? Task.FromException(new TimeoutException("fetch failed")) : Task.CompletedTask;
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        var received = new List<Byte>();

        await stream.Invoking(s => ReadIntoAsync(s, received)).Should().ThrowAsync<TimeoutException>().WithMessage("fetch failed");
        var readAgain = stream.Invoking(s => ReadIntoAsync(s, received));

        await readAgain.Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*chunk 15 is out of order where chunk 16 was expected*");
    }

    [Test]
    public async Task DownloadAsBytesAsync_BsonNullFileId_IgnoresChunksWithoutAnExactReference([Values] Boolean missingFileId)
    {
        var databaseName = TestDatabases.NewName("GridFSReadNullId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var id = BsonNull.Value;
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 1, 1));
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.InsertOneAsync(GridFSUploads.ChunkWithoutExactReference(id, 0, missingFileId));

        await bucket.Invoking(b => b.DownloadAsBytesAsync(id)).Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*chunk 0 is missing*");

        await chunks.InsertOneAsync(GridFSDownloadIntegrationTests.Chunk(id, 0, [42]));
        (await bucket.DownloadAsBytesAsync(id)).Should().Equal(42);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_SeekPastADuplicateOfAPartlyReadChunk_ReadsTheRequestedChunk()
    {
        var databaseName = TestDatabases.NewName("GridFSSeekPastDuplicate");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 6, 2));
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync([
            GridFSDownloadIntegrationTests.Chunk(id, 0, [1, 2]),
            GridFSDownloadIntegrationTests.Chunk(id, 0, [1, 2]),
            GridFSDownloadIntegrationTests.Chunk(id, 1, [3, 4]),
            GridFSDownloadIntegrationTests.Chunk(id, 2, [5, 6])
        ]);
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        (await stream.ReadAsync(new Byte[1])).Should().Be(1);
        recorder.Clear();

        stream.Seek(2, SeekOrigin.Begin).Should().Be(2);

        recorder.Commands.Should().BeEmpty();
        var buffer = new Byte[2];
        (await stream.ReadAsync(buffer)).Should().Be(2);
        buffer.Should().Equal(3, 4);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadAgainAfterTheCorruptionCheckWasCancelled_ThrowsTheCorruption()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryCancelled");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(10);
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(GridFSDownloadIntegrationTests.FilesDocument(id, 10, 4));
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync([
            GridFSDownloadIntegrationTests.Chunk(id, 0, content[..4]),
            GridFSDownloadIntegrationTests.Chunk(id, 0, content[..4]),
            GridFSDownloadIntegrationTests.Chunk(id, 1, content[4..8]),
            GridFSDownloadIntegrationTests.Chunk(id, 2, content[8..])
        ]);
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        (await stream.ReadAsync(new Byte[4])).Should().Be(4);
        recorder.Clear();
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        recorder.CommandStarted += command =>
        {
            if (command.Name == "find" && command.Command["find"] == "bucket.files")
                // The command is awaited before the cancellation source is disposed.
                // ReSharper disable once AccessToDisposedClosure
                cancellation.Cancel();
        };

        await stream.Invoking(s => s.ReadAsync(new Byte[4], token).AsTask()).Should().ThrowAsync<OperationCanceledException>();
        recorder.For("find", "bucket.files").Should().ContainSingle();
        var readAgain = stream.Invoking(s => s.ReadAsync(new Byte[4]).AsTask());

        await readAgain.Should().ThrowAsync<GridFSCorruptFileException>().WithMessage("*chunk 0 is out of order where chunk 1 was expected*");
        recorder.For("find", "bucket.files").Should().HaveCount(2);
        recorder.For("find", "bucket.chunks").Should().BeEmpty();
    }

    [Test]
    public async Task OpenDownloadStreamAsync_FileChangedWhileConsumingTheFinalChunk_ChecksVersionAtTheEnd([Values] Boolean snapshot)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadBufferedChange");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = new Byte[]
        {
            1,
            2,
            3
        };
        var file = await bucket.UploadFromBytesAsync("buffered.bin", content);
        using var session = snapshot
            ? await helper.Client.StartSessionAsync(new ClientSessionOptions
            {
                Snapshot = true
            })
            : null;
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id, session);
        recorder.For("find", "bucket.files").Should().ContainSingle().Subject.Command.Contains("projection").Should().BeFalse();
        recorder.Clear();
        var firstByte = new Byte[1];
        (await stream.ReadAsync(firstByte)).Should().Be(1);
        firstByte.Should().Equal(1);

        await helper.ExecuteInTransactionAsync(async (_, writerSession, token) =>
        {
            var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
            await chunks.UpdateOneAsync(writerSession,
                                        new BsonDocument("files_id", file.Id),
                                        new BsonDocument("$set", new BsonDocument("data", new BsonBinaryData([4, 5, 6]))),
                                        cancellationToken: token);
            await bucket.Files.UpdateOneAsync(writerSession,
                                              f => f.Id == file.Id,
                                              Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.UploadDateUtc, file.UploadDateUtc.AddSeconds(1)),
                                              cancellationToken: token);
        });

        var remaining = new Byte[2];
        if (snapshot)
        {
            (await stream.ReadAsync(remaining)).Should().Be(2);
            remaining.Should().Equal(content[1..]);
        }
        else
        {
            await stream.Invoking(s => s.ReadAsync(remaining.AsMemory()).AsTask()).Should().ThrowAsync<GridFSFileChangedException>();
            stream.Position.Should().Be(1);
        }

        var projection = recorder.For("find", "bucket.files").Should().ContainSingle().Subject.Command["projection"].AsBsonDocument;
        projection.Should().BeEquivalentTo(new BsonDocument
        {
            { "_id", 0 },
            { "uploadDate", 1 },
            { "length", 1 },
            { "chunkSize", 1 }
        });
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ReadAgainAfterTheFileChanged_ThrowsAgain()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRetryChanged");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(ChunkSize + 5));
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        await bucket.Files.UpdateOneAsync(f => f.Id == file.Id,
                                          Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.UploadDateUtc, file.UploadDateUtc.AddSeconds(1)));

        await stream.Invoking(GridFSDownloads.ReadToEndAsync).Should().ThrowAsync<GridFSFileChangedException>();
        var readAgain = stream.Invoking(s => s.ReadAsync(new Byte[ChunkSize]).AsTask());

        await readAgain.Should().ThrowAsync<GridFSFileChangedException>();
    }

    [Test]
    public async Task Download_InASnapshotSession_ReturnsTheOriginalBytesWhileTheFileChanges([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadSnapshot");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(40 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        var changes = 0;
        ((GridFSBucket<TestMetadata, ObjectId>)bucket).BetweenDownloadBatchesHook = async token =>
        {
            if (changes++ > 0)
                return;

            await bucket.Files.UpdateOneAsync(f => f.Id == file.Id, Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.UploadDateUtc, DateTime.UtcNow),
                                              cancellationToken: token);
            await helper.Database.GetCollection<BsonDocument>("bucket.chunks")
                        .UpdateManyAsync(new BsonDocument("files_id", file.Id),
                                         new BsonDocument("$set", new BsonDocument("data", new BsonBinaryData(new Byte[ChunkSize]))),
                                         cancellationToken: token);
        };
        using var session = await helper.Client.StartSessionAsync(new ClientSessionOptions
        {
            Snapshot = true
        });

        (await GridFSDownloads.DownloadAsync(bucket, method, file.Id, session)).Should().Equal(content);
        changes.Should().BeGreaterThan(0);
        (await bucket.DownloadAsBytesAsync(file.Id)).Should().OnlyContain(b => b == 0);
    }

    private static async Task AssertReadAsync(Stream stream, Byte[] content, Int32 count)
    {
        var start = (Int32)stream.Position;
        var buffer = new Byte[count];
        var total = 0;
        Int32 read;
        while (total < count && (read = await stream.ReadAsync(buffer.AsMemory(total))) > 0)
            total += read;

        buffer[..total].Should().Equal(content.Skip(start).Take(count));
        stream.Position.Should().Be(start + total);
    }

    private static async Task ReadIntoAsync(Stream stream, List<Byte> received)
    {
        var buffer = new Byte[ChunkSize];
        Int32 read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
            received.AddRange(buffer[..read]);
    }

    private static String ExpectedReason(Corruption corruption)
        => corruption switch
        {
            Corruption.MissingLength => "it has no length",
            Corruption.FractionalLength => "its length 10.5 is not an integral number",
            Corruption.NegativeLength => "its length -1 is negative",
            Corruption.StringLength => "its length 10 is not an integral number",
            Corruption.FractionalDecimal128Length => "its length 10.5 is not an integral number",
            Corruption.Decimal128LengthAboveInt64 => "its length 9223372036854775808 is not an integral number",
            Corruption.NaNDecimal128ChunkSize => "its chunkSize NaN is not an integral number",
            Corruption.Decimal128ChunkSizeAboveInt64 => "its chunkSize 1E+19 is not an integral number",
            Corruption.MissingChunkSize => "it has no chunkSize",
            Corruption.FractionalChunkSize => "its chunkSize 4.5 is not an integral number",
            Corruption.ZeroChunkSize => $"its chunk size 0 is not between 1 and {Int32.MaxValue}",
            Corruption.ChunkSizeAboveInt32 => $"its chunk size {Int32.MaxValue + 1L} is not between 1 and {Int32.MaxValue}",
            Corruption.TooManyChunks => $"its length {Int32.MaxValue + 2L} needs more than {Int32.MaxValue} chunks of 1 bytes",
            Corruption.StringData => "the data of chunk 1 is not binary",
            Corruption.MissingChunk => "chunk 1 is missing",
            Corruption.ExtraChunk => "it has an extra chunk 3 after its last chunk 2",
            Corruption.DuplicateChunk => "chunk 1 is out of order where chunk 2 was expected",
            Corruption.StringChunkNumber => "a chunk has the invalid number 2 where chunk 2 was expected",
            Corruption.ShortChunk => "chunk 1 has 3 bytes instead of 4",
            Corruption.LongLastChunk => "chunk 2 has 4 bytes instead of 2",
            _ => throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null)
        };

    private static void Corrupt(BsonDocument files, List<BsonDocument> chunks, Corruption corruption, ObjectId id)
    {
        switch (corruption)
        {
            case Corruption.MissingLength:
                files.Remove("length");
                break;
            case Corruption.FractionalLength:
                files["length"] = 10.5;
                break;
            case Corruption.NegativeLength:
                files["length"] = -1L;
                break;
            case Corruption.StringLength:
                files["length"] = "10";
                break;
            case Corruption.FractionalDecimal128Length:
                files["length"] = new BsonDecimal128(Decimal128.Parse("10.5"));
                break;
            case Corruption.Decimal128LengthAboveInt64:
                files["length"] = new BsonDecimal128(Decimal128.Parse("9223372036854775808"));
                break;
            case Corruption.NaNDecimal128ChunkSize:
                files["chunkSize"] = new BsonDecimal128(Decimal128.QNaN);
                break;
            case Corruption.Decimal128ChunkSizeAboveInt64:
                files["chunkSize"] = new BsonDecimal128(Decimal128.Parse("1E+19"));
                break;
            case Corruption.MissingChunkSize:
                files.Remove("chunkSize");
                break;
            case Corruption.FractionalChunkSize:
                files["chunkSize"] = 4.5;
                break;
            case Corruption.ZeroChunkSize:
                files["chunkSize"] = 0;
                break;
            case Corruption.ChunkSizeAboveInt32:
                files["chunkSize"] = Int32.MaxValue + 1L;
                break;
            case Corruption.TooManyChunks:
                files["length"] = Int32.MaxValue + 2L;
                files["chunkSize"] = 1;
                break;
            case Corruption.StringData:
                chunks[1]["data"] = "abcd";
                break;
            case Corruption.MissingChunk:
                chunks.RemoveAt(1);
                break;
            case Corruption.ExtraChunk:
                chunks.Add(GridFSDownloadIntegrationTests.Chunk(id, 3, [1]));
                break;
            case Corruption.DuplicateChunk:
                chunks.Add(GridFSDownloadIntegrationTests.Chunk(id, 1, [1, 2, 3, 4]));
                break;
            case Corruption.StringChunkNumber:
                // A full read sorts a string after every number, so the last chunk reaches the number check.
                chunks[2]["n"] = "2";
                break;
            case Corruption.ShortChunk:
                chunks[1]["data"] = new BsonBinaryData([1, 2, 3]);
                break;
            default:
                chunks[2]["data"] = new BsonBinaryData([1, 2, 3, 4]);
                break;
        }
    }

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder);
}
