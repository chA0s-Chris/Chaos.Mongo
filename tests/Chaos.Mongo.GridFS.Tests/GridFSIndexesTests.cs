// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver.Core.Clusters;
using NUnit.Framework;

public class GridFSIndexesTests
{
    [TestCase(ClusterType.Sharded, false, false, "example", true)]
    [TestCase(ClusterType.LoadBalanced, false, false, "example", true)]
    [TestCase(ClusterType.Standalone, true, false, "example", true)]
    [TestCase(ClusterType.ReplicaSet, false, true, "example", true)]
    [TestCase(ClusterType.ReplicaSet, false, false, "local", true)]
    [TestCase(ClusterType.ReplicaSet, false, false, "example", false)]
    public void NeedsReadinessHint_DeploymentOptions_SelectsExpectedReadinessCheck(ClusterType clusterType,
                                                                                   Boolean isStandalone,
                                                                                   Boolean isStrict,
                                                                                   String databaseName,
                                                                                   Boolean expected)
        => GridFSIndexes.NeedsReadinessHint(clusterType, isStandalone, isStrict, databaseName).Should().Be(expected);

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadChunkIndexCursorAsync_InterruptedGetMore_ClosesTheLatestCursorAndPreservesTheError(Boolean cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        Exception originalError = cancel ? new OperationCanceledException(cancellationToken) : new IOException("getMore failed.");
        var commands = new List<(BsonDocument Command, CancellationToken Token)>();
        var cursor = new BsonDocument
        {
            { "id", new BsonInt64(17) },
            { "firstBatch", new BsonArray() }
        };

        var read = () => GridFSIndexes.ReadChunkIndexCursorAsync(cursor, "fs.chunks", RunCommandAsync, NullLogger.Instance, cancellationToken);

        (await read.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(originalError);
        commands.Should().HaveCount(3);
        commands[0].Command["getMore"].AsInt64.Should().Be(17);
        commands[1].Command["getMore"].AsInt64.Should().Be(29);
        commands[2].Command.Equals(new BsonDocument
        {
            { "killCursors", "fs.chunks" },
            {
                "cursors", new BsonArray
                {
                    29L
                }
            }
        }).Should().BeTrue();
        commands[2].Token.Should().NotBe(cancellationToken);

        Task<BsonDocument> RunCommandAsync(BsonDocument command, CancellationToken token)
        {
            commands.Add((command, token));
            if (commands.Count == 1)
            {
                return Task.FromResult(new BsonDocument("cursor", new BsonDocument
                {
                    { "id", new BsonInt64(29) },
                    { "nextBatch", new BsonArray() }
                }));
            }

            if (commands.Count == 3)
                return Task.FromException<BsonDocument>(new IOException("killCursors failed."));

            if (cancel)
                // The awaited cursor reader calls this before the test disposes the cancellation source.
                // ReSharper disable once AccessToDisposedClosure
                cancellation.Cancel();
            return Task.FromException<BsonDocument>(originalError);
        }
    }
}
