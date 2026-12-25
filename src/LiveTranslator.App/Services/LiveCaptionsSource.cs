using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

using LiveTranslator.Core.Pipeline;

namespace LiveTranslator.App.Services;

public enum CaptionState { Stopped, Starting, Listening, Unavailable }

/// <summary>
/// Reads the recognized text out of Windows Live Captions through UI Automation.
/// Window discovery and hiding follow LiveCaptions-Translator (Apache-2.0).
/// </summary>
/// <remarks>
/// Polling runs on a dedicated thread and raises <see cref="TextChanged"/> the instant the text
/// differs, so caption latency is bounded by the poll interval (15 ms by default) rather than by
/// a chain of sleeping loops.
/// </remarks>
public sealed class LiveCaptionsSource : IDisposable
{
    private const string ProcessName = "LiveCaptions";
    private const string WindowClass = "LiveCaptionsDesktopWindow";
    private const string TextBlockId = "CaptionsTextBlock";

    // Unexpected failures (a UI Automation timeout, access denied, ...) are retried at this pace.
    private static readonly TimeSpan ErrorRetryDelay = TimeSpan.FromSeconds(1);

    // Guards the window state shared with the UI thread. Never held while waiting for Live Captions to
    // start or answer: the UI thread takes it when pausing or applying settings.
    private readonly object _gate = new();
    private readonly PollingThread _reader;
    private volatile int _pollMs = 15;
    private volatile bool _hideWindow = true;
    private AutomationElement? _window;
    private AutomationElement? _textBlock;
    private Process? _launchedByUs;
    private bool _hidden;
    private CaptionState _lastState = CaptionState.Stopped;
    private string _lastMessage = "";
    private string _lastText = "";

    public LiveCaptionsSource() => _reader = new PollingThread("LiveCaptions reader", ReadOnce, OnReadFailed);

    public event Action<string>? TextChanged;
    public event Action<CaptionState, string>? StateChanged;

    public int PollMs
    {
        get => _pollMs;
        set => _pollMs = Math.Clamp(value, 5, 500);
    }

    public bool HideWindow
    {
        get => _hideWindow;
        set
        {
            _hideWindow = value;
            lock (_gate)
            {
                if (_window is null)
                    return;
                if (value) Hide(_window);
                else Restore(_window);
            }
        }
    }

    public void Start() => _reader.Start();

    public void Stop()
    {
        _reader.Stop(TimeSpan.FromSeconds(2));
        Report(CaptionState.Stopped, "已暂停");
    }

    /// <summary>Stops reading and gives Live Captions back: restored if it was already open, closed if we started it.</summary>
    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            try
            {
                if (_launchedByUs is { HasExited: false } process)
                {
                    process.Kill();
                    process.WaitForExit(2000);
                }
                else if (_window is not null)
                {
                    Restore(_window);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ElementNotAvailableException or COMException)
            {
                // Already gone.
            }
            _window = null;
            _textBlock = null;
        }
    }

    private TimeSpan ReadOnce(CancellationToken ct)
    {
        if (_lastState == CaptionState.Stopped)
        {
            _lastText = "";
            Report(CaptionState.Starting, "正在连接 Windows 实时辅助字幕…");
        }

        var textBlock = _textBlock;
        if (textBlock is null)
        {
            // The caption text element only exists while speech is on screen, so poll for it
            // quickly; a missing window is a slower condition (launching / not installed).
            var attach = TryAttach(ct);
            if (attach != Attach.Ready)
                return TimeSpan.FromMilliseconds(attach == Attach.WaitingForSpeech ? 50 : 1000);
            textBlock = _textBlock!;
        }

        var text = textBlock.Current.Name ?? "";
        ct.ThrowIfCancellationRequested(); // paused meanwhile: the engine has been reset
        if (!string.Equals(text, _lastText, StringComparison.Ordinal))
        {
            _lastText = text;
            TextChanged?.Invoke(text);
        }
        return TimeSpan.FromMilliseconds(_pollMs);
    }

    private TimeSpan OnReadFailed(Exception ex)
    {
        AutomationElement? window;
        lock (_gate)
        {
            _textBlock = null;
            window = _window;
        }
        if (!IsAlive(window))
        {
            // Live Captions was closed: reattach, relaunching it if needed.
            lock (_gate)
            {
                _window = null;
                _hidden = false;
            }
            Report(CaptionState.Starting, "实时辅助字幕已断开，正在重新连接…");
        }
        if (IsElementGone(ex))
            return TimeSpan.FromMilliseconds(_pollMs);
        Report(CaptionState.Starting, $"读取实时辅助字幕出错，正在重试：{ex.Message}");
        return ErrorRetryDelay;
    }

    /// <summary>The routine ways UI Automation says that an element went away.</summary>
    private static bool IsElementGone(Exception ex) => ex is ElementNotAvailableException or COMException or InvalidOperationException;

    private enum Attach { Ready, WaitingForSpeech, NoWindow }

    private Attach TryAttach(CancellationToken ct)
    {
        var window = _window;
        if (window is null)
        {
            window = FindWindow() ?? Launch(ct);
            ct.ThrowIfCancellationRequested();
            if (window is null)
            {
                Report(CaptionState.Unavailable,
                    "找不到 Windows 实时辅助字幕（需要 Windows 11 22H2 及以上）。仍可在右下角手动输入文字翻译。");
                return Attach.NoWindow;
            }
            EnsureOnScreen(window);
            lock (_gate)
                _window = window;
        }

        lock (_gate)
        {
            ct.ThrowIfCancellationRequested(); // Dispose() may have given the window back already
            if (_hideWindow && !_hidden)
                Hide(window);
        }

        var textBlock = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, TextBlockId));
        ct.ThrowIfCancellationRequested();
        _textBlock = textBlock;
        Report(CaptionState.Listening, textBlock is null ? "已连接实时辅助字幕，等待语音…" : "正在监听实时辅助字幕");
        return textBlock is null ? Attach.WaitingForSpeech : Attach.Ready;
    }

    private static bool IsAlive(AutomationElement? window)
    {
        if (window is null)
            return false;
        try
        {
            _ = window.Current.ProcessId;
            return true;
        }
        catch (Exception)
        {
            return false; // whatever the reason, it cannot be read any more
        }
    }

    private void Report(CaptionState state, string message)
    {
        if (state == _lastState && message == _lastMessage)
            return;
        _lastState = state;
        _lastMessage = message;
        StateChanged?.Invoke(state, message);
    }

    private static AutomationElement? FindWindow() =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, WindowClass));

    /// <summary>Starts Live Captions if needed and waits for its window; can take seconds, so call it without the lock.</summary>
    private AutomationElement? Launch(CancellationToken ct)
    {
        try
        {
            if (Process.GetProcessesByName(ProcessName).Length == 0)
            {
                var process = Process.Start(new ProcessStartInfo(ProcessName + ".exe") { UseShellExecute = true });
                lock (_gate)
                    _launchedByUs = process;
            }
        }
        catch (Win32Exception)
        {
            return null; // not installed on this Windows version
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (FindWindow() is { } window)
                return window;
            if (ct.WaitHandle.WaitOne(100))
                break;
        }
        return null;
    }

    private static nint Handle(AutomationElement window) => new(window.Current.NativeWindowHandle);

    /// <summary>UI Automation stops reporting text for a window placed off-screen.</summary>
    private static void EnsureOnScreen(AutomationElement window)
    {
        var hWnd = Handle(window);
        if (!NativeMethods.GetWindowRect(hWnd, out var rect))
            return;
        if (rect.Left < 0 || rect.Top < 0 || rect.Right - rect.Left < 100 || rect.Bottom - rect.Top < 100)
            NativeMethods.MoveWindow(hWnd, 800, 600, 600, 200, true);
    }

    private void Hide(AutomationElement window)
    {
        var hWnd = Handle(window);
        NativeMethods.ShowWindow(hWnd, NativeMethods.SW_MINIMIZE);
        NativeMethods.SetExStyleFlag(hWnd, NativeMethods.WS_EX_TOOLWINDOW, true); // also hides it from the taskbar
        _hidden = true;
    }

    private void Restore(AutomationElement window)
    {
        var hWnd = Handle(window);
        NativeMethods.SetExStyleFlag(hWnd, NativeMethods.WS_EX_TOOLWINDOW, false);
        NativeMethods.ShowWindow(hWnd, NativeMethods.SW_RESTORE);
        _hidden = false;
    }
}
