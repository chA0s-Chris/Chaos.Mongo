// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests;

using Chaos.Mongo.TestSupport;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using NUnit.Framework;

public class ContainerStartDiagnosticsTests
{
    [Test]
    public async Task StartWithDiagnosticsAsync_ContainerNeverCreated_ReportsOriginalFailure()
    {
        // Arrange
        // Docker is unreachable here, so the start fails before Docker creates the container, the way a refused image
        // pull does.
        var container = new ContainerBuilder(MongoDbTestImages.Primary)
                        .WithDockerEndpoint($"unix:///{Guid.NewGuid():N}/docker.sock")
                        .WithCleanUp(false)
                        .Build();

        // Act
        var act = () => container.StartWithDiagnosticsAsync();

        // Assert
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        var inner = thrown.WithInnerException<Exception>().Which;
        thrown.Which.Message.Should()
              .Contain(MongoDbTestImages.Primary)
              .And.Contain(inner.Message)
              .And.Contain("has no state for the container");
    }
}
