using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace FesticalDoomsday.Client.Backend;

/// <summary>
/// Optional, account-independent retry scheduler. Does not perform any game
/// authentication itself. Callers must provide a connection delegate that
/// serialises the real Connect operation with the existing account worker.
/// </summary>
internal sealed class AutoReconnectManager : IDisposable
{
    internal enum Outcome { Connected, TransientFailure, AuthenticationRejected }

    private sealed class State
    {
        internal readonly object Gate = new();
        internal bool Enabled;
        internal CancellationTokenSource? Pending;
        internal int Generation;
    }

    private readonly ConcurrentDictionary<string, State> _states = new();
    private readonly Func<string, CancellationToken, Task<Outcome>> _attempt;
    private readonly Action<string, string>? _status;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public AutoReconnectManager(
        Func<string, CancellationToken, Task<Outcome>> attempt,
        Action<string, string>? status = null,
        int maxSimultaneous = 3)
    {
        _attempt = attempt ?? throw new ArgumentNullException(nameof(attempt));
        _status = status;
        _slots = new SemaphoreSlim(Math.Clamp(maxSimultaneous, 1, 50));
    }

    public void SetEnabled(string accountId, bool enabled)
    {
        var state = _states.GetOrAdd(accountId, _ => new State());
        lock (state.Gate)
        {
            state.Enabled = enabled;
            if (!enabled) CancelLocked(state);
        }
    }

    // Call after a MANUAL disconnect, account removal, or before manual Connect.
    // This cancels scheduled retries but keeps the user's enable preference.
    public void Cancel(string accountId)
    {
        if (_states.TryGetValue(accountId, out var state))
            lock (state.Gate) CancelLocked(state);
    }

    // Call after a successful login of any kind; resets retry state.
    public void MarkConnected(string accountId) => Cancel(accountId);

    // Call only from the current reader's unexpected-drop branch, after cleanup.
    public void NotifyUnexpectedDrop(string accountId)
    {
        if (_disposed) return;
        var state = _states.GetOrAdd(accountId, _ => new State());
        CancellationTokenSource source;
        int generation;
        lock (state.Gate)
        {
            if (!state.Enabled || state.Pending is not null) return;
            source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            state.Pending = source;
            generation = ++state.Generation;
        }
        _ = RetryAsync(accountId, state, source, generation);
    }

    private async Task RetryAsync(string id, State state, CancellationTokenSource source, int generation)
    {
        var token = source.Token;
        var delaySeconds = 5.0;
        var attemptNumber = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var jitter = Random.Shared.NextDouble() * 0.2 * delaySeconds;
                _status?.Invoke(id, $"Reconnect scheduled in {delaySeconds + jitter:0}s");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds + jitter), token).ConfigureAwait(false);
                await _slots.WaitAsync(token).ConfigureAwait(false);
                Outcome outcome;
                try
                {
                    token.ThrowIfCancellationRequested();
                    attemptNumber++;
                    _status?.Invoke(id, $"Reconnecting (attempt {attemptNumber})");
                    outcome = await _attempt(id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    outcome = Outcome.TransientFailure;
                }
                finally
                {
                    _slots.Release();
                }

                token.ThrowIfCancellationRequested();
                if (outcome == Outcome.Connected)
                {
                    _status?.Invoke(id, "Connected");
                    return;
                }
                if (outcome == Outcome.AuthenticationRejected)
                {
                    _status?.Invoke(id, "Login required: automatic retries stopped");
                    return;
                }
                delaySeconds = Math.Min(60.0, delaySeconds * 2.0);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Manual disconnect, removal, shutdown, or successful manual login.
        }
        finally
        {
            lock (state.Gate)
            {
                if (state.Generation == generation && ReferenceEquals(state.Pending, source))
                    state.Pending = null;
            }
            source.Dispose();
        }
    }

    private static void CancelLocked(State state)
    {
        state.Generation++;
        var pending = state.Pending;
        state.Pending = null;
        pending?.Cancel(); // RetryAsync owns and disposes this source.
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        foreach (var state in _states.Values)
            lock (state.Gate) CancelLocked(state);
        // Intentionally do not dispose _slots/_lifetime here: in-flight
        // asynchronous attempts may still be unwinding and releasing slots.
    }
}
