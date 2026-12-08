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
    // ───────────────────────── R5: scheduled commands (#147) ─────────────────────────

    /// <summary>The schedules list shows Core's Describe line per rule; selection maps back by index (the list is rebuilt on every edit).</summary>
    private void RebuildScheduleRows()
    {
        SchedulesList.ItemsSource = _working.CommandSchedules
            .Select(r => r.Describe())
            .ToList();
    }
    private ScheduledCommand? SelectedSchedule() =>
        SchedulesList.SelectedIndex >= 0 && SchedulesList.SelectedIndex < _working.CommandSchedules.Count
            ? _working.CommandSchedules[SchedulesList.SelectedIndex]
            : null;
    private void OnAddSchedule(object sender, RoutedEventArgs e)
    {
        if (_working.CommandSchedules.Count >= CommandScheduler.MaxRules)
        {
            System.Windows.MessageBox.Show(this,
                Strings.Format("set.schedules_cap", CommandScheduler.MaxRules),
                Strings.Get("scheduled_commands"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new ScheduleRuleWindow { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        if (dialog.ShowDialog() == true && dialog.Rule is { } rule)
        {
            _working.CommandSchedules.Add(rule);
            RebuildScheduleRows();
        }
    }
    private void OnEditSchedule(object sender, RoutedEventArgs e)
    {
        if (SelectedSchedule() is not { } existing)
            return;
        var dialog = new ScheduleRuleWindow(existing) { Owner = this };
        dialog.SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(dialog);
        if (dialog.ShowDialog() == true && dialog.Rule is { } rule)
        {
            var index = _working.CommandSchedules.IndexOf(existing);
            if (index >= 0)
                _working.CommandSchedules[index] = rule;
            RebuildScheduleRows();
        }
    }
    private void OnRemoveSchedule(object sender, RoutedEventArgs e)
    {
        if (SelectedSchedule() is not { } existing)
            return;
        _working.CommandSchedules.Remove(existing);
        RebuildScheduleRows();
    }
    // ───────────────────────── R5: the reports (#146/#150) ─────────────────────────

    private void OnOpenWeeklyDigest(object sender, RoutedEventArgs e) => _openWeeklyDigest?.Invoke();
    private void OnOpenStatsDashboard(object sender, RoutedEventArgs e) => _openStatsDashboard?.Invoke();
}
