// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Driver;

/// <summary>
/// The transaction state of a session when a stream was opened: whether it was in a transaction and, if so, that
/// transaction's number.
/// </summary>
internal readonly record struct GridFSTransactionState(Boolean HasSession, Boolean InTransaction, Int64 TransactionNumber)
{
    /// <summary>
    /// Captures the transaction state of <paramref name="session"/>, or an unbound state without a session.
    /// </summary>
    public static GridFSTransactionState Capture(IClientSessionHandle? session)
    {
        if (session is null)
            return default;

        return session.IsInTransaction
            ? new GridFSTransactionState(true, true, session.WrappedCoreSession.CurrentTransaction.TransactionNumber)
            : new GridFSTransactionState(true, false, 0);
    }

    /// <summary>
    /// Returns whether the transaction state of <paramref name="session"/> differs from this captured state, for example
    /// because the transaction was aborted or committed, or another transaction was started. A disposed session counts
    /// as changed, because its transaction state can no longer be read.
    /// </summary>
    public Boolean HasChanged(IClientSessionHandle? session)
    {
        if (!HasSession)
            return false;

        try
        {
            return Capture(session) != this;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }
}
