// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using MongoDB.Driver;
using MongoDB.Driver.Core;

/// <summary>
/// Distinguishes errors that affect a whole store from errors of a single stream.
/// </summary>
internal static class StoreWideError
{
    private const Int32 UnauthorizedCode = 13;
    private const String UnknownCommitResultLabel = "UnknownTransactionCommitResult";

    /// <summary>
    /// Gets a value indicating whether an error of the driver would also occur for other streams, or leaves the
    /// outcome of a commit unknown or not replicated as requested. The caller must rule out before that code of the
    /// application threw the exception, because it can use the same types.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns><c>true</c> when the error is not limited to one stream; otherwise <c>false</c>.</returns>
    public static Boolean Matches(Exception exception)
        => exception switch
        {
            // The driver can wrap the last error of a transaction in a TimeoutException when its retries run out. A
            // TimeoutException of its own means that no server or connection was available.
            TimeoutException { InnerException: MongoException inner } => Matches(inner),
            TimeoutException => true,
            MongoConnectionException or MongoProxyConnectionException or MongoClientException => true,
            MongoNotPrimaryException or MongoNodeIsRecoveringException => true,
            MongoCommandException { Code: UnauthorizedCode } => true,

            // The commit was applied, but not replicated as requested. The label is missing if that is impossible.
            MongoWriteConcernException => true,
            MongoException error => error.HasErrorLabel(UnknownCommitResultLabel),
            _ => false
        };
}
