// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

/// <summary>
/// A clock that runs <see cref="Callback"/> before it returns the time, so a test can act at the moment an operation
/// reads the clock.
/// </summary>
public sealed class CallbackTimeProvider : TimeProvider
{
    public Action? Callback { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        Callback?.Invoke();
        return base.GetUtcNow();
    }
}
