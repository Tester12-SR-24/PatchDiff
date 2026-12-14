using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PatchDiff.Models;
using PatchDiff.Services;
using System.Diagnostics;
using System.IO;

namespace PatchDiff.Views;

public partial class HistoryView : UserControl
{
    sealed class RevRow
    {
        public required RevisionInfo Info;
        public required string DllPath;
        public string ShaShort => Info.Sha256[..12];
        public string WhenLocal => Info.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        public string VersionLabel => "v" + Info.AssemblyVersion;
        public string TypeLabel => $"{Info.TypeCount} types archived";
        public string Title => $"{ShaShort} · {WhenLocal} · {VersionLabel}";
        public string Sub => TypeLabel;
    }

    // Assigned only when the view is constructed via the parameterized constructor;
    // the parameterless constructor exists for runtime-XAML support only.
    readonly WatchedDll _watch = null!;

    public event Action<AssemblyDiffResult>? DiffRequested;

    /// <summary>
    /// For runtime-XAML support only — normal usage goes through the parameterized
    /// constructor; the history view is not usable without a watch.
    /// </summary>
    public HistoryView()
    {
        InitializeComponent();
    }

    public HistoryView(WatchedDll watch)
    {
        InitializeComponent();
        _watch = watch;
        TitleText.Text = $"Revision history — {watch.DisplayName}";
        var revs = new RevisionStore().List(watch.Path);
        var rows = revs.OrderByDescending(r => r.CapturedUtc)
            .Select(r => new RevRow { Info = r, DllPath = watch.Path })
            .ToList();
        MetaText.Text = rows.Count == 0
            ? "No revisions archived yet."
            : $"{rows.Count} revision{(rows.Count == 1 ? "" : "s")} archived (every analyzed version is kept).";
        EmptyState.IsVisible = rows.Count == 0;
        RevisionList.IsVisible = rows.Count > 0;
        RevisionList.ItemsSource = rows;
    }

    /// <summary>
    /// Builds the diff for this revision row. Against the previous revision when one
    /// exists, otherwise against the current baseline. Shows the reason and returns
    /// null when no comparison is possible.
    /// </summary>
    async Task<AssemblyDiffResult?> BuildDiff(RevRow row, bool againstCurrent)
    {
        try
        {
            var store = new RevisionStore();
            var newSnap = await Task.Run(() =>
                againstCurrent ? SnapshotStore.Load(_watch.Path) : store.LoadRevision(_watch.Path, row.Info.Sha256));
            if (newSnap is null)
            {
                MessageBox.Show("Could not load that revision.");
                return null;
            }

            AssemblySnapshot oldSnap;
            var revs = store.List(_watch.Path).OrderBy(r => r.CapturedUtc).ToList();
            if (againstCurrent)
            {
                if (row.Info.Sha256 == newSnap.Sha256)
                {
                    MessageBox.Show("That revision is the current baseline — nothing to compare.");
                    return null;
                }
                var clicked = store.LoadRevision(_watch.Path, row.Info.Sha256);
                if (clicked is null)
                {
                    MessageBox.Show("Could not load that revision.");
                    return null;
                }
                oldSnap = clicked;
            }
            else
            {
                var idx = revs.FindIndex(r => r.Sha256 == row.Info.Sha256);
                if (idx <= 0)
                {
                    MessageBox.Show("This is the oldest revision — nothing before it.");
                    return null;
                }
                oldSnap = store.LoadRevision(_watch.Path, revs[idx - 1].Sha256)!;
            }

            return new DiffService().Compare(oldSnap, newSnap,
                title: $"{Path.GetFileName(_watch.Path)} ({oldSnap.AssemblyVersion} → {newSnap.AssemblyVersion})");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Compare failed: {ex.Message}");
            return null;
        }
    }

    async Task ShowDiff(RevRow row, bool againstCurrent)
    {
        var diff = await BuildDiff(row, againstCurrent);
        if (diff is null) return;
        if (!diff.HasChanges)
        {
            MessageBox.Show("No type changes between those revisions.");
            return;
        }
        DiffRequested?.Invoke(diff);
    }

    /// <summary>
    /// Writes this revision's diff as a standalone HTML report — the same report the
    /// watcher saves for automatic diffs — and opens it in the browser. Prefers the
    /// diff against the previous revision; for the oldest one it falls back to the
    /// current baseline.
    /// </summary>
    async void OnExportHtml(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Control)?.DataContext is not RevRow row) return;
        var diff = await BuildDiff(row, againstCurrent: false)
                   ?? await BuildDiff(row, againstCurrent: true);
        if (diff is null) return;
        if (!diff.HasChanges)
        {
            MessageBox.Show("No type changes between those revisions — nothing to report.");
            return;
        }
        try
        {
            var path = SnapshotStore.WriteHtmlReport(diff);
            ShellOpen.Open(TopLevel.GetTopLevel(this) as Avalonia.Controls.Window, path);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Export failed: {ex.Message}");
        }
    }

    async void OnDiffPrev(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Control)?.DataContext is not RevRow row) return;
        await ShowDiff(row, againstCurrent: false);
    }

    async void OnDiffCurrent(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Control)?.DataContext is not RevRow row) return;
        await ShowDiff(row, againstCurrent: true);
    }

    async void OnRestore(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Control)?.DataContext is not RevRow row) return;
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null) return;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Restore this revision as…",
                SuggestedFileName = Path.GetFileNameWithoutExtension(_watch.Name) + "_" + row.ShaShort + Path.GetExtension(_watch.Name),
                FileTypeChoices = new[] { new FilePickerFileType("Assemblies") { Patterns = new[] { "*.dll" } } },
            });
            if (file is null) return;
            var store = new RevisionStore();
            var restored = store.Restore(_watch.Path, row.Info.Sha256, file.Path.LocalPath);
            ShellOpen.Open(TopLevel.GetTopLevel(this) as Avalonia.Controls.Window, Path.GetDirectoryName(restored)!);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Restore failed: {ex.Message}");
        }
    }

}
