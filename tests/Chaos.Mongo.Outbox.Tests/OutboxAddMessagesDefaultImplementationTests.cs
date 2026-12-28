// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.Outbox.Tests;

using Chaos.Mongo.TestSupport;
using FluentAssertions;
using MongoDB.Driver;
using NUnit.Framework;

/// <summary>
/// Tests the default implementation of <see cref="IOutbox.AddMessagesAsync{TPayload}"/> with an outbox that only
/// implements <see cref="IOutbox.AddMessageAsync{TPayload}"/>, like one written against 1.0.0.
/// </summary>
public class OutboxAddMessagesDefaultImplementationTests
{
    private SingleMessageOutbox _implementation;
    private IOutbox _outbox;
    private IClientSessionHandle _session;

    [SetUp]
    public void Setup()
    {
        _implementation = new SingleMessageOutbox();
        _outbox = _implementation;
        _session = new FakeClientSessionHandle();
    }

    [TearDown]
    public void TearDown() => _session.Dispose();

    [Test]
    public async Task AddMessagesAsync_EmptyPayloads_AddsNothing()
    {
        await _outbox.AddMessagesAsync<TestPayload>(_session, []);

        _implementation.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_LazyPayloads_EnumeratesThemOnce()
    {
        var enumerations = 0;

        IEnumerable<TestPayload> CreatePayloads()
        {
            enumerations++;
            yield return new TestPayload();
            yield return new TestPayload();
        }

        await _outbox.AddMessagesAsync(_session, CreatePayloads());

        enumerations.Should().Be(1);
        _implementation.Calls.Should().HaveCount(2);
    }

    [Test]
    public async Task AddMessagesAsync_NullPayloadAfterValidOne_ThrowsBeforeTheFirstMessage()
    {
        var act = () => _outbox.AddMessagesAsync(_session, [new TestPayload(), null!]);

        (await act.Should().ThrowExactlyAsync<ArgumentException>()).WithParameterName("payloads").WithMessage("*index 1*");
        _implementation.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_NullPayloads_ThrowsArgumentNullException()
    {
        var act = () => _outbox.AddMessagesAsync<TestPayload>(_session, null!);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("payloads");
    }

    [Test]
    public async Task AddMessagesAsync_NullSession_ThrowsArgumentNullException()
    {
        var act = () => _outbox.AddMessagesAsync(null!, [new TestPayload()]);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("session");
        _implementation.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task AddMessagesAsync_SeveralPayloads_PassesThemToAddMessageAsyncOneAfterTheOther()
    {
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        TestPayload[] payloads = [new(), new(), new()];

        await _outbox.AddMessagesAsync(_session, payloads, "corr-1", cancellationToken);

        _implementation.Calls.Select(call => call.Payload).Should().Equal(payloads, ReferenceEquals);
        _implementation.Calls.Should().OnlyContain(call => ReferenceEquals(call.Session, _session) &&
                                                           (call.CorrelationId == "corr-1") &&
                                                           (call.CancellationToken == cancellationToken));
        _implementation.HadOverlappingCalls.Should().BeFalse();
    }

    private sealed record AddMessageCall(IClientSessionHandle Session, Object Payload, String? CorrelationId, CancellationToken CancellationToken);

    /// <summary>
    /// An outbox that doesn't know <see cref="IOutbox.AddMessagesAsync{TPayload}"/>.
    /// </summary>
    private sealed class SingleMessageOutbox : IOutbox
    {
        private Boolean _isAdding;

        public List<AddMessageCall> Calls { get; } = [];

        public Boolean HadOverlappingCalls { get; private set; }

        public async Task AddMessageAsync<TPayload>(IClientSessionHandle session,
                                                    TPayload payload,
                                                    String? correlationId = null,
                                                    CancellationToken cancellationToken = default)
            where TPayload : class
        {
            HadOverlappingCalls |= _isAdding;
            _isAdding = true;
            Calls.Add(new AddMessageCall(session, payload, correlationId, cancellationToken));

            // Returns to the caller before the message is added, so a caller that doesn't await the call overlaps with it.
            await Task.Yield();
            _isAdding = false;
        }
    }
}
