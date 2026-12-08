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
    // ─────────────────── R5B: conversation tools (#201–#206) ───────────────────

    /// <summary>
    /// The page bridge's other end (R5B). Everything the page posts
    /// is untrusted input: Core's parser decides the shape, and a
    /// null parse is simply ignored — a changed page can at worst
    /// make these features stop, never fault the shell. Nothing the
    /// page sends is ever logged (a draft is the user's own words; a
    /// snippet is a piece of a conversation).
    /// </summary>
    private async void OnPageWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsCurrentWebViewEvent(sender))
            return;
        string json;
        try { json = e.WebMessageAsJson; }
        catch { return; }
        if (PageBridge.TryParse(json) is not { } message)
            return;
        switch (message.Kind)
        {
            case PageBridgeKind.Ready:
                await PushPageStateAsync();
                break;
            case PageBridgeKind.Bookmark:
                if (!_isLocked)
                    PromptAndSaveBookmark(message.Text);
                break;
            case PageBridgeKind.Draft:
                OnPageDraftChanged(message.Text);
                break;
            case PageBridgeKind.DraftSent:
                OnPageDraftSent();
                break;
            case PageBridgeKind.LongPaste:
                OnPageLongPaste();
                break;
            case PageBridgeKind.FollowUpChip:
                OnFollowUpChip(message.Text);
                break;
            case PageBridgeKind.ApprovalAppeared:
                OnApprovalCardAppeared(message.Signal);
                break;
            case PageBridgeKind.ApprovalGone:
                OnApprovalCardGone();
                break;
        }
    }

    private async Task PushPageStateAsync()
    {
        await ApplyPageStyleAsync();
        await PushFollowUpChipsConfigAsync();
        if (!_settings.DraftsAutosaveEnabled || _isLocked || !_webReady)
            return;
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        string? draft;
        try { draft = ConversationDraftStore.Load(AppPaths.DraftsPath).Get(_settings.ActiveProfileId, route); }
        catch { draft = null; }
        if (string.IsNullOrEmpty(draft))
            return;
        try
        {
            await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.RestoreDraft(draft));
        }
        catch (Exception ex) { _log.Warn($"Draft restore failed: {ex.Message}"); }
    }

    /// <summary>Apply the active profile's conversation CSS (#201/#205) to the current page — the style element is replaced, never stacked, and an all-default profile clears it back to the page as shipped.</summary>
    private async Task ApplyPageStyleAsync()
    {
        if (!_webReady)
            return;
        try
        {
            await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ApplyStyle(PageStyleCss.Build(ActiveProfile())));
        }
        catch (Exception ex) { _log.Warn($"Page style apply failed: {ex.Message}"); }
    }

    /// <summary>A draft changed in the page (R5B #204): file it under the current conversation for the active profile. Empty text clears the draft — that IS the sent/cleared signal from the composer's side.</summary>
    private void OnPageDraftChanged(string text)
    {
        // v2.1.0: the meter and the tidy offer read the same report
        // first — they obey their own switch, not the autosave one.
        UpdateDraftMeter(text);
        if (!_settings.DraftsAutosaveEnabled || _isLocked)
            return;
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        try
        {
            var drafts = ConversationDraftStore.Load(AppPaths.DraftsPath);
            if (drafts.Set(_settings.ActiveProfileId, route, text, DateTimeOffset.UtcNow))
                ConversationDraftStore.Save(AppPaths.DraftsPath, drafts);
        }
        catch (Exception ex) { _log.Warn($"Draft save failed: {ex.Message}"); }
    }

    /// <summary>A send was attempted in the page (R5B #204): the draft for this conversation has done its job — clear it.</summary>
    private void OnPageDraftSent()
    {
        // v2.1.0: the meter empties with the composer, and a tidy
        // offer about a sent draft is moot.
        _currentDraftText = "";
        _longPastePending = false;
        DismissTidyOffer();
        SetDraftMeterText("");
        var route = AppRoute.FromUrl(Browser.Source?.ToString());
        if (route is null)
            return;
        try
        {
            var drafts = ConversationDraftStore.Load(AppPaths.DraftsPath);
            if (drafts.Remove(_settings.ActiveProfileId, route))
                ConversationDraftStore.Save(AppPaths.DraftsPath, drafts);
        }
        catch (Exception ex) { _log.Warn($"Draft clear failed: {ex.Message}"); }
    }

    // ─────────────────── v2.1.0: draft meter + tidy paste ───────────────────

    /// <summary>A long paste landed in the composer (v2.1.0): the report carries only its length, which the shell doesn't even need to keep — the draft channel delivers the text itself a moment later, and Core's rule judges THAT. All this does is arm the offer check for the next draft report.</summary>
    private void OnPageLongPaste()
    {
        if (!_settings.DraftMeterEnabled || _isLocked)
            return;
        _longPastePending = true;
    }

    /// <summary>Read a fresh draft report for the meter and the tidy offer (v2.1.0): refresh the meter line, and — when a long paste is waiting on this very draft — offer the tidy form if Core says the draft needs it. Runs on every draft report, whatever the autosave switch says; the meter switch governs everything here.</summary>
    private void UpdateDraftMeter(string text)
    {
        _currentDraftText = text;
        if (_isLocked)
            return;
        SetDraftMeterText(_settings.DraftMeterEnabled
            ? DraftMeter.Format(
                DraftMeter.Measure(text),
                Strings.Get("status.draft_meter"),
                Strings.Get("status.draft_meter_long"),
                Strings.Get("status.draft_meter_very_long"),
                CultureInfo.GetCultureInfo(Strings.Current.Language))
            : "");
        if (_longPastePending)
        {
            _longPastePending = false;
            if (_settings.DraftMeterEnabled && PasteTidier.NeedsTidying(text))
                ShowTidyOffer();
        }
    }

    /// <summary>Put a meter line in the bar (v2.1.0) and refresh the Compact Focus pill, which appends the same line to the status it mirrors (see SetStatus).</summary>
    private void SetDraftMeterText(string text)
    {
        _draftMeterText = text;
        DraftMeterText.Text = text;
        RefreshStatusPill();
    }

    /// <summary>Show the tidy offer in the status bar (v2.1.0). Non-modal: it waits there until the draft is sent, the route or tab changes, the setting turns off, or the user answers it.</summary>
    private void ShowTidyOffer()
    {
        TidyOfferPanel.Visibility = Visibility.Visible;
    }

    /// <summary>Retire the tidy offer (v2.1.0), whoever asked: answered, sent, navigated away, tab switched, or the feature switched off.</summary>
    private void DismissTidyOffer()
    {
        _longPastePending = false;
        if (TidyOfferPanel is not null)
            TidyOfferPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>"Tidy it" (v2.1.0): replace the composer's text with Core's tidied form of the tracked draft, through the bridge's replace path. The page reports the tidied draft straight back, which refreshes the meter and — carrying the tidied header — can never re-trigger the offer. Sending stays the user's act.</summary>
    private async void OnTidyDraft(object sender, RoutedEventArgs e)
    {
        DismissTidyOffer();
        if (!_webReady || !_settings.DraftMeterEnabled || _isLocked)
            return;
        var tidied = PasteTidier.Tidy(_currentDraftText);
        if (tidied.Length == 0 || tidied == _currentDraftText)
            return;
        var replaced = false;
        try
        {
            replaced = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ReplaceDraft(tidied)) == "true";
        }
        catch (Exception ex) { _log.Warn($"Draft tidy failed: {ex.Message}"); }
        SetStatus(replaced
            ? Strings.Get("status.draft_tidied")
            : Strings.Get("status.couldnt_find_message_box_tidy"));
    }

    /// <summary>"Leave it" (v2.1.0): the paste stays exactly as pasted; the offer just goes away.</summary>
    private void OnLeaveDraft(object sender, RoutedEventArgs e) => DismissTidyOffer();

    /// <summary>The meter switch changed in Settings (v2.1.0): off hides the meter and retires any standing offer at once; on lets the next draft report light the meter again.</summary>
    private void ApplyDraftMeterSetting()
    {
        if (_settings.DraftMeterEnabled)
            return;
        DismissTidyOffer();
        SetDraftMeterText("");
    }

    // ─────────────────── v2.1.0: follow-up chips ───────────────────

    /// <summary>Push the chips configuration to the page (v2.1.0): the switch, Core's long-answer threshold, and the six labels in the active language. Called on the bridge's ready handshake (so a fresh document — or a new language — is configured before any answer settles) and whenever the setting changes.</summary>
    private async Task PushFollowUpChipsConfigAsync()
    {
        if (!_webReady)
            return;
        try
        {
            var chips = FollowUpChips.All
                .Select(chip => (chip.Id, Label: Strings.Get(chip.LabelKey)))
                .ToList();
            await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.ConfigureFollowUpChips(
                    _settings.FollowUpChipsEnabled, FollowUpChips.LongAnswerWordThreshold, chips));
        }
        catch (Exception ex) { _log.Warn($"Follow-up chips configure failed: {ex.Message}"); }
    }

    /// <summary>The chips switch changed in Settings (v2.1.0): the page is re-configured — off retires any standing bar at once, on lets the next settled long answer offer the bar again.</summary>
    private void ApplyFollowUpChipsSetting() => _ = PushFollowUpChipsConfigAsync();

    /// <summary>A follow-up chip was clicked (v2.1.0): the bridge carried only the chip's id (Core's parser already refused anything outside the fixed set); resolve it to the prompt text in the active language and drop it into the composer through the snippet insert path — it lands unsent, for the user to edit or send. The answer the chip sat under is never seen here: it was measured on the page, and only there.</summary>
    private async void OnFollowUpChip(string chipId)
    {
        if (_isLocked)
            return;
        if (FollowUpChips.Find(chipId) is not { } chip)
            return;
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var inserted = false;
        try
        {
            inserted = await Browser.CoreWebView2.ExecuteScriptAsync(
                PageScripts.InsertSnippet(Strings.Get(chip.PromptKey))) == "true";
        }
        catch (Exception ex) { _log.Warn($"Follow-up chip insert failed: {ex.Message}"); }
        SetStatus(inserted
            ? Strings.Get("status.followup_added")
            : Strings.Get("status.couldnt_find_message_box_followup"));
    }

    private void OnAskAboutPage(object sender, RoutedEventArgs e) =>
        _ = AskAboutPageAsync();

    /// <summary>
    /// Ask about this page (v2.1.0): pull the active tab's readable
    /// text — only now, at the user's click, through the same
    /// ExecuteScript channel export uses — and start a NEW
    /// conversation with Core's labelled context block in its
    /// message box, ready for the user's question. Offered on any
    /// page that isn't a conversation (Core's route rule decides);
    /// on a conversation it answers with the reason instead. The
    /// extracted text goes only into that composer: never logged,
    /// never stored, never sent.
    /// </summary>
    private async Task AskAboutPageAsync()
    {
        if (!_webReady)
        {
            SetStatus(Strings.Get("status.the_page_isn_t_ready_yet"));
            return;
        }
        var sourceUrl = Browser.Source?.ToString();
        if (PageContext.IsConversationRoute(sourceUrl))
        {
            SetStatus(Strings.Get("status.ask_page_is_a_conversation"));
            return;
        }
        if (_tabs.Count >= MaxOpenTabs)
        {
            SetStatus($"You can have up to {MaxOpenTabs} tabs open");
            return;
        }
        string? extractionJson = null;
        try
        {
            var raw = await Browser.CoreWebView2.ExecuteScriptAsync(PageScripts.ExtractReadableText);
            if (raw is not null && raw != "null")
                extractionJson = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception ex) { _log.Warn($"Ask about this page: extraction failed: {ex.Message}"); }
        var page = PageContext.TryParseExtraction(extractionJson);
        var host = Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
        var context = page is null
            ? null
            : PageContext.Compose(page.Title, host, page.Text,
                Strings.Get("page_context.header"),
                Strings.Get("page_context.header_no_title"),
                Strings.Get("page_context.cut_note"));
        if (context is null)
        {
            SetStatus(Strings.Get("status.ask_page_nothing_readable"));
            return;
        }
        if (!IsVisible)
            ShowFromTray();
        var tab = CreateTab(UrlPolicy.HomeUrl, activate: true);
        await InsertPageContextWhenReadyAsync(tab, context);
    }

    /// <summary>
    /// Land the composed context in the new tab's composer (v2.1.0).
    /// A fresh conversation's message box exists only once the page
    /// has rendered, so the insert is retried for a bounded while —
    /// the draft-restore discipline (land when the composer is
    /// there) applied from the shell side. The insert itself
    /// focuses the box. If the user closes the tab meanwhile there
    /// is nothing to add to; if the box never appears, the status
    /// says so honestly rather than claiming the text landed.
    /// </summary>
    private async Task InsertPageContextWhenReadyAsync(BrowserTabState tab, string context) =>
        await InsertContextWhenReadyAsync(
            tab, context,
            Strings.Get("status.ask_page_added"),
            Strings.Get("status.ask_page_no_message_box"));
}
