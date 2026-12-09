// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using NUnit.Framework;
using System.IO.Compression;
using System.Text.Json;
using DriverGridFSBucket = MongoDB.Driver.GridFS.GridFSBucket;
using DriverGridFSBucketOptions = MongoDB.Driver.GridFS.GridFSBucketOptions;
using DriverGridFSFileInfo = MongoDB.Driver.GridFS.GridFSFileInfo;

public enum UnsupportedUploadId
{
    Array,
    RegularExpression,
    Undefined,
    ZeroTimestamp,
    NestedDollarField,
    NonStringDbRefCollection,
    MissingDbRefId,
    NonStringDbRefDatabase,
    NestedJavaScriptScope
}

[Category("Integration")]
public class GridFSUploadIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task OpenUploadStreamAsync_GZipStreamWithJsonSerializer_StoresTheCompressedDocument()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadWrapper");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var report = new Report("weekly", Enumerable.Range(0, 5000).ToArray());

        // The pattern from the GridFS guide: the wrapper is disposed before the upload is completed.
        await using var upload = await bucket.OpenUploadStreamAsync("report.json.gz");
        await using (var gzip = new GZipStream(upload, CompressionLevel.Optimal, leaveOpen: true))
        {
            await JsonSerializer.SerializeAsync(gzip, report);
        }

        var file = await upload.CompleteAsync();

        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var stored = await new DriverGridFSBucket(database, new DriverGridFSBucketOptions
        {
            BucketName = "bucket"
        }).DownloadAsBytesAsync(file.Id);
        await using var decompressed = new GZipStream(new MemoryStream(stored), CompressionMode.Decompress);
        var read = await JsonSerializer.DeserializeAsync<Report>(decompressed);
        file.Length.Should().BeGreaterThan(ChunkSize);
        read.Should().BeEquivalentTo(report);
    }

    [Test]
    public async Task Upload_AnyLength_DriverDownloadsTheFileByteIdentically([Values] UploadMethod method,
                                                                             [Values(0, 3 * ChunkSize, (3 * ChunkSize) + 100)]
                                                                             Int32 length)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadRoundTrip");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1234567));
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)),
                                                                    configureServices: services => services.AddSingleton<TimeProvider>(timeProvider));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(length);
        var options = new GridFSUploadOptions<TestMetadata>
        {
            Metadata = new TestMetadata
            {
                Customer = "c",
                Revision = 3
            }
        };

        var file = await GridFSUploads.UploadAsync(bucket, method, "report.pdf", content, options);

        var expectedDate = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1230000);
        file.Length.Should().Be(length);
        file.ChunkSizeBytes.Should().Be(ChunkSize);
        file.Filename.Should().Be("report.pdf");
        file.UploadDateUtc.Should().Be(expectedDate);
        file.Metadata.Should().BeEquivalentTo(options.Metadata);

        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var driverBucket = new DriverGridFSBucket(database, new DriverGridFSBucketOptions
        {
            BucketName = "bucket"
        });
        (await driverBucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
        var info = await (await driverBucket.FindAsync(Builders<DriverGridFSFileInfo>.Filter.Eq("_id", file.Id))).SingleAsync();
        info.Length.Should().Be(length);
        info.ChunkSizeBytes.Should().Be(ChunkSize);
        info.Filename.Should().Be("report.pdf");
        info.UploadDateTime.Should().Be(expectedDate);
        ((Object)info.Metadata).Should().Be(new BsonDocument
        {
            { "Customer", "c" },
            { "Revision", 3 }
        });
        var chunkCount = await database.GetCollection<BsonDocument>("bucket.chunks").CountDocumentsAsync(new BsonDocument("files_id", file.Id));
        chunkCount.Should().Be((length + ChunkSize - 1) / ChunkSize);
    }

    [Test]
    public async Task UploadFromBytesAsync_MetadataChangesDuringSerialization_ReturnsStoredValues()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadStoredMetadata");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<UploadMetadata>("bucket");
        var observedAt = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
        var options = new GridFSUploadOptions<UploadMetadata>
        {
            Metadata = new UploadMetadata
            {
                ObservedAt = observedAt.AddTicks(7)
            }
        };

        var result = await bucket.UploadFromBytesAsync("metadata.bin", new Byte[1], options);
        var stored = await bucket.Files.Find(file => file.Id == result.Id).SingleAsync();

        result.Metadata.Should().BeEquivalentTo(stored.Metadata);
        stored.Metadata.Should().BeEquivalentTo(new UploadMetadata
        {
            ObservedAt = observedAt
        });
    }

    [Test]
    public async Task OpenUploadStreamAsync_MetadataChangesAfterOpening_StoresTheValidatedDocument()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadMetadataSnapshot");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<SingleSerializationMetadata>("bucket");
        var metadata = new SingleSerializationMetadata("original");
        await using var stream = await bucket.OpenUploadStreamAsync("metadata.bin", new GridFSUploadOptions<SingleSerializationMetadata>
        {
            Metadata = metadata
        });

        metadata.Value = "changed";
        await stream.WriteAsync(new Byte[1]);
        var file = await stream.CompleteAsync();

        metadata.SerializationCount.Should().Be(1);
        file.Metadata!.Value.Should().Be("original");
        var stored = await database.GetCollection<BsonDocument>("bucket.files").Find(new BsonDocument("_id", file.Id)).SingleAsync();
        stored["metadata"].Should().Be(new BsonDocument("value", "original"));
    }

    [Test]
    public async Task UploadFromBytesAsync_StoredFile_MongofilesGetReturnsItByteIdentically()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadMongofiles");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content((2 * ChunkSize) + 10);
        var file = await bucket.UploadFromBytesAsync("tool.bin", content);

        var container = await MongoDbTestContainer.StartContainerAsync();
        var localPath = $"/tmp/{file.Id}";
        var mongofiles = $"mongofiles --quiet --username mongo --password mongo --authenticationDatabase admin --db {databaseName} --prefix bucket";
        var byName = await container.ExecAsync(["sh", "-c", $"{mongofiles} get tool.bin --local {localPath} && base64 -w0 {localPath} && rm {localPath}"]);
        var byId = await container.ExecAsync([
            "sh", "-c", $"{mongofiles} get_id '{{\"$oid\":\"{file.Id}\"}}' --local {localPath} && base64 -w0 {localPath} && rm {localPath}"
        ]);

        byName.ExitCode.Should().Be(0, byName.Stderr);
        Convert.FromBase64String(byName.Stdout.Trim()).Should().Equal(content);
        byId.ExitCode.Should().Be(0, byId.Stderr);
        Convert.FromBase64String(byId.Stdout.Trim()).Should().Equal(content);
    }

    [Test]
    public async Task Upload_UnregisteredBucket_UsesTheSpecificationsDefaultChunkSize([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadDefaultChunk");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("unregistered");

        var file = await GridFSUploads.UploadAsync(bucket, method, "a.bin", GridFSUploads.Content(300 * 1024));

        file.ChunkSizeBytes.Should().Be(255 * 1024);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var stored = await database.GetCollection<BsonDocument>("unregistered.files").Find(new BsonDocument("_id", file.Id)).SingleAsync();
        stored["chunkSize"].Should().Be(new BsonInt32(255 * 1024));
        (await database.GetCollection<BsonDocument>("unregistered.chunks").CountDocumentsAsync(new BsonDocument("files_id", file.Id))).Should().Be(2);
    }

    [Test]
    public async Task UploadFromStreamAsync_LargeSource_InsertsEachBatchBeforeReadingMoreThanOneChunkBeyondIt()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadInterleaving");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(64 * ChunkSize);
        var source = new RecordingSourceStream(content);
        var bytesReadAtInserts = new List<Int64>();
        recorder.CommandStarted += command =>
        {
            if (command is { Name: "insert" } && command.Command["insert"] == "bucket.chunks")
                bytesReadAtInserts.Add(source.BytesRead);
        };

        var file = await bucket.UploadFromStreamAsync("a.bin", source);

        file.Length.Should().Be(content.Length);
        bytesReadAtInserts.Should().HaveCount(4);
        for (var i = 0; i < bytesReadAtInserts.Count; i++)
            bytesReadAtInserts[i].Should().BeLessThanOrEqualTo(((i + 1) * 16 * ChunkSize) + ChunkSize);

        recorder.For("insert", "bucket.chunks").Should().OnlyContain(c => c.Command["documents"].AsBsonArray.Count == 16);
    }

    [Test]
    public async Task UploadFromStreamAsync_LargeChunks_InsertsAtMost16MiBOfChunkDataPerBatch()
    {
        const Int32 chunkSize = 6 * 1024 * 1024;
        var databaseName = TestDatabases.NewName("GridFSUploadBatchBytes");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(chunkSize)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content((3 * chunkSize) + 1024);

        await using (var source = new MemoryStream(content))
            await bucket.UploadFromStreamAsync("a.bin", source);

        var batchSizes = recorder.For("insert", "bucket.chunks")
                                 .Select(c => c.Command["documents"].AsBsonArray.Sum(d => (Int64)d["data"].AsBsonBinaryData.Bytes.Length))
                                 .ToList();
        batchSizes.Should().Equal(2L * chunkSize, chunkSize + 1024L);
    }

    [Test]
    public async Task Upload_GeneratedId_ReturnsTheStoredFile([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadReturn");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var options = new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = 512,
            Metadata = new TestMetadata
            {
                Customer = "x"
            }
        };

        var file = await GridFSUploads.UploadAsync(bucket, method, "a.bin", GridFSUploads.Content(1500), options);

        file.Id.Should().NotBe(ObjectId.Empty);
        file.ChunkSizeBytes.Should().Be(512);
        var stored = await bucket.Files.Find(f => f.Id == file.Id).SingleAsync();
        stored.Should().BeEquivalentTo(file);
    }

    [Test]
    public async Task OpenUploadStreamAsync_Id_EqualsTheStoredFilesId()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadStreamId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");

        await using var stream = await bucket.OpenUploadStreamAsync("a.bin");
        await stream.WriteAsync(GridFSUploads.Content(10));
        var file = await stream.CompleteAsync();

        file.Id.Should().Be(stream.Id);
        (await bucket.Files.CountDocumentsAsync(f => f.Id == stream.Id)).Should().Be(1);
    }

    [Test]
    public async Task Upload_EmptyObjectId_IsStoredExactly([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadEmptyObjectId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)));
        IGridFSBucket<TestMetadata, ObjectId> bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();

        var file = await GridFSUploads.UploadAsync(bucket, method, ObjectId.Empty, "a.bin", GridFSUploads.Content(2 * ChunkSize));

        file.Id.Should().Be(ObjectId.Empty);
        await AssertStoredIdAsync(serviceProvider, new BsonObjectId(ObjectId.Empty), 2);
    }

    [Test]
    public async Task Upload_EmptyGuid_IsStoredExactly([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadEmptyGuid");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata, Guid>("bucket", b => b.WithChunkSize(ChunkSize)));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata, Guid>>();

        var file = await GridFSUploads.UploadAsync(bucket, method, Guid.Empty, "a.bin", GridFSUploads.Content(2 * ChunkSize));

        file.Id.Should().Be(Guid.Empty);
        await AssertStoredIdAsync(serviceProvider, new BsonBinaryData(Guid.Empty, GuidRepresentation.Standard), 2);
    }

    [Test]
    public async Task Upload_ChunkNumberBeyondInt32MaxValue_ThrowsBeforeWritingThatChunk()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadChunkOverflow");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        await using var stream = (GridFSBucketUploadStream<TestMetadata, ObjectId>)await bucket.OpenUploadStreamAsync("a.bin", new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = 1
        });
        stream.NextChunkNumber = Int32.MaxValue - 15L;

        var act = stream.Invoking(s => s.WriteAsync(GridFSUploads.Content(17)).AsTask());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*would exceed {Int32.MaxValue}*");
        var insertedChunkNumbers = recorder.For("insert", "bucket.chunks")
                                           .SelectMany(c => c.Command["documents"].AsBsonArray.Select(d => d["n"].AsInt32))
                                           .ToList();
        insertedChunkNumbers.Should().HaveCount(16).And.OnlyContain(n => n >= Int32.MaxValue - 15);
        insertedChunkNumbers.Max().Should().Be(Int32.MaxValue);
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(0);
    }

    [Test]
    public async Task UploadFromStreamAsync_NonReadableSource_ThrowsArgumentExceptionBeforeAnyCommand()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadNonReadable");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, gridFS => gridFS.WithBucket<TestMetadata>("bucket"), recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await using var source = new GZipStream(Stream.Null, CompressionMode.Compress);

        var act = source.Invoking(s => bucket.UploadFromStreamAsync("a.bin", s));

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("source");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Upload_NullIdOrFilename_ThrowsArgumentNullExceptionBeforeAnyCommand([Values] UploadMethod method,
                                                                                          [Values("id", "filename")] String parameter)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadNullArgument");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata, String>("bucket"), recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata, String>>();
        var source = new RecordingSourceStream(GridFSUploads.Content(10));
        var id = parameter == "id" ? null : "file";
        var filename = parameter == "filename" ? null : "a.bin";

        var act = () => Upload(bucket, method, id!, filename!, source, null);

        (await act.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be(parameter);
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task UploadFromStreamAsync_NullSource_ThrowsArgumentNullExceptionBeforeAnyCommand()
    {
        var databaseName = TestDatabases.NewName("GridFSUploadNullSource");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");

        var act = () => bucket.UploadFromStreamAsync("a.bin", null!);

        (await act.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("source");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Upload_MetadataSerializerChangesTheCallerId_StoresTheOriginalId([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadMetadataChangesId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<SingleSerializationMetadata, BsonDocument>("bucket");
        await bucket.EnsureIndexesAsync();
        var id = new BsonDocument("name", "original");
        var originalId = new BsonDocument("name", "original");
        var metadata = new SingleSerializationMetadata("metadata")
        {
            OnSerialize = () => id["name"] = "changed"
        };
        var options = new GridFSUploadOptions<SingleSerializationMetadata>
        {
            Metadata = metadata
        };

        var file = await GridFSUploads.UploadAsync(bucket, method, id, "a.bin", GridFSUploads.Content(10), options);

        id["name"].AsString.Should().Be("changed");
        file.Id.Equals(originalId).Should().BeTrue();
        await AssertStoredIdAsync(serviceProvider, originalId, 1);
    }

    [Test]
    public async Task Upload_MetadataThatIsNotADocument_ThrowsArgumentExceptionBeforeAnyCommand([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadScalarMetadata");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<ScalarMetadata>("bucket");
        var source = new RecordingSourceStream(GridFSUploads.Content(10));
        var options = new GridFSUploadOptions<ScalarMetadata>
        {
            Metadata = new ScalarMetadata()
        };

        var act = () => Upload(bucket, method, ObjectId.GenerateNewId(), "a.bin", source, options);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("options");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Upload_UnsupportedBsonId_ThrowsArgumentExceptionBeforeAnyCommand(
        [Values] UploadMethod method,
        [Values] UnsupportedUploadId kind)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadUnsupportedId");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var source = new RecordingSourceStream(GridFSUploads.Content(10));
        BsonValue id = kind switch
        {
            UnsupportedUploadId.Array => new BsonArray
            {
                "first",
                "second"
            },
            UnsupportedUploadId.RegularExpression => new BsonRegularExpression("name"),
            UnsupportedUploadId.Undefined => BsonUndefined.Value,
            UnsupportedUploadId.ZeroTimestamp => new BsonTimestamp(0, 0),
            UnsupportedUploadId.NestedDollarField => new BsonDocument("nested", new BsonArray
            {
                new BsonDocument("$invalid", 1)
            }),
            UnsupportedUploadId.NonStringDbRefCollection => new BsonDocument("$ref", 1).Add("$id", 1),
            UnsupportedUploadId.MissingDbRefId => new BsonDocument("$ref", "items"),
            UnsupportedUploadId.NonStringDbRefDatabase => new BsonDocument("$ref", "items").Add("$id", 1).Add("$db", 1),
            UnsupportedUploadId.NestedJavaScriptScope => new BsonDocument("script", new BsonJavaScriptWithScope("function() {}", new BsonDocument("$invalid", 1))),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        var act = () => Upload(bucket, method, id, "a.bin", source, null);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("id");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [TestCase(1, 0)]
    [TestCase(0, 1)]
    public async Task Upload_NonzeroBsonTimestampId_StoresTheExactId(Int32 timestamp, Int32 increment)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadTimestampId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonValue>("bucket");
        var id = new BsonTimestamp(timestamp, increment);

        var file = await bucket.UploadFromBytesAsync(id, "timestamp.bin", new Byte[] { 1 });

        file.Id.Should().Be(id);
        await AssertStoredIdAsync(serviceProvider, id, 1);
    }

    [Test]
    public async Task Upload_DocumentIdWithValidDbRef_StoresTheId([Values] Boolean withDatabase)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadDbRefId");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, BsonDocument>("bucket");
        var reference = new BsonDocument
        {
            { "$ref", "items" },
            { "$id", 1 }
        };
        if (withDatabase)
            reference.Add("$db", databaseName);

        reference.Add("extra", "value");
        var id = new BsonDocument("nested", new BsonArray
        {
            reference
        });

        var file = await bucket.UploadFromBytesAsync(id, "dbref.bin", new Byte[] { 1 });

        file.Id.Equals(id).Should().BeTrue();
        await AssertStoredIdAsync(serviceProvider, id, 1);
    }

    [Test]
    public async Task Upload_ChunkSizeOutOfRange_ThrowsArgumentOutOfRangeExceptionBeforeAnyCommand([Values] UploadMethod method,
                                                                                                   [Values(-1, 0, (15 * 1024 * 1024) + 1)]
                                                                                                   Int32 chunkSize)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadChunkSize");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName, recorder: recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        var source = new RecordingSourceStream(GridFSUploads.Content(10));
        var options = new GridFSUploadOptions<TestMetadata>
        {
            ChunkSizeBytes = chunkSize
        };

        var act = () => Upload(bucket, method, ObjectId.GenerateNewId(), "a.bin", source, options);

        (await act.Should().ThrowAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("options");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Upload_UnacknowledgedWriteConcernOutsideATransaction_ThrowsInvalidOperationExceptionBeforeAnyCommand(
        [Values] UploadMethod method, [Values] Boolean withSession)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadUnacknowledged");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithWriteConcern(WriteConcern.Unacknowledged)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        using var session = withSession ? await serviceProvider.GetRequiredService<IMongoHelper>().Client.StartSessionAsync() : null;
        var source = new RecordingSourceStream(GridFSUploads.Content(10));

        // The assertion below invokes the delegate before the session is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = () => Upload(bucket, method, ObjectId.GenerateNewId(), "a.bin", source, null, session);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unacknowledged write concern*");
        source.BytesRead.Should().Be(0);
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public async Task Upload_UnacknowledgedBucketInsideATransaction_StoresTheFile([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSUploadUnackTxn");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithWriteConcern(WriteConcern.Unacknowledged)
                                                                                                                  .WithChunkSize(ChunkSize)));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await helper.Database.CreateCollectionAsync("bucket.files");
        await helper.Database.CreateCollectionAsync("bucket.chunks");
        var content = GridFSUploads.Content((2 * ChunkSize) + 1);

        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        var file = await GridFSUploads.UploadAsync(bucket, method, "a.bin", content, session: session);
        await session.CommitTransactionAsync();

        var driverBucket = new DriverGridFSBucket(helper.Database, new DriverGridFSBucketOptions
        {
            BucketName = "bucket"
        });
        (await driverBucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    private static async Task AssertStoredIdAsync(IServiceProvider serviceProvider, BsonValue expectedId, Int32 expectedChunks)
    {
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var files = await database.GetCollection<BsonDocument>("bucket.files").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        files.Should().ContainSingle().Which["_id"].Should().Be(expectedId);
        var chunks = await database.GetCollection<BsonDocument>("bucket.chunks").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        chunks.Should().HaveCount(expectedChunks).And.OnlyContain(c => c["files_id"].Equals(expectedId));
    }

    private static async Task Upload<TMetadata, TFileId>(IGridFSBucket<TMetadata, TFileId> bucket,
                                                         UploadMethod method,
                                                         TFileId id,
                                                         String filename,
                                                         Stream source,
                                                         GridFSUploadOptions<TMetadata>? options,
                                                         IClientSessionHandle? session = null)
        where TMetadata : class
        where TFileId : notnull
    {
        switch (method)
        {
            case UploadMethod.Bytes:
                await bucket.UploadFromBytesAsync(id, filename, new Byte[10], options, session);
                break;
            case UploadMethod.Stream:
                await bucket.UploadFromStreamAsync(id, filename, source, options, session);
                break;
            default:
                await using (var stream = await bucket.OpenUploadStreamAsync(id, filename, options, session))
                {
                    await stream.CopyToAsync(Stream.Null);
                }

                break;
        }
    }

    private sealed record Report(String Name, Int32[] Values);
}

public sealed class UploadMetadata
{
    public DateTime ObservedAt { get; set; }
}

/// <summary>
/// Metadata that serializes to a string instead of a document.
/// </summary>
[BsonSerializer(typeof(ScalarMetadataSerializer))]
public sealed class ScalarMetadata;

/// <summary>
/// Serializes <see cref="ScalarMetadata"/> as a string.
/// </summary>
public sealed class ScalarMetadataSerializer : SerializerBase<ScalarMetadata>
{
    public override ScalarMetadata Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        context.Reader.ReadString();
        return new ScalarMetadata();
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, ScalarMetadata value)
        => context.Writer.WriteString("scalar");
}

[BsonSerializer(typeof(SingleSerializationMetadataSerializer))]
public sealed class SingleSerializationMetadata
{
    public SingleSerializationMetadata(String value) => Value = value;

    public Action? OnSerialize { get; set; }

    public Int32 SerializationCount { get; set; }

    public String Value { get; set; }
}

public sealed class SingleSerializationMetadataSerializer : SerializerBase<SingleSerializationMetadata>
{
    public override SingleSerializationMetadata Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var value = context.Reader.GetCurrentBsonType() == BsonType.String
            ? context.Reader.ReadString()
            : BsonDocumentSerializer.Instance.Deserialize(context)["value"].AsString;
        return new SingleSerializationMetadata(value);
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, SingleSerializationMetadata value)
    {
        value.OnSerialize?.Invoke();
        if (value.SerializationCount++ == 0)
            BsonDocumentSerializer.Instance.Serialize(context, new BsonDocument("value", value.Value));
        else
            context.Writer.WriteString(value.Value);
    }
}
