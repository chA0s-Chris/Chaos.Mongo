// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Integrity;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Passes completed anchors to the application's completion hook, in sequence order and at least once.
/// </summary>
/// <remarks>
/// An anchor is marked notified only after the hook returns. A failing hook, or evidence that cannot be resolved, is
/// logged and retried on the next run, and later anchors are not notified before it succeeds; anchoring itself
/// continues. Each hook call runs in its own dependency-injection scope. The run's lock is checked before each anchor
/// and kept alive while its evidence is resolved and its hook runs; when the lease cannot be extended, the hook is
/// cancelled and its anchor stays unnotified, so a slow hook keeps the lock instead of outliving it while another
/// instance notifies the same anchors.
/// <para>
/// An anchor whose hook returned is marked notified even when an extension of the lease fails after that, without
/// checking the lock again. The lock does not fence the write, so a check would only narrow that window, and failing
/// it would call the hook a second time for work it already did. Marking is safe without the lock: only the first
/// mark of an anchor is stored, and the next anchor is not notified before the lock is checked again.
/// </para>
/// </remarks>
internal sealed class AnchorCompletionNotifier
{
    private readonly Func<IServiceProvider, CompletedAnchor, CancellationToken, Task> _hook;
    private readonly ILogger _logger;
    private readonly AnchorEvidenceResolver _resolver;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AnchorStore _store;
    private readonly TimeProvider _timeProvider;

    public AnchorCompletionNotifier(IMongoHelper mongoHelper,
                                    IntegrityAnchoringOptions options,
                                    IServiceScopeFactory scopeFactory,
                                    Func<IServiceProvider, CompletedAnchor, CancellationToken, Task> hook,
                                    TimeProvider timeProvider,
                                    ILogger<AnchorCompletionNotifier> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _store = new AnchorStore(mongoHelper, options);
        _resolver = new AnchorEvidenceResolver(mongoHelper, options);
        _scopeFactory = scopeFactory;
        _hook = hook;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Gets or sets how often the lock is checked, and extended if needed, while a hook runs. Defaults to a quarter
    /// of the lock lease.
    /// </summary>
    internal TimeSpan LeaseCheckInterval { get; set; } = MongoDefaults.LockLeaseTime / 4;

    /// <summary>
    /// Notifies the completed anchors that were not yet notified, stopping at the first failing hook call or when the
    /// lock is lost.
    /// </summary>
    /// <param name="ensureLockAsync">Checks, and extends if needed, the lock of the run.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// <c>true</c> when every completed anchor is notified; <c>false</c> when a hook call failed or the lock was lost,
    /// so the remaining anchors are notified on a later run.
    /// </returns>
    public async Task<Boolean> NotifyAsync(Func<CancellationToken, Task<Boolean>> ensureLockAsync, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ensureLockAsync);
        while (true)
        {
            if (!await ensureLockAsync.Invoke(cancellationToken))
            {
                return false;
            }

            if (await _store.FindFirstUnnotifiedAsync(cancellationToken) is not { } anchor)
            {
                return true;
            }

            if (!await InvokeHookAsync(anchor, ensureLockAsync, cancellationToken))
            {
                return false;
            }

            await _store.MarkNotifiedAsync(anchor.Id, _timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        }
    }

    /// <summary>
    /// Cancels the hook. A cancellation callback the hook registered that throws is logged as its own failure, so it
    /// neither replaces the lock loss nor is reported as one.
    /// </summary>
    private Task CancelHookLoggingFailuresAsync(CancellationTokenSource hookCancellation)
        => CancelWithoutEclipsingAsync(hookCancellation, "cancelling a completion hook after the anchoring lock was lost");

    /// <summary>
    /// Cancels <paramref name="source"/> and logs a callback that failed. A failing logging provider is ignored: the
    /// diagnostic must not replace the outcome of the hook or the caller's cancellation, nor keep the lease check from
    /// being joined, and the cancellation has been requested either way.
    /// </summary>
    private async Task CancelWithoutEclipsingAsync(CancellationTokenSource source, String operation)
    {
        try
        {
            await source.CancelLoggingFailuresAsync(_logger, operation);
        }
        catch (Exception)
        {
            // Nothing is left to report a failing logger to.
        }
    }

    /// <summary>
    /// Calls the hook for one anchor while keeping the lock alive; the hook is cancelled when the lease cannot be
    /// extended.
    /// </summary>
    /// <returns><c>true</c> when the hook returned normally.</returns>
    private async Task<Boolean> InvokeHookAsync(AnchorRecord anchor,
                                                Func<CancellationToken, Task<Boolean>> ensureLockAsync,
                                                CancellationToken cancellationToken)
    {
        using var hookCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var hookCompleted = new CancellationTokenSource();
        var keepAlive = KeepLockAliveAsync(ensureLockAsync, hookCancellation, hookCompleted.Token);
        try
        {
            var completed = await _resolver.ResolveAsync(anchor, hookCancellation.Token);
            await using var scope = _scopeFactory.CreateAsyncScope();
            await _hook.Invoke(scope.ServiceProvider, completed, hookCancellation.Token);

            // A hook that observes the cancellation and returns normally may have abandoned its work as well.
            if (hookCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                LogLockLost(anchor);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (hookCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogLockLost(anchor);
            return false;
        }
        catch (AnchorEvidenceException ex)
        {
            _logger.LogError(ex, "The evidence of anchor {AnchorSequence} cannot be resolved; it and later anchors are notified on a later run",
                             anchor.Sequence);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "The completion hook failed for anchor {AnchorSequence}; it and later anchors are notified on a later run",
                             anchor.Sequence);
            return false;
        }
        finally
        {
            // Cancelling hookCompleted must not replace the outcome the hook or the caller's cancellation determined.
            await CancelWithoutEclipsingAsync(hookCompleted, "completing the hook of an anchor");
            await keepAlive;
        }
    }

    /// <summary>
    /// Extends the lock at <see cref="LeaseCheckInterval"/> until the hook completes, cancelling the hook when an
    /// extension fails.
    /// </summary>
    private async Task KeepLockAliveAsync(Func<CancellationToken, Task<Boolean>> ensureLockAsync,
                                          CancellationTokenSource hookCancellation,
                                          CancellationToken hookCompleted)
    {
        try
        {
            while (true)
            {
                await Task.Delay(LeaseCheckInterval, _timeProvider, hookCompleted);
                if (!await ensureLockAsync.Invoke(hookCompleted))
                {
                    await CancelHookLoggingFailuresAsync(hookCancellation);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (hookCompleted.IsCancellationRequested)
        {
            // The hook completed.
        }
        catch (Exception ex)
        {
            // The lease may have expired, so the hook must not continue as if the lock were held.
            _logger.LogWarning(ex, "The anchoring lock could not be extended while a completion hook was running");
            await CancelHookLoggingFailuresAsync(hookCancellation);
        }
    }

    private void LogLockLost(AnchorRecord anchor)
        => _logger.LogWarning("The completion hook for anchor {AnchorSequence} was cancelled because the anchoring lock could not be extended; " +
                              "the anchor is notified on a later run",
                              anchor.Sequence);
}
