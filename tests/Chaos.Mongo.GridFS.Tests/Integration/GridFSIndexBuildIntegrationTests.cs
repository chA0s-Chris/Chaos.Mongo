// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

[Category("Integration")]
[NonParallelizable] // hangAfterInitializingIndexBuild affects every index build on the shared server.
public class GridFSIndexBuildIntegrationTests
{
    private const String PauseIndexBuild = "hangAfterInitializingIndexBuild";
    private String _connectionString;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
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
        await chunks.InsertOneAsync(GridFSIndexesIntegrationTests.GridFSChunkDocument("File"));
        if (hasDuplicates)
            await chunks.InsertOneAsync(GridFSIndexesIntegrationTests.GridFSChunkDocument("File"));

        var admin = helper.Client.GetDatabase("admin");
        await ConfigureIndexBuildPauseAsync(admin, "alwaysOn");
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
            await WaitForPendingChunksIndexAsync(helper.Database, build);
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
            (await GridFSIndexesIntegrationTests.IndexNamesAsync(helper.Database, "bucket.chunks")).Should().NotContain("external_unique");
            cache.TryGet(databaseName, "bucket").Should().BeNull();
            await chunks.DeleteOneAsync(new BsonDocument("files_id", "File"));
        }

        await bucket.EnsureIndexesAsync();
        cache.TryGet(databaseName, "bucket").Should().Be(new GridFSIndexState(true));
        (await strictIndexes.EnsureAsync(CancellationToken.None)).HasUniqueChunksIndex.Should().BeTrue();
    }

    private static Task ConfigureIndexBuildPauseAsync(IMongoDatabase admin, String mode)
        => admin.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "configureFailPoint", PauseIndexBuild },
            { "mode", mode }
        });

    private static async Task WaitForPendingChunksIndexAsync(IMongoDatabase database, Task build)
    {
        // The server-wide failpoint can also be entered by another index build. Wait for this collection's build.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var command = new BsonDocument
        {
            { "listIndexes", "bucket.chunks" },
            { "includeBuildUUIDs", true }
        };
        while (true)
        {
            if (build.IsCompleted)
            {
                await build;
                Assert.Fail("The chunks index build completed before it could be observed pending.");
            }

            var result = await database.RunCommandAsync<BsonDocument>(command, cancellationToken: timeout.Token);
            if (result["cursor"]["firstBatch"].AsBsonArray.Any(index => index.AsBsonDocument.Contains("buildUUID") && index["spec"]["name"] == "external_unique"))
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }
}
