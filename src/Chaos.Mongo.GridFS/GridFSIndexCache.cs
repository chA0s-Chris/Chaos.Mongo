// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using System.Collections.Concurrent;

/// <summary>
/// Remembers, per database and bucket name, which buckets had their indexes checked in this service provider and
/// whether a non-partial unique chunks index exists.
/// </summary>
/// <remarks>
/// Each entry carries a generation. A check reads the generation before it starts and records its result only if the
/// generation is unchanged, so a result that overlaps an invalidation, for example a drop, is not recorded.
/// </remarks>
internal sealed class GridFSIndexCache
{
    private readonly ConcurrentDictionary<(String Database, String Bucket), Entry> _entries = new();

    /// <summary>
    /// Returns the current generation of the bucket's entry.
    /// </summary>
    public Int64 GetGeneration(String databaseName, String bucketName)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            return entry.Generation;
        }
    }

    /// <summary>
    /// Returns the gate for lazy checks in the current generation. A new generation gets a new gate so an obsolete
    /// check cannot delay the first check after an explicit refresh or drop.
    /// </summary>
    public (Int64 Generation, SemaphoreSlim Gate) GetLazyCheckGate(String databaseName, String bucketName)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            return (entry.Generation, entry.LazyCheckGate);
        }
    }

    /// <summary>
    /// Raises the generation of the bucket's entry and forgets its recorded state, so the next check runs again.
    /// </summary>
    public void Invalidate(String databaseName, String bucketName)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            entry.AdvanceGeneration();
            entry.ExplicitlyRefreshed = false;
            entry.State = null;
        }
    }

    /// <summary>
    /// Records the lazy result if the generation is unchanged. An explicit refresh supplies its current result instead.
    /// Drop invalidation leaves the cache empty for the next operation.
    /// </summary>
    /// <returns>The state to use, or <c>null</c> if the explicit refresh found a pending build and a recheck is needed.</returns>
    public GridFSIndexState? ResolveLazyCheckResult(String databaseName, String bucketName, Int64 generation, GridFSIndexState state)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            if (entry.Generation != generation)
                return entry.State is null && !entry.ExplicitlyRefreshed ? state : entry.State;

            entry.State = state;
            return state;
        }
    }

    /// <summary>
    /// Returns the recorded state of the bucket, or <c>null</c> when it has not been checked since the last
    /// invalidation.
    /// </summary>
    public GridFSIndexState? TryGet(String databaseName, String bucketName)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            return entry.State;
        }
    }

    /// <summary>
    /// Records <paramref name="state"/> and raises the generation if the generation still equals
    /// <paramref name="generation"/>, so no check that started earlier can record its older result afterwards.
    /// </summary>
    /// <returns><c>true</c> when the state was recorded.</returns>
    public Boolean TryRecordAndSupersede(String databaseName, String bucketName, Int64 generation, GridFSIndexState state)
    {
        var entry = GetEntry(databaseName, bucketName);
        lock (entry)
        {
            if (entry.Generation != generation)
                return false;

            entry.AdvanceGeneration();
            entry.ExplicitlyRefreshed = true;
            entry.State = state;
            return true;
        }
    }

    private Entry GetEntry(String databaseName, String bucketName)
        => _entries.GetOrAdd((databaseName, bucketName), static _ => new Entry());

    private sealed class Entry
    {
        public Boolean ExplicitlyRefreshed;
        public Int64 Generation;
        public SemaphoreSlim LazyCheckGate = new(1, 1);
        private GridFSIndexState? _state;

        public GridFSIndexState? State
        {
            get => _state;
            set => _state = value is { HasPendingUniqueChunksIndex: true } ? null : value;
        }

        public void AdvanceGeneration()
        {
            Generation++;
            LazyCheckGate = new SemaphoreSlim(1, 1);
        }
    }
}

/// <summary>
/// The result of an index check of a GridFS bucket.
/// </summary>
/// <param name="HasUniqueChunksIndex">Whether a non-partial unique index on <c>{ files_id: 1, n: 1 }</c> exists.</param>
internal sealed record GridFSIndexState(Boolean HasUniqueChunksIndex)
{
    /// <summary>
    /// Whether a matching unique index is still building and its result needs to be checked again.
    /// </summary>
    public Boolean HasPendingUniqueChunksIndex { get; init; }
}
