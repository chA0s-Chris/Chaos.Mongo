// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Tests;

using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Logging;

/// <summary>
/// Hand-crafted <see cref="IContainer"/> whose <see cref="StartAsync"/> throws the given exception. By default, Docker
/// never created the container, the way a refused image pull does: it has no state and reading <see cref="Name"/>
/// throws, as for a real container. With <see cref="CreatedName"/> set, Docker created the container and it exited
/// during its start.
/// </summary>
internal sealed class FailingToStartContainer : IContainer
{
    private readonly Exception _startFailure;

    public FailingToStartContainer(IImage image, Exception startFailure)
    {
        Image = image;
        _startFailure = startFailure;
    }

    public event EventHandler? Created
    {
        add { }
        remove { }
    }

    public event EventHandler? Creating
    {
        add { }
        remove { }
    }

    public event EventHandler? Paused
    {
        add { }
        remove { }
    }

    public event EventHandler? Pausing
    {
        add { }
        remove { }
    }

    public event EventHandler? Started
    {
        add { }
        remove { }
    }

    public event EventHandler? Starting
    {
        add { }
        remove { }
    }

    public event EventHandler? Stopped
    {
        add { }
        remove { }
    }

    public event EventHandler? Stopping
    {
        add { }
        remove { }
    }

    public event EventHandler? Unpaused
    {
        add { }
        remove { }
    }

    public event EventHandler? Unpausing
    {
        add { }
        remove { }
    }

    /// <summary>The name of a container that Docker created; <c>null</c> for one it never created.</summary>
    public String? CreatedName { get; init; }

    public Int64 ExitCode { get; init; }

    /// <summary>The exception that reading the exit code throws, such as after Docker removed the container.</summary>
    public Exception? ExitCodeFailure { get; init; }

    public String StandardError { get; init; } = String.Empty;

    public String StandardOutput { get; init; } = String.Empty;

    public DateTime CreatedTime => throw new NotSupportedException();
    public TestcontainersHealthStatus Health => throw new NotSupportedException();
    public Int64 HealthCheckFailingStreak => throw new NotSupportedException();
    public String Hostname => throw new NotSupportedException();
    public String Id => throw new NotSupportedException();
    public IImage Image { get; }
    public String IpAddress => throw new NotSupportedException();
    public ILogger Logger => throw new NotSupportedException();
    public String MacAddress => throw new NotSupportedException();
    public String Name => CreatedName ?? throw new InvalidOperationException("The container was never created, so it has no name.");
    public DateTime PausedTime => throw new NotSupportedException();
    public DateTime StartedTime => throw new NotSupportedException();
    public TestcontainersStates State => CreatedName is null ? TestcontainersStates.Undefined : TestcontainersStates.Exited;
    public DateTime StoppedTime => throw new NotSupportedException();
    public DateTime UnpausedTime => throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public String GetConnectionString(ConnectionMode connectionMode = ConnectionMode.Host) => throw new NotSupportedException();

    public String GetConnectionString(String name, ConnectionMode connectionMode = ConnectionMode.Host) => throw new NotSupportedException();

    public Task ConnectAsync(INetwork network, CancellationToken ct = default) => throw new NotSupportedException();

    public Task ConnectAsync(String networkName, CancellationToken ct = default) => throw new NotSupportedException();

    public Task CopyAsync(Byte[] fileContent,
                          String filePath,
                          UInt32 uid = 0,
                          UInt32 gid = 0,
                          UnixFileModes fileMode = Unix.FileMode644,
                          CancellationToken ct = default) => throw new NotSupportedException();

    public Task CopyAsync(DirectoryInfo source,
                          String target,
                          UInt32 uid = 0,
                          UInt32 gid = 0,
                          UnixFileModes fileMode = Unix.FileMode644,
                          CancellationToken ct = default) => throw new NotSupportedException();

    public Task CopyAsync(FileInfo source,
                          String target,
                          UInt32 uid = 0,
                          UInt32 gid = 0,
                          UnixFileModes fileMode = Unix.FileMode644,
                          CancellationToken ct = default) => throw new NotSupportedException();

    public Task CopyAsync(String source,
                          String target,
                          UInt32 uid = 0,
                          UInt32 gid = 0,
                          UnixFileModes fileMode = Unix.FileMode644,
                          CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ExecResult> ExecAsync(IList<String> command, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Int64> GetExitCodeAsync(CancellationToken ct = default)
        => ExitCodeFailure is null ? Task.FromResult(ExitCode) : Task.FromException<Int64>(ExitCodeFailure);

    public Task<(String Stdout, String Stderr)> GetLogsAsync(DateTime since = default,
                                                             DateTime until = default,
                                                             Boolean timestampsEnabled = true,
                                                             CancellationToken ct = default)
        => Task.FromResult((StandardOutput, StandardError));

    public UInt16 GetMappedPublicPort() => throw new NotSupportedException();

    public UInt16 GetMappedPublicPort(Int32 containerPort) => throw new NotSupportedException();

    public UInt16 GetMappedPublicPort(String containerPort) => throw new NotSupportedException();

    public IReadOnlyDictionary<UInt16, UInt16> GetMappedPublicPorts() => throw new NotSupportedException();

    public Task PauseAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public Task<Byte[]> ReadFileAsync(String filePath, CancellationToken ct = default) => throw new NotSupportedException();

    public Task StartAsync(CancellationToken ct = default) => Task.FromException(_startFailure);

    public Task StopAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public Task UnpauseAsync(CancellationToken ct = default) => throw new NotSupportedException();
}
