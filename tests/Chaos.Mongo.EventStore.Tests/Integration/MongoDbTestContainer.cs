// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Tests.Integration;

using Chaos.Mongo.TestSupport;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Containers;
using Testcontainers.MongoDb;

public static class MongoDbTestContainer
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static MongoDbContainer? Container;

    /// <summary>
    /// Whether this process started the MongoDB server it uses, rather than sharing its parent's.
    /// </summary>
    public static Boolean OwnsServer => Container is not null;

    public static async Task<MongoDbContainer> StartContainerAsync()
    {
        if (Container is { State: TestcontainersStates.Running })
            return Container;

        await Gate.WaitAsync();
        try
        {
            if (Container is { State: TestcontainersStates.Running })
                return Container;

            Container = new MongoDbBuilder()
                        .WithImage(MongoDbTestImages.Selected)
                        .WithReplicaSet()
                        // Test commands enable fail points, which force server errors such as a lost change-stream history.
                        .WithCommand("--setParameter", "enableTestCommands=1")
                        // MongoDB 8.x images crash on Linux kernels newer than 6.19 unless rseq is
                        // pinned. See https://jira.mongodb.org/browse/SERVER-121912
                        .WithEnvironment("GLIBC_TUNABLES", "glibc.pthread.rseq=1")
                        // Keeps the mongosh that Testcontainers runs out of /data/db, the image's default HOME. It runs while the
                        // entrypoint still changes the owner of all files there. When mongosh deletes one of its lock files
                        // at that moment, the entrypoint fails and the container stops before mongod starts.
                        .WithEnvironment("HOME", "/tmp")
                        // Keeps the data files in memory: every write on the replica set is journaled and synced to
                        // disk, which made the EventStore suite almost three times slower on a volume.
                        .WithTmpfsMount("/data/db")
                        .WithCreateParameterModifier(parameters =>
                        {
                            parameters.HostConfig ??= new HostConfig();
                            parameters.HostConfig.Ulimits =
                            [
                                new Ulimit
                                {
                                    Name = "nofile",
                                    Soft = 65536,
                                    Hard = 65536
                                }
                            ];
                        })
                        .Build();

            await Container.StartWithDiagnosticsAsync();
            return Container;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task StopContainerAsync()
    {
        if (Container is null)
            return;

        var container = Container;
        Container = null;
        await container.DisposeAsync();
    }
}
