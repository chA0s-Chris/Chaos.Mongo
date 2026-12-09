// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using NUnit.Framework;

public class GridFSUploadStreamTests
{
    [Test]
    public async Task OpenUploadStreamAsync_SynchronousMembers_ThrowOrDoNothing()
    {
        await using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unused");
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        await using var stream = await bucket.OpenUploadStreamAsync("a.txt");

        stream.CanRead.Should().BeFalse();
        stream.CanSeek.Should().BeFalse();
        stream.CanWrite.Should().BeTrue();
        stream.Invoking(s => s.Write([1, 2], 0, 2)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Write(new Byte[] { 1 }.AsSpan())).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.WriteByte(1)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Read(new Byte[1], 0, 1)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Seek(0, SeekOrigin.Begin)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.SetLength(0)).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Position = 0).Should().Throw<NotSupportedException>();
        stream.Invoking(s => s.Flush()).Should().NotThrow();
        await stream.Invoking(s => s.FlushAsync()).Should().NotThrowAsync();
        await stream.Invoking(s => s.ReadAsync(new Byte[1], 0, 1)).Should().ThrowAsync<NotSupportedException>();

        await stream.WriteAsync(new Byte[]
        {
            1,
            2,
            3
        });
        stream.Position.Should().Be(3);
        stream.Length.Should().Be(3);
    }

    [Test]
    public async Task Dispose_BeforeCompletion_ClosesWithoutCleanUpAndLogsAWarning()
    {
        var logger = new RecordingLogger<GridFSBucketProvider>();
        await using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unused",
                                                                    configureServices: services => services.AddSingleton<ILogger<GridFSBucketProvider>>(logger));
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");
        var stream = await bucket.OpenUploadStreamAsync("a.txt");
        await stream.WriteAsync(new Byte[]
        {
            1,
            2,
            3
        });

        // The test covers the synchronous Dispose on purpose.
        // ReSharper disable once MethodHasAsyncOverload
        stream.Dispose();

        stream.CanWrite.Should().BeFalse();
        await stream.Invoking(s => s.WriteAsync(new Byte[] { 1 }).AsTask()).Should().ThrowAsync<ObjectDisposedException>();
        await stream.Invoking(s => s.CompleteAsync()).Should().ThrowAsync<ObjectDisposedException>();
        await stream.Invoking(s => s.AbortAsync()).Should().ThrowAsync<ObjectDisposedException>();
        await stream.DisposeAsync();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("disposed synchronously"));
    }

    [Test]
    public async Task OpenUploadStreamAsync_GeneratedId_IsANewObjectId()
    {
        await using var serviceProvider = GridFSTestServices.Create(GridFSTestServices.UnusedConnectionString, "unused");
        var bucket = serviceProvider.GetRequiredService<IGridFSBucketProvider>().GetBucket<TestMetadata>("bucket");

        await using var first = await bucket.OpenUploadStreamAsync("a.txt");
        await using var second = await bucket.OpenUploadStreamAsync("a.txt");

        first.Id.Should().NotBe(ObjectId.Empty);
        second.Id.Should().NotBe(first.Id);
    }
}
