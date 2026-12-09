// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS;

/// <summary>
/// The base of the exceptions of GridFS buckets.
/// </summary>
public class GridFSException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GridFSException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The optional inner exception.</param>
    public GridFSException(String message, Exception? innerException = null)
        : base(message, innerException) { }
}
