using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PatchDiff.Models;
using PatchDiff.Services;
using System.Collections.Specialized;

namespace PatchDiff.Views;

/// <summary>Folder watch list and recorded asset changes.</summary>
public sealed class AssetMonitorView : UserControl, IDisposable
{
    readonly AssetWatchManager _manager = AssetWatchManager.Instance;
    readonly ListBox _folders = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly ListBox _changes = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly TextBlock _summary = new() { FontSize = 11, Foreground = Brush("#95a3b7"), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _progressText = new() { FontSize = 10, Foreground = Brush("#8290a5") };
    readonly ProgressBar _progress = new() { Height = 5, Minimum = 0, Maximum = 1, IsVisible = false };
    NotifyCollectionChangedEventHandler? _watchedChanged;
    Action<AssetFolderWatch, int>? _changesRecorded;
    Action<AssetFolderWatch, int, int, string, bool>? _scanProgressChanged;
    bool _disposed;

    public AssetMonitorView()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20) };
        var title = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 14) };
        title.Children.Add(new TextBlock { Text = "ASSET MONITOR", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#72dcd0") });
        title.Children.Add(new TextBlock { Text = "Track changes in asset folders", FontSize = 23, FontWeight = FontWeight.SemiBold });
        title.Children.Add(new TextBlock { Text = "Monitor any folder recursively. PatchDiff records additions, edits and deletions, and keeps a copy of each new or changed file version.", FontSize = 12, Foreground = Brush("#9aa8bb"), TextWrapping = TextWrapping.Wrap });
        Grid.SetRow(title, 0); root.Children.Add(title);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*"), ColumnSpacing = 12 };
        var left = Card();
        var leftStack = new DockPanel();
        var folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        var add = Button("Add folder…", "primary"); add.Click += async (_, _) => await PickFolder();
        var remove = Button("Remove", "toolbar"); remove.Click += (_, _) => { if (_folders.SelectedItem is AssetFolderWatch f) { _manager.Remove(f); Refresh(); } };
        folderButtons.Children.Add(add); folderButtons.Children.Add(remove); DockPanel.SetDock(folderButtons, Dock.Top); leftStack.Children.Add(folderButtons);
        _folders.SelectionChanged += (_, _) => RefreshChanges();
        _folders.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AssetFolderWatch>((folder, _) =>
        {
            var panel = new StackPanel { Spacing = 3, Margin = new Thickness(2, 5) };
            panel.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(folder.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)), FontSize = 12, FontWeight = FontWeight.SemiBold });
            panel.Children.Add(new TextBlock { Text = MainWindow.DisplayPath(folder.Path), FontSize = 10, Foreground = Brush("#8290a5"), TextWrapping = TextWrapping.Wrap });
            return panel;
        });
        leftStack.Children.Add(_folders); left.Child = leftStack; Grid.SetColumn(left, 0); body.Children.Add(left);

        var right = Card();
        var rightStack = new DockPanel();
        var header = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 9) };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 7 };
        header.Children.Add(actions);
        var heading = new TextBlock { Text = "Recorded changes", FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var check = Button("Recheck", "toolbar"); check.Click += (_, _) => { if (_folders.SelectedItem is AssetFolderWatch f) _manager.Recheck(f); };
        var export = Button("Export HTML…", "secondary"); export.Click += async (_, _) => await Export();
        Grid.SetColumn(check, 1); Grid.SetColumn(export, 2); actions.Children.Add(heading); actions.Children.Add(check); actions.Children.Add(export);
        header.Children.Add(_summary); DockPanel.SetDock(header, Dock.Top); rightStack.Children.Add(header);
        var progressPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        progressPanel.Children.Add(_progressText);
        progressPanel.Children.Add(_progress);
        DockPanel.SetDock(progressPanel, Dock.Top); rightStack.Children.Add(progressPanel);
        _changes.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AssetChange>((change, _) =>
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("105,95,*,Auto"), Margin = new Thickness(4, 6) };
            row.Children.Add(new TextBlock { Text = change.When.ToString("yyyy-MM-dd HH:mm:ss"), FontSize = 10, Foreground = Brush("#7d8ba0"), VerticalAlignment = VerticalAlignment.Center });
            var kind = new TextBlock { Text = change.Kind.ToUpperInvariant(), FontSize = 9, FontWeight = FontWeight.Bold, Foreground = change.Kind == "Deleted" ? Brush("#f08e97") : change.Kind == "Added" ? Brush("#6dda9f") : Brush("#e5b567"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(kind, 1); row.Children.Add(kind);
            var file = new StackPanel { Spacing = 2 };
            file.Children.Add(new TextBlock { Text = change.RelativePath, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            file.Children.Add(new TextBlock { Text = change.Sha256.Length > 0 ? $"SHA-256 {change.Sha256[..Math.Min(16, change.Sha256.Length)]} · {change.Size:N0} bytes" : "", FontSize = 9, Foreground = Brush("#748197") });
            Grid.SetColumn(file, 2); row.Children.Add(file);
            var captured = new TextBlock { Text = change.CapturedPath.Length > 0 ? "CAPTURED" : "", FontSize = 9, Foreground = Brush("#72dcd0"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(captured, 3); row.Children.Add(captured);
            return new Border { BorderBrush = Brush("#25303d"), BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        });
        rightStack.Children.Add(_changes); right.Child = rightStack; Grid.SetColumn(right, 1); body.Children.Add(right);
        Grid.SetRow(body, 1); root.Children.Add(body);
        var note = new TextBlock { Text = "Unity bundles, serialized files and other binaries are tracked by file hash and captured as opaque files. Use an asset browser such as AssetStudio to inspect their contents.", FontSize = 10, Foreground = Brush("#748197"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 2, 0) };
        Grid.SetRow(note, 2); root.Children.Add(note);
        Content = root;
        _watchedChanged = (_, _) => Dispatcher.UIThread.Post(() => { if (!_disposed) Refresh(); });
        _changesRecorded = (folder, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (ReferenceEquals(_folders.SelectedItem, folder)) RefreshChanges();
        });
        _scanProgressChanged = (folder, completed, total, status, finished) => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (!ReferenceEquals(_folders.SelectedItem, folder)) return;
            _progress.IsVisible = true;
            _progress.IsIndeterminate = !finished && total <= 0;
            if (finished)
            {
                _progress.Maximum = Math.Max(1, total);
                _progress.Value = _progress.Maximum;
                _progressText.Text = status;
            }
            else if (total <= 0)
            {
                _progressText.Text = status.Contains(" · ", StringComparison.Ordinal)
                    ? status
                    : $"{status} · {completed:N0} files processed";
            }
            else
            {
                _progress.Maximum = Math.Max(1, total);
                _progress.Value = Math.Min(completed, _progress.Maximum);
                var percent = (int)Math.Clamp(completed * 100.0 / _progress.Maximum, 0, 100);
                _progressText.Text = $"{status} · {percent}% · {completed:N0} of about {total:N0} files";
            }
        });
        _manager.Watched.CollectionChanged += _watchedChanged;
        _manager.ChangesRecorded += _changesRecorded;
        _manager.ScanProgressChanged += _scanProgressChanged;
        Refresh();
    }

    async Task PickFolder()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var selected = await storage.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Choose an asset folder to monitor", AllowMultiple = false });
        if (selected.Count > 0) { _manager.Add(selected[0].Path.LocalPath); Refresh(); }
    }

    async Task Export()
    {
        if (_folders.SelectedItem is not AssetFolderWatch folder) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var file = await storage.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "Export asset change history",
            SuggestedFileName = $"asset-changes-{DateTime.Now:yyyyMMdd-HHmmss}.html",
            DefaultExtension = "html",
            FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("HTML document") { Patterns = new[] { "*.html" } } },
        });
        if (file is null) return;
        try { AssetWatchManager.ExportHtml(folder, file.Path.LocalPath); }
        catch (Exception ex) { _summary.Text = $"Export failed: {ex.Message}"; }
    }

    void Refresh()
    {
        _folders.ItemsSource = null; _folders.ItemsSource = _manager.Watched;
        if (_folders.SelectedItem is null && _manager.Watched.Count > 0)
            _folders.SelectedItem = _manager.Watched[0];
        RefreshChanges();
    }
    void RefreshChanges()
    {
        var folder = _folders.SelectedItem as AssetFolderWatch ?? _manager.Watched.FirstOrDefault();
        _changes.ItemsSource = folder is null ? Array.Empty<AssetChange>() : AssetWatchManager.SnapshotChanges(folder);
        _summary.Text = folder is null ? "Choose a folder to establish a baseline." : $"{AssetWatchManager.ChangeCount(folder):N0} recent changes (up to 1,000 retained) · baseline and change captures are stored locally · {folder.Path}";
    }
    static Border Card() => new() { Background = Brush("#141a24"), BorderBrush = Brush("#283142"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12) };
    static Button Button(string label, string cssClass) { var b = new Button { Content = label }; b.Classes.Add(cssClass); return b; }
    static IBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_watchedChanged is not null) _manager.Watched.CollectionChanged -= _watchedChanged;
        if (_changesRecorded is not null) _manager.ChangesRecorded -= _changesRecorded;
        if (_scanProgressChanged is not null) _manager.ScanProgressChanged -= _scanProgressChanged;
    }
}
