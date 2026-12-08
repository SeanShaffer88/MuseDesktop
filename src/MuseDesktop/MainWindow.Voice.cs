using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Grid = System.Windows.Controls.Grid;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class MainWindow : Window
{
    /// <summary>
    /// Quick dictate (S11 #97): the tray item, the Jump List task, the
    /// --dictate flag, and the dictate intent all land here. Show the
    /// window, give the Muse PAGE the focus, and state the honest
    /// next step in the status bar. The boundary is deliberate:
    /// MuseDesktop never injects script into muse.ai, so it cannot
    /// press Muse's voice button or move the page's own focus onto
    /// the composer — focus enters the page here (WebView2's Focus),
    /// and Muse's own UI takes it from there.
    /// </summary>
    public void QuickDictate()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowFromTray();
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.muse_isn_t_ready_yet_quick_dictate_will"));
            return;
        }
        try { Browser.Focus(); }
        catch (Exception ex) { _log.Warn($"Quick dictate focus failed: {ex.Message}"); }
        if (_micGrantedThisSession)
        {
            SetStatus(Strings.Get("dictate.ready_note"));
            return;
        }
        // Not granted yet this session — but Muse's saved choice (the
        // S7 permission record) may already say Allow, in which case
        // nothing needs granting. Check before sending the user off to
        // grant anything; the provisional line shows meanwhile.
        SetStatus(Strings.Get("dictate.grant_needed_note"));
        _ = RefreshQuickDictateNoteAsync();
    }

    private async Task RefreshQuickDictateNoteAsync()
    {
        try
        {
            var rows = await _privacyGateway.GetPermissionsAsync();
            var saved = rows.FirstOrDefault(r =>
                r.Kind.Equals("Microphone", StringComparison.OrdinalIgnoreCase)
                && r.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase));
            if (saved?.State == "Allow")
                SetStatus(Strings.Get("dictate.ready_note"));
        }
        catch (Exception ex) { _log.Warn($"Quick dictate permission check failed: {ex.Message}"); }
    }

    // ─────────────────── v2.1.0: voice in, voice out ───────────────────
    //
    // The app's OWN voice paths, beside quick dictate — which is
    // untouched: it still only focuses the page and hands off to
    // Muse's voice button. Dictation here is the app's own
    // engine (Windows speech recognition, on-device) writing
    // through the snippet insert path; read-aloud pulls the last
    // answer through the export channel at the user's click and
    // speaks Core's segments with Windows speech synthesis. No
    // new Settings switches: the ⋯ menu and Ctrl+K are the doors,
    // and both features are toggles on those same doors.

    private void OnDictate(object sender, RoutedEventArgs e) => ToggleDictation();

    /// <summary>Start or stop dictation (v2.1.0). Starting is honest about the machine it finds — no recognizer, no recognizer for this language (a fallback starts, and the status names it), or no microphone are distinct status lines, never a silent nothing.</summary>
    private void ToggleDictation()
    {
        if (_dictation.IsListening)
        {
            _dictation.Stop();
            SetStatus(Strings.Get("status.dictation_stopped"));
            return;
        }
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var result = _dictation.Start(CultureInfo.GetCultureInfo(Strings.Current.Language));
        switch (result.Outcome)
        {
            case DictationStartOutcome.Started:
                SetStatus(Strings.Get("status.dictation_listening"));
                break;
            case DictationStartOutcome.StartedWithFallbackRecognizer:
                SetStatus(Strings.Format("status.dictation_no_recognizer_language",
                    result.RecognizerCultureName ?? ""));
                break;
            case DictationStartOutcome.NoRecognizerInstalled:
                SetStatus(Strings.Get("status.dictation_no_recognizer"));
                break;
            case DictationStartOutcome.NoMicrophone:
                SetStatus(Strings.Get("status.dictation_no_microphone"));
                break;
            default:
                SetStatus(Strings.Get("status.dictation_failed"));
                break;
        }
    }

    /// <summary>A final dictation result (v2.1.0), arriving on an engine thread: marshal to the window, then append the words to the composer through the snippet insert path — unsent, exactly like a snippet, and kept by the ordinary draft channel from there. Interim hypotheses never reach this handler; the engine only reports finals.</summary>
    private void OnDictatedText(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnDictatedText(text));
            return;
        }
        _ = InsertDictatedTextAsync(text);
    }

    private async Task InsertDictatedTextAsync(string text)
    {
        if (!_dictation.IsListening || _isLocked || !_webReady)
        {
            _dictation.Stop();
            return;
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(text)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Dictation insert failed: {ex.Message}"); }
        if (!inserted)
        {
            // The message box this dictation was aimed at is gone
            // (the page changed shape under it): stop rather than
            // keep listening into the void, and say so.
            _dictation.Stop();
            SetStatus(Strings.Get("status.dictation_couldnt_find_message_box"));
        }
    }

    /// <summary>The recognizer ended on its own (v2.1.0) — an audio problem the restart couldn't absorb. The status says dictation stopped; nothing pretends otherwise.</summary>
    private void OnDictationEnded()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnDictationEnded);
            return;
        }
        if (!_dictation.IsListening)
            SetStatus(Strings.Get("status.dictation_stopped"));
    }

    private void OnReadAloud(object sender, RoutedEventArgs e) => _ = ToggleReadAloudAsync();

    /// <summary>
    /// Read the last answer aloud (v2.1.0): pull the conversation
    /// through the same ExecuteScript channel export uses — only
    /// now, at the user's click — take the newest assistant
    /// message (Core's pick), segment it for the ear (Core's
    /// <see cref="SpeechText.Segment"/>), and speak it segment by
    /// segment with the control bar holding the controls. The text
    /// is spoken and forgotten: never logged, never stored.
    /// Running it again while reading stops the reading.
    /// </summary>
    private async Task ToggleReadAloudAsync()
    {
        if (_readAloud.IsActive)
        {
            StopReading();
            SetStatus(Strings.Get("status.reading_stopped"));
            return;
        }
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractConversation);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Read aloud: extraction failed: {ex.Message}"); }
        var messages = ConversationExport.TryParseExtraction(extractionJson);
        if (messages is null)
        {
            SetStatus(Strings.Get("status.reading_failed"));
            return;
        }
        var segments = SpeechText.Segment(
            SpeechText.LastAssistantAnswer(messages), Strings.Get("speech.code_block"));
        if (segments.Count == 0)
        {
            SetStatus(Strings.Get("status.reading_nothing"));
            return;
        }
        _readAloud.Start(segments,
            CultureInfo.GetCultureInfo(Strings.Current.Language), Dispatcher);
        ShowReadAloudControls();
        SetStatus(Strings.Get("status.reading_started"));
    }

    /// <summary>Show the reading controls (v2.1.0; the floating control bar since M5): build the pill at the first reading and present it docked to this window.</summary>
    private void ShowReadAloudControls()
    {
        if (_readAloudBar is null)
        {
            _readAloudBar = new ReadAloudBarWindow(_readAloud, ToggleReadingPause, StopReadingFromBar)
            { Owner = this };
            _readAloudBar.Closed += (_, _) => _readAloudBar = null;
        }
        _readAloudBar.Present();
    }

    private void HideReadAloudControls() => _readAloudBar?.Retire();

    /// <summary>Stop the reading (v2.1.0) and retire its controls — whoever asked: the user, a tab or route change, the lock, or the window closing.</summary>
    private void StopReading()
    {
        _readAloud.Stop();
        HideReadAloudControls();
    }

    /// <summary>The control bar's Pause/Resume (v2.1.0 as a status-bar button; the bar's delegate since M5): the engine pauses or resumes the synthesizer and the controller together, the bar's face follows the controller, and the status line says which happened.</summary>
    private void ToggleReadingPause()
    {
        if (!_readAloud.IsActive)
            return;
        var paused = _readAloud.TogglePause();
        SetStatus(Strings.Get(paused ? "status.reading_paused" : "status.reading_resumed"));
    }

    /// <summary>The control bar's Stop (M5): stop the reading and say so, as the status-bar button did.</summary>
    private void StopReadingFromBar()
    {
        StopReading();
        SetStatus(Strings.Get("status.reading_stopped"));
    }

    /// <summary>The reading finished on its own (v2.1.0): retire the controls and say so.</summary>
    private void OnReadingFinished()
    {
        HideReadAloudControls();
        SetStatus(Strings.Get("status.reading_finished"));
    }

    /// <summary>The synthesizer failed mid-reading (v2.1.0): retire the controls and say so plainly.</summary>
    private void OnReadingFailed()
    {
        HideReadAloudControls();
        SetStatus(Strings.Get("status.reading_failed"));
    }

    /// <summary>
    /// End both voice features without a word (v2.1.0): a tab
    /// switch, a route change, the lock engaging, or the window
    /// closing. Those changes are the user's own acts and the
    /// status line has their news; the menu headers and the
    /// reading controls follow the engines' state on their own.
    /// </summary>
    private void StopVoiceFeatures()
    {
        if (_dictation.IsListening)
            _dictation.Stop();
        if (_readAloud.IsActive)
            StopReading();
    }
}
