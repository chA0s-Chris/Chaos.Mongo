// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests.Integration;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using NUnit.Framework;

[Category("Integration")]
public class GridFSFilesIntegrationTests
{
    private String _connectionString = null!;

    [OneTimeSetUp]
    public async Task GetConnectionString() => _connectionString = await MongoDbTestContainer.GetConnectionStringAsync();

    [Test]
    public async Task Files_TypedMetadataFilterAndUpdate_ReadsAndWritesMetadataElements([Values] Boolean withSession)
    {
        var databaseName = TestDatabases.NewName("GridFSFilesMetadata");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<TestMetadata>("attachments", null));
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var bucket = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var id = ObjectId.GenerateNewId();
        await bucket.Files.InsertOneAsync(new GridFSFile<TestMetadata, ObjectId>
        {
            Id = id,
            Filename = "a.txt",
            ChunkSizeBytes = 1024,
            UploadDateUtc = DateTime.UtcNow,
            Metadata = new TestMetadata
            {
                Customer = "first",
                Revision = 1
            }
        });
        var update = Builders<GridFSFile<TestMetadata, ObjectId>>.Update.Set(f => f.Metadata!.Customer, "second").Inc(f => f.Metadata!.Revision, 1);

        UpdateResult result;
        GridFSFile<TestMetadata, ObjectId>? found;
        if (withSession)
        {
            using var session = await helper.Client.StartSessionAsync();
            session.StartTransaction();
            result = await bucket.Files.UpdateOneAsync(session, f => f.Metadata!.Customer == "first", update);
            found = await bucket.Files.Find(session, f => f.Metadata!.Customer == "second").SingleOrDefaultAsync();
            await session.CommitTransactionAsync();
        }
        else
        {
            result = await bucket.Files.UpdateOneAsync(f => f.Metadata!.Customer == "first", update);
            found = await bucket.Files.Find(f => f.Metadata!.Customer == "second").SingleOrDefaultAsync();
        }

        result.ModifiedCount.Should().Be(1);
        found.Should().NotBeNull();
        found.Id.Should().Be(id);
        found.Metadata!.Revision.Should().Be(2);
        var raw = await helper.Database.GetCollection<BsonDocument>("attachments.files").Find(new BsonDocument("_id", id)).SingleAsync();
        raw["metadata"].Should().Be(new BsonDocument
        {
            { "Customer", "second" },
            { "Revision", 2 }
        });
    }

    [Test]
    public async Task GetBucket_ClassMapMismatch_ThrowsBeforeAnyCommand()
    {
        BsonClassMap.RegisterClassMap<GridFSFile<CommandlessMismatchMetadata, ObjectId>>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
        });
        var databaseName = TestDatabases.NewName("GridFSFilesMismatch");
        var recorder = new CommandRecorder();
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName,
                                                                    gridFS => gridFS.WithBucket<CommandlessMismatchMetadata>("files", null), recorder);

        serviceProvider.Invoking(sp => sp.GetRequiredService<IGridFSBucket<CommandlessMismatchMetadata>>())
                       .Should().Throw<InvalidOperationException>().WithMessage($"*{typeof(GridFSFile<CommandlessMismatchMetadata, ObjectId>).FullName}*'Filename'*");
        recorder.Commands.Should().BeEmpty();
    }

    [Test]
    public void GuidIds_ApplicationRegisteredSerializer_RoundTrip() => RunIsolated(nameof(GuidIds_ApplicationRegisteredSerializer_IsolatedCase));

    [Test]
    [Explicit("Runs in an isolated process through GuidIds_ApplicationRegisteredSerializer_RoundTrip.")]
    public async Task GuidIds_ApplicationRegisteredSerializer_IsolatedCase()
    {
        BsonSerializer.RegisterSerializer(new MongoDB.Bson.Serialization.Serializers.GuidSerializer(GuidRepresentation.CSharpLegacy));

        await AssertGuidRoundTripAsync(id => new BsonBinaryData(id, GuidRepresentation.CSharpLegacy));
    }

    [Test]
    public void GuidIds_ApplicationRegisteredStringSerializer_RoundTrip() => RunIsolated(nameof(GuidIds_ApplicationRegisteredStringSerializer_IsolatedCase));

    [Test]
    [Explicit("Runs in an isolated process through GuidIds_ApplicationRegisteredStringSerializer_RoundTrip.")]
    public async Task GuidIds_ApplicationRegisteredStringSerializer_IsolatedCase()
    {
        BsonSerializer.RegisterSerializer(new MongoDB.Bson.Serialization.Serializers.GuidSerializer(BsonType.String));

        await AssertGuidRoundTripAsync(id => new BsonString(id.ToString()));
    }

    [Test]
    public void GuidIds_DefaultResolvedBeforeWithGridFS_RoundTrip() => RunIsolated(nameof(GuidIds_DefaultResolvedBeforeWithGridFS_IsolatedCase));

    [Test]
    [Explicit("Runs in an isolated process through GuidIds_DefaultResolvedBeforeWithGridFS_RoundTrip.")]
    public async Task GuidIds_DefaultResolvedBeforeWithGridFS_IsolatedCase()
    {
        _ = BsonSerializer.LookupSerializer<Guid>();

        await AssertGuidRoundTripAsync(id => new BsonBinaryData(id, GuidRepresentation.Standard));
    }

    [Test]
    public void GuidIds_NoSerializerRegistered_RoundTrip() => RunIsolated(nameof(GuidIds_NoSerializerRegistered_IsolatedCase));

    [Test]
    [Explicit("Runs in an isolated process through GuidIds_NoSerializerRegistered_RoundTrip.")]
    public async Task GuidIds_NoSerializerRegistered_IsolatedCase() => await AssertGuidRoundTripAsync(id => new BsonBinaryData(id, GuidRepresentation.Standard));

    private async Task AssertGuidRoundTripAsync(Func<Guid, BsonValue> expectedStoredId)
    {
        var databaseName = TestDatabases.NewName("GridFSGuidIds");
        await using var serviceProvider = GridFSTestServices.Create(_connectionString, databaseName);
        var bucket = (GridFSBucket<TestMetadata, Guid>)serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, Guid>("scans");
        var id = Guid.NewGuid();

        await bucket.Files.InsertOneAsync(new GridFSFile<TestMetadata, Guid>
        {
            Id = id,
            Filename = "scan.png",
            UploadDateUtc = DateTime.UtcNow
        });
        await bucket.Chunks.InsertOneAsync(new GridFSChunk<Guid>
        {
            Id = ObjectId.GenerateNewId(),
            FilesId = id,
            N = 0,
            Data = [1, 2, 3]
        });

        var file = await bucket.Files.Find(f => f.Id == id).SingleAsync();
        var chunk = await bucket.Chunks.Find(c => c.FilesId == id).SingleAsync();
        var database = serviceProvider.GetRequiredService<IMongoHelper>().Database;
        var rawFile = await database.GetCollection<BsonDocument>("scans.files").Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        var rawChunk = await database.GetCollection<BsonDocument>("scans.chunks").Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();

        file.Id.Should().Be(id);
        chunk.FilesId.Should().Be(id);
        chunk.Data.Should().Equal(1, 2, 3);
        rawFile["_id"].Should().Be(expectedStoredId(id));
        rawChunk["files_id"].Should().Be(expectedStoredId(id));
        rawChunk["data"].AsBsonBinaryData.SubType.Should().Be(BsonBinarySubType.Binary);
    }

    private void RunIsolated(String isolatedCase)
    {
        var result = IsolatedConventionTestProcess.Run($"{typeof(GridFSFilesIntegrationTests).FullName}.{isolatedCase}", _connectionString);

        result.ExitCode.Should().Be(0, "the isolated case must pass; output:\n{0}\n{1}", result.StandardOutput, result.StandardError);
    }
}

public sealed class CommandlessMismatchMetadata;
