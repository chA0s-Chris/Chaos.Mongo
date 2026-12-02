// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

/// <summary>
/// The metadata of most test files.
/// </summary>
public sealed class TestMetadata
{
    public String? Customer { get; set; }

    public Int32 Revision { get; set; }
}

/// <summary>
/// A second metadata type, for tests that need a type pair that no other bucket uses.
/// </summary>
public sealed class OtherMetadata
{
    public String? Label { get; set; }
}
