// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Integrity;

/// <summary>
/// Describes how an event was sealed into its stream's hash chain.
/// </summary>
/// <remarks>
/// This enum is persisted in MongoDB as a string, so its member names (<see cref="Append"/> and
/// <see cref="Retroactive"/>) are part of the storage contract and must not be renamed. Inside the hash chain itself,
/// the seal mode uses a separate, fixed <c>0x01</c>/<c>0x02</c> byte encoding that is independent of the enum's
/// member names.
/// </remarks>
public enum IntegritySealMode
{
    /// <summary>
    /// The event was sealed while it was appended.
    /// </summary>
    Append,

    /// <summary>
    /// The event was sealed after it had been stored without integrity data.
    /// </summary>
    Retroactive
}
