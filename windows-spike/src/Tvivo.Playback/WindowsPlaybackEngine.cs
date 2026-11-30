using LibVLCSharp.Shared;using LibVLCSharp.Platforms.Windows;
using Tvivo.Core;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Tvivo.Playback.Tests")]

namespace Tvivo.Playback;

public enum VlcPlaybackState
{
    Preparing,
    Playing,
    Failed,
    Completed,
    Stopping,
}

public sealed class VlcPlaybackStateChangedEventArgs : EventArgs
{
    public VlcPlaybackStateChangedEventArgs(PlaybackSessionToken session, VlcPlaybackState state)
    {
        Session = session;
        State = state;
    }

    public PlaybackSessionToken Session { get; }
    public VlcPlaybackState State { get; }
}

public sealed class VlcPlaybackEngine : IPlaybackEngine, IPlaybackRateEngine, ITrackSelectingEngine, IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TrackProbeDeadline = TimeSpan.FromSeconds(10);

    private readonly bool _enableLiveTimeshift;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly object _trackSync = new();
    private readonly TaskCompletionSource<LibVLC> _libVlcReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private VideoView? _view;
    private LibVLC? _libVlc;
    private Media? _media;
    private MediaPlayer? _player;
    private PlaybackSessionToken? _currentSession;
    private EventHandlers? _handlers;
    private CancellationTokenSource? _trackProbeCancellation;
    private PlaybackTrackSnapshot _tracks = PlaybackTrackSnapshot.Unresolved;
    private bool _defaultSubtitleApplied;
    private Task _releaseTask = Task.CompletedTask;
    private bool _releaseFailed;
    private int _volumePercent = 100;
    private bool _isMuted;
    private bool _disposed;
    private bool _liveTimeshiftConfigured;
    private Stopwatch? _attemptClock;
    private AttemptWarningRing? _warnings;
    private AttemptWarningRing? _releasingWarnings;
    private volatile bool _missingDecoderLogged;
    private volatile bool _forbiddenLogged;
    private volatile bool _notFoundLogged;

    public VlcPlaybackEngine(bool enableLiveTimeshift = false)
    {
        _enableLiveTimeshift = enableLiveTimeshift;
    }

    public VideoView View => _view ?? throw new InvalidOperationException("The XAML VideoView has not initialized.");

    public bool HasPlayer => _player is not null;
    public bool HasMedia => _media is not null;
    public PlaybackSessionToken? CurrentSession => _currentSession;
    public void PublishPendingWarnings()
    {
        if (_warnings is { } warnings)
            foreach (var line in warnings.Drain()) LifecycleEvent?.Invoke($"event=playback.vlc.warning {line}");
    }
    public bool IsPlaying => _player?.IsPlaying == true;
    public bool IsBuffering => _player?.State == VLCState.Buffering;
    public bool IsPaused => _player?.State == VLCState.Paused;
    public bool IsEnded => _player?.State == VLCState.Ended;
    public int? HttpStatus => _warnings?.HttpStatus;
    public bool IsStopped => _player?.State == VLCState.Stopped;
    public double PlaybackRate
    {
        get => _player?.Rate ?? 1;
        set
        {
            if (_player is { } player) player.SetRate((float)value);
        }
    }
    public long Time => _player?.Time ?? 0;
    public long Length => _player?.Length ?? 0;
    public PlaybackTimeline Timeline => new(Time, Length > 0 ? Length : null);
    public int Volume
    {
        get => _player is { } player
            ? VlcVolumeCurve.ToSliderPercent(player.Volume)
            : _volumePercent;
        set
        {
            _volumePercent = Math.Clamp(value, 0, 100);
            if (_player is { } player)
                player.Volume = VlcVolumeCurve.ToPlayerVolume(_volumePercent);
        }
    }
    public bool IsMuted
    {
        get => _player?.Mute ?? _isMuted;
        set
        {
            _isMuted = value;
            if (_player is { } player && player.Mute != value)
                player.Mute = value;
        }
    }

    public void TogglePause()
    {
        if (_player is not { } player || !(IsPlaying || IsBuffering || IsPaused))
            return;

        var phase = IsPaused ? "resume" : "pause";
        player.Pause();
        if (_liveTimeshiftConfigured)
            _ = SampleAfterTransitionAsync(player, phase);
    }

    public void Seek(long timeMilliseconds)
    {
        if (_player is { } player && Timeline.ClampSeekTarget(timeMilliseconds) is { } target)
            player.Time = target;
    }

    public bool TryResume(long positionMilliseconds)
    {
        if (_player is not { } player || _media is null || _disposed)
            return false;
        if (Timeline.ClampSeekTarget(positionMilliseconds) is { } target && target > 0)
            player.Time = target;
        return player.Play();
    }

    // Diagnostic-only escape hatch. A live input has no finite Timeline, so Seek remains gated.
    // This submits one backward seek while paused; true means submitted, not that VLC honored it.
    public Task<bool> ProbePausedLiveSeekAsync(long timeMilliseconds) => Task.Run(async () =>
    {
        MediaPlayer? player;
        lock (_trackSync)
            player = _liveTimeshiftConfigured ? _player : null;
        if (player is null)
            return false;

        try
        {
            if (!IsCurrentPlayer(player) || player.State != VLCState.Paused ||
                timeMilliseconds < 0 || timeMilliseconds >= player.Time)
                return false;

            player.Time = timeMilliseconds;
            await Task.Delay(250).ConfigureAwait(false);
            if (IsCurrentPlayer(player))
                EmitPlaybackSample("seek_back_paused", player);
            return true;
        }
        catch (Exception exception)
        {
            Log($"event=playback.timeshift.probe_seek engine=LibVLC result=error error={exception.GetType().Name}");
            return false;
        }
    });

    public event EventHandler<VlcPlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler? TracksChanged;
    public event Action<string>? LifecycleEvent;

    public PlaybackTrackSnapshot GetTracks()
    {
        lock (_trackSync)
            return _tracks;
    }

    public bool SelectAudio(string key) => TryQueueTrackSelection(TrackKind.Audio, key, markDefaultApplied: false);

    public bool SelectSubtitle(string? keyOrNullForOff) =>
        TryQueueTrackSelection(TrackKind.Subtitle, keyOrNullForOff, markDefaultApplied: true);

    public void ApplyDefaultSubtitle(
        string? preferredLanguage,
        bool explicitOff,
        string? uiCultureTwoLetterCode)
    {
        PlaybackTrackSnapshot snapshot;
        lock (_trackSync)
        {
            if (_defaultSubtitleApplied)
                return;
            snapshot = _tracks;
        }

        if (snapshot.Subtitles.Count == 0)
            return;

        var key = TrackSelectionPolicy.PickSubtitle(
            snapshot.Subtitles,
            preferredLanguage,
            explicitOff,
            uiCultureTwoLetterCode);
        if (TryQueueTrackSelection(TrackKind.Subtitle, key, markDefaultApplied: false))
        {
            lock (_trackSync)
                _defaultSubtitleApplied = true;
            Log($"event=playback.tracks.default engine=LibVLC key={key ?? "off"}");
        }
    }

    public async Task<PlaybackAttemptResult> StartAsync(
        StreamSource source,
        PlaybackSessionToken session,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _releaseTask.WaitAsync(cancellationToken).ConfigureAwait(true);
            await StopCore(_currentSession).WaitAsync(cancellationToken).ConfigureAwait(true);
            if (_releaseFailed)
                return PlaybackAttemptResult.HostFailure;
            cancellationToken.ThrowIfCancellationRequested();

            LibVLC libVlc;
            try
            {
                libVlc = await _libVlcReady.Task
                    .WaitAsync(StartupDeadline, cancellationToken)
                    .ConfigureAwait(true);
            }
            catch (TimeoutException exception)
            {
                Log($"Timed out waiting for LibVLC readiness after {StartupDeadline.TotalSeconds:0.###} seconds. {exception.GetType().Name}");
                return PlaybackAttemptResult.Timeout;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Log("Cancelled while waiting for LibVLC readiness.");
                return PlaybackAttemptResult.Cancelled;
            }
            catch (Exception exception)
            {
                Log($"LibVLC readiness failed before playback could start. {exception.GetType().Name}");
                return PlaybackAttemptResult.HostFailure;
            }

            if (source.DirectUri is null)
                return PlaybackAttemptResult.HostFailure;

            _attemptClock = Stopwatch.StartNew();
            _warnings = new AttemptWarningRing();
            _missingDecoderLogged = false;
            _forbiddenLogged = false;
            _notFoundLogged = false;
            EmitPhase("open-start");
            var timeshiftPath = PrepareLiveTimeshift(source.Kind);
            Media media;
            try { media = new Media(libVlc, source.DirectUri, Array.Empty<string>()); }
            catch (Exception exception)
            {
                LifecycleEvent?.Invoke($"event=playback.vlc.exception phase=source-open type={exception.GetType().Name} hresult=0x{exception.HResult:X8} message={exception.Message}");
                FlushWarnings();
                return PlaybackAttemptResult.HostFailure;
            }
            EmitPhase("source-created");
            var timeshiftOptions = LiveTimeshiftOptions.ForMedia(source.Kind, _enableLiveTimeshift && timeshiftPath is not null, timeshiftPath);
            foreach (var option in timeshiftOptions)
                media.AddOption(option);
            // Open at the resume point so playback never flashes the start of the film first.
            if (source.StartPositionMilliseconds is > 0 and var startMs)
                media.AddOption(string.Create(System.Globalization.CultureInfo.InvariantCulture, $":start-time={startMs / 1000.0:0.###}"));
            if (timeshiftOptions.Count > 0)
            {
                var message = $"event=playback.timeshift.config engine=LibVLC scope=media granularity_bytes={LiveTimeshiftOptions.GranularityBytes}";
                EmitTimeshiftDiagnostic(message);
            }
            var player = new MediaPlayer(libVlc)
            {
                Media = media,
                // LibVLC's own click-to-pause would toggle on each click of a double-click;
                // the window handles video clicks itself (single = pause, double = cinema).
                EnableMouseInput = false,
            };
            var playingSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlers = new EventHandlers(
                session,
                player,
                state => PublishState(session, state),
                resolved => RefreshVlcTracks(session, player, resolved),
                () =>
                {
                    playingSeen.TrySetResult();
                    // Reapply once playback is active so the mmdevice backend
                    // writes this volume over a persisted Windows session scalar.
                    // Never call libvlc setters on the event thread: a concurrent UI-thread call
                    // (e.g. a stall restart setting Mute) deadlocks against the player lock held
                    // while the Playing callback is delivered.
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        if (!ReferenceEquals(_player, player)) return;
                        player.Volume = VlcVolumeCurve.ToPlayerVolume(_volumePercent);
                        player.Mute = _isMuted;
                        if (_liveTimeshiftConfigured)
                            EmitPlaybackSample("playing", player);
                    });
                    RefreshVlcTracks(session, player, resolvedWhenTracksPresent: false);
                    StartTrackProbe(session, player);
                }, phase => _warnings?.Enqueue($"phase={phase} elapsedMs={_attemptClock?.ElapsedMilliseconds ?? 0}"));

            lock (_trackSync)
            {
                _media = media;
                _player = player;
                _handlers = handlers;
                _currentSession = session;
                _tracks = PlaybackTrackSnapshot.Unresolved;
                _defaultSubtitleApplied = false;
                _liveTimeshiftConfigured = timeshiftPath is not null;
            }
            View.MediaPlayer = player;

            player.Playing += handlers.Playing;
            player.Vout += handlers.Vout;
            player.EncounteredError += handlers.EncounteredError;
            player.EndReached += handlers.EndReached;
            player.ESAdded += handlers.ESAdded;
            player.ESDeleted += handlers.ESDeleted;
            player.ESSelected += handlers.ESSelected;
            PublishState(session, VlcPlaybackState.Preparing);

            try
            {
                // StartAsync is entered and resumed on the window dispatcher. LibVLC's
                // MediaPlayer is apartment-bound here, so invoke Play on that same
                // dispatcher instead of moving the call to a pool thread. Play can block
                // while LibVLC opens a source; moving this instance to a pool thread is
                // unsafe because it is bound to the VideoView dispatcher apartment.
                using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var cancellationRegistration = linkedCancellation.Token.Register(
                    () => handlers.Completion.TrySetResult(PlaybackAttemptResult.Cancelled));
                var timeoutTask = Task.Delay(StartupDeadline, linkedCancellation.Token);
                if (EngineFallbackPolicy.AppliesNoVideoGrace(source.Kind))
                    _ = WatchForMissingVideoAsync(session, player, handlers, playingSeen.Task, linkedCancellation.Token);
                var playTask = Task.FromResult(player.Play());
                var completed = await Task.WhenAny(handlers.Completion.Task, timeoutTask, playTask)
                    .ConfigureAwait(true);

                if (completed == playTask && !await playTask.ConfigureAwait(true))
                {
                    PublishState(session, VlcPlaybackState.Failed);
                    handlers.Completion.TrySetResult(PlaybackAttemptResult.HostFailure);
                }

                if (completed == playTask && !handlers.Completion.Task.IsCompleted)
                    completed = await Task.WhenAny(handlers.Completion.Task, timeoutTask).ConfigureAwait(true);

                if (completed == timeoutTask && !handlers.Completion.Task.IsCompleted && player.VoutCount > 0)
                    handlers.Completion.TrySetResult(PlaybackAttemptResult.FirstFrame);

                // The Vout/Playing callback may have completed as the deadline
                // continuation was queued. Its session result takes precedence.
                var result = handlers.Completion.Task.IsCompleted
                    ? await handlers.Completion.Task.ConfigureAwait(true)
                    : completed == timeoutTask
                    ? cancellationToken.IsCancellationRequested
                        ? PlaybackAttemptResult.Cancelled
                        : PlaybackAttemptResult.Timeout
                    : await handlers.Completion.Task.ConfigureAwait(true);

                // A logged "no suitable decoder" turns a vague failure or timeout into "format not supported".
                result = PlaybackFailureClassifier.RefineLibVlcFailure(result, _missingDecoderLogged, _forbiddenLogged, _notFoundLogged);

                if (result != PlaybackAttemptResult.FirstFrame)
                {
                    if (result == PlaybackAttemptResult.Timeout)
                        PublishState(session, VlcPlaybackState.Failed);
                    if (!playTask.IsCompleted)
                    {
                        // Do not let a second potentially blocking native call prevent
                        // timeout/cancellation recovery. Detach now, and gate the next
                        // open on native Play returning and its media being disposed.
                        AbandonTimedOutStart(session, player, media, handlers, playTask,
                            result == PlaybackAttemptResult.Cancelled ? "user-cancelled" : result == PlaybackAttemptResult.Timeout ? "timeout" : "error");
                    }
                    else
                    {
                        await StopCore(session, result == PlaybackAttemptResult.Cancelled ? "user-cancelled" : result == PlaybackAttemptResult.Timeout ? "timeout" : "error").ConfigureAwait(true);
                    }
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await StopCore(session, "user-cancelled").ConfigureAwait(true);
                return PlaybackAttemptResult.Cancelled;
            }
            catch (Exception exception)
            {
                Log($"Playback startup failed: {exception.GetType().Name} (HRESULT 0x{exception.HResult:X8}).");
                await StopCore(session, "error").ConfigureAwait(true);
                return PlaybackAttemptResult.HostFailure;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(PlaybackSessionToken session, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            await StopCore(session).WaitAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // Native release can need the WinUI dispatcher to pump. Never wait for it there.
        if (_view?.DispatcherQueue?.HasThreadAccess == true || _player is not null || !_releaseTask.IsCompleted)
            throw new InvalidOperationException("Use DisposeAsync on the owning dispatcher while playback is active.");
        if (!_gate.Wait(0))
            throw new InvalidOperationException("DisposeAsync must be used while playback is in flight.");

        try
        {
            if (_disposed)
                return;

            lock (_lifecycleLock)
            {
                if (_libVlc is { } libVlc) libVlc.Log -= OnLibVlcLog;
                _libVlc?.Dispose();
                _libVlc = null;
                _disposed = true;
            }
            LifecycleEvent?.Invoke("event=playback.engine.dispose engine=LibVLC context=released");
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed)
                return;

            await StopCore(_currentSession).ConfigureAwait(true);
            LibVLCSharp.Shared.LibVLC? toRelease;
            lock (_lifecycleLock)
            {
                toRelease = _libVlc;
                if (toRelease is not null) toRelease.Log -= OnLibVlcLog;
                _libVlc = null;
                _disposed = true;
            }
            // libvlc_release can block for seconds (module/thread teardown). Run it off the UI thread
            // so callers' WaitAsync timeouts can actually fire and the window closes promptly.
            if (toRelease is not null) await Task.Run(toRelease.Dispose).ConfigureAwait(true);
            LifecycleEvent?.Invoke("event=playback.engine.dispose engine=LibVLC context=released");
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    public void InitializeView(VideoView view, InitializedEventArgs e)
    {
        Log("Entered OnViewInitialized.");
        string[] swapChainOptions;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _view = view;
            swapChainOptions = e.SwapChainOptions;
        }

        Log($"Read VideoView swap-chain options: length={swapChainOptions.Length}, values=[{string.Join(", ", swapChainOptions)}].");
        Log("Constructing LibVLC on a worker thread.");
        _ = Task.Run(() => new LibVLC(swapChainOptions)).ContinueWith(task =>
        {
            if (task.IsFaulted)
            {
                var exception = task.Exception?.GetBaseException() ?? new InvalidOperationException("LibVLC construction failed.");
                Log($"LibVLC construction prevented readiness completion. {exception.GetType().Name}");
                _libVlcReady.TrySetException(exception);
                return;
            }

            var libVlc = task.Result;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    libVlc.Dispose();
                    _libVlcReady.TrySetException(new ObjectDisposedException(nameof(VlcPlaybackEngine)));
                    return;
                }

                _libVlc = libVlc;
                libVlc.Log += OnLibVlcLog;
            }

            Log("LibVLC construction succeeded.");
            _libVlcReady.TrySetResult(libVlc);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void AbandonTimedOutStart(
        PlaybackSessionToken session,
        MediaPlayer player,
        Media media,
        EventHandlers handlers,
        Task<bool> playTask,
        string reason)
    {
        lock (_trackSync)
        {
            if (_currentSession != session)
                return;
        }

        lock (_trackSync)
        {
            _player = null;
            _media = null;
            _handlers = null;
            _currentSession = null;
            _liveTimeshiftConfigured = false;
        }
        CancelTrackProbe();
        lock (_trackSync)
        {
            _tracks = PlaybackTrackSnapshot.Unresolved;
            _defaultSubtitleApplied = false;
        }
        handlers.Invalidate();
        try { DetachPlayerHandlers(player, handlers); }
        catch (Exception exception) { RecordReleaseSetupError("handlers", exception); }
        try { DetachPlayerFromView(); }
        catch (Exception exception) { RecordReleaseSetupError("surface", exception); }
        try { EmitPhase("stop"); }
        catch (Exception exception) { RecordReleaseSetupError("phase", exception); }
        var warnings = Interlocked.Exchange(ref _warnings, null);
        Volatile.Write(ref _releasingWarnings, warnings);
        var clock = _attemptClock;
        _attemptClock = null;
        _releaseTask = ReleaseNativeAsync(player, media, reason, "deferred", warnings, clock, playTask);
    }

    private void DetachPlayerFromView()
    {
        var view = _view;
        if (view is null)
            return;

        if (view.DispatcherQueue?.HasThreadAccess == true)
        {
            view.MediaPlayer = null;
            LifecycleEvent?.Invoke("event=playback.engine.surface engine=LibVLC surface=detached");
        }
        else
            view.DispatcherQueue?.TryEnqueue(() =>
            {
                view.MediaPlayer = null;
                LifecycleEvent?.Invoke("event=playback.engine.surface engine=LibVLC surface=detached");
            });
    }

    private static readonly string LogPath = Path.Combine(
        Path.GetTempPath(),
        "tvivo-playback-engine.log");
    private static readonly object LogSync = new();

    private void OnLibVlcLog(object? sender, LogEventArgs args)
    {
        if (args.Level >= LibVLCSharp.Shared.LogLevel.Warning)
        {
            if (PlaybackFailureClassifier.IsMissingDecoderLog(args.Message))
                _missingDecoderLogged = true;
            if (PlaybackFailureClassifier.IsForbiddenLog(args.Message))
                _forbiddenLogged = true;
            if (PlaybackFailureClassifier.IsNotFoundLog(args.Message))
            {
                _notFoundLogged = true;
                var session = _currentSession;
                var handlers = _handlers;
                if (session is not null && handlers is { IsCurrent: true } && handlers.Session == session)
                {
                    LifecycleEvent?.Invoke($"event=playback.http-not-found session={session.Value}");
                    handlers.Completion.TrySetResult(PlaybackAttemptResult.NotFound);
                }
            }
            (Volatile.Read(ref _warnings) ?? Volatile.Read(ref _releasingWarnings))?.Enqueue($"level={args.Level} module={args.Module} message={args.Message}");
        }
    }

    // Audio can start while the video decoder is missing: the stream is "playing" but no picture ever
    // appears. Without this the attempt only fails at the 30 s startup deadline, as a vague timeout.
    // Runs on the window dispatcher (same context as StartAsync), so it cannot race StopCore.
    private async Task WatchForMissingVideoAsync(
        PlaybackSessionToken session,
        MediaPlayer player,
        EventHandlers handlers,
        Task playingSeen,
        CancellationToken cancellationToken)
    {
        try
        {
            await playingSeen.WaitAsync(cancellationToken).ConfigureAwait(true);
            await Task.Delay(EngineFallbackPolicy.NoVideoGrace, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_trackSync)
        {
            if (!ReferenceEquals(_player, player) || _currentSession != session)
                return;
        }
        if (handlers.Completion.Task.IsCompleted || player.VoutCount > 0)
            return;
        Log("event=playback.novideo engine=LibVLC outcome=unsupported-media");
        handlers.Completion.TrySetResult(PlaybackAttemptResult.UnsupportedMedia);
    }

    private void EmitPhase(string phase) =>
        LifecycleEvent?.Invoke($"event=playback.phase engine=LibVLC phase={phase} elapsedMs={_attemptClock?.ElapsedMilliseconds ?? 0} httpStatus={_warnings?.HttpStatus?.ToString() ?? "unknown"} redirect=unknown");

    private void FlushWarnings()
    {
        var ring = Interlocked.Exchange(ref _warnings, null);
        var clock = _attemptClock;
        _attemptClock = null;
        FlushWarnings(ring, clock);
    }

    private void FlushWarnings(AttemptWarningRing? ring, Stopwatch? clock, bool released = true)
    {
        if (ring is not null)
            foreach (var line in ring.Drain()) TryEmitLifecycleEvent($"event=playback.vlc.warning {line}");
        if (clock is not null)
            TryEmitLifecycleEvent($"event=playback.phase engine=LibVLC phase={(released ? "release-complete" : "release-failed")} elapsedMs={clock.ElapsedMilliseconds} httpStatus={ring?.HttpStatus?.ToString() ?? "unknown"} redirect=unknown");
    }

    private void TryEmitLifecycleEvent(string message)
    {
        try { LifecycleEvent?.Invoke(message); }
        catch (Exception exception) { LogRelease($"event=playback.release.listener-error error={exception.GetType().Name}"); }
    }

    private static void LogRelease(string message)
    {
        try { Log(message); }
        catch (Exception) { } // A broken diagnostic sink must not fault an unawaited release task.
    }

    private string? PrepareLiveTimeshift(StreamKind kind)
    {
        if (!_enableLiveTimeshift || kind != StreamKind.Live)
            return null;

        try
        {
            var path = LiveTimeshiftOptions.DirectoryPath(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            LiveTimeshiftOptions.ThrowIfReparseDirectory(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(path);
            LiveTimeshiftOptions.ThrowIfReparseDirectory(path);
            CleanupTimeshiftFiles();
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Log($"event=playback.timeshift.setup engine=LibVLC result=error error={exception.GetType().Name}");
            return null;
        }
    }

    private void CleanupTimeshiftFiles()
    {
        if (!_enableLiveTimeshift)
            return;

        try
        {
            var path = LiveTimeshiftOptions.DirectoryPath(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            var removed = LiveTimeshiftOptions.CleanupStaleFiles(path);
            if (removed > 0)
                Log($"event=playback.timeshift.cleanup engine=LibVLC removed={removed}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Log($"event=playback.timeshift.cleanup engine=LibVLC result=error error={exception.GetType().Name}");
        }
    }

    private async Task SampleAfterTransitionAsync(MediaPlayer player, string phase)
    {
        await Task.Delay(250).ConfigureAwait(false);
        if (IsCurrentPlayer(player))
            EmitPlaybackSample(phase, player);
    }

    private bool IsCurrentPlayer(MediaPlayer player)
    {
        lock (_trackSync)
            return ReferenceEquals(_player, player) && !_disposed;
    }

    private void EmitPlaybackSample(string phase, MediaPlayer player)
    {
        try
        {
            var message = $"event=playback.timeshift.sample engine=LibVLC phase={phase} " +
                $"time_ms={player.Time} length_ms={player.Length} " +
                $"position={player.Position.ToString("R", CultureInfo.InvariantCulture)} " +
                $"is_seekable={player.IsSeekable} can_pause={player.CanPause} state={player.State}";
            EmitTimeshiftDiagnostic(message);
        }
        catch (ObjectDisposedException)
        {
            // A queued sample may race normal StopCore disposal.
        }
    }

    private void EmitTimeshiftDiagnostic(string message)
    {
        Log(message);
        try { LifecycleEvent?.Invoke(message); }
        catch (Exception exception)
        {
            Log($"event=playback.timeshift.diagnostic engine=LibVLC result=listener-error error={exception.GetType().Name}");
        }
    }

    private static void Log(string message)
    {
        var safeMessage = System.Text.RegularExpressions.Regex.Replace(
            message, @"(?i)\b(?:https?|rtsp)://[^\s\]\)\}""']+", "[redacted-url]");
        safeMessage = System.Text.RegularExpressions.Regex.Replace(
            safeMessage, @"(?i)\b(?:username|password|accountid|account_id)\s*[=:]\s*[^\s;,]+", "[redacted-field]");
        if (safeMessage.Length > 4096) safeMessage = safeMessage[..4096] + "[truncated]";
        var line = $"[{DateTimeOffset.Now:O}] [VlcPlaybackEngine] {safeMessage}{Environment.NewLine}";
        Console.WriteLine(line.TrimEnd());
        try
        {
            lock (LogSync)
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length + System.Text.Encoding.UTF8.GetByteCount(line) > 1024 * 1024)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
                File.AppendAllText(LogPath, line);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[{DateTimeOffset.Now:O}] [VlcPlaybackEngine] Unable to append diagnostic log: {exception.GetType().Name}");
        }
    }

    private Task StopCore(PlaybackSessionToken? session, string? reason = null)
    {
        if (session is not null)
        {
            lock (_trackSync)
            {
                if (_currentSession != session)
                    return _releaseTask;
            }
        }

        MediaPlayer? player;
        Media? media;
        EventHandlers? handlers;
        PlaybackSessionToken? currentSession;
        bool hadLiveTimeshift;
        lock (_trackSync)
        {
            player = _player;
            media = _media;
            handlers = _handlers;
            currentSession = _currentSession;
            hadLiveTimeshift = _liveTimeshiftConfigured;
            _player = null;
            _media = null;
            _handlers = null;
            _currentSession = null;
            _liveTimeshiftConfigured = false;
        }
        CancelTrackProbe();
        lock (_trackSync)
        {
            _tracks = PlaybackTrackSnapshot.Unresolved;
            _defaultSubtitleApplied = false;
        }

        if (player is null)
            return _releaseTask;
        handlers?.Invalidate();
        try
        {
            reason ??= player.State == VLCState.Ended ? "completed" : "user-cancelled";
            EmitPhase("stop");
            if (currentSession is { } token)
                PublishState(token, VlcPlaybackState.Stopping);
        }
        catch (Exception exception) { RecordReleaseSetupError("state", exception); }
        if (handlers is not null)
        {
            try { DetachPlayerHandlers(player, handlers); }
            catch (Exception exception) { RecordReleaseSetupError("handlers", exception); }
        }
        try { DetachPlayerFromView(); }
        catch (Exception exception) { RecordReleaseSetupError("surface", exception); }
        if (hadLiveTimeshift)
        {
            try { EmitPlaybackSample("stop_before", player); }
            catch (Exception exception) { RecordReleaseSetupError("sample", exception); }
        }
        var warnings = Interlocked.Exchange(ref _warnings, null);
        Volatile.Write(ref _releasingWarnings, warnings);
        var clock = _attemptClock;
        _attemptClock = null;
        _releaseTask = ReleaseNativeAsync(player, media, reason ?? "user-cancelled", "deferred", warnings, clock);
        return _releaseTask;
    }

    private void RecordReleaseSetupError(string phase, Exception exception)
    {
        // Setup/diagnostic steps do not decide whether the connection was released; the native stop and dispose do.
        LogRelease($"event=playback.release.error phase={phase} error={exception.GetType().Name}");
    }

    private async Task ReleaseNativeAsync(MediaPlayer player, Media? media, string reason, string path,
        AttemptWarningRing? warnings, Stopwatch? clock, Task? playTask = null)
    {
        try
        {
            if (playTask is not null)
            {
                try { await playTask.ConfigureAwait(true); }
                catch (Exception exception) { LogRelease($"event=playback.release.play-error error={exception.GetType().Name}"); }
            }

            var ownerThread = Environment.CurrentManagedThreadId;
            var result = await Task.Run(() =>
            {
                var errors = new List<string>();
                var started = Stopwatch.GetTimestamp();
                try { player.Stop(); }
                catch (Exception exception) { errors.Add($"stop:{exception.GetType().Name}"); }
                var stopMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                try { player.Dispose(); }
                catch (Exception exception) { errors.Add($"dispose:{exception.GetType().Name}"); }
                var disposeMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                try { media?.Dispose(); }
                catch (Exception exception) { errors.Add($"media:{exception.GetType().Name}"); }
                var mediaMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                CleanupTimeshiftFiles();
                var cleanupMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                return (stopMs, disposeMs, mediaMs, cleanupMs,
                    onUiThread: Environment.CurrentManagedThreadId == ownerThread, errors);
            }).ConfigureAwait(true);

            LogRelease($"event=playback.release.timing stopMs={result.stopMs} disposeMs={result.disposeMs} mediaMs={result.mediaMs} cleanupMs={result.cleanupMs} onUiThread={result.onUiThread.ToString().ToLowerInvariant()}");
            if (result.errors.Count > 0)
            {
                // Only a failed stop or player dispose can leave the stream open, so only those block later starts.
                if (result.errors.Any(error => error.StartsWith("stop:", StringComparison.Ordinal) ||
                    error.StartsWith("dispose:", StringComparison.Ordinal)))
                    _releaseFailed = true;
                foreach (var error in result.errors)
                    LogRelease($"event=playback.release.error phase={error}");
            }
            TryEmitLifecycleEvent($"event=playback.engine.release engine=LibVLC reason={reason} path={path} callbacks=detached surface=detach-requested player=dispose-attempted media=dispose-attempted");
        }
        catch (Exception exception)
        {
            _releaseFailed = true;
            LogRelease($"event=playback.release.error phase=unexpected error={exception.GetType().Name}");
            try { await Task.Run(CleanupTimeshiftFiles).ConfigureAwait(true); }
            catch (Exception cleanupException)
            {
                LogRelease($"event=playback.release.error phase=cleanup error={cleanupException.GetType().Name}");
            }
        }
        finally
        {
            try { FlushWarnings(warnings, clock, !_releaseFailed); }
            catch (Exception exception)
            {
                LogRelease($"event=playback.release.error phase=warnings error={exception.GetType().Name}");
            }
            Volatile.Write(ref _releasingWarnings, null);
        }
    }

    private static void DetachPlayerHandlers(MediaPlayer player, EventHandlers handlers)
    {
        player.Playing -= handlers.Playing;
        player.Vout -= handlers.Vout;
        player.EncounteredError -= handlers.EncounteredError;
        player.EndReached -= handlers.EndReached;
        player.ESAdded -= handlers.ESAdded;
        player.ESDeleted -= handlers.ESDeleted;
        player.ESSelected -= handlers.ESSelected;
    }

    private void StartTrackProbe(PlaybackSessionToken session, MediaPlayer player)
    {
        var cancellation = new CancellationTokenSource();
        CancelTrackProbe();
        _trackProbeCancellation = cancellation;
        _ = ProbeTracksAsync(session, player, cancellation);
    }

    private async Task ProbeTracksAsync(
        PlaybackSessionToken session,
        MediaPlayer player,
        CancellationTokenSource cancellation)
    {
        var deadline = DateTimeOffset.UtcNow + TrackProbeDeadline;
        try
        {
            while (IsCurrentPlayer(session, player))
            {
                var atDeadline = DateTimeOffset.UtcNow >= deadline;
                RefreshVlcTracks(session, player, atDeadline);
                if (atDeadline)
                    return;

                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log($"Track probe failed. {exception.GetType().Name}");
        }
        finally
        {
            // A probe that ran to its deadline must not leave a disposed source behind for the
            // next StopCore/StartTrackProbe to Cancel (that threw ObjectDisposedException and
            // blocked every later start).
            Interlocked.CompareExchange(ref _trackProbeCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private void CancelTrackProbe()
    {
        var probe = Interlocked.Exchange(ref _trackProbeCancellation, null);
        try
        {
            probe?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RefreshVlcTracks(
        PlaybackSessionToken session,
        MediaPlayer player,
        bool resolvedWhenTracksPresent)
    {
        if (!IsCurrentPlayer(session, player))
            return;

        PlaybackTrackSnapshot snapshot;
        try
        {
            Media? media;
            lock (_trackSync)
                media = _media;
            var mediaTracks = media?.Tracks ?? Array.Empty<MediaTrack>();
            var audioLanguages = mediaTracks
                .Where(track => track.TrackType == TrackType.Audio)
                .ToDictionary(track => track.Id, track => track.Language);
            var subtitleLanguages = mediaTracks
                .Where(track => track.TrackType == TrackType.Text)
                .ToDictionary(track => track.Id, track => track.Language);

            var audio = (player.AudioTrackDescription ?? [])
                .Where(description => description.Id != -1)
                .Select((description, index) => new PlaybackTrack(
                    TrackKind.Audio,
                    description.Id.ToString(CultureInfo.InvariantCulture),
                    TrackSelectionPolicy.GetDisplayName(
                        TrackKind.Audio,
                        description.Name,
                        audioLanguages.GetValueOrDefault(description.Id),
                        index + 1),
                    audioLanguages.GetValueOrDefault(description.Id),
                    description.Id == player.AudioTrack))
                .ToArray();
            var subtitles = (player.SpuDescription ?? [])
                .Where(description => description.Id != -1)
                .Select((description, index) => new PlaybackTrack(
                    TrackKind.Subtitle,
                    description.Id.ToString(CultureInfo.InvariantCulture),
                    TrackSelectionPolicy.GetDisplayName(
                        TrackKind.Subtitle,
                        description.Name,
                        subtitleLanguages.GetValueOrDefault(description.Id),
                        index + 1),
                    subtitleLanguages.GetValueOrDefault(description.Id),
                    description.Id == player.Spu))
                .ToArray();

            snapshot = new PlaybackTrackSnapshot(
                audio,
                subtitles,
                resolvedWhenTracksPresent || audio.Length > 0 || subtitles.Length > 0);
        }
        catch (Exception exception)
        {
            Log($"Track enumeration failed. {exception.GetType().Name}");
            return;
        }

        PublishTracks(snapshot, "probe", session, player);
    }

    private void PublishTracks(
        PlaybackTrackSnapshot snapshot,
        string source,
        PlaybackSessionToken session,
        MediaPlayer player)
    {
        bool changed;
        lock (_trackSync)
        {
            if (_currentSession != session || !ReferenceEquals(_player, player))
                return;
            changed = !TrackSnapshotsEqual(_tracks, snapshot);
            if (changed)
                _tracks = snapshot;
        }

        if (!changed)
            return;

        var audioLanguages = string.Join(",", snapshot.Audio.Select(track => track.LanguageCode ?? "unknown"));
        var subtitleLanguages = string.Join(",", snapshot.Subtitles.Select(track => track.LanguageCode ?? "unknown"));
        var selectedAudio = snapshot.Audio.FirstOrDefault(track => track.IsSelected)?.Key ?? "none";
        var selectedSubtitle = snapshot.Subtitles.FirstOrDefault(track => track.IsSelected)?.Key ?? "off";
        var message = $"event=playback.tracks engine=LibVLC source={source} resolved={snapshot.IsResolved} " +
                      $"audioCount={snapshot.Audio.Count} subtitleCount={snapshot.Subtitles.Count} " +
                      $"audioLanguages=[{audioLanguages}] subtitleLanguages=[{subtitleLanguages}] " +
                      $"selectedAudio={selectedAudio} selectedSubtitle={selectedSubtitle}";
        Log(message);
        LifecycleEvent?.Invoke(message);
        TracksChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool TryQueueTrackSelection(TrackKind kind, string? key, bool markDefaultApplied)
    {
        MediaPlayer? player;
        PlaybackSessionToken session;
        lock (_trackSync)
        {
            player = _player;
            if (player is null || _currentSession is not { } currentSession)
                return false;
            session = currentSession;

            if (kind == TrackKind.Audio &&
                !int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return false;
            if (kind == TrackKind.Subtitle && key is not null &&
                !int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return false;
            if (markDefaultApplied && kind == TrackKind.Subtitle)
                _defaultSubtitleApplied = true;
        }

        void ApplySelection()
        {
            if (!IsCurrentPlayer(session, player))
                return;

            try
            {
                var selected = kind == TrackKind.Audio
                    ? player.SetAudioTrack(int.Parse(key!, CultureInfo.InvariantCulture))
                    : player.SetSpu(key is null ? -1 : int.Parse(key, CultureInfo.InvariantCulture));
                Log($"event=playback.tracks.select engine=LibVLC kind={kind} key={key ?? "off"} success={selected}");
                RefreshVlcTracks(session, player, resolvedWhenTracksPresent: true);
            }
            catch (Exception exception)
            {
                Log($"Track selection failed. engine=LibVLC kind={kind} {exception.GetType().Name}");
            }
        }

        try
        {
            if (_view?.DispatcherQueue?.TryEnqueue(ApplySelection) == true)
                return true;
        }
        catch (Exception exception)
        {
            Log($"Track selection dispatcher enqueue failed. {exception.GetType().Name}");
        }

        _ = Task.Run(ApplySelection);
        return true;
    }

    private bool IsCurrentPlayer(PlaybackSessionToken session, MediaPlayer player)
    {
        lock (_trackSync)
            return _currentSession == session && ReferenceEquals(_player, player) && !_disposed;
    }

    private static bool TrackSnapshotsEqual(PlaybackTrackSnapshot left, PlaybackTrackSnapshot right) =>
        left.IsResolved == right.IsResolved &&
        left.Audio.SequenceEqual(right.Audio) &&
        left.Subtitles.SequenceEqual(right.Subtitles);

    private void PublishState(PlaybackSessionToken session, VlcPlaybackState state)
    {
        _view?.DispatcherQueue?.TryEnqueue(() =>
        {
            if (_currentSession == session || state is VlcPlaybackState.Stopping or VlcPlaybackState.Completed or VlcPlaybackState.Failed)
                StateChanged?.Invoke(this, new VlcPlaybackStateChangedEventArgs(session, state));
        });
    }

    private sealed class EventHandlers
    {
        private readonly Action<VlcPlaybackState> _publishState;
        private readonly Action<bool> _refreshTracks;
        private readonly Action _onPlaying;
        private readonly Action<string> _enqueuePhase;
        private int _invalidated;
        private int _firstFrameReported;

        public EventHandlers(
            PlaybackSessionToken session,
            MediaPlayer player,
            Action<VlcPlaybackState> publishState,
            Action<bool> refreshTracks,
            Action onPlaying,
            Action<string> enqueuePhase)
        {
            Session = session;
            _publishState = publishState;
            _refreshTracks = refreshTracks;
            _onPlaying = onPlaying;
            _enqueuePhase = enqueuePhase;
            Playing = (_, _) =>
            {
                if (IsCurrent)
                {
                    _enqueuePhase("Playing");
                    _publishState(VlcPlaybackState.Playing);
                    _onPlaying();
                }
            };
            Vout = (_, _) =>
            {
                if (IsCurrent && player.VoutCount > 0 && Interlocked.Exchange(ref _firstFrameReported, 1) == 0)
                {
                    _enqueuePhase("Vout");
                    Completion.TrySetResult(PlaybackAttemptResult.FirstFrame);
                }
            };
            EncounteredError = (_, _) =>
            {
                if (IsCurrent)
                {
                    _publishState(VlcPlaybackState.Failed);
                    Completion.TrySetResult(PlaybackAttemptResult.UnknownFailure);
                }
            };
            EndReached = (_, _) =>
            {
                if (IsCurrent)
                {
                    _publishState(VlcPlaybackState.Completed);
                    Completion.TrySetResult(PlaybackAttemptResult.UnknownFailure);
                }
            };
            ESAdded = (_, _) =>
            {
                if (IsCurrent)
                    _refreshTracks(true);
            };
            ESDeleted = (_, _) =>
            {
                if (IsCurrent)
                    _refreshTracks(true);
            };
            ESSelected = (_, _) =>
            {
                if (IsCurrent)
                    _refreshTracks(true);
            };
        }

        public TaskCompletionSource<PlaybackAttemptResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PlaybackSessionToken Session { get; }

        public EventHandler<EventArgs> Playing { get; }
        public EventHandler<MediaPlayerVoutEventArgs> Vout { get; }
        public EventHandler<EventArgs> EncounteredError { get; }
        public EventHandler<EventArgs> EndReached { get; }
        public EventHandler<MediaPlayerESAddedEventArgs> ESAdded { get; }
        public EventHandler<MediaPlayerESDeletedEventArgs> ESDeleted { get; }
        public EventHandler<MediaPlayerESSelectedEventArgs> ESSelected { get; }

        public bool IsCurrent => Volatile.Read(ref _invalidated) == 0;

        public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);
    }
}

internal static class LiveTimeshiftOptions
{
    // VLC 3 treats granularity as a per-file limit, not a cap on the whole paused backlog.
    internal const int GranularityBytes = 50 * 1024 * 1024;
    internal const int MaxCleanupFiles = 256;

    internal static string DirectoryPath(string localAppData) =>
        Path.IsPathFullyQualified(localAppData)
            ? Path.Combine(localAppData, "Tvivo", "timeshift")
            : throw new ArgumentException("Local app data path must be absolute.", nameof(localAppData));

    internal static IReadOnlyList<string> ForMedia(StreamKind kind, bool enabled, string? path) =>
        enabled && kind == StreamKind.Live && !string.IsNullOrWhiteSpace(path)
            ? [$":input-timeshift-path={path}", $":input-timeshift-granularity={GranularityBytes}"]
            : [];

    internal static int CleanupStaleFiles(string directory)
    {
        if (!Directory.Exists(directory))
            return 0;
        ThrowIfReparseDirectory(Path.GetDirectoryName(directory)!);
        ThrowIfReparseDirectory(directory);

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "vlc-timeshift.*", SearchOption.TopDirectoryOnly)
                     .Take(MaxCleanupFiles))
        {
            var name = Path.GetFileName(file);
            if (name.Length != "vlc-timeshift.".Length + 6 ||
                !name.StartsWith("vlc-timeshift.", StringComparison.Ordinal) ||
                !name["vlc-timeshift.".Length..].All(char.IsAsciiLetterOrDigit))
                continue;

            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    continue;
                File.Delete(file);
                removed++;
            }
            catch (IOException) { } // Active files can still be held by native VLC.
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    internal static void ThrowIfReparseDirectory(string directory)
    {
        if (Directory.Exists(directory) &&
            (new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Timeshift directory is a reparse point.");
    }
}
