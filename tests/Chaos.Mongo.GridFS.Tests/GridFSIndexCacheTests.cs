// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using FluentAssertions;
using NUnit.Framework;

public class GridFSIndexCacheTests
{
    [Test]
    public void Invalidate_AfterRecord_ForgetsTheStateAndRaisesTheGeneration()
    {
        var cache = new GridFSIndexCache();
        cache.TryRecord("db", "bucket", cache.GetGeneration("db", "bucket"), new GridFSIndexState(true));

        cache.Invalidate("db", "bucket");

        cache.TryGet("db", "bucket").Should().BeNull();
        cache.GetGeneration("db", "bucket").Should().Be(1);
    }

    [Test]
    public void TryGet_UncheckedBucket_ReturnsNull()
        => new GridFSIndexCache().TryGet("db", "bucket").Should().BeNull();

    [Test]
    public void TryRecord_CurrentGeneration_RecordsTheState()
    {
        var cache = new GridFSIndexCache();

        var recorded = cache.TryRecord("db", "bucket", cache.GetGeneration("db", "bucket"), new GridFSIndexState(false));

        recorded.Should().BeTrue();
        cache.TryGet("db", "bucket").Should().Be(new GridFSIndexState(false));
        cache.TryGet("db", "other").Should().BeNull();
        cache.TryGet("other", "bucket").Should().BeNull();
    }

    [Test]
    public void TryRecord_LazyCheckOverlappingAnExplicitCheck_CannotReplaceTheExplicitResult()
    {
        var cache = new GridFSIndexCache();
        var lazyGeneration = cache.GetGeneration("db", "bucket");
        var explicitGeneration = cache.GetGeneration("db", "bucket");

        var explicitRecorded = cache.TryRecordAndSupersede("db", "bucket", explicitGeneration, new GridFSIndexState(true));
        var lazyRecorded = cache.TryRecord("db", "bucket", lazyGeneration, new GridFSIndexState(false));

        explicitRecorded.Should().BeTrue();
        lazyRecorded.Should().BeFalse();
        cache.TryGet("db", "bucket").Should().Be(new GridFSIndexState(true));
    }

    [Test]
    public void TryRecordAndSupersede_GenerationChangedSinceTheCheckStarted_DoesNotRecord()
    {
        var cache = new GridFSIndexCache();
        var generation = cache.GetGeneration("db", "bucket");
        cache.Invalidate("db", "bucket");

        var recorded = cache.TryRecordAndSupersede("db", "bucket", generation, new GridFSIndexState(true));

        recorded.Should().BeFalse();
        cache.TryGet("db", "bucket").Should().BeNull();
        cache.GetGeneration("db", "bucket").Should().Be(1);
    }

    [Test]
    public void TryRecord_GenerationChangedSinceTheCheckStarted_DoesNotRecord()
    {
        var cache = new GridFSIndexCache();
        var generation = cache.GetGeneration("db", "bucket");
        cache.Invalidate("db", "bucket");

        var recorded = cache.TryRecord("db", "bucket", generation, new GridFSIndexState(true));

        recorded.Should().BeFalse();
        cache.TryGet("db", "bucket").Should().BeNull();
    }
}
