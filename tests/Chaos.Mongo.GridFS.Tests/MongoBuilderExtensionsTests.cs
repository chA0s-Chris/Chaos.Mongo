// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using Chaos.Mongo.Configuration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;

public class MongoBuilderExtensionsTests
{
    [Test]
    public void WithBucket_ChunkSizeAtLimits_IsAccepted()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("smallest", bucket => bucket.WithChunkSize(1))
                                                                        .WithBucket<OtherMetadata>("largest", bucket => bucket.WithChunkSize(15 * 1024 * 1024)));

        act.Should().NotThrow();
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase((15 * 1024 * 1024) + 1)]
    public void WithBucket_ChunkSizeOutOfRange_ThrowsArgumentOutOfRangeException(Int32 chunkSize)
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("files", bucket => bucket.WithChunkSize(chunkSize)));

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("chunkSizeBytes");
    }

    [Test]
    public void WithBucket_DuplicateName_ThrowsInvalidOperationException()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("files")
                                                                        .WithBucket<OtherMetadata>("files"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*'files'*already registered*");
    }

    [TestCase("")]
    [TestCase("a$b")]
    [TestCase("a\0b")]
    [TestCase("system")]
    [TestCase("system.files")]
    public void WithBucket_InvalidName_ThrowsArgumentException(String bucketName)
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>(bucketName));

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("bucketName");
    }

    [Test]
    public void WithBucket_NullName_ThrowsArgumentNullException()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>(null!));

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("bucketName");
    }

    [Test]
    public void WithBucket_NullConfigure_ThrowsArgumentNullException()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("a", null!));

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("configure");
    }

    [Test]
    public void WithBucket_NullSettings_ThrowArgumentNullException()
    {
        var builder = CreateMongoBuilder();

        builder.Invoking(b => b.WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("a", bucket => bucket.WithReadConcern(null!))))
               .Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("readConcern");
        CreateMongoBuilder().Invoking(b => b.WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("a", bucket => bucket.WithReadPreference(null!))))
                            .Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("readPreference");
        CreateMongoBuilder().Invoking(b => b.WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("a", bucket => bucket.WithWriteConcern(null!))))
                            .Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("writeConcern");
    }

    [TestCase(true, "first", "*'first'*already registered*")]
    [TestCase(false, "second", "*'second'*already registered for the bucket 'first'*")]
    public void WithBucket_NestedDuplicate_ThrowsAndReleasesThePendingRegistration(Boolean sameName, String name, String error)
    {
        var builder = CreateMongoBuilder();
        builder.WithGridFS(gridFS =>
        {
            var register = () => gridFS.WithBucket<TestMetadata>("first", _ =>
            {
                if (sameName)
                    gridFS.WithBucket<OtherMetadata>(name);
                else
                    gridFS.WithBucket<TestMetadata>(name);
            });

            register.Should().Throw<InvalidOperationException>().WithMessage(error);
            gridFS.WithBucket<TestMetadata>("first");
        });

        using var services = builder.Services.BuildServiceProvider();
        services.GetServices<IGridFSBucket<TestMetadata>>().Should().ContainSingle()
                .Which.BucketName.Should().Be("first");
    }

    [Test]
    public void WithBucket_SameTypePairTwice_ThrowsInvalidOperationException()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("first")
                                                                        .WithBucket<TestMetadata, ObjectId>("second"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*'second'*already registered for the bucket 'first'*");
    }

    [Test]
    public void WithBucket_SameMetadataWithOtherFileIdType_IsAccepted()
    {
        var act = () => CreateMongoBuilder().WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("first")
                                                                        .WithBucket<TestMetadata, Guid>("second"));

        act.Should().NotThrow();
    }

    [TestCase(true, null, true)]
    [TestCase(true, false, false)]
    [TestCase(false, null, false)]
    [TestCase(false, true, true)]
    public void WithGridFS_AutomaticIndexCreation_RegistersConfiguratorOnlyWhenEnabled(Boolean global, Boolean? bucketSetting, Boolean expected)
    {
        var builder = CreateMongoBuilder();

        builder.WithGridFS(gridFS => gridFS.WithAutomaticIndexCreation(global)
                                           .WithBucket<TestMetadata>("files", bucket =>
                                           {
                                               if (bucketSetting is { } enabled)
                                                   bucket.WithAutomaticIndexCreation(enabled);
                                           }));

        using var serviceProvider = builder.Services.BuildServiceProvider();
        serviceProvider.GetServices<IMongoConfigurator>().OfType<GridFSBucketConfigurator>().Should().HaveCount(expected ? 1 : 0);
    }

    [Test]
    public void WithGridFS_CalledTwice_ThrowsInvalidOperationException()
    {
        var builder = CreateMongoBuilder().WithGridFS();

        var act = () => builder.WithGridFS(gridFS => gridFS.WithBucket<TestMetadata>("files"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Test]
    public void WithGridFS_NestedRegistration_ThrowsAndReleasesThePendingRegistration()
    {
        var builder = CreateMongoBuilder();
        var register = () => builder.WithGridFS(_ => builder.WithGridFS());

        register.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
        builder.WithGridFS();

        using var services = builder.Services.BuildServiceProvider();
        services.GetServices<IGridFSBucketProvider>().Should().ContainSingle();
    }

    [Test]
    public void WithGridFS_NullBuilder_ThrowsArgumentNullException()
    {
        var act = () => MongoBuilderExtensions.WithGridFS(null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("builder");
    }

    [Test]
    public void WithGridFS_WithoutConfigure_ResolvesUnregisteredBuckets()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");

        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("anything");

        bucket.BucketName.Should().Be("anything");
        serviceProvider.GetServices<IMongoConfigurator>().OfType<GridFSBucketConfigurator>().Should().BeEmpty();
    }

    [Test]
    public async Task GridFSBucketConfigurator_NullHelper_ThrowsArgumentNullException()
    {
        var configurator = new GridFSBucketConfigurator(_ => Task.CompletedTask);

        var act = () => configurator.ConfigureAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Test]
    public void GridFSBucketConfigurator_NullCallback_ThrowsArgumentNullException()
    {
        var act = () => new GridFSBucketConfigurator(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private static MongoBuilder CreateMongoBuilder()
        => new ServiceCollection().AddMongo(MongoUrl.Create(GridFSTestServices.UnusedConnectionString), "unit");
}
