// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

/// <summary>
/// Signals from inside the transaction delegate to the <see cref="EventStreamAppendEngine"/> that the read model of a
/// stream was rebuilt or removed after the append loaded it. Never exposed to callers. It is a type of its own, because
/// <c>onBeforeCommit</c> callbacks can throw a <see cref="Errors.MongoConcurrencyException"/> that must not be retried.
/// </summary>
internal sealed class ReadModelReplacedException : Exception
{
    public ReadModelReplacedException(EventStreamAppend stream)
        : base("The read model was rebuilt or removed after the append loaded it.") => Stream = stream;

    public EventStreamAppend Stream { get; }
}
