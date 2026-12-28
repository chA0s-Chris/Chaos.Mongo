// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

internal static class OutboxPayloads
{
    /// <summary>
    /// Copies the payloads, so that they are enumerated only once, and rejects null elements.
    /// </summary>
    /// <param name="payloads">The payloads to copy.</param>
    /// <returns>The payloads in their original order.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="payloads"/> contains a null payload.</exception>
    public static IReadOnlyList<TPayload> CopyValidated<TPayload>(IEnumerable<TPayload> payloads)
        where TPayload : class
    {
        var copy = payloads.ToArray();
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        // Nothing enforces the annotation for the elements of the caller's collection.
        var nullIndex = Array.FindIndex(copy, static payload => payload is null);
        if (nullIndex >= 0)
        {
            throw new ArgumentException($"The payload at index {nullIndex} is null.", nameof(payloads));
        }

        return copy;
    }
}
