// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// Thrown when a GridFS file changed or was deleted while a full read of it ran: its <c>uploadDate</c>, <c>length</c> or <c>chunkSize</c> differ from the files document the read
/// started with.
/// </summary>
public sealed class GridFSFileChangedException : GridFSException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GridFSFileChangedException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public GridFSFileChangedException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
