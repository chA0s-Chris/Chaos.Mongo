// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using NUnit.Framework;

public class ContainerStartDiagnosticsTests
{
    [Test]
    public async Task StartWithDiagnosticsAsync_ContainerExitedDuringStart_ReportsNameExitCodeAndLastOutput()
    {
        // Arrange
        var startFailure = new InvalidOperationException("Docker API responded with status code=Conflict.");
        var container = new FailingToStartContainer(new FakeImage(MongoDbTestImages.Primary), startFailure)
        {
            CreatedName = "mongo-under-test",
            ExitCode = 14,
            StandardOutput = String.Join('\n', Enumerable.Range(1, 50).Select(line => $"output line {line:D2}")),
            StandardError = "error line"
        };

        // Act
        var act = () => container.StartWithDiagnosticsAsync();

        // Assert
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.InnerException.Should().BeSameAs(startFailure);
        thrown.Which.Message.Should()
              .Contain(MongoDbTestImages.Primary)
              .And.Contain(startFailure.Message)
              .And.Contain("Container: mongo-under-test. Exit code: 14.")
              .And.Contain("output line 11")
              .And.Contain("output line 50")
              .And.NotContain("output line 10")
              .And.Contain("error line");
    }

    [Test]
    public async Task StartWithDiagnosticsAsync_ContainerNeverCreated_ReportsOriginalFailure()
    {
        // Arrange
        var pullFailure = new InvalidOperationException("Docker API responded with status code=TooManyRequests.");
        var container = new FailingToStartContainer(new FakeImage(MongoDbTestImages.Primary), pullFailure);

        // Act
        var act = () => container.StartWithDiagnosticsAsync();

        // Assert
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.InnerException.Should().BeSameAs(pullFailure);
        thrown.Which.Message.Should()
              .Contain(MongoDbTestImages.Primary)
              .And.Contain(pullFailure.Message)
              .And.Contain("has no state for the container");
    }

    [Test]
    public async Task StartWithDiagnosticsAsync_StateUnreadable_ReportsNameAndOriginalFailure()
    {
        // Arrange
        var startFailure = new InvalidOperationException("Docker API responded with status code=Conflict.");
        var container = new FailingToStartContainer(new FakeImage(MongoDbTestImages.Primary), startFailure)
        {
            CreatedName = "mongo-under-test",
            ExitCodeFailure = new InvalidOperationException("No such container: mongo-under-test.")
        };

        // Act
        var act = () => container.StartWithDiagnosticsAsync();

        // Assert
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.InnerException.Should().BeSameAs(startFailure);
        thrown.Which.Message.Should()
              .Contain(startFailure.Message)
              .And.Contain("Container: mongo-under-test. Its state could not be read: No such container: mongo-under-test.");
    }
}
