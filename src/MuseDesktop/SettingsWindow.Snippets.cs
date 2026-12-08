using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class SettingsWindow
{
    /// <summary>Reload the selected profile's snippet list from the store, keeping the editor's selection where it still exists.</summary>
    private void RefreshSnippetList()
    {
        var profileId = SelectedProfile?.Id;
        IReadOnlyList<PromptSnippet> snippets = profileId is null
            ? Array.Empty<PromptSnippet>()
            : PromptSnippetStore.Load(AppPaths.SnippetsPath).EntriesFor(profileId);
        SnippetList.ItemsSource = snippets;
        SnippetList.DisplayMemberPath = nameof(PromptSnippet.Name);
        var keep = _selectedSnippetId is null
            ? null
            : snippets.FirstOrDefault(s => s.Id == _selectedSnippetId);
        SnippetList.SelectedItem = keep;
        if (keep is null && _selectedSnippetId is not null)
        {
            _selectedSnippetId = null;
            SnippetNameText.Text = "";
            SnippetBodyText.Text = "";
        }
        var enabled = profileId is not null;
        SnippetList.IsEnabled = SnippetNameText.IsEnabled = SnippetBodyText.IsEnabled
            = SaveSnippetButton.IsEnabled = NewSnippetButton.IsEnabled = enabled;
        DeleteSnippetButton.IsEnabled = enabled && keep is not null;
    }
    private void OnSnippetSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SnippetList.SelectedItem is not PromptSnippet snippet)
            return; // losing the selection (a refresh) never wipes the editor
        _selectedSnippetId = snippet.Id;
        SnippetNameText.Text = snippet.Name;
        SnippetBodyText.Text = snippet.Body;
        DeleteSnippetButton.IsEnabled = true;
        SnippetStatus.Text = "";
    }
    private void OnSaveSnippet(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var all = PromptSnippetStore.Load(AppPaths.SnippetsPath);
        var now = DateTimeOffset.UtcNow;
        PromptSnippet? added = null;
        var ok = _selectedSnippetId is { } id && all.Find(selected.Id, id) is not null
            ? all.Update(selected.Id, id, SnippetNameText.Text, SnippetBodyText.Text, now)
            : (added = all.Add(selected.Id, SnippetNameText.Text, SnippetBodyText.Text, now)) is not null;
        if (!ok)
        {
            SnippetStatus.Text = PromptSnippets.CleanName(SnippetNameText.Text) is null
                ? Strings.Get("set.snippet_name")
                : Strings.Format("set.snippet_text", PromptSnippets.MaxBodyLength);
            return;
        }
        PromptSnippetStore.Save(AppPaths.SnippetsPath, all);
        if (added is not null)
            _selectedSnippetId = added.Id;
        SnippetStatus.Text = Strings.Get("ui.snippet_saved_it_s_in_ctrl_k_and_the");
        RefreshSnippetList();
    }
    private void OnNewSnippet(object sender, RoutedEventArgs e)
    {
        _selectedSnippetId = null;
        SnippetList.SelectedItem = null;
        SnippetNameText.Text = "";
        SnippetBodyText.Text = "";
        SnippetStatus.Text = "";
        SnippetNameText.Focus();
    }
    private void OnDeleteSnippet(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected || _selectedSnippetId is not { } id)
            return;
        var all = PromptSnippetStore.Load(AppPaths.SnippetsPath);
        if (all.Remove(selected.Id, id))
        {
            PromptSnippetStore.Save(AppPaths.SnippetsPath, all);
            _selectedSnippetId = null;
            SnippetNameText.Text = "";
            SnippetBodyText.Text = "";
            SnippetStatus.Text = Strings.Get("ui.snippet_deleted");
        }
        RefreshSnippetList();
    }
}
