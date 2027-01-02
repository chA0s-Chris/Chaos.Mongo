// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using DriverGridFSBucket = MongoDB.Driver.GridFS.GridFSBucket;
using DriverGridFSBucketOptions = MongoDB.Driver.GridFS.GridFSBucketOptions;
using DriverGridFSUploadOptions = MongoDB.Driver.GridFS.GridFSUploadOptions;

public enum LegacyFormat
{
    NoFilename,
    Int32LengthAndChunkSize,
    DoubleLengthAndChunkSize,
    Decimal128LengthAndChunkSize,
    NonInt32ChunkNumbers
}

[Category("Integration")]
public class GridFSDownloadIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Download_FileWrittenByThisPackage_ReturnsTheExactContent([Values] DownloadMethod method,
                                                                               [Values(0, 3 * ChunkSize, (3 * ChunkSize) + 100)]
                                                                               Int32 length,
                                                                               [Values] Boolean byName)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadOwn");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(length);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);

        var downloaded = byName
            ? await GridFSDownloads.DownloadByNameAsync(bucket, method, "a.bin")
            : await GridFSDownloads.DownloadAsync(bucket, method, file.Id);

        downloaded.Should().Equal(content);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_MutatingTheExposedBinaryId_ReadsTheOriginalFile()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadBinaryId");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero));
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    configureServices: services => services.AddSingleton<TimeProvider>(clock));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonBinaryData>("bucket");
        var firstId = new BsonBinaryData(new Byte[] { 1 });
        var secondId = new BsonBinaryData(new Byte[] { 2 });
        var first = await bucket.UploadFromBytesAsync(firstId, "first.bin", new Byte[] { 5 });
        var second = await bucket.UploadFromBytesAsync(secondId, "second.bin", new Byte[] { 6 });
        second.UploadDateUtc.Should().Be(first.UploadDateUtc);
        second.Length.Should().Be(first.Length);
        second.ChunkSizeBytes.Should().Be(first.ChunkSizeBytes);

        await using var stream = await bucket.OpenDownloadStreamAsync(firstId);
        stream.File.Id.Bytes[0] = 2;

        await using var content = new MemoryStream();
        await stream.CopyToAsync(content);
        content.ToArray().Should().Equal(5);
    }

    [Test]
    public async Task Download_FileWrittenByTheDriver_ReturnsTheExactContent([Values] DownloadMethod method,
                                                                             [Values(3 * ChunkSize, (3 * ChunkSize) + 100)]
                                                                             Int32 length)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadDriver");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(length);
        var driverBucket = new DriverGridFSBucket(serviceProvider.GetRequiredService<IMongoHelper>().Database, new DriverGridFSBucketOptions
        {
            BucketName = "bucket"
        });
        var id = await driverBucket.UploadFromBytesAsync("driver.bin", content, new DriverGridFSUploadOptions
        {
            ChunkSizeBytes = ChunkSize,
            Metadata = new BsonDocument("Customer", "driver")
        });

        (await GridFSDownloads.DownloadAsync(bucket, method, id)).Should().Equal(content);
        (await GridFSDownloads.DownloadByNameAsync(bucket, method, "driver.bin")).Should().Equal(content);
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        stream.File.Metadata!.Customer.Should().Be("driver");
        stream.File.ChunkSizeBytes.Should().Be(ChunkSize);
    }

    [Test]
    public async Task Download_FileWrittenByMongofilesPut_ReturnsTheExactContent([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadMongofiles");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(2 * 255 * 1024);
        var container = await MongoDbTestContainer.StartContainerAsync();
        var localPath = $"/tmp/{databaseName}.bin";
        await container.CopyAsync(content, localPath);

        var result = await container.ExecAsync([
            "sh", "-c",
            $"mongofiles --quiet --username mongo --password mongo --authenticationDatabase admin --db {databaseName} --prefix bucket " +
            $"put tool.bin --local {localPath} && rm {localPath}"
        ]);

        result.ExitCode.Should().Be(0, result.Stderr);
        var id = (await bucket.Files.Find(f => f.Filename == "tool.bin").SingleAsync()).Id;
        (await GridFSDownloads.DownloadAsync(bucket, method, id)).Should().Equal(content);
        (await GridFSDownloads.DownloadByNameAsync(bucket, method, "tool.bin")).Should().Equal(content);
    }

    [Test]
    public async Task DownloadToStreamAsync_DestinationChangesTheCallerId_ReadsTheOriginalFile()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadMutatedId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var id = new BsonDocument("name", "original");
        var otherId = new BsonDocument("name", "other");
        await bucket.UploadFromBytesAsync(id, "original.bin", new Byte[] { 1 });
        await bucket.UploadFromBytesAsync(otherId, "other.bin", new Byte[] { 2 });
        await using var destination = new GridFSDestinationWithCanWriteCallback(() => id["name"] = "other");

        await bucket.DownloadToStreamAsync(id, destination);

        id["name"].AsString.Should().Be("other");
        destination.ToArray().Should().Equal(1);
    }

    [Test]
    public async Task DownloadToStreamAsync_FileChangedDuringLastDestinationWrite_ThrowsGridFSFileChangedException()
    {
        var databaseName = TestDatabases.NewName("GridFSCopyEndChanged");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = new Byte[]
        {
            1,
            2
        };
        var file = await bucket.UploadFromBytesAsync("copy.bin", content);
        await using var destination = new GridFSChangingDestination(() => bucket.Files.UpdateOneAsync(
                                                                        f => f.Id == file.Id,
                                                                        Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(
                                                                            f => f.UploadDateUtc, file.UploadDateUtc.AddSeconds(1))));

        await destination.Invoking(s => bucket.DownloadToStreamAsync(file.Id, s)).Should().ThrowAsync<GridFSFileChangedException>();
        destination.ToArray().Should().Equal(content);
    }

    [Test]
    public async Task DownloadToStreamAsync_LargeFile_WritesToTheDestinationBeforeFetchingTheLastBatch()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadInterleaving");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(64 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        await using var destination = new MemoryStream();
        var writtenAtGetMores = new List<Int64>();
        recorder.CommandStarted += command =>
        {
            if (command.Name == "getMore" && command.Command["collection"] == "bucket.chunks")
                // The download raises the event before the destination is disposed.
                // ReSharper disable once AccessToDisposedClosure
                writtenAtGetMores.Add(destination.Length);
        };

        await bucket.DownloadToStreamAsync(file.Id, destination);

        destination.ToArray().Should().Equal(content);
        // The three getMores fetch the batches after the first; a last one confirms that no extra chunk follows.
        writtenAtGetMores.Take(3).Should().Equal(16L * ChunkSize, 32L * ChunkSize, 48L * ChunkSize);
    }

    [Test]
    public async Task DownloadToStream_NonWritableDestination_ThrowsArgumentExceptionBeforeAnyCommand([Values] Boolean byName)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadNonWritable");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", ReadOnlyMemory<Byte>.Empty);
        await using var destination = new MemoryStream([], false);
        recorder.Clear();

        var act = destination.Invoking(d => byName ? bucket.DownloadToStreamByNameAsync("a.bin", d) : bucket.DownloadToStreamAsync(file.Id, d));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("destination");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Download_ZeroLengthFile_ReturnsEmptyContentWithoutQueryingTheChunks([Values] DownloadMethod method,
                                                                                          [Values] Boolean withAnEmptyChunk)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadZero");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(FilesDocument(id, 0, ChunkSize));
        if (withAnEmptyChunk)
            await database.GetCollection<BsonDocument>("bucket.chunks").InsertOneAsync(Chunk(id, 0, []));

        recorder.Clear();

        (await GridFSDownloads.DownloadAsync(bucket, method, id)).Should().BeEmpty();
        recorder.Commands.Should().NotContain(c => c.Command.Contains(c.Name) && c.Command[c.Name] == "bucket.chunks");
    }

    [Test]
    public async Task DownloadAsBytesAsync_InATransactionOnASecondaryPreferredBucket_ReturnsTheUploadedContent()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadSecPref");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)
                                                                                                                  .WithReadPreference(ReadPreference.SecondaryPreferred)));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content((3 * ChunkSize) + 10);

        // A transaction reads with its own read preference, which is the primary, and not with the bucket's.
        var downloaded = await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            var file = await bucket.UploadFromBytesAsync("a.bin", content, session: session, cancellationToken: token);
            return await bucket.DownloadAsBytesAsync(file.Id, session: session, cancellationToken: token);
        });

        downloaded.Should().Equal(content);
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ZeroLengthFileChangedBeforeTheRead_ThrowsGridFSFileChangedExceptionOnEveryRead([Values] ChangedField field)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadZeroChanged");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", Array.Empty<Byte>());
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        var update = field switch
        {
            ChangedField.UploadDate => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.UploadDateUtc, file.UploadDateUtc.AddSeconds(1)),
            ChangedField.Length => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.Length, 1L),
            _ => Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.ChunkSizeBytes, ChunkSize + 1)
        };
        await bucket.Files.UpdateOneAsync(f => f.Id == file.Id, update);

        var act = stream.Invoking(GridFSDownloads.ReadToEndAsync);

        await act.Should().ThrowAsync<GridFSFileChangedException>().WithMessage($"*{file.Id}*was changed or deleted while it was read*");

        // Restoring the file does not end the failure: every later read throws it again until a seek.
        await bucket.Files.ReplaceOneAsync(f => f.Id == file.Id, file);
        await act.Should().ThrowAsync<GridFSFileChangedException>().WithMessage($"*{file.Id}*was changed or deleted while it was read*");
    }

    [Test]
    public async Task OpenDownloadStreamAsync_ZeroLengthFileReadAgain_ChecksTheFileOnce()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadZeroOnce");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", Array.Empty<Byte>());
        await using var stream = await bucket.OpenDownloadStreamAsync(file.Id);
        recorder.Clear();

        (await stream.ReadAsync(new Byte[10])).Should().Be(0);
        (await stream.ReadAsync(new Byte[10])).Should().Be(0);

        recorder.For("find", "bucket.files").Should().ContainSingle();
        recorder.Commands.Should().NotContain(c => c.Command.Contains(c.Name) && c.Command[c.Name] == "bucket.chunks");
    }

    [Test]
    public async Task Download_LegacyFilesDocument_ReturnsTheExactContent([Values] DownloadMethod method, [Values] LegacyFormat format)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadLegacy");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content(10);
        var files = FilesDocument(id, 10, 4);
        switch (format)
        {
            case LegacyFormat.NoFilename:
                files.Remove("filename");
                break;
            case LegacyFormat.Int32LengthAndChunkSize:
                files["length"] = new BsonInt32(10);
                break;
            case LegacyFormat.DoubleLengthAndChunkSize:
                files["length"] = new BsonDouble(10);
                files["chunkSize"] = new BsonDouble(4);
                break;
            case LegacyFormat.Decimal128LengthAndChunkSize:
                // Other notations of the same integers, one with a positive and one with a negative exponent.
                files["length"] = new BsonDecimal128(Decimal128.Parse("1E+1"));
                files["chunkSize"] = new BsonDecimal128(Decimal128.Parse("4.00"));
                break;
        }

        // Chunk numbers of other integral types, as other GridFS implementations may write them.
        BsonValue[] chunkNumbers = format == LegacyFormat.NonInt32ChunkNumbers
            ? [new BsonInt64(0), new BsonDouble(1), new BsonDecimal128(Decimal128.Parse("2.0"))]
            : [0, 1, 2];
        await database.GetCollection<BsonDocument>("bucket.files").InsertOneAsync(files);
        await database.GetCollection<BsonDocument>("bucket.chunks").InsertManyAsync([
            Chunk(id, chunkNumbers[0], content[..4]), Chunk(id, chunkNumbers[1], content[4..8]), Chunk(id, chunkNumbers[2], content[8..])
        ]);

        (await GridFSDownloads.DownloadAsync(bucket, method, id)).Should().Equal(content);
        await using var stream = await bucket.OpenDownloadStreamAsync(id);
        stream.File.Length.Should().Be(10);
        stream.File.ChunkSizeBytes.Should().Be(4);
        stream.File.Filename.Should().Be(format == LegacyFormat.NoFilename ? null : "legacy.bin");
    }

    [Test]
    public async Task DownloadByName_Revisions_FollowTheSpecificationsNumbering([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRevisions");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var serviceProvider = CreateServices(databaseName, configureServices: services => services.AddSingleton<TimeProvider>(timeProvider));
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var firstId = ObjectId.GenerateNewId();
        var secondId = ObjectId.GenerateNewId();
        await bucket.UploadFromBytesAsync(firstId, "report.pdf", new Byte[] { 0 });
        // The second revision has the same upload date, so the ID decides.
        await bucket.UploadFromBytesAsync(secondId, "report.pdf", new Byte[] { 1 });
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        // The third revision has the smallest ID but the newest upload date.
        await bucket.UploadFromBytesAsync(ObjectId.Empty, "report.pdf", new Byte[] { 2 });
        await bucket.UploadFromBytesAsync(ObjectId.GenerateNewId(), "other.pdf", new Byte[] { 9 });

        foreach (var (revision, expected) in new[]
                 {
                     (0, 0),
                     (1, 1),
                     (2, 2),
                     (-1, 2),
                     (-2, 1),
                     (-3, 0)
                 })
            (await GridFSDownloads.DownloadByNameAsync(bucket, method, "report.pdf", revision)).Should().Equal([(Byte)expected], $"revision {revision}");

        foreach (var revision in new[]
                 {
                     3,
                     -4
                 })
        {
            var missingRevision = () => GridFSDownloads.DownloadByNameAsync(bucket, method, "report.pdf", revision);
            await missingRevision.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage($"*no revision {revision} of the file named 'report.pdf'*");
        }

        var unknown = () => GridFSDownloads.DownloadByNameAsync(bucket, method, "unknown.pdf");
        await unknown.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage("*no file named 'unknown.pdf'*");
    }

    [Test]
    public async Task Download_MissingFile_ThrowsGridFSFileNotFoundException([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadMissing");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, id);

        await act.Should().ThrowAsync<GridFSFileNotFoundException>().WithMessage($"*no file with the ID {id}*");
    }

    [Test]
    public async Task Download_UndefinedId_ThrowsArgumentExceptionBeforeAnyCommand([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadUndefined");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("values");

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, BsonUndefined.Value);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("id");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Download_RegularExpressionIdMatchingAStringId_ThrowsGridFSFileNotFoundException([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadRegex");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("values");
        var content = GridFSUploads.Content(10);
        await bucket.UploadFromBytesAsync(new BsonString("abc"), "a.bin", content);

        var act = () => GridFSDownloads.DownloadAsync(bucket, method, new BsonRegularExpression("^a"));

        await act.Should().ThrowAsync<GridFSFileNotFoundException>();
        (await GridFSDownloads.DownloadAsync(bucket, method, new BsonString("abc"))).Should().Equal(content);
    }

    [Test]
    public async Task DownloadAsBytesAsync_FileLongerThanTheMaximumLength_ThrowsBeforeReadingChunks([Values] Boolean byName)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadMaximum");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var file = await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(100));
        recorder.Clear();

        var act = () => byName ? bucket.DownloadAsBytesByNameAsync("a.bin", maximumLength: 99) : bucket.DownloadAsBytesAsync(file.Id, 99);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*100 bytes, more than the 99 bytes*");
        recorder.For("find", "bucket.chunks").Should().BeEmpty();
        (await bucket.DownloadAsBytesAsync(file.Id, 100)).Should().HaveCount(100);
    }

    [Test]
    public async Task DownloadAsBytesAsync_FileLongerThanArrayMaxLength_ThrowsBeforeReadingChunks()
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadArrayMax");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await serviceProvider.GetRequiredService<IMongoHelper>().Database.GetCollection<BsonDocument>("bucket.files")
                             .InsertOneAsync(FilesDocument(id, Array.MaxLength + 1L, 255 * 1024));

        var act = () => bucket.DownloadAsBytesAsync(id, Int64.MaxValue);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*more than the {Array.MaxLength} bytes*");
        recorder.For("find", "bucket.chunks").Should().BeEmpty();
    }

    [Test]
    public async Task DownloadAsBytesAsync_NonPositiveMaximumLength_ThrowsBeforeAnyCommand([Values(0L, -1L)] Int64 maximumLength, [Values] Boolean byName)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadMaxInvalid");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();

        var act = () => byName
            ? bucket.DownloadAsBytesByNameAsync("a.bin", maximumLength: maximumLength)
            : bucket.DownloadAsBytesAsync(ObjectId.GenerateNewId(), maximumLength);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("maximumLength");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Download_WithSession_UsesItForEveryRead([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadSession");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(40 * ChunkSize);
        var file = await bucket.UploadFromBytesAsync("a.bin", content);
        using var session = await helper.Client.StartSessionAsync();
        var sessionId = session.ServerSession.Id;
        recorder.Clear();

        (await GridFSDownloads.DownloadAsync(bucket, method, file.Id, session)).Should().Equal(content);

        var reads = recorder.Commands.Where(c => c.Name is "find" or "getMore").ToList();
        reads.Should().HaveCountGreaterThan(3);
        reads.Should().OnlyContain(c => c.Command["lsid"].Equals(sessionId));
    }

    [Test]
    public async Task Download_InsideATransaction_SeesTheTransactionsUncommittedUpload([Values] DownloadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSDownloadTxn");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        var content = GridFSUploads.Content((2 * ChunkSize) + 5);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();

        var file = await bucket.UploadFromBytesAsync("a.bin", content, session: session);

        (await GridFSDownloads.DownloadAsync(bucket, method, file.Id, session)).Should().Equal(content);
        var outside = () => GridFSDownloads.DownloadAsync(bucket, method, file.Id);
        await outside.Should().ThrowAsync<GridFSFileNotFoundException>();
        await session.AbortTransactionAsync();
    }

    internal static BsonDocument Chunk(BsonValue filesId, BsonValue n, Byte[] data)
        => new()
        {
            { "_id", ObjectId.GenerateNewId() },
            { "files_id", filesId },
            { "n", n },
            { "data", new BsonBinaryData(data) }
        };

    internal static BsonDocument FilesDocument(BsonValue id, Int64 length, Int32 chunkSize)
        => new()
        {
            { "_id", id },
            { "length", length },
            { "chunkSize", chunkSize },
            { "uploadDate", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            { "filename", "legacy.bin" }
        };

    private ServiceProvider CreateServices(String databaseName, CommandRecorder? recorder = null, Action<IServiceCollection>? configureServices = null)
        => GridFSTestServices.Create(_connectionString, databaseName,
                                     gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)), recorder, configureServices);
}

internal sealed class GridFSDestinationWithCanWriteCallback : MemoryStream
{
    private readonly Action _onCanWrite;

    public GridFSDestinationWithCanWriteCallback(Action onCanWrite) => _onCanWrite = onCanWrite;

    public override Boolean CanWrite
    {
        get
        {
            _onCanWrite.Invoke();
            return base.CanWrite;
        }
    }
}

internal sealed class GridFSChangingDestination : MemoryStream
{
    private readonly Func<Task> _afterWrite;

    public GridFSChangingDestination(Func<Task> afterWrite) => _afterWrite = afterWrite;

    public override async ValueTask WriteAsync(ReadOnlyMemory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        await base.WriteAsync(buffer, cancellationToken);
        await _afterWrite.Invoke();
    }
}
