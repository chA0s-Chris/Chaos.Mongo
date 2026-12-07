// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.Configuration;
using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

[Category("Integration")]
public class GridFSIndexesIntegrationTests
{
    private const String PauseIndexBuild = "hangAfterInitializingIndexBuild";
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task ConfiguratorRunner_RegisteredPopulatedBucket_CreatesIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSConfigurator");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("attachments"));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        await database.GetCollection<BsonDocument>("attachments.files").InsertOneAsync(new BsonDocument("filename", "existing"));

        await serviceProvider.GetRequiredService<IMongoConfiguratorRunner>().RunConfiguratorsAsync();

        (await IndexNamesAsync(database, "attachments.files")).Should().Contain("filename_1_uploadDate_1");
        (await IndexNamesAsync(database, "attachments.chunks")).Should().Contain("files_id_1_n_1");
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "attachments").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public async Task ConfiguratorRunner_AutomaticIndexCreationOff_CreatesNoIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSConfiguratorOff");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithAutomaticIndexCreation(false)
                                                                                    .WithBucket<TestMetadata>("attachments"));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;

        await serviceProvider.GetRequiredService<IMongoConfiguratorRunner>().RunConfiguratorsAsync();

        (await database.ListCollectionNames().ToListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task EnsureIndexesAsync_ExistingIndexesWithOtherNamesAndNumericKeys_CreatesNoFurtherIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesExisting");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        await database.GetCollection<BsonDocument>("bucket.files").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
            {
                { "filename", 1L },
                { "uploadDate", 1.0 }
            }, new CreateIndexOptions
            {
                Name = "by_name"
            }));
        await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
            {
                { "files_id", 1.0 },
                { "n", 1L }
            }, new CreateIndexOptions
            {
                Name = "by_chunk",
                Unique = true
            }));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");

        await bucket.EnsureIndexesAsync();

        (await IndexNamesAsync(database, "bucket.files")).Should().BeEquivalentTo("_id_", "by_name");
        (await IndexNamesAsync(database, "bucket.chunks")).Should().BeEquivalentTo("_id_", "by_chunk");
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public async Task EnsureIndexesAsync_NewBucket_CreatesBothIndexes()
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesNew");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, Guid>("bucket");

        await bucket.EnsureIndexesAsync();

        var filesIndex = (await ListIndexesAsync(database, "bucket.files")).Single(i => i["name"] == "filename_1_uploadDate_1");
        filesIndex["key"].Should().Be(new BsonDocument
        {
            { "filename", 1 },
            { "uploadDate", 1 }
        });
        var chunksIndex = (await ListIndexesAsync(database, "bucket.chunks")).Single(i => i["name"] == "files_id_1_n_1");
        chunksIndex["key"].Should().Be(new BsonDocument
        {
            { "files_id", 1 },
            { "n", 1 }
        });
        chunksIndex["unique"].ToBoolean().Should().BeTrue();
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    [NonParallelizable] // Pausing index builds affects the whole test server.
    public async Task EnsureIndexesAsync_UniqueChunksIndexBuild_RecordsOnlyACommittedBuild([Values] Boolean hasDuplicates)
    {
        var databaseName = TestDatabases.NewName("GridFSIndexBuild");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        var cache = serviceProvider.GetRequiredService<GridFSIndexCache>();
        var chunks = helper.Database.GetCollection<BsonDocument>("bucket.chunks");
        var strictSettings = MongoClientSettings.FromConnectionString(_connectionString);
        strictSettings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        using var strictClient = new MongoClient(strictSettings);
        var strictIndexes = new GridFSIndexes(strictClient.GetDatabase(databaseName), "bucket", new MongoCollectionSettings(), new GridFSIndexCache(),
                                              new RecordingLogger<GridFSBucketProvider>());

        await helper.Database.GetCollection<BsonDocument>("bucket.files").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
            {
                { "filename", 1 },
                { "uploadDate", 1 }
            }));
        await chunks.InsertOneAsync(GridFSChunkDocument("File"));
        if (hasDuplicates)
            await chunks.InsertOneAsync(GridFSChunkDocument("File"));

        var admin = helper.Client.GetDatabase("admin");
        var configured = await ConfigureIndexBuildPauseAsync(admin, "alwaysOn");
        var build = chunks.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
                                               {
                                                   { "files_id", 1 },
                                                   { "n", 1 }
                                               },
                                               new CreateIndexOptions
                                               {
                                                   Name = "external_unique",
                                                   Unique = true
                                               }));
        try
        {
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "waitForFailPoint", PauseIndexBuild },
                { "timesEntered", configured["count"].ToInt64() + 1 },
                { "maxTimeMS", 10_000 }
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await bucket.EnsureIndexesAsync(timeout.Token);
            cache.TryGet(databaseName, "bucket").Should().BeNull();
            (await strictIndexes.EnsureAsync(timeout.Token)).HasUniqueChunksIndex.Should().BeFalse();
        }
        finally
        {
            await ConfigureIndexBuildPauseAsync(admin, "off");
            if (hasDuplicates)
            {
                var failedBuild = () => build;
                await failedBuild.Should().ThrowAsync<MongoCommandException>().Where(exception => exception.Code == 11000);
            }
            else
            {
                await build;
            }
        }

        if (hasDuplicates)
        {
            (await IndexNamesAsync(helper.Database, "bucket.chunks")).Should().NotContain("external_unique");
            cache.TryGet(databaseName, "bucket").Should().BeNull();
            await chunks.DeleteOneAsync(new BsonDocument("files_id", "File"));
        }

        await bucket.EnsureIndexesAsync();
        cache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
        (await strictIndexes.EnsureAsync(CancellationToken.None)).HasUniqueChunksIndex.Should().BeTrue();
    }

    [Test]
    public async Task EnsureIndexesAsync_HiddenUniqueChunksIndex_ConfirmsUniquenessOnlyWhenReadinessCanBeVerified()
    {
        var databaseName = TestDatabases.NewName("GridFSHiddenChunksIndex");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        var cache = serviceProvider.GetRequiredService<GridFSIndexCache>();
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

        var strictSettings = MongoClientSettings.FromConnectionString(_connectionString);
        strictSettings.ServerApi = new ServerApi(ServerApiVersion.V1, strict: true);
        using var strictClient = new MongoClient(strictSettings);
        var strictCache = new GridFSIndexCache();
        var strictIndexes = new GridFSIndexes(strictClient.GetDatabase(databaseName), "bucket", new MongoCollectionSettings(), strictCache,
                                              new RecordingLogger<GridFSBucketProvider>());

        await bucket.EnsureIndexesAsync();
        cache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
        (await strictIndexes.EnsureAsync(CancellationToken.None)).Should().Be(new GridFSIndexState(false));
        strictCache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(false));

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

        (await strictIndexes.EnsureAsync(CancellationToken.None)).HasUniqueChunksIndex.Should().BeTrue();
    }

    [Test]
    public async Task EnsureIndexesAsync_CollectionsWithCaseInsensitiveDefaultCollation_CreatesIndexesWithTheSimpleCollation()
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesCollation");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var caseInsensitive = new CreateCollectionOptions
        {
            Collation = new Collation("en", strength: CollationStrength.Secondary)
        };
        await database.CreateCollectionAsync("bucket.files", caseInsensitive);
        await database.CreateCollectionAsync("bucket.chunks", caseInsensitive);
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, String>("bucket");

        await bucket.EnsureIndexesAsync();

        (await ListIndexesAsync(database, "bucket.files")).Single(i => i["name"] == "filename_1_uploadDate_1").Contains("collation").Should().BeFalse();
        (await ListIndexesAsync(database, "bucket.chunks")).Single(i => i["name"] == "files_id_1_n_1").Contains("collation").Should().BeFalse();
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        await chunks.InsertOneAsync(GridFSChunkDocument("File"));
        var act = () => chunks.InsertOneAsync(GridFSChunkDocument("file"));
        await act.Should().NotThrowAsync();
    }

    [Test]
    public async Task EnsureIndexesAsync_NonUniqueAndUniqueChunksIndexesInEitherOrder_RecordsTheUniqueIndex(
        [Values] Boolean uniqueFirst)
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesBoth");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var chunks = database.GetCollection<BsonDocument>("bucket.chunks");
        var keys = new BsonDocument
        {
            { "files_id", 1 },
            { "n", 1 }
        };
        var unique = new CreateIndexModel<BsonDocument>(keys, new CreateIndexOptions
        {
            Name = "unique",
            Unique = true
        });
        var nonUnique = new CreateIndexModel<BsonDocument>(keys, new CreateIndexOptions
        {
            Name = "non_unique",
            Collation = new Collation("en")
        });
        foreach (var model in uniqueFirst
                     ? new[]
                     {
                         unique,
                         nonUnique
                     }
                     : new[]
                     {
                         nonUnique,
                         unique
                     })
        {
            await chunks.Indexes.CreateOneAsync(model);
        }

        await serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket").EnsureIndexesAsync();

        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
        (await IndexNamesAsync(database, "bucket.chunks")).Should().BeEquivalentTo("_id_", "unique", "non_unique");
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task EnsureIndexesAsync_ChunksIndexThatIsNotUniqueOrIsPartial_KeepsItAndLogsAWarning(Boolean unique, Boolean partial)
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesWeak");
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    configureServices: services => services.AddSingleton<ILogger<GridFSBucketProvider>>(logger));
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var options = new CreateIndexOptions<BsonDocument>
        {
            Name = "weak",
            Unique = unique
        };
        if (partial)
            options.PartialFilterExpression = Builders<BsonDocument>.Filter.Exists("files_id");

        await database.GetCollection<BsonDocument>("bucket.chunks").Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument
            {
                { "files_id", 1 },
                { "n", 1 }
            }, options));

        await serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket").EnsureIndexesAsync();

        (await IndexNamesAsync(database, "bucket.chunks")).Should().BeEquivalentTo("_id_", "weak");
        (await IndexNamesAsync(database, "bucket.files")).Should().Contain("filename_1_uploadDate_1");
        serviceProvider.GetRequiredService<GridFSIndexCache>().TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(false));
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("no non-partial unique index"));
    }

    [Test]
    public async Task EnsureIndexesAsync_RegisteredBucketWithUnacknowledgedWriteConcern_CreatesIndexesAcknowledged()
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesW0");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>(
                                                                        "bucket", bucket => bucket.WithWriteConcern(WriteConcern.Unacknowledged)),
                                                                    recorder);

        await serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>().EnsureIndexesAsync();

        var createIndexes = recorder.Commands.Where(c => c.Name == "createIndexes").ToList();
        createIndexes.Should().HaveCount(2);
        createIndexes.Should().OnlyContain(c => !c.Command.Contains("writeConcern") || c.Command["writeConcern"]["w"] != 0);
        (await IndexNamesAsync(serviceProvider.GetRequiredService<IMongoHelper>().Database, "bucket.chunks")).Should().Contain("files_id_1_n_1");
    }

    [Test]
    public async Task EnsureIndexesAsync_RegisteredBucketWithMajorityWriteConcern_UsesIt()
    {
        var databaseName = TestDatabases.NewName("GridFSIndexesWMajority");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("bucket", bucket => bucket.WithWriteConcern(WriteConcern.WMajority)),
                                                                    recorder);

        await serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>().EnsureIndexesAsync();

        recorder.Commands.Where(c => c.Name == "createIndexes").Should().HaveCount(2)
                .And.OnlyContain(c => c.Command["writeConcern"]["w"] == "majority");
    }

    private static Task<BsonDocument> ConfigureIndexBuildPauseAsync(IMongoDatabase admin, String mode)
        => admin.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "configureFailPoint", PauseIndexBuild },
            { "mode", mode }
        });

    private static BsonDocument GridFSChunkDocument(String filesId)
        => new()
        {
            { "files_id", filesId },
            { "n", 0 },
            { "data", new BsonBinaryData([1]) }
        };

    private static async Task<IReadOnlyList<String>> IndexNamesAsync(IMongoDatabase database, String collectionName)
        => (await ListIndexesAsync(database, collectionName)).Select(i => i["name"].AsString).ToList();

    private static async Task<List<BsonDocument>> ListIndexesAsync(IMongoDatabase database, String collectionName)
        => await (await database.GetCollection<BsonDocument>(collectionName).Indexes.ListAsync()).ToListAsync();
}
