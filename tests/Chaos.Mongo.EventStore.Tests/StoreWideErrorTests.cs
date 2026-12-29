// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests;

using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using NUnit.Framework;
using System.Net;

public class StoreWideErrorTests
{
    private static readonly ConnectionId Connection = new(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));

    [TestCaseSource(nameof(GetErrorsOfOneStream))]
    public void Matches_ErrorOfOneStream_ReturnsFalse(Exception exception) => StoreWideError.Matches(exception).Should().BeFalse();

    [TestCaseSource(nameof(GetStoreWideErrors))]
    public void Matches_StoreWideError_ReturnsTrue(Exception exception) => StoreWideError.Matches(exception).Should().BeTrue();

    private static MongoCommandException CreateCommandException(Int32 code)
        => new(Connection, "failed", new BsonDocument("find", "events"), new BsonDocument("code", code));

    private static IEnumerable<TestCaseData> GetErrorsOfOneStream()
    {
        yield return Named("transaction lifetime exceeded", CreateCommandException(251));
        yield return Named("retries exhausted after a conflict", new TimeoutException("retries", CreateCommandException(112)));
        yield return Named("operation exceeded its time limit", new MongoExecutionTimeoutException(Connection, "slow"));
        yield return Named("unreadable event", new FormatException("unreadable"));
        yield return Named("cancellation of something else", new OperationCanceledException());
    }

    private static IEnumerable<TestCaseData> GetStoreWideErrors()
    {
        yield return Named("lost connection", new MongoConnectionException(Connection, "lost"));
        yield return Named("failed authentication", new MongoAuthenticationException(Connection, "denied"));
        yield return Named("failed proxy", new MongoProxyConnectionException("proxy", new IOException("lost")));
        yield return Named("wrong configuration", new MongoConfigurationException("wrong"));
        yield return Named("no primary", new MongoNotPrimaryException(Connection, new BsonDocument(), new BsonDocument()));
        yield return Named("recovering server", new MongoNodeIsRecoveringException(Connection, new BsonDocument(), new BsonDocument()));
        yield return Named("no server available", new TimeoutException("server selection"));
        yield return Named("missing permission", CreateCommandException(13));
        yield return Named("impossible write concern",
                           new MongoWriteConcernException(Connection, "failed", new WriteConcernResult(new BsonDocument("code", 100))));
        yield return Named("retries exhausted after a lost connection",
                           new TimeoutException("retries", new MongoConnectionException(Connection, "lost")));

        var unknownCommit = CreateCommandException(64);
        unknownCommit.AddErrorLabel("UnknownTransactionCommitResult");
        yield return Named("unknown commit", unknownCommit);
        yield return Named("unknown commit after retries", new TimeoutException("retries", unknownCommit));
    }

    private static TestCaseData Named(String name, Exception exception) => new TestCaseData(exception).SetArgDisplayNames(name);
}
