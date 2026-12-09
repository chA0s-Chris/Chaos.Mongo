// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests;

using DotNet.Testcontainers.Images;

/// <summary>
/// Hand-crafted <see cref="IImage"/> that only knows its full name, so a test fully controls the image name that the
/// code under test reports.
/// </summary>
internal sealed class FakeImage : IImage
{
    public FakeImage(String fullName) => FullName = fullName;

    public String Digest => throw new NotSupportedException();
    public String FullName { get; }
    public String Platform => throw new NotSupportedException();
    public String Registry => throw new NotSupportedException();
    public String Repository => throw new NotSupportedException();
    public String Tag => throw new NotSupportedException();

    public String GetHostname() => throw new NotSupportedException();

    public Boolean MatchLatestOrNightly() => throw new NotSupportedException();

    public Boolean MatchVersion(Predicate<String> predicate) => throw new NotSupportedException();

    public Boolean MatchVersion(Predicate<Version> predicate) => throw new NotSupportedException();
}
