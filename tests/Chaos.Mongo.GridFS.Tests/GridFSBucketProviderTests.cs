// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using System.Collections.Concurrent;

public class GridFSBucketProviderTests
{
    [Test]
    public void Constructor_NullArgument_ThrowsArgumentNullException()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var helper = serviceProvider.GetRequiredService<IMongoHelper>();
        var options = new GridFSOptions();
        var cache = new GridFSIndexCache();
        var logger = NullLogger<GridFSBucketProvider>.Instance;

        new Action(() => _ = new GridFSBucketProvider(null!, options, cache, TimeProvider.System, logger)).Should().Throw<ArgumentNullException>();
        new Action(() => _ = new GridFSBucketProvider(helper, null!, cache, TimeProvider.System, logger)).Should().Throw<ArgumentNullException>();
        new Action(() => _ = new GridFSBucketProvider(helper, options, null!, TimeProvider.System, logger)).Should().Throw<ArgumentNullException>();
        new Action(() => _ = new GridFSBucketProvider(helper, options, cache, null!, logger)).Should().Throw<ArgumentNullException>();
        new Action(() => _ = new GridFSBucketProvider(helper, options, cache, TimeProvider.System, null!)).Should().Throw<ArgumentNullException>();
    }

    [Test]
    public void GetBucket_ConcurrentCalls_ReturnOneInstance()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();
        var buckets = new ConcurrentBag<IGridFSBucket<TestMetadata>>();

        SimultaneousCalls.Run(8, () => buckets.Add(provider.GetBucket<TestMetadata>("concurrent")));

        buckets.Distinct().Should().ContainSingle();
    }

    [TestCase("")]
    [TestCase("a$b")]
    [TestCase("a\0b")]
    [TestCase("system")]
    [TestCase("system.files")]
    public void GetBucket_InvalidName_ThrowsArgumentException(String bucketName)
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        provider.Invoking(p => p.GetBucket<TestMetadata>(bucketName)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("bucketName");
        provider.Invoking(p => p.GetBucket<TestMetadata, Guid>(bucketName)).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("bucketName");
    }

    [Test]
    public void GetBucket_RegisteredBucket_UsesItsSettings()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit",
                                                              gridFS => gridFS.WithBucket<TestMetadata>("attachments", bucket => bucket
                                                                                                            .WithChunkSize(1024)
                                                                                                            .WithReadPreference(ReadPreference.SecondaryPreferred)
                                                                                                            .WithReadConcern(ReadConcern.Majority)
                                                                                                            .WithWriteConcern(WriteConcern.W2)));

        var bucket = (GridFSBucket<TestMetadata, ObjectId>)serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();

        foreach (var settings in new[]
                 {
                     bucket.Files.Settings,
                     bucket.Chunks.Settings
                 })
        {
            settings.ReadPreference.Should().Be(ReadPreference.SecondaryPreferred);
            settings.ReadConcern.Should().Be(ReadConcern.Majority);
            settings.WriteConcern.Should().Be(WriteConcern.W2);
        }

        bucket.Context.Options.ChunkSizeBytes.Should().Be(1024);
        bucket.Context.Options.IsRegistered.Should().BeTrue();
    }

    [Test]
    public void GetBucket_RegisteredBucketWithoutSettings_UsesDatabaseSettings()
    {
        const String connectionString = "mongodb://localhost:27017/?readPreference=secondaryPreferred&readConcernLevel=majority&w=majority";
        using var serviceProvider = GridFSTestServices.Create(connectionString, "unit", gridFS => gridFS.WithBucket<TestMetadata>("attachments", null));

        var registered = (GridFSBucket<TestMetadata, ObjectId>)serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();
        var unregistered = (GridFSBucket<OtherMetadata, ObjectId>)serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<OtherMetadata>("other");

        foreach (var bucket in new[]
                 {
                     registered.Context.Options,
                     unregistered.Context.Options
                 })
        {
            bucket.ChunkSizeBytes.Should().Be(261120);
        }

        foreach (var settings in new[]
                 {
                     registered.Files.Settings,
                     registered.Chunks.Settings,
                     unregistered.Files.Settings,
                     unregistered.Chunks.Settings
                 })
        {
            settings.ReadPreference.Should().Be(ReadPreference.SecondaryPreferred);
            settings.ReadConcern.Should().Be(ReadConcern.Majority);
            settings.WriteConcern.Should().Be(WriteConcern.WMajority);
        }

        unregistered.Context.Options.IsRegistered.Should().BeFalse();
    }

    [Test]
    public void GetBucket_RegisteredGuidBucket_ResolvesOnlyItsTypePair()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit",
                                                              gridFS => gridFS.WithBucket<TestMetadata, Guid>("scans", null));

        var injected = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata, Guid>>();

        injected.Should().BeSameAs(serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata, Guid>("scans"));
        serviceProvider.GetService<IGridFSBucket<TestMetadata>>().Should().BeNull();
    }

    [Test]
    public void GetBucket_RegisteredNameWithOtherTypeArguments_ThrowsInvalidOperationException()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit",
                                                              gridFS => gridFS.WithBucket<TestMetadata>("attachments", null));
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        provider.Invoking(p => p.GetBucket<OtherMetadata>("attachments")).Should().Throw<InvalidOperationException>().WithMessage("*'attachments'*");
        provider.Invoking(p => p.GetBucket<TestMetadata, Guid>("attachments")).Should().Throw<InvalidOperationException>().WithMessage("*'attachments'*");
    }

    [Test]
    public void GetBucket_RegisteredObjectIdBucket_ReturnsOneInstanceForEveryForm()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit",
                                                              gridFS => gridFS.WithBucket<TestMetadata, ObjectId>("attachments", null));
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var injected = serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata>>();

        injected.Should().BeSameAs(serviceProvider.GetRequiredService<IGridFSBucket<TestMetadata, ObjectId>>());
        injected.Should().BeSameAs(provider.GetBucket<TestMetadata>("attachments"));
        injected.Should().BeSameAs(provider.GetBucket<TestMetadata, ObjectId>("attachments"));
        injected.BucketName.Should().Be("attachments");
    }

    [Test]
    public void GetBucket_UnregisteredName_UsesCollectionsOfTheBucketName()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var bucket = (GridFSBucket<TestMetadata, String>)provider.GetBucket<TestMetadata, String>("scratch");

        bucket.Files.CollectionNamespace.FullName.Should().Be("unit.scratch.files");
        bucket.Chunks.CollectionNamespace.FullName.Should().Be("unit.scratch.chunks");
    }

    [Test]
    public void GetBucket_UnregisteredNameWithSeveralTypeArguments_ReturnsOneInstancePerTypePair()
    {
        using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unit");
        var provider = serviceProvider.GetRequiredService<IGridFSBucketProvider>();

        var objectIdBucket = provider.GetBucket<TestMetadata>("scratch");
        var guidBucket = provider.GetBucket<TestMetadata, Guid>("scratch");
        var otherBucket = provider.GetBucket<OtherMetadata>("scratch");

        objectIdBucket.Should().BeSameAs(provider.GetBucket<TestMetadata, ObjectId>("scratch"));
        guidBucket.Should().BeSameAs(provider.GetBucket<TestMetadata, Guid>("scratch"));
        new Object[]
        {
            objectIdBucket,
            guidBucket,
            otherBucket
        }.Distinct().Should().HaveCount(3);
    }
}
