// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

using MongoDB.Driver;

/// <summary>
/// Whether a session is in a transaction and the number of the latest transaction still exposed by the driver.
/// </summary>
internal readonly record struct GridFSTransactionState(Boolean HasSession, Boolean InTransaction, Int64? TransactionNumber)
{
    /// <summary>
    /// Captures the transaction state of <paramref name="session"/>, or an unbound state without a session.
    /// </summary>
    public static GridFSTransactionState Capture(IClientSessionHandle? session)
    {
        if (session is null)
            return default;

        return new GridFSTransactionState(true, session.IsInTransaction, session.WrappedCoreSession.CurrentTransaction?.TransactionNumber);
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
            var current = Capture(session);
            // Ordinary commands can clear the driver's completed transaction. A different transaction number that is
            // still available identifies an intervening transaction, even if it ended before this check.
            return !current.HasSession || current.InTransaction != InTransaction ||
                   ((InTransaction || current.TransactionNumber.HasValue) && current.TransactionNumber != TransactionNumber);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }
}
