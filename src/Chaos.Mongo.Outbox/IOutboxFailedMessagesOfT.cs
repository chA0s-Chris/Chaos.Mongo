// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox;

/// <summary>
/// Lists, counts, requeues and deletes the failed messages of the outbox identified by <typeparamref name="TOutbox"/>.
/// </summary>
/// <typeparam name="TOutbox">The marker type that identifies the outbox destination.</typeparam>
public interface IOutboxFailedMessages<TOutbox> : IOutboxFailedMessages;
