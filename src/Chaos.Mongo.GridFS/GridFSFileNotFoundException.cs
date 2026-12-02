// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// Thrown when a GridFS file, or the requested revision of a file name, does not exist.
/// </summary>
public sealed class GridFSFileNotFoundException : GridFSException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GridFSFileNotFoundException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public GridFSFileNotFoundException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
