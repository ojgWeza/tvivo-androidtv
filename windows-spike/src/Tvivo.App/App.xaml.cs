using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using Tvivo.Core;
using Tvivo.Infrastructure;
using Tvivo.Playback;

[assembly: InternalsVisibleTo("Tvivo.App.Tests")]

namespace Tvivo.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; }
    private static Mutex? _singleInstanceMutex;
    private Window? _window;

    static App()
    {
        LaunchDiagnostics.Write("App static initialization entered");
        try
        {
            Services = ConfigureServices();
            LaunchDiagnostics.Write("App services configured");
        }
        catch (Exception exception)
        {
            LaunchDiagnostics.WriteException("App static initialization failed", exception);
            throw;
        }
    }

    public App()
    {
        TimingOperation.UiDispatcherQueue = TimingOperation.GetCurrentDispatcherQueue();
        LaunchDiagnostics.Write("App constructor entered");
        LaunchDiagnostics.Write($"event=app.version version={typeof(App).Assembly.GetName().Version}");
        PerfToggles.LogStartup(LaunchDiagnostics.Write);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        ConfigureXamlDiagnostics();
        InitializeComponent();
        // Interface-thread failures fail fast inside XAML and never reach the AppDomain handler,
        // so without this a crash leaves nothing in the log. The crash itself is not suppressed.
        UnhandledException += OnXamlUnhandledException;
        LaunchDiagnostics.Write("App XAML initialized");
    }

    private void OnXamlUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args) =>
        LaunchDiagnostics.WriteXamlFailure(args.Message, args.Exception);

    private void ConfigureXamlDiagnostics()
    {
        if (PerfToggles.IsDisabled("xamltrace")) return;

        var debugSettings = DebugSettings;
        debugSettings.IsXamlResourceReferenceTracingEnabled = true;
        debugSettings.IsBindingTracingEnabled = true;
        debugSettings.XamlResourceReferenceFailed += (_, _) =>
            LaunchDiagnostics.Write("XAML resource reference failed");
        debugSettings.BindingFailed += (_, _) =>
            LaunchDiagnostics.Write("XAML binding failed");
#if TVIVO_XAML_DIAGNOSTICS
        debugSettings.FailFastOnErrors = true;
        LaunchDiagnostics.Write("XAML diagnostics enabled: FailFastOnErrors=true");
#else
        LaunchDiagnostics.Write("XAML diagnostics enabled: FailFastOnErrors=false");
#endif
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var launchTiming = new TimingOperation("startup.launch");
        launchTiming.Mark("begin");
        try
        {
            var mutexName = SingleInstanceGuard.GetMutexName(Environment.GetEnvironmentVariable("TVIVO_DATA_ROOT"));
            if (!SingleInstanceGuard.TryAcquire(mutexName, out var acquiredMutex))
            {
                var activated = SingleInstanceGuard.ActivateExistingInstance(Process.GetCurrentProcess().Id);
                LaunchDiagnostics.Write($"event=app.second-instance activated-existing={activated.ToString().ToLowerInvariant()}");
                Environment.Exit(0);
                return;
            }
            _singleInstanceMutex = acquiredMutex;
            GC.KeepAlive(_singleInstanceMutex);

            LaunchDiagnostics.Write("OnLaunched entered");
            if (Environment.GetEnvironmentVariable("TVIVO_NET_LOG") == "1")
            {
                NetworkTally.Log = LaunchDiagnostics.Write;
                NetworkTally.StartPeriodicLog(TimeSpan.FromSeconds(30));
            }
            _window ??= new MainWindow();
            launchTiming.Mark("window-constructed");
            ((MainWindow)_window).WriteAppStartDiagnostics();
            ((MainWindow)_window).PrepareForActivation();
            LaunchDiagnostics.Write("MainWindow constructed; startup window state applied; activating");
            _window.Activate();
            launchTiming.Mark("activated");
            TimingFrame.AfterNextFrame(launchTiming, "first-frame");
#if DEBUG && TVIVO_SCOUT
            Scout.Adapters.WinUI.ProbeHost.Start(_window);
#endif
            LaunchDiagnostics.Write("MainWindow activated");
        }
        catch (Exception exception)
        {
            LaunchDiagnostics.WriteExceptionDetails("OnLaunched failed", exception);
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICatalogProvider>(_ => new XtreamCatalogProvider(epgLog: LaunchDiagnostics.Write));
        services.AddSingleton<IEpgProvider>(sp => (IEpgProvider)sp.GetRequiredService<ICatalogProvider>());
        services.AddSingleton<EpgCoordinator>();
        services.AddSingleton(sp => new SqliteCatalogRepository(timing: (operation, phase, ms, stepMs) =>
            LaunchDiagnostics.Write($"event=timing op={operation} phase={phase} ms={ms} stepMs={stepMs} uiThread={TimingOperation.IsUiThread.ToString().ToLowerInvariant()}")));
        services.AddSingleton<IFileSizeProbe>(_ => new HttpFileSizeProbe(log: LaunchDiagnostics.Write));
        services.AddSingleton<SpotlightSettingsService>();
        services.AddSingleton<CatalogRefreshService>();
        services.AddSingleton<ICredentialStore, DpapiCredentialStore>();
        services.AddSingleton<VlcPlaybackEngine>();
        services.AddSingleton<FFmpegInteropPlaybackEngine>();
        return services.BuildServiceProvider();
    }

    private static void OnUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception exception)
            LaunchDiagnostics.WriteException($"Unhandled exception (terminating={args.IsTerminating})", exception);
        else
            LaunchDiagnostics.WriteUnhandled($"Unhandled exception (terminating={args.IsTerminating})");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        LaunchDiagnostics.WriteException("Unobserved task exception", args.Exception);
        args.SetObserved();
    }
}

internal static class LaunchDiagnostics
{
    private static readonly object Sync = new();
    private static readonly BlockingCollection<LogItem> Pending = new(512);
    private static readonly Task Writer = Task.Factory.StartNew(WriteLoop, CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);
    private static readonly string[] Breadcrumbs = new string[60];
    private static int _breadcrumbNext;
    private static int _breadcrumbCount;
    private static int _droppedLines;
    private static readonly bool VerboseDiagnostics = Environment.GetEnvironmentVariable("TVIVO_DIAG") == "1";
    private static long _lastResumeLogAt;
    private static long _lastArtworkLogAt;
    private static readonly SecretScrubber Scrubber = new();
    private static readonly string SessionId = Guid.NewGuid().ToString("N");
    private const long MaxLogBytes = 1024 * 1024;
    private const int MaxExportLines = 400;
    private const int MaxExportChars = 65536;
    internal static string LogPath { get; set; } = Tvivo.Core.TvivoDataPaths.For("tvivo-launch.log");
    private static string _engine = "unknown";
    private static string _theme = "unknown";

    internal static void SetAppContext(string engine, string theme)
    {
        lock (Sync)
        {
            _engine = SanitizeLabel(engine);
            _theme = SanitizeLabel(theme);
        }
    }

    internal static void WriteAppStart()
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var version = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";
#if DEBUG
        SentryBridge.Start(version);
#endif
        Write($"event=app.start version={version} config={configuration} engine={_engine} theme={_theme}");
    }

    public static void SetActiveSecrets(ProviderConnection connection) =>
        Scrubber.SetActiveSecrets(connection.Endpoint.Host, connection.Username, connection.Password);

    public static void ClearActiveSecrets() => Scrubber.Clear();

    private static string Sanitize(string message)
    {
        // Values are replaced first: a bare media path, quoted MRL or exception message
        // may contain credentials without a URL scheme or named field.
        var safeMessage = Scrubber.Scrub(message);
        safeMessage = Regex.Replace(safeMessage,
            @"(?i)\b(?:https?|rtsp)://[^\s\]\)\}""']+", "[redacted-url]");
        safeMessage = Regex.Replace(safeMessage,
            @"(?i)/(?:series|movie|live)/[^/\s""']+/[^/\s""']+/[^\s\)\}""']+", "[redacted-path]");
        safeMessage = Regex.Replace(safeMessage,
            @"(?i)\b(?:username|password|accountid|account_id|itemid|item_id|streamid|stream_id|episodeid|episode_id)\s*[=:]\s*[^\s;,]+", "[redacted-field]");
        safeMessage = Regex.Replace(safeMessage,
            @"(?i)\b(?:set-cookie|cookie)\s*:\s*[^\r\n]+", "[redacted-cookie]");
        if (safeMessage.Length > 4096) safeMessage = safeMessage[..4096] + "[truncated]";
        return safeMessage;
    }

    public static void Write(string message)
    {
        if (message.Contains("event=perf.artwork", StringComparison.Ordinal) &&
            (!VerboseDiagnostics || !Throttle(ref _lastArtworkLogAt, TimeSpan.FromSeconds(60)))) return;
        if (message.Contains("event=resume.save", StringComparison.Ordinal) &&
            !message.Contains("forced=true", StringComparison.Ordinal) &&
            !Throttle(ref _lastResumeLogAt, TimeSpan.FromSeconds(60))) return;
        if (!VerboseDiagnostics && IsSuppressed(message)) return;
        var safeMessage = Sanitize(message);
        var line = $"{DateTimeOffset.Now:O} session={SessionId} {safeMessage}{Environment.NewLine}";
        Debug.Write(line);
#if DEBUG
        SentryBridge.OnLog(safeMessage);
#endif
        if (!Pending.TryAdd(new LogItem(line, null, LogPath))) Interlocked.Increment(ref _droppedLines);
    }

    private static bool IsSuppressed(string message)
    {
        if (message.Contains("event=window.move", StringComparison.Ordinal) ||
            message.Contains("event=wheelprobe", StringComparison.Ordinal) && !message.Contains("event=wheelprobe.start", StringComparison.Ordinal) ||
            message.Contains("event=keyprobe", StringComparison.Ordinal) ||
            message.Contains(".cursor-", StringComparison.Ordinal) || message.Contains("event=cinema.cursor", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool Throttle(ref long last, TimeSpan interval)
    {
        var now = Environment.TickCount64;
        while (true)
        {
            var previous = Volatile.Read(ref last);
            if (now - previous < interval.TotalMilliseconds) return false;
            if (Interlocked.CompareExchange(ref last, now, previous) == previous) return true;
        }
    }

    private static void WriteCrash(string message)
    {
        FlushCrashQueue();
        WriteCrashNow(message);
    }

    private static void WriteCrashNow(string message)
    {
        var safeMessage = Sanitize(message);
        var line = $"{DateTimeOffset.Now:O} session={SessionId} {safeMessage}{Environment.NewLine}";
        Debug.Write(line);
#if DEBUG
        SentryBridge.OnLog(safeMessage);
#endif
        Append(line, LogPath);
    }

    internal static bool IsVerboseDiagnosticsEnabled => VerboseDiagnostics;

    internal static void Breadcrumb(string value)
    {
        var safe = Sanitize(value);
        lock (Breadcrumbs)
        {
            Breadcrumbs[_breadcrumbNext] = $"{DateTimeOffset.Now:O} {safe}";
            _breadcrumbNext = (_breadcrumbNext + 1) % Breadcrumbs.Length;
            _breadcrumbCount = Math.Min(_breadcrumbCount + 1, Breadcrumbs.Length);
        }
    }

    private static void WriteLoop()
    {
        foreach (var item in Pending.GetConsumingEnumerable())
        {
            if (item.Line is not null) Append(item.Line, item.Path);
            item.Flushed?.TrySetResult();
        }
    }

    private static void Append(string line, string path)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                DiagnosticLogRotation.RotateIfNeeded(path, Encoding.UTF8.GetByteCount(line), MaxLogBytes);
                File.AppendAllText(path, line);
            }
        }
        catch { Debug.WriteLine("Unable to write tvivo-launch.log"); }
    }

    internal static void Flush(TimeSpan timeout)
        => FlushCore(timeout);

    private static void FlushCrashQueue()
        => FlushCore(TimeSpan.FromSeconds(2)); // a stuck writer must never block the crash line

    private static void FlushCore(TimeSpan timeout)
    {
        if (Task.CurrentId == Writer.Id) return;
        var dropped = Interlocked.Exchange(ref _droppedLines, 0);
        if (dropped > 0)
        {
            if (timeout == Timeout.InfiniteTimeSpan)
                WriteCrashNow($"event=diagnostics.dropped count={dropped}");
            else
            {
                var safeMessage = Sanitize($"event=diagnostics.dropped count={dropped}");
                var line = $"{DateTimeOffset.Now:O} session={SessionId} {safeMessage}{Environment.NewLine}";
                if (!Pending.TryAdd(new LogItem(line, null, LogPath))) Interlocked.Add(ref _droppedLines, dropped);
            }
        }
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new LogItem(null, flushed, LogPath);
        if (timeout == Timeout.InfiniteTimeSpan) Pending.Add(barrier);
        else if (!Pending.TryAdd(barrier, timeout)) return;
        if (timeout == Timeout.InfiniteTimeSpan) flushed.Task.GetAwaiter().GetResult();
        else flushed.Task.Wait(timeout);
    }

    private sealed record LogItem(string? Line, TaskCompletionSource? Flushed, string Path);

    public static string ExportRecent()
    {
        Flush(TimeSpan.FromSeconds(2)); // the newest lines may still be queued
        lock (Sync)
        {
            try
            {
                if (!File.Exists(LogPath)) return "No diagnostics available.";
                var lines = new Queue<string>();
                var noisyLinesOmitted = 0;
                foreach (var line in File.ReadLines(LogPath))
                {
                    if (!line.Contains($"session={SessionId} ", StringComparison.Ordinal)) continue;
                    var safeLine = Sanitize(line);
                    if (IsNoisy(safeLine))
                    {
                        noisyLinesOmitted++;
                        continue;
                    }
                    lines.Enqueue(safeLine);
                    if (lines.Count > MaxExportLines) lines.Dequeue();
                }
                var header = Sanitize($"Diagnostics appVersion={typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown"} config={BuildConfiguration()} engine={_engine} theme={_theme} os=\"{SanitizeLabel(Environment.OSVersion.VersionString)}\" session={SessionId} utc={DateTimeOffset.UtcNow:O}");
                var outputLines = new List<string> { header, $"{noisyLinesOmitted} noisy lines omitted" };
                outputLines.AddRange(lines);
                while (outputLines.Count > 2 && string.Join(Environment.NewLine, outputLines).Length > MaxExportChars)
                    outputLines.RemoveAt(2);
                var output = string.Join(Environment.NewLine, outputLines);
                return output.Length > MaxExportChars ? output[..MaxExportChars] : output;
            }
            catch
            {
                return "Diagnostics could not be read.";
            }
        }
    }

    private static bool IsNoisy(string line) =>
        line.Contains("event=perf.surface", StringComparison.Ordinal) ||
        line.Contains("event=perf.process", StringComparison.Ordinal) ||
        line.Contains("event=perf.timergap", StringComparison.Ordinal) ||
        line.Contains("event=perf.shelfwindow", StringComparison.Ordinal) ||
        line.Contains("event=hover.metadata", StringComparison.Ordinal) ||
        line.Contains("event=artwork.", StringComparison.Ordinal) &&
            !line.Contains("event=artwork.failure", StringComparison.Ordinal) ||
        line.Contains("BACK-TRACE", StringComparison.Ordinal) &&
            line.Contains("compositor-frame", StringComparison.Ordinal);

    private static string SanitizeLabel(string value) =>
        Regex.Replace(value, @"[\r\n\t\x00-\x1F\x7F]+", " ").Trim();

    private static string BuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    public static void WriteException(string message, Exception exception)
    {
        FlushCrashQueue();
        var label = Scrubber.HasActiveSecrets ? message : "Exception before account registration";
        WriteCrash($"{label}: {exception.GetType().Name} (message omitted)");
    }

    internal static void WriteUnhandled(string message)
    {
        FlushCrashQueue();
        WriteCrash(message);
    }

    public static void WriteXamlFailure(string? message, Exception? exception)
    {
        FlushCrashQueue();
        // The text is kept only once the scrubber knows the account secrets; addresses are always removed.
        var text = !Scrubber.HasActiveSecrets ? "(message omitted)" :
            System.Text.RegularExpressions.Regex.Replace(message ?? string.Empty, @"[a-zA-Z]+://\S+", "<url>")
                .ReplaceLineEndings(" | ");
        if (text.Length > 800) text = text[..800];
        WriteCrash($"event=crash.xaml type={exception?.GetType().Name ?? "unknown"} hresult=0x{exception?.HResult ?? 0:X8} message={text}");
        var stack = exception?.StackTrace?.ReplaceLineEndings(" | ");
        if (!string.IsNullOrWhiteSpace(stack) && Scrubber.HasActiveSecrets)
            WriteCrash($"event=crash.xaml.stack {(stack.Length > 1500 ? stack[..1500] : stack)}");
        lock (Breadcrumbs)
        {
            var start = (_breadcrumbNext - _breadcrumbCount + Breadcrumbs.Length) % Breadcrumbs.Length;
            for (var index = 0; index < _breadcrumbCount; index++)
                Append($"{DateTimeOffset.Now:O} session={SessionId} event=crash.breadcrumb {Breadcrumbs[(start + index) % Breadcrumbs.Length]}{Environment.NewLine}", LogPath);
        }
        FlushCrashQueue();
    }

    public static void WriteExceptionDetails(string message, Exception exception)
    {
        Flush(TimeSpan.FromMilliseconds(750));
        WriteException(message, exception);
        var label = Scrubber.HasActiveSecrets ? message : "Exception before account registration";
        WriteCrash($"{label} hresult: 0x{exception.HResult:X8}");
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            WriteCrash($"{label} inner: {inner.GetType().Name}");
            WriteCrash($"{label} inner hresult: 0x{inner.HResult:X8}");
        }
    }
}

internal sealed class TimingOperation
{
    internal static Microsoft.UI.Dispatching.DispatcherQueue? UiDispatcherQueue { get; set; }
    internal static bool IsUiThread => UiDispatcherQueue?.HasThreadAccess == true;

    internal static Microsoft.UI.Dispatching.DispatcherQueue? GetCurrentDispatcherQueue()
    {
        try { return Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(); }
        catch { return null; }
    }
    private readonly string _name;
    private readonly string? _mode;
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _last = Stopwatch.GetTimestamp();

    internal TimingOperation(string name, string? mode = null)
    {
        _name = name;
        _mode = mode;
    }

    internal void Mark(string phase)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (long)Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds;
        var step = (long)Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
        _last = now;
        var mode = _mode is null ? string.Empty : $" mode={_mode}";
        LaunchDiagnostics.Write($"event=timing op={_name} phase={phase} ms={elapsed} stepMs={step}{mode} uiThread={IsUiThread.ToString().ToLowerInvariant()}");
    }
}

internal static class TimingFrame
{
    internal static void AfterNextFrame(TimingOperation operation, string phase)
    {
        EventHandler<object> handler = null!;
        handler = (_, _) =>
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= handler;
            operation.Mark(phase);
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += handler;
    }
}
