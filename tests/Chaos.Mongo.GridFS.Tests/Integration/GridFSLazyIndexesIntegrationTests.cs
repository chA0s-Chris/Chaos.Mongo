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

public enum IndexCreationSetting
{
    GloballyOff,
    OffForTheBucket
}

[Category("Integration")]
public class GridFSLazyIndexesIntegrationTests
{
    private const Int32 ChunkSize = 1024;
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Upload_EmptyFilesCollection_CreatesTheIndexesOnce([Values] Boolean registered)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyEmpty");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder: recorder);
        var bucket = GetBucket(serviceProvider, registered);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucketName = registered ? "bucket" : "unregistered";

        await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));
        await bucket.UploadFromBytesAsync(ObjectId.GenerateNewId(), "b.bin", GridFSUploads.Content(10));

        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
        recorder.Commands.Count(c => c.Name == "createIndexes").Should().Be(2);
        await AssertIndexesExistAsync(database, bucketName);
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, bucketName).Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public async Task Upload_ConcurrentColdCallers_ChecksIndexesOnceAndCancelsOnlyTheWaitingCaller()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyConcurrent");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder: recorder);
        var bucket = GetBucket(serviceProvider, true);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        recorder.CommandStarted += command =>
        {
            if (command.Name == "listIndexes" && command.Command["listIndexes"] == "bucket.files" && observed.TrySetResult())
            {
                // The first command runs while this test's release event is alive.
                // ReSharper disable once AccessToDisposedClosure
                release.Wait(TimeSpan.FromSeconds(15));
            }
        };
        var first = Task.Run(() => bucket.UploadFromBytesAsync("first.bin", new Byte[1]));
        Task<GridFSFile<TestMetadata, ObjectId>> second;
        try
        {
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = bucket.UploadFromBytesAsync("second.bin", new Byte[1]);
            var cancelled = bucket.UploadFromBytesAsync("cancelled.bin", new Byte[1], cancellationToken: cancellation.Token);
            await cancellation.CancelAsync();
            Func<Task> cancelledUpload = () => cancelled;
            await cancelledUpload.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(first, second);
        recorder.Commands.Count(command => command.Name == "listIndexes").Should().Be(2);
        recorder.Commands.Count(command => command.Name == "createIndexes").Should().Be(2);
        (await bucket.Files.CountDocumentsAsync(FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty)).Should().Be(2);
    }

    [Test]
    public async Task Upload_IndexPreparationAbortsTheTransaction_SendsNoChunkInsert()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyAbortedTransaction");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, false, recorder: recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = GetBucket(serviceProvider, true);
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        recorder.CommandStarted += command =>
        {
            // Index preparation runs while the upload session is still alive.
            // ReSharper disable once AccessToDisposedClosure
            if (command.Name == "listIndexes" && command.Command["listIndexes"] == "bucket.chunks")
                session.AbortTransaction();
        };
        recorder.Clear();

        var act = session.Invoking(s => bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(16 * ChunkSize), session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
        session.IsInTransaction.Should().BeFalse();
        recorder.For("insert", "bucket.chunks").Should().BeEmpty();
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task Upload_CallerIdWithInterveningTransactionDuringIndexPreparation_SkipsLookupAndWrites([Values(0, 16 * ChunkSize)] Int32 length)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyInterveningTxn");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, false, recorder: recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = GetBucket(serviceProvider, true);
        await GridFSUploadTransactionIntegrationTests.CreateCollectionsAsync(helper.Database);
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument
        {
            { "files_id", 1 },
            { "n", 1 }
        }, new CreateIndexOptions
        {
            Unique = true
        }));
        using var session = await helper.Client.StartSessionAsync();
        recorder.CommandStarted += command =>
        {
            if (command.Name != "listIndexes" || command.Command["listIndexes"] != "bucket.chunks")
                return;

            // The awaited upload invokes this listener while the session is alive.
            // ReSharper disable AccessToDisposedClosure
            session.StartTransaction();
            session.AbortTransaction();
            // ReSharper restore AccessToDisposedClosure
        };
        recorder.Clear();

        var act = session.Invoking(s => bucket.UploadFromBytesAsync(ObjectId.GenerateNewId(), "a.bin", GridFSUploads.Content(length), session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction state*changed*");
        session.IsInTransaction.Should().BeFalse();
        session.WrappedCoreSession.CurrentTransaction.Should().NotBeNull();
        recorder.For("find", "bucket.files").Should().BeEmpty();
        recorder.Commands.Should().NotContain(c => c.Name == "insert" || c.Name == "delete");
        await GridFSUploadTransactionIntegrationTests.AssertEmptyAsync(helper.Database);
    }

    [Test]
    public async Task Upload_ExplicitIndexRefreshSupersedesColdCheck_UsesTheRefreshedResult([Values] Boolean indexInitiallyVisible)
    {
        var databaseName = TestDatabases.NewName("GridFSRefreshLazyCheck");
        var recorder = new CommandRecorder();
        var settings = MongoClientSettings.FromConnectionString(_connectionString);
        settings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        recorder.Attach(settings);
        using var client = new MongoClient(settings);
        var database = client.GetDatabase(databaseName);
        var options = new GridFSOptions
        {
            AutomaticIndexCreation = false
        };
        var bucketOptions = new GridFSBucketOptions
        {
            BucketName = "bucket"
        };
        var cache = new GridFSIndexCache();
        var logger = new RecordingLogger<GridFSBucketProvider>();
        var bucket = new GridFSBucket<TestMetadata>(new GridFSBucketContext(bucketOptions, options, database, cache, TimeProvider.System, logger));
        if (indexInitiallyVisible)
        {
            await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(new BsonDocument
                                                   {
                                                       { "files_id", 1 },
                                                       { "n", 1 }
                                                   },
                                                   new CreateIndexOptions
                                                   {
                                                       Name = "unique_chunks",
                                                       Unique = true
                                                   }));
        }

        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bucket.IndexCheckHook = token => observed.TrySetResult() ? resume.Task.WaitAsync(token) : Task.CompletedTask;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var id = ObjectId.GenerateNewId();
        var upload = bucket.UploadFromBytesAsync(id, "refresh.bin", new Byte[1], cancellationToken: timeout.Token);
        try
        {
            var first = await Task.WhenAny(observed.Task, upload).WaitAsync(timeout.Token);
            if (first == upload)
            {
                await upload;
                Assert.Fail("The upload completed before its index check paused.");
            }

            if (indexInitiallyVisible)
            {
                using var adminClient = new MongoClient(_connectionString);
                await adminClient.GetDatabase(databaseName).RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "collMod", "bucket.chunks" },
                    {
                        "index", new BsonDocument
                        {
                            { "name", "unique_chunks" },
                            { "hidden", true }
                        }
                    }
                }, cancellationToken: timeout.Token);
            }

            await bucket.EnsureIndexesAsync(timeout.Token);
        }
        finally
        {
            resume.TrySetResult();
        }

        cache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(!indexInitiallyVisible));
        if (indexInitiallyVisible)
        {
            Func<Task> act = () => upload;
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no confirmed non-partial unique index*");
            recorder.For("insert", "bucket.chunks").Should().BeEmpty();
        }
        else
        {
            (await upload).Id.Should().Be(id);
            recorder.For("insert", "bucket.chunks").Should().ContainSingle();
        }
    }

    [Test]
    public async Task Upload_HiddenChunksIndexWithStrictApi_ReusesTheCacheUntilExplicitRefresh()
    {
        var databaseName = TestDatabases.NewName("GridFSHiddenLazyCache");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
            {
                { "files_id", 1 },
                { "n", 1 }
            }, new CreateIndexOptions
            {
                Name = "hidden_unique",
                Unique = true,
                Hidden = true
            }));

        var recorder = new CommandRecorder();
        var strictSettings = MongoClientSettings.FromConnectionString(_connectionString);
        strictSettings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        recorder.Attach(strictSettings);
        using var strictClient = new MongoClient(strictSettings);
        var logger = new RecordingLogger<GridFSBucketProvider>();
        var options = new GridFSOptions
        {
            AutomaticIndexCreation = false
        };
        var bucketOptions = new GridFSBucketOptions
        {
            BucketName = "bucket"
        };
        var bucket = new GridFSBucket<TestMetadata>(new GridFSBucketContext(bucketOptions, options, strictClient.GetDatabase(databaseName),
                                                                            new GridFSIndexCache(), TimeProvider.System, logger));

        await bucket.UploadFromBytesAsync("a.bin", new Byte[1]);
        await bucket.UploadFromBytesAsync("b.bin", new Byte[1]);

        recorder.For("listIndexes", "bucket.files").Should().ContainSingle();
        recorder.For("listIndexes", "bucket.chunks").Should().ContainSingle();

        await database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "collMod", "bucket.chunks" },
            {
                "index", new BsonDocument
                {
                    { "name", "hidden_unique" },
                    { "hidden", false }
                }
            }
        });
        var id = ObjectId.GenerateNewId();
        await bucket.Invoking(b => b.UploadFromBytesAsync(id, "c.bin", new Byte[1]))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*no confirmed non-partial unique index*");

        await bucket.EnsureIndexesAsync();
        (await bucket.UploadFromBytesAsync(id, "c.bin", new Byte[1])).Id.Should().Be(id);
    }

    [Test]
    public async Task Upload_NewServiceProvider_ChecksTheIndexesAgain()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyPerProvider");
        await using (var first = CreateServices(databaseName))
            await GetBucket(first, true).UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));

        var recorder = new CommandRecorder();
        await using var second = CreateServices(databaseName, recorder: recorder);

        await GetBucket(second, true).UploadFromBytesAsync("b.bin", GridFSUploads.Content(10));

        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
        recorder.Commands.Should().NotContain(c => c.Name == "createIndexes");
    }

    [Test]
    public async Task Upload_PopulatedRegisteredBucket_CreatesTheIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyPopulatedReg");
        await using var serviceProvider = CreateServices(databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        await InsertForeignFileAsync(database, "bucket");

        await GetBucket(serviceProvider, true).UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));

        await AssertIndexesExistAsync(database, "bucket");
    }

    [Test]
    public async Task Upload_PopulatedUnregisteredBucket_LogsAWarningAndCreatesNoIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyPopulatedUnreg");
        var recorder = new CommandRecorder();
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = CreateServices(databaseName, recorder: recorder, logger: logger);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        await InsertForeignFileAsync(database, "unregistered");
        var bucket = GetBucket(serviceProvider, false);

        await bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));

        recorder.Commands.Should().NotContain(c => c.Name == "createIndexes");
        (await IndexNamesAsync(database, "unregistered.files")).Should().Equal("_id_");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("is not registered and its files collection has documents"));
    }

    [Test]
    public async Task Upload_AutomaticIndexCreationOff_CreatesIndexesOnlyForUnregisteredBucketsUnderTheGlobalSetting(
        [Values] IndexCreationSetting setting, [Values] Boolean registered)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyOff");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName,
                                                         setting == IndexCreationSetting.GloballyOff ? false : null,
                                                         setting == IndexCreationSetting.OffForTheBucket ? false : null,
                                                         recorder);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucketName = registered ? "bucket" : "unregistered";

        await GetBucket(serviceProvider, registered).UploadFromBytesAsync("a.bin", GridFSUploads.Content(10));

        var expectsIndexes = setting == IndexCreationSetting.OffForTheBucket && !registered;
        recorder.Commands.Count(c => c.Name == "listIndexes").Should().Be(2);
        recorder.Commands.Any(c => c.Name == "createIndexes").Should().Be(expectsIndexes);
        (await IndexNamesAsync(database, bucketName + ".chunks")).Should().HaveCount(expectsIndexes ? 2 : 1);
    }

    [Test]
    public async Task Upload_CallerIdWithIndexesCreatedBeforehandAndAutomaticCreationOff_SucceedsWithoutCreateIndexes([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyCallerIdOff");
        await using (var setup = CreateServices(databaseName))
            await GetBucket(setup, true).EnsureIndexesAsync();

        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, false, recorder: recorder);
        var id = ObjectId.GenerateNewId();

        var file = await GridFSUploads.UploadAsync(GetBucket(serviceProvider, true), method, id, "a.bin", GridFSUploads.Content(3 * ChunkSize));

        file.Id.Should().Be(id);
        recorder.Commands.Should().NotContain(c => c.Name == "createIndexes");
        recorder.For("find", "bucket.files").Should().ContainSingle().Which.Command["filter"]
                .Should().Be(new BsonDocument("_id", new BsonDocument("$eq", id)));
    }

    [Test]
    public async Task Upload_CallerIdOnABucketWithMajorityReadConcern_ChecksTheExistingFileWithTheLocalReadConcern()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyLocalRead");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithChunkSize(ChunkSize)
                                                                                                                  .WithReadConcern(ReadConcern.Majority)),
                                                                    recorder);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        await bucket.EnsureIndexesAsync();
        recorder.Clear();

        await bucket.UploadFromBytesAsync(ObjectId.GenerateNewId(), "a.bin", GridFSUploads.Content(ChunkSize));

        var find = recorder.For("find", "bucket.files").Should().ContainSingle().Subject.Command;
        find["readConcern"]["level"].AsString.Should().Be("local");
    }

    [Test]
    public async Task Upload_CallerIdWithoutAUniqueChunksIndex_ThrowsBeforeWritingWhileAGeneratedIdSucceeds([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyNoUnique");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, false, recorder: recorder);
        var bucket = GetBucket(serviceProvider, true);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;

        var act = () => GridFSUploads.UploadAsync(bucket, method, ObjectId.GenerateNewId(), "a.bin", GridFSUploads.Content(20 * ChunkSize));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no confirmed non-partial unique index*Establish a committed index*EnsureIndexesAsync*");
        recorder.Commands.Should().NotContain(c => c.Name == "insert");
        await GridFSUploads.UploadAsync(bucket, method, "b.bin", GridFSUploads.Content(20 * ChunkSize));
        (await database.GetCollection<BsonDocument>("bucket.files").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
    }

    [Test]
    public async Task Upload_DuplicateIdRunToCompletion_FailsAndTheOriginalStaysByteIdentical([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyDuplicate");
        await using var serviceProvider = CreateServices(databaseName);
        var bucket = GetBucket(serviceProvider, true);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var id = ObjectId.GenerateNewId();
        var content = GridFSUploads.Content((3 * ChunkSize) + 7);
        await bucket.UploadFromBytesAsync(id, "original.bin", content);

        var act = () => GridFSUploads.UploadAsync(bucket, method, id, "second.bin", GridFSUploads.Content(20 * ChunkSize));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*already has a file with the ID {id}*");
        (await GridFSUploadTransactionIntegrationTests.DownloadAsync(database, id)).Should().Equal(content);
        (await bucket.Files.Find(f => f.Id == id).SingleAsync()).Filename.Should().Be("original.bin");
    }

    [Test]
    public async Task Upload_IdOfAStoredZeroLengthFile_ThrowsBeforeWriting([Values] UploadMethod method)
    {
        var databaseName = TestDatabases.NewName("GridFSLazyZeroLength");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder: recorder);
        var bucket = GetBucket(serviceProvider, true);
        var chunks = serviceProvider.GetRequiredService<IMongoHelper>().Database.GetCollection<BsonDocument>("bucket.chunks");
        var id = ObjectId.GenerateNewId();
        await bucket.UploadFromBytesAsync(id, "empty.bin", ReadOnlyMemory<Byte>.Empty);
        var chunksBefore = await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
        recorder.Clear();

        var act = () => GridFSUploads.UploadAsync(bucket, method, id, "second.bin", GridFSUploads.Content(3 * ChunkSize));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already has a file*");
        recorder.Commands.Should().NotContain(c => c.Name == "insert");
        (await chunks.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(chunksBefore);
    }

    [Test]
    public async Task Upload_NewUnregisteredBucketInExecuteInTransactionAsync_CommitsBothWritesAfterARetry()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyFirstTxn");
        await using var serviceProvider = CreateServices(databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var documents = helper.Database.GetCollection<BsonDocument>("documents");
        await helper.Database.CreateCollectionAsync("documents");
        var bucket = GetBucket(serviceProvider, false);
        var content = GridFSUploads.Content((2 * ChunkSize) + 1);
        var passes = 0;

        var file = await helper.ExecuteInTransactionAsync(async (_, session, token) =>
        {
            passes++;
            await documents.InsertOneAsync(session, new BsonDocument("_id", "first"), cancellationToken: token);
            return await bucket.UploadFromBytesAsync("a.bin", content, session: session, cancellationToken: token);
        });

        passes.Should().BeGreaterThan(1);
        (await documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty)).Should().Be(1);
        var driverBucket = new MongoDB.Driver.GridFS.GridFSBucket(helper.Database, new MongoDB.Driver.GridFS.GridFSBucketOptions
        {
            BucketName = "unregistered"
        });
        (await driverBucket.DownloadAsBytesAsync(file.Id)).Should().Equal(content);
    }

    [Test]
    public async Task Upload_InATransactionThatReadTheExistingFilesCollection_ThrowsThatTheIndexesMustExistFirst()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyTxnBlocked");
        var recorder = new CommandRecorder();
        await using var serviceProvider = CreateServices(databaseName, recorder: recorder);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = GetBucket(serviceProvider, true);
        await helper.Database.CreateCollectionAsync("bucket.files");
        using var session = await helper.Client.StartSessionAsync();
        session.StartTransaction();
        (await bucket.Files.Find(session, FilterDefinition<GridFSFile<TestMetadata, ObjectId>>.Empty).AnyAsync()).Should().BeFalse();

        var act = session.Invoking(s => bucket.UploadFromBytesAsync("a.bin", GridFSUploads.Content(10), session: s));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*indexes of GridFS bucket 'bucket' must exist before a transaction uses it*");
        await session.AbortTransactionAsync();
        recorder.Commands.Where(c => c.Name == "createIndexes").Should().NotBeEmpty()
                .And.OnlyContain(c => c.Command["maxTimeMS"].ToInt64() == 5000);
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().BeNull();
    }

    [Test]
    public async Task Upload_UnacknowledgedBucketThatNeedsItsIndexesInAnAcknowledgedTransaction_SucceedsAndCreatesTheIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSLazyW0Txn");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", b => b.WithWriteConcern(WriteConcern.Unacknowledged)));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var content = GridFSUploads.Content(10);

        var file = await helper.ExecuteInTransactionAsync((_, session, token) => bucket.UploadFromBytesAsync("a.bin", content, session: session, cancellationToken: token),
                                                          new TransactionOptions(writeConcern: WriteConcern.WMajority));

        await AssertIndexesExistAsync(helper.Database, "bucket");
        (await bucket.Files.CountDocumentsAsync(f => f.Id == file.Id)).Should().Be(1);
    }

    private static async Task AssertIndexesExistAsync(IMongoDatabase database, String bucketName)
    {
        (await IndexNamesAsync(database, bucketName + ".files")).Should().BeEquivalentTo("_id_", "filename_1_uploadDate_1");
        var chunksIndexes = await (await database.GetCollection<BsonDocument>(bucketName + ".chunks").Indexes.ListAsync()).ToListAsync();
        chunksIndexes.Should().ContainSingle(i => i["name"] == "files_id_1_n_1").Which["unique"].ToBoolean().Should().BeTrue();
    }

    private static IGridFSBucket<TestMetadata> GetBucket(IServiceProvider serviceProvider, Boolean registered)
        => serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>(registered ? "bucket" : "unregistered");

    private static async Task<List<String>> IndexNamesAsync(IMongoDatabase database, String collectionName)
    {
        var indexes = await (await database.GetCollection<BsonDocument>(collectionName).Indexes.ListAsync()).ToListAsync();
        return indexes.Select(i => i["name"].AsString).ToList();
    }

    /// <summary>
    /// Inserts a files document that another writer stored, so the files collection is populated.
    /// </summary>
    private static Task InsertForeignFileAsync(IMongoDatabase database, String bucketName)
        => database.GetCollection<BsonDocument>(bucketName + ".files").InsertOneAsync(new BsonDocument
        {
            { "_id", ObjectId.GenerateNewId() },
            { "length", 0L },
            { "chunkSize", ChunkSize },
            { "uploadDate", DateTime.UtcNow },
            { "filename", "foreign.bin" }
        });

    private ServiceProvider CreateServices(String databaseName,
                                           Boolean? globalIndexCreation = null,
                                           Boolean? bucketIndexCreation = null,
                                           CommandRecorder? recorder = null,
                                           RecordingLogger<GridFSBucketProvider>? logger = null)
        => GridFSTestServices.Create(_connectionString, databaseName, gridFS =>
                                     {
                                         if (globalIndexCreation is { } global)
                                             gridFS.WithAutomaticIndexCreation(global);

                                         gridFS.WithBucket<TestMetadata>("bucket", b =>
                                         {
                                             b.WithChunkSize(ChunkSize);
                                             if (bucketIndexCreation is { } perBucket)
                                                 b.WithAutomaticIndexCreation(perBucket);
                                         });
                                     }, recorder,
                                     services =>
                                     {
                                         if (logger is not null)
                                             services.AddSingleton<ILogger<GridFSBucketProvider>>(logger);
                                     });
}
