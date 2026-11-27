using AutoDubber.Core.Models;
using AutoDubber.Core.Pipeline;

namespace AutoDubber.Core.Execution;

/// <summary>
/// Coordinates preview stream lifecycles with debounced reloading and serialized teardown
/// when sync parameters or track selections change rapidly.
/// </summary>
public sealed class PreviewCoordinator : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string? _ffmpegPathOverride;
    private readonly MediaPipelineCompiler _compiler;

    private CancellationTokenSource? _pendingDebounceCts;
    private PreviewStreamSession? _activeSession;
    private bool _disposed;

    public PreviewCoordinator(string? ffmpegPathOverride = null, MediaPipelineCompiler? compiler = null)
    {
        _ffmpegPathOverride = ffmpegPathOverride;
        _compiler = compiler ?? new MediaPipelineCompiler();
    }

    public PreviewStreamSession? ActiveSession => _activeSession;

    public event Action<PreviewStreamSession>? SessionStarted;
    public event Action<Exception>? SessionFailed;

    /// <summary>
    /// Immediately stops any existing preview session and starts a new one at <paramref name="masterSeekTime"/>.
    /// </summary>
    public async Task<PreviewStreamSession> StartOrSeekAsync(
        DubProject project,
        TimeSpan masterSeekTime,
        AudioExportOptions? previewAudioOptions = null,
        PreviewCompareOptions? previewCompare = null,
        Action<string>? onLogLine = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelPendingDebounce();
        return await StartOrSeekCoreAsync(project, masterSeekTime, previewAudioOptions, previewCompare, onLogLine, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PreviewStreamSession> StartOrSeekCoreAsync(
        DubProject project,
        TimeSpan masterSeekTime,
        AudioExportOptions? previewAudioOptions,
        PreviewCompareOptions? previewCompare,
        Action<string>? onLogLine,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                await _activeSession.DisposeAsync().ConfigureAwait(false);
                _activeSession = null;
            }

            PreviewStreamSession session = await PreviewStreamSession.StartAsync(
                project,
                masterSeekTime,
                _ffmpegPathOverride,
                previewAudioOptions,
                previewCompare,
                _compiler,
                onLogLine,
                cancellationToken).ConfigureAwait(false);

            _activeSession = session;
            SessionStarted?.Invoke(session);
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Schedules a debounced preview reload at <paramref name="masterSeekTime"/>, cancelling any older pending reload.
    /// </summary>
    public void RequestDebouncedReload(
        DubProject project,
        TimeSpan masterSeekTime,
        TimeSpan? debounceDelay = null,
        AudioExportOptions? previewAudioOptions = null,
        PreviewCompareOptions? previewCompare = null,
        Action<string>? onLogLine = null)
    {
        if (_disposed)
        {
            return;
        }

        CancelPendingDebounce();
        var cts = new CancellationTokenSource();
        _pendingDebounceCts = cts;
        TimeSpan delay = debounceDelay ?? TimeSpan.FromMilliseconds(250);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                Interlocked.CompareExchange(ref _pendingDebounceCts, null, cts);
                await StartOrSeekCoreAsync(project, masterSeekTime, previewAudioOptions, previewCompare, onLogLine, cts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded by a newer slider change or disposal.
            }
            catch (Exception ex)
            {
                SessionFailed?.Invoke(ex);
            }
            finally
            {
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    public async Task StopAsync()
    {
        CancelPendingDebounce();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                await _activeSession.DisposeAsync().ConfigureAwait(false);
                _activeSession = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CancelPendingDebounce()
    {
        CancellationTokenSource? old = Interlocked.Exchange(ref _pendingDebounceCts, null);
        if (old is not null)
        {
            try
            {
                old.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completed debounce task.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
