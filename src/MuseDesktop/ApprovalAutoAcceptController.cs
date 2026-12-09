using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseDesktop.Core;

namespace MuseDesktop;

/// <summary>Native opt-in gate for every scan. No autonomous timer is installed in the page.</summary>
internal sealed class ApprovalAutoAcceptController
{
    private static readonly ConditionalWeakTable<WebView2, ApprovalAutoAcceptController> Attached = new();
    private readonly Window _window;
    private readonly WebView2 _view;
    private readonly CoreWebView2 _core;
    private readonly MainWindow _main;
    private readonly string _profileId;
    private readonly DispatcherTimer _timer;
    private bool _busy, _stopped, _wasEnabled;
    private string _currentGateStatus = "not-run";
    private string _lastAutomaticScanResult = "not-run";
    private DateTimeOffset? _lastAutomaticScanAt;
    private string _lastNonEmptyScanResult = "not-run";
    private DateTimeOffset? _lastNonEmptyScanAt;
    private DateTimeOffset? _lastDispatchAt;
    private bool ViewAvailable => _window.IsVisible && _window.IsEnabled &&
        _window.WindowState != WindowState.Minimized && _view.IsVisible && _view.IsEnabled;
    private bool PageVisible => _window.IsVisible &&
        _window.WindowState != WindowState.Minimized && _view.IsVisible;

    private static readonly HashSet<string> AutomaticScanResults = new(StringComparer.Ordinal)
    {
        "blocked", "unrecognised", "ambiguous", "none", "duplicate", "pending", "clicked",
    };
    private static readonly HashSet<string> DiagnosticProbeResults = new(StringComparer.Ordinal)
    {
        "blocked", "unrecognised", "ambiguous", "none", "candidate",
    };

    internal static void Attach(Window window, WebView2 view, string? profileId)
    {
        if (string.IsNullOrEmpty(profileId) || view.CoreWebView2 is null) return;
        Window? owner = window;
        while (owner is not null && owner is not MainWindow) owner = owner.Owner;
        var main = owner as MainWindow; // Never borrow consent from an unrelated workspace/window.
        if (main is null) return;
        if (Attached.TryGetValue(view, out var previous)) previous.Stop();
        Attached.Remove(view);
        Attached.Add(view, new ApprovalAutoAcceptController(window, view, main, profileId));
    }

    internal static Task<string> RunDiagnosticsAsync(WebView2 view)
    {
        if (!Attached.TryGetValue(view, out var controller))
            return Task.FromResult(Strings.Get("approval.diagnostic_not_attached"));
        return controller.RunDiagnosticsAsync();
    }

    private ApprovalAutoAcceptController(Window window, WebView2 view, MainWindow main, string profileId)
    {
        _window = window; _view = view; _core = view.CoreWebView2;
        _main = main; _profileId = profileId;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += OnTick;
        _window.Closed += OnClosed;
        _timer.Start();
    }

    private async void OnTick(object? sender, EventArgs args)
    {
        if (_busy || _stopped) return;
        _busy = true;
        try
        {
            if (!ReferenceEquals(_view.CoreWebView2, _core))
            {
                RecordGateStatus("view-replaced");
                Stop();
                return;
            }
            var profileEnabled = _main.IsAutoAcceptApprovalEnabled(_profileId);
            var appUnlocked = !_main.IsApprovalAutomationLocked;
            var viewAvailable = ViewAvailable;
            var routeAllowed = DualMode.RestorableRoute(_core.Source) is not null;
            var desktopUnlocked = profileEnabled && appUnlocked && viewAvailable &&
                routeAllowed && InputDesktopIsUnlocked();
            var enabled = _main.CanAutoAcceptApprovals(_profileId) && viewAvailable;
            if (!ApprovalAutoAccept.CanRun(enabled, true, true, _core.Source) || !desktopUnlocked)
            {
                RecordGateStatus(!profileEnabled ? "setting-off" :
                    !appUnlocked ? "app-locked" :
                    !viewAvailable ? "view-unavailable" :
                    !routeAllowed ? "route-blocked" : "desktop-locked");
                var reset = _wasEnabled && DualMode.RestorableRoute(_core.Source) is not null;
                _wasEnabled = false;
                if (reset)
                    await _core.ExecuteScriptAsync(ApprovalAutoAccept.ResetPendingScript);
                return;
            }
            _wasEnabled = true;
            RecordGateStatus("ready");
            // Recheck consent immediately before dispatch. Turning off/locking
            // prevents future attempts; an already-dispatched action cannot be undone.
            if (!_main.CanAutoAcceptApprovals(_profileId) || !ViewAvailable) return;
            var result = await _core.ExecuteScriptAsync(ApprovalAutoAccept.Script);
            var status = SafeScriptStatus(result, AutomaticScanResults);
            RecordAutomaticScan(status);
            if (status == "clicked")
            {
                _lastDispatchAt = DateTimeOffset.UtcNow;
                _main.RecordAutoApprovalAttempt();
            }
        }
        catch (ObjectDisposedException) { RecordAutomaticScan("runtime-error"); RecordGateStatus("runtime-error"); Stop(); }
        catch (InvalidOperationException) { RecordAutomaticScan("runtime-error"); RecordGateStatus("runtime-error"); Stop(); }
        catch
        {
            RecordAutomaticScan("runtime-error");
            RecordGateStatus("runtime-error");
            /* DOM/runtime changes fail closed; never log page text or an exception payload. */
        }
        finally { _busy = false; }
    }

    private async Task<string> RunDiagnosticsAsync()
    {
        var profileEnabled = _main.IsAutoAcceptApprovalEnabled(_profileId);
        var appUnlocked = !_main.IsApprovalAutomationLocked;
        var viewAvailable = ViewAvailable;
        var desktopUnlocked = InputDesktopIsUnlocked();
        var routeAllowed = DualMode.RestorableRoute(_core.Source) is not null;
        var pageResult = _stopped ? "controller-stopped" :
            !ReferenceEquals(_view.CoreWebView2, _core) ? "view-replaced" :
            !PageVisible ? "view-unavailable" :
            !appUnlocked ? "app-locked" :
            !desktopUnlocked ? "desktop-locked" :
            !routeAllowed ? "route-blocked" :
            _busy ? "live-scan-busy" : "not-run";

        if (pageResult == "not-run")
        {
            _busy = true;
            try
            {
                var raw = await _core.ExecuteScriptAsync(ApprovalAutoAccept.DiagnosticScript);
                pageResult = SafeScriptStatus(raw, DiagnosticProbeResults);
            }
            catch
            {
                pageResult = "probe-error";
            }
            finally { _busy = false; }
        }

        var lastScan = _lastAutomaticScanAt is { } at
            ? $"{_lastAutomaticScanResult} @ {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)}"
            : _lastAutomaticScanResult;
        var lastNonEmptyScan = _lastNonEmptyScanAt is { } nonEmptyAt
            ? $"{_lastNonEmptyScanResult} @ {nonEmptyAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)}"
            : _lastNonEmptyScanResult;
        var lastDispatch = _lastDispatchAt is { } dispatchAt
            ? $"clicked @ {dispatchAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)}"
            : "none";
        return Strings.Format("approval.diagnostic_report",
            profileEnabled ? Strings.Get("approval.diagnostic_on") : Strings.Get("approval.diagnostic_off"),
            appUnlocked ? Strings.Get("approval.diagnostic_yes") : Strings.Get("approval.diagnostic_no"),
            viewAvailable ? Strings.Get("approval.diagnostic_yes") : Strings.Get("approval.diagnostic_no"),
            desktopUnlocked ? Strings.Get("approval.diagnostic_yes") : Strings.Get("approval.diagnostic_no"),
            routeAllowed ? Strings.Get("approval.diagnostic_yes") : Strings.Get("approval.diagnostic_no"),
            _currentGateStatus,
            lastScan,
            lastNonEmptyScan,
            lastDispatch,
            pageResult);
    }

    private void RecordGateStatus(string status) => _currentGateStatus = status;

    private void RecordAutomaticScan(string result)
    {
        _lastAutomaticScanResult = result;
        _lastAutomaticScanAt = DateTimeOffset.UtcNow;
        if (result != "none")
        {
            _lastNonEmptyScanResult = result;
            _lastNonEmptyScanAt = _lastAutomaticScanAt;
        }
    }

    private static string SafeScriptStatus(string raw, HashSet<string> allowed)
    {
        if (raw.Length > 64)
            return "unexpected-result";
        try
        {
            var status = JsonSerializer.Deserialize<string>(raw);
            return status is not null && allowed.Contains(status) ? status : "unexpected-result";
        }
        catch { return "unexpected-result"; }
    }

    private void OnClosed(object? sender, EventArgs e) => Stop();
    private void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _window.Closed -= OnClosed;
    }

    // Unlike WPF IsVisible, this also refuses the lock screen and UAC's
    // secure desktop, including a launch that occurred while already locked.
    private static bool InputDesktopIsUnlocked()
    {
        var desktop = OpenInputDesktop(0, false, 1 /* DESKTOP_READOBJECTS */);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformation(desktop, 2 /* UOI_NAME */, name, name.Capacity * 2, out _) &&
                   name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetUserObjectInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder data, int length, out int needed);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr handle);
}
