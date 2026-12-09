// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.GridFS.Tests;

using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using System.Collections.Concurrent;

/// <summary>
/// Records the commands a client sends, so tests can check which commands and options were sent.
/// </summary>
public sealed class CommandRecorder
{
    private static readonly HashSet<String> ConnectionCommands = new(StringComparer.Ordinal)
    {
        "hello",
        "isMaster",
        "ismaster",
        "buildInfo",
        "saslStart",
        "saslContinue",
        "endSessions",
        "ping"
    };

    private readonly ConcurrentQueue<RecordedCommand> _commands = new();

    /// <summary>
    /// Raised synchronously on the driver's thread when a command starts, before it is sent.
    /// </summary>
    public event Action<RecordedCommand>? CommandStarted;

    /// <summary>
    /// Gets the recorded commands in the order they were started, without the commands of connection handling.
    /// </summary>
    public IReadOnlyList<RecordedCommand> Commands => _commands.Where(c => !ConnectionCommands.Contains(c.Name)).ToList();

    /// <summary>
    /// Subscribes to the commands of a client built from <paramref name="settings"/>.
    /// </summary>
    public void Attach(MongoClientSettings settings)
        => settings.ClusterConfigurator = builder =>
            builder.Subscribe<CommandStartedEvent>(e =>
            {
                var command = new RecordedCommand(e.CommandName, e.Command.DeepClone().AsBsonDocument, e.DatabaseNamespace.DatabaseName);
                _commands.Enqueue(command);
                CommandStarted?.Invoke(command);
            });

    /// <summary>
    /// Forgets the commands recorded so far.
    /// </summary>
    public void Clear() => _commands.Clear();

    /// <summary>
    /// Returns the recorded commands with the given name that target <paramref name="collectionName"/>.
    /// </summary>
    public IReadOnlyList<RecordedCommand> For(String commandName, String collectionName)
        => Commands.Where(c => c.Name == commandName && c.Command[commandName] is BsonString target && target.Value == collectionName).ToList();
}

/// <summary>
/// One recorded command.
/// </summary>
/// <param name="Name">The command name.</param>
/// <param name="Command">The command document.</param>
/// <param name="DatabaseName">The database the command was sent to.</param>
public sealed record RecordedCommand(String Name, BsonDocument Command, String DatabaseName);
