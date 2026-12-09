// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// Thrown when a GridFS file fails validation: its files document has an invalid <c>length</c> or <c>chunkSize</c>, or a chunk is missing, extra, out of order or has the wrong size
/// or type.
/// </summary>
public sealed class GridFSCorruptFileException : GridFSException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GridFSCorruptFileException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public GridFSCorruptFileException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
