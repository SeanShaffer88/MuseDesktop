using System.Windows;
using MuseDesktop.Core;

namespace MuseDesktop;

/// <summary>
/// The Diagnostics window (S8 #73/#74/#77/#78; S10 #89/#90/#93 made it
/// the full panel): a read-only report the main window's provider
/// composes on demand (runtime health, proxy, memory, startup
/// timings, file paths — and since S10 also architecture, Windows and
/// .NET versions, the active profile, the update channel, data sizes,
/// and the most recent errors, redacted). Below the intro sits the
/// Page health section: a button that probes the loaded page through
/// the main window's provider and lists Core's per-feature verdicts
/// for the page-based features (bookmarks, drafts, export, approval
/// alerts). Below that, the Field pass section opens the guided
/// on-machine checklist (the user's own verdicts, kept on this PC)
/// through an optional delegate. Refresh re-asks the report
/// provider; Copy puts the report on the clipboard. The S10 actions
/// (export support bundle, open today's log, copy last error) are
/// optional delegates from the main window, shown only when supplied.
/// </summary>
public partial class DiagnosticsWindow : Window
{
    private readonly Func<Task<string>> _reportProvider;
    private int _reportGeneration;
    private readonly Action? _onRollback;
    private readonly Action? _onExportBundle;
    private readonly Action? _onOpenLog;
    private readonly Func<string?>? _lastErrorProvider;
    private readonly Func<Task<IReadOnlyList<PageHealthFinding>?>>? _pageHealthProvider;
    private readonly Func<Task<string>>? _approvalAutoAcceptProvider;
    private readonly Action? _onOpenFieldPass;

    /// <summary>
    /// <paramref name="rollbackLabel"/> + <paramref name="onRollback"/>
    /// (v0.13.0, S9 #84) show the "Reinstall previous version" button
    /// when the updater has a usable kept installer; the owner window
    /// owns the confirm + launch + exit. The S10 delegates
    /// (<paramref name="onExportBundle"/>, <paramref name="onOpenLog"/>,
    /// <paramref name="lastErrorProvider"/>) light up the support
    /// actions row; the main window supplies all three.
    /// </summary>
    public DiagnosticsWindow(Func<Task<string>> reportProvider,
        string? rollbackLabel = null, Action? onRollback = null,
        Action? onExportBundle = null, Action? onOpenLog = null,
        Func<string?>? lastErrorProvider = null,
        Func<Task<IReadOnlyList<PageHealthFinding>?>>? pageHealthProvider = null,
        Action? onOpenFieldPass = null,
        Func<Task<string>>? approvalAutoAcceptProvider = null)
    {
        _reportProvider = reportProvider;
        _onRollback = onRollback;
        _onExportBundle = onExportBundle;
        _onOpenLog = onOpenLog;
        _lastErrorProvider = lastErrorProvider;
        _pageHealthProvider = pageHealthProvider;
        _approvalAutoAcceptProvider = approvalAutoAcceptProvider;
        _onOpenFieldPass = onOpenFieldPass;
        InitializeComponent();
        if (pageHealthProvider is not null)
        {
            PageHealthPanel.Visibility = Visibility.Visible;
            PageHealthText.Text = Strings.Get("page_health_not_run");
        }
        if (approvalAutoAcceptProvider is not null)
        {
            ApprovalAutoAcceptPanel.Visibility = Visibility.Visible;
            ApprovalAutoAcceptText.Text = Strings.Get("approval.diagnostic_not_run");
        }
        if (onOpenFieldPass is not null)
            FieldPassPanel.Visibility = Visibility.Visible;
        if (rollbackLabel is not null && onRollback is not null)
        {
            RollbackButton.Content = rollbackLabel;
            RollbackButton.Visibility = Visibility.Visible;
        }
        if (onExportBundle is not null)
            ExportBundleButton.Visibility = Visibility.Visible;
        if (onOpenLog is not null)
            OpenLogButton.Visibility = Visibility.Visible;
        if (lastErrorProvider is not null)
            CopyLastErrorButton.Visibility = Visibility.Visible;
        _ = RefreshReportAsync();
    }

    /// <summary>
    /// Run the Page health check (Diagnostics): ask the main window
    /// to probe the loaded page and list Core's per-feature verdicts.
    /// A null result means no page is loaded yet — say so and leave
    /// the button ready for another run.
    /// </summary>
    private async void OnRunPageHealth(object sender, RoutedEventArgs e)
    {
        if (_pageHealthProvider is null)
            return;
        RunPageHealthButton.IsEnabled = false;
        PageHealthText.Text = Strings.Get("page_health_checking");
        try
        {
            var findings = await _pageHealthProvider();
            PageHealthText.Text = findings is null
                ? Strings.Get("page_health_no_page")
                : string.Join("\n", PageHealth.RenderLines(findings));
        }
        catch (Exception)
        {
            PageHealthText.Text = Strings.Get("page_health_failed");
        }
        finally
        {
            RunPageHealthButton.IsEnabled = true;
        }
    }

    private async void OnRunApprovalDiagnostic(object sender, RoutedEventArgs e)
    {
        if (_approvalAutoAcceptProvider is null)
            return;
        RunApprovalDiagnosticButton.IsEnabled = false;
        ApprovalAutoAcceptText.Text = Strings.Get("approval.diagnostic_checking");
        try
        {
            ApprovalAutoAcceptText.Text = await _approvalAutoAcceptProvider();
        }
        catch (Exception)
        {
            ApprovalAutoAcceptText.Text = Strings.Get("approval.diagnostic_failed");
        }
        finally
        {
            RunApprovalDiagnosticButton.IsEnabled = true;
        }
    }

    private void OnCopyApprovalDiagnostic(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(ApprovalAutoAcceptText.Text);
            CopyNote.Text = Strings.Get("ui.copied");
        }
        catch
        {
            CopyNote.Text = Strings.Get("ui.couldn_t_copy_the_clipboard_is_busy");
        }
    }

    /// <summary>Open the guided field pass (the main window owns the window; it is modeless, so it floats alongside this dialog's owner chain).</summary>
    private void OnOpenFieldPass(object sender, RoutedEventArgs e) => _onOpenFieldPass?.Invoke();

    private void OnRollback(object sender, RoutedEventArgs e) => _onRollback?.Invoke();

    private void OnExportBundle(object sender, RoutedEventArgs e) => _onExportBundle?.Invoke();

    private void OnOpenLog(object sender, RoutedEventArgs e) => _onOpenLog?.Invoke();

    /// <summary>Copy just the newest error, redacted (S10 #93).</summary>
    private void OnCopyLastError(object sender, RoutedEventArgs e)
    {
        var last = _lastErrorProvider?.Invoke();
        if (last is null)
        {
            CopyNote.Text = Strings.Get("ui.no_errors_in_the_current_log_nothing_to");
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(last);
            CopyNote.Text = Strings.Get("ui.copied_the_most_recent_error_redacted");
        }
        catch
        {
            CopyNote.Text = Strings.Get("ui.couldn_t_copy_the_clipboard_is_busy");
        }
    }

    private async Task RefreshReportAsync()
    {
        var generation = ++_reportGeneration;
        ReportText.Text = Strings.Get("pr20.collecting_diagnostics");
        try
        {
            var report = await _reportProvider();
            if (generation == _reportGeneration)
                ReportText.Text = report;
        }
        catch (Exception ex)
        {
            if (generation == _reportGeneration)
                ReportText.Text = Strings.Format("ui.diagnostics_couldnt_be_collected", ex.Message);
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshReportAsync();

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(ReportText.Text);
            CopyNote.Text = Strings.Get("ui.copied");
        }
        catch
        {
            CopyNote.Text = Strings.Get("ui.couldn_t_copy_the_clipboard_is_busy");
        }
    }
}
