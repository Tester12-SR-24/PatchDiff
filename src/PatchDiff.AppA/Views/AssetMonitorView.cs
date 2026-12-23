using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PatchDiff.Models;
using PatchDiff.Services;

namespace PatchDiff.Views;

/// <summary>Asset inventory, file/folder hierarchy, file classes and recorded changes.</summary>
public sealed class AssetMonitorView : UserControl, IDisposable
{
    const int PageSize = 40;
    readonly AssetWatchManager _manager = AssetWatchManager.Instance;
    readonly ListBox _folders = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly StackPanel _assets = new() { Spacing = 4 };
    readonly StackPanel _history = new() { Spacing = 4 };
    readonly StackPanel _hierarchy = new() { Spacing = 4 };
    readonly StackPanel _classes = new() { Spacing = 4 };
    readonly Grid _pageHost = new();
    readonly Dictionary<AssetPage, Control> _pages = new();
    readonly Dictionary<AssetPage, int> _pageNumbers = new();
    readonly Dictionary<AssetPage, TextBlock> _pageLabels = new();
    readonly Dictionary<AssetPage, ScrollViewer> _pageScrollers = new();
    readonly Dictionary<AssetPage, Button> _previousButtons = new();
    readonly Dictionary<AssetPage, Button> _nextButtons = new();
    readonly Dictionary<AssetPage, Button> _tabButtons = new();
    readonly Dictionary<string, Button> _assetButtons = new(StringComparer.OrdinalIgnoreCase);
    readonly TextBlock _heading = new() { Text = "Asset list", FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _summary = new() { FontSize = 11, Foreground = Brush("#95a3b7"), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _progressText = new() { FontSize = 10, Foreground = Brush("#8290a5") };
    readonly ProgressBar _progress = new() { Height = 5, Minimum = 0, Maximum = 1, IsVisible = false };
    readonly TextBlock _detailTitle = new() { Text = "Select a file to inspect it", FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _detailMeta = new() { FontSize = 10, Foreground = Brush("#95a3b7"), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _detailHint = new() { FontSize = 10, Foreground = Brush("#e5b567"), TextWrapping = TextWrapping.Wrap };
    readonly TextBox _detailText = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, monospace"), FontSize = 10, Background = Brush("#10161f"), BorderThickness = new Thickness(0), MinHeight = 90 };
    readonly Image _detailImage = new() { Stretch = Stretch.Uniform, MaxHeight = 310, IsVisible = false };
    AssetFolderWatch? _selectedFolder;
    List<InventoryRow> _inventory = new();
    List<HierarchyRow> _hierarchyRows = new();
    List<ClassRow> _classRows = new();
    string? _folderFilter;
    string? _classFilter;
    string? _exactAssetPath;
    AssetPage _selectedPage;
    InventoryRow? _selectedAsset;
    Bitmap? _previewBitmap;
    int _previewRequest;
    int _inventoryRequest;
    bool _disposed;
    NotifyCollectionChangedEventHandler? _watchedChanged;
    Action<AssetFolderWatch, int>? _changesRecorded;
    Action<AssetFolderWatch>? _inventoryUpdated;
    Action<AssetFolderWatch, int, int, string, bool>? _scanProgressChanged;

    public AssetMonitorView()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20) };
        var title = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 14) };
        title.Children.Add(new TextBlock { Text = "ASSET MONITOR", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#72dcd0") });
        title.Children.Add(new TextBlock { Text = "Browse tracked files and changes", FontSize = 23, FontWeight = FontWeight.SemiBold });
        title.Children.Add(new TextBlock { Text = "Inspect common image and text files, browse the folder hierarchy, and group files by type.", FontSize = 12, Foreground = Brush("#9aa8bb"), TextWrapping = TextWrapping.Wrap });
        Grid.SetRow(title, 0); root.Children.Add(title);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*"), ColumnSpacing = 12 };
        var left = Card();
        var leftStack = new DockPanel();
        var folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 8) };
        var add = Button("Add folder…", "primary"); add.Click += async (_, _) => await PickFolder();
        var remove = Button("Remove", "toolbar"); remove.Click += (_, _) => { if (_folders.SelectedItem is AssetFolderWatch f) { _manager.Remove(f); RefreshFolders(); } };
        folderButtons.Children.Add(add); folderButtons.Children.Add(remove); DockPanel.SetDock(folderButtons, Dock.Top); leftStack.Children.Add(folderButtons);
        _folders.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AssetFolderWatch>((folder, _) =>
        {
            var panel = new StackPanel { Spacing = 3, Margin = new Thickness(2, 5) };
            panel.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(folder.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)), FontSize = 12, FontWeight = FontWeight.SemiBold });
            panel.Children.Add(new TextBlock { Text = MainWindow.DisplayPath(folder.Path), FontSize = 10, Foreground = Brush("#8290a5"), TextWrapping = TextWrapping.Wrap });
            return panel;
        });
        _folders.SelectionChanged += (_, _) => SelectFolder(_folders.SelectedItem as AssetFolderWatch);
        leftStack.Children.Add(_folders); left.Child = leftStack; Grid.SetColumn(left, 0); body.Children.Add(left);

        var right = Card();
        var rightStack = new DockPanel();
        var header = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 9) };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 7 };
        var check = Button("Recheck", "toolbar"); check.Click += (_, _) => { if (_selectedFolder is not null) _manager.Recheck(_selectedFolder); };
        var export = Button("Export HTML…", "secondary"); export.Click += async (_, _) => await Export();
        Grid.SetColumn(check, 1); Grid.SetColumn(export, 2); actions.Children.Add(_heading); actions.Children.Add(check); actions.Children.Add(export);
        header.Children.Add(actions);
        header.Children.Add(_summary);
        DockPanel.SetDock(header, Dock.Top); rightStack.Children.Add(header);

        var progressPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        progressPanel.Children.Add(_progressText); progressPanel.Children.Add(_progress);
        DockPanel.SetDock(progressPanel, Dock.Top); rightStack.Children.Add(progressPanel);

        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 0, 0, 8) };
        AddTab(tabStrip, AssetPage.Assets, "Asset List");
        AddTab(tabStrip, AssetPage.Hierarchy, "Scene Hierarchy");
        AddTab(tabStrip, AssetPage.Classes, "Asset Classes");
        AddTab(tabStrip, AssetPage.Changes, "Changes");
        DockPanel.SetDock(tabStrip, Dock.Top); rightStack.Children.Add(tabStrip);

        AddPagedPage(AssetPage.Assets, BuildAssetPage());
        AddPagedPage(AssetPage.Hierarchy, _hierarchy);
        AddPagedPage(AssetPage.Classes, _classes);
        AddPagedPage(AssetPage.Changes, _history);
        rightStack.Children.Add(_pageHost); right.Child = rightStack;
        Grid.SetColumn(right, 1); body.Children.Add(right);
        Grid.SetRow(body, 1); root.Children.Add(body);

        var note = new TextBlock
        {
            Text = "Scene Hierarchy shows the monitored folder structure. Asset Classes are grouped by filename extension. Unity .assets and bundle object decoding is not enabled yet; supported loose image and text files can be previewed.",
            FontSize = 10, Foreground = Brush("#748197"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 2, 0),
        };
        Grid.SetRow(note, 2); root.Children.Add(note);
        Content = root;

        _changesRecorded = (folder, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !ReferenceEquals(_selectedFolder, folder)) return;
            RefreshPage(AssetPage.Changes);
            RefreshSummary();
        });
        _inventoryUpdated = folder => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !ReferenceEquals(_selectedFolder, folder)) return;
            _ = RefreshInventoryAsync(folder);
        });
        _scanProgressChanged = (folder, completed, total, status, finished) => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !ReferenceEquals(_selectedFolder, folder)) return;
            _progress.IsVisible = true;
            _progress.IsIndeterminate = !finished && total <= 0;
            if (finished)
            {
                _progress.Maximum = Math.Max(1, total);
                _progress.Value = _progress.Maximum;
                _progressText.Text = status;
            }
            else if (total <= 0)
                _progressText.Text = status.Contains(" · ", StringComparison.Ordinal) ? status : $"{status} · {completed:N0} files processed";
            else
            {
                _progress.Maximum = Math.Max(1, total);
                _progress.Value = Math.Min(completed, _progress.Maximum);
                var percent = (int)Math.Clamp(completed * 100.0 / _progress.Maximum, 0, 100);
                _progressText.Text = $"{status} · {percent}% · {completed:N0} of about {total:N0} files";
            }
        });
        _watchedChanged = (_, _) => Dispatcher.UIThread.Post(() => { if (!_disposed) RefreshFolders(); });
        _manager.Watched.CollectionChanged += _watchedChanged;
        _manager.ChangesRecorded += _changesRecorded;
        _manager.InventoryUpdated += _inventoryUpdated;
        _manager.ScanProgressChanged += _scanProgressChanged;
        RefreshFolders();
        ShowPage(AssetPage.Assets);
    }

    Control BuildAssetPage()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1.1*,0.9*"), ColumnSpacing = 9 };
        var listPanel = new DockPanel();
        var filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(0, 0, 0, 6) };
        var all = Button("All assets", "toolbar");
        all.Click += (_, _) => { _folderFilter = null; _classFilter = null; _exactAssetPath = null; _selectedAsset = null; ClearPreview(); _pageNumbers[AssetPage.Assets] = 0; RefreshPage(AssetPage.Assets); };
        filterRow.Children.Add(all); DockPanel.SetDock(filterRow, Dock.Top); listPanel.Children.Add(filterRow);
        listPanel.Children.Add(CreatePagedList(AssetPage.Assets, _assets));
        var listBorder = Card(); listBorder.Child = listPanel; Grid.SetColumn(listBorder, 0); grid.Children.Add(listBorder);

        var inspector = Card();
        var detailPanel = new DockPanel { LastChildFill = true };
        var meta = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 0, 9) };
        meta.Children.Add(_detailTitle); meta.Children.Add(_detailMeta); meta.Children.Add(_detailHint);
        DockPanel.SetDock(meta, Dock.Top); detailPanel.Children.Add(meta);
        DockPanel.SetDock(_detailImage, Dock.Top); detailPanel.Children.Add(_detailImage);
        detailPanel.Children.Add(new ScrollViewer { Content = _detailText, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        inspector.Child = detailPanel; Grid.SetColumn(inspector, 1); grid.Children.Add(inspector);
        return grid;
    }

    Control CreatePagedList(AssetPage page, StackPanel list)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var scroll = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        _pageScrollers[page] = scroll;
        Grid.SetRow(scroll, 0); grid.Children.Add(scroll);
        var pager = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7, Margin = new Thickness(0, 7, 0, 0) };
        var previous = Button("‹ Newer", "toolbar");
        var label = new TextBlock { FontSize = 10, Foreground = Brush("#8491a5"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var next = Button("Older ›", "toolbar");
        previous.Click += (_, _) => MovePage(page, -1); next.Click += (_, _) => MovePage(page, 1);
        Grid.SetColumn(label, 1); Grid.SetColumn(next, 2); pager.Children.Add(previous); pager.Children.Add(label); pager.Children.Add(next);
        Grid.SetRow(pager, 1); grid.Children.Add(pager);
        _pageLabels[page] = label; _previousButtons[page] = previous; _nextButtons[page] = next;
        return grid;
    }

    void AddPagedPage(AssetPage page, Control pageContent)
    {
        Control content = pageContent is StackPanel list ? CreatePagedList(page, list) : pageContent;
        content.IsVisible = false;
        _pages[page] = content;
        _pageHost.Children.Add(content);
    }

    void AddTab(Panel strip, AssetPage page, string label)
    {
        var button = Button(label, "toolbar");
        button.Click += (_, _) => ShowPage(page);
        _tabButtons[page] = button;
        strip.Children.Add(button);
    }

    void ShowPage(AssetPage page)
    {
        _selectedPage = page;
        foreach (var (key, control) in _pages) control.IsVisible = key == page;
        foreach (var (key, button) in _tabButtons)
        {
            button.Background = key == page ? Brush("#263746") : Brush("#151b25");
            button.Foreground = key == page ? Brush("#72dcd0") : Brush("#c4cedb");
        }
        _heading.Text = page switch
        {
            AssetPage.Assets => "Asset List",
            AssetPage.Hierarchy => "Scene Hierarchy · folder structure",
            AssetPage.Classes => "Asset Classes · grouped by extension",
            _ => "Recorded changes",
        };
        _pageScrollers[page].Offset = new Vector(0, 0);
        RefreshPage(page);
    }

    void MovePage(AssetPage page, int delta)
    {
        _pageNumbers[page] = Math.Max(0, _pageNumbers.GetValueOrDefault(page) + delta);
        _pageScrollers[page].Offset = new Vector(0, 0);
        RefreshPage(page);
    }

    void RefreshPage(AssetPage page)
    {
        if (page is not (AssetPage.Assets or AssetPage.Hierarchy or AssetPage.Classes or AssetPage.Changes)) return;
        IEnumerable<object> rows = page switch
        {
            AssetPage.Assets => FilteredAssets().Cast<object>(),
            AssetPage.Hierarchy => _hierarchyRows.Cast<object>(),
            AssetPage.Classes => _classRows.Cast<object>(),
            _ => (_selectedFolder is null ? Array.Empty<AssetChange>() : AssetWatchManager.SnapshotChanges(_selectedFolder)).Cast<object>(),
        };
        var snapshot = rows.ToArray();
        var pageCount = Math.Max(1, (snapshot.Length + PageSize - 1) / PageSize);
        var index = Math.Clamp(_pageNumbers.GetValueOrDefault(page), 0, pageCount - 1);
        _pageNumbers[page] = index;
        var list = page switch
        {
            AssetPage.Assets => _assets,
            AssetPage.Hierarchy => _hierarchy,
            AssetPage.Classes => _classes,
            _ => _history,
        };
        if (page == AssetPage.Assets) _assetButtons.Clear();
        list.Children.Clear();
        var pageRows = snapshot.Skip(index * PageSize).Take(PageSize).ToArray();
        if (pageRows.Length == 0)
            list.Children.Add(new TextBlock
            {
                Text = page == AssetPage.Changes ? "No recorded changes yet." : "No files to show.",
                FontSize = 12, Foreground = Brush("#7f8da2"), Margin = new Thickness(12, 18),
            });
        else
            foreach (var item in pageRows) list.Children.Add(CreatePageRow(page, item));
        var start = snapshot.Length == 0 ? 0 : index * PageSize + 1;
        var end = Math.Min(snapshot.Length, (index + 1) * PageSize);
        _pageLabels[page].Text = snapshot.Length == 0 ? "No items" : $"{start:N0}–{end:N0} of {snapshot.Length:N0}";
        _previousButtons[page].IsEnabled = index > 0;
        _nextButtons[page].IsEnabled = index + 1 < pageCount;
    }

    Control CreatePageRow(AssetPage page, object item) => (page, item) switch
    {
        (AssetPage.Assets, InventoryRow row) => CreateAssetRow(row),
        (AssetPage.Hierarchy, HierarchyRow row) => CreateHierarchyRow(row),
        (AssetPage.Classes, ClassRow row) => CreateClassRow(row),
        (AssetPage.Changes, AssetChange change) => CreateHistoryRow(change),
        _ => new Border(),
    };

    IEnumerable<InventoryRow> FilteredAssets()
    {
        IEnumerable<InventoryRow> rows = _inventory;
        if (!string.IsNullOrEmpty(_folderFilter))
            rows = rows.Where(f => f.RelativePath.StartsWith(_folderFilter, StringComparison.OrdinalIgnoreCase));
        if (_classFilter is not null)
            rows = rows.Where(f => string.Equals(f.Extension, _classFilter, StringComparison.OrdinalIgnoreCase));
        if (_exactAssetPath is not null)
            rows = rows.Where(f => string.Equals(f.RelativePath, _exactAssetPath, StringComparison.OrdinalIgnoreCase));
        return rows;
    }

    Control CreateAssetRow(InventoryRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        var stack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = row.RelativePath, FontSize = 13, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock { Text = $"{row.ExtensionLabel} · {FormatSize(row.Size)}", FontSize = 10, Foreground = Brush("#99a8bd") });
        grid.Children.Add(stack);
        grid.Children.Add(new TextBlock { Text = row.Sha256[..Math.Min(8, row.Sha256.Length)], FontSize = 10, Foreground = Brush("#7d8da3"), VerticalAlignment = VerticalAlignment.Center });
        var button = RowButton(grid, ReferenceEquals(_selectedAsset, row));
        _assetButtons[row.RelativePath] = button;
        button.Click += async (_, _) =>
        {
            _selectedAsset = row;
            foreach (var (path, assetButton) in _assetButtons)
            {
                var selected = string.Equals(path, row.RelativePath, StringComparison.OrdinalIgnoreCase);
                assetButton.Background = Brush(selected ? "#203442" : "#171f2a");
                assetButton.BorderBrush = Brush(selected ? "#4faaa9" : "#293444");
            }
            await ShowPreviewAsync(row);
        };
        return button;
    }

    Control CreateHierarchyRow(HierarchyRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
        grid.Children.Add(new TextBlock { Text = row.IsFolder ? "▸" : "•", FontSize = 14, Foreground = row.IsFolder ? Brush("#72dcd0") : Brush("#7e8da3"), VerticalAlignment = VerticalAlignment.Center });
        var name = new TextBlock { Text = row.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(row.Depth * 14, 0, 0, 0) };
        Grid.SetColumn(name, 1); grid.Children.Add(name);
        var count = new TextBlock { Text = row.IsFolder ? $"{row.FileCount:N0} files" : "", FontSize = 10, Foreground = Brush("#8e9db2"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 2); grid.Children.Add(count);
        var button = RowButton(grid);
        button.Click += (_, _) => SelectHierarchyRow(row);
        return button;
    }

    Control CreateClassRow(ClassRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 14 };
        grid.Children.Add(new TextBlock { Text = row.ExtensionLabel, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { Text = $"{row.Count:N0} files", FontSize = 11, Foreground = Brush("#a3b0c2"), VerticalAlignment = VerticalAlignment.Center };
        var size = new TextBlock { Text = FormatSize(row.TotalSize), FontSize = 11, Foreground = Brush("#72dcd0"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 1); Grid.SetColumn(size, 2); grid.Children.Add(count); grid.Children.Add(size);
        var button = RowButton(grid);
        button.Click += (_, _) =>
        {
            _folderFilter = null; _exactAssetPath = null; _classFilter = row.Extension; _selectedAsset = null;
            _pageNumbers[AssetPage.Assets] = 0; ShowPage(AssetPage.Assets);
        };
        return button;
    }

    Control CreateHistoryRow(AssetChange change)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,85,*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(new TextBlock { Text = change.When.ToString("yyyy-MM-dd HH:mm:ss"), FontSize = 10, Foreground = Brush("#8998ad"), VerticalAlignment = VerticalAlignment.Center });
        var kind = new TextBlock
        {
            Text = change.Kind.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeight.Bold,
            Foreground = change.Kind == "Deleted" ? Brush("#f08e97") : change.Kind == "Added" ? Brush("#6dda9f") : Brush("#e5b567"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(kind, 1); grid.Children.Add(kind);
        var file = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        file.Children.Add(new TextBlock { Text = change.RelativePath, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        file.Children.Add(new TextBlock { Text = change.Sha256.Length > 0 ? $"SHA-256 {change.Sha256[..Math.Min(16, change.Sha256.Length)]} · {FormatSize(change.Size)}" : "", FontSize = 10, Foreground = Brush("#7f8da2") });
        Grid.SetColumn(file, 2); grid.Children.Add(file);
        var captured = new TextBlock { Text = change.CapturedPath.Length > 0 ? "CAPTURED" : "", FontSize = 9, Foreground = Brush("#72dcd0"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(captured, 3); grid.Children.Add(captured);
        return new Border
        {
            Background = Brush("#171f2a"), BorderBrush = Brush("#293444"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10), MinHeight = 54, Child = grid,
        };
    }

    static Button RowButton(Control content, bool selected = false) => new()
    {
        Content = content,
        Classes = { "assetRow" },
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(12, 10),
        MinHeight = 54,
        Background = Brush(selected ? "#203442" : "#171f2a"),
        BorderBrush = Brush(selected ? "#4faaa9" : "#293444"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
    };

    void SelectHierarchyRow(HierarchyRow row)
    {
        _classFilter = null;
        _exactAssetPath = row.IsFolder ? null : row.RelativePath;
        _folderFilter = row.IsFolder && row.RelativePath.Length > 0 ? row.RelativePath + "/" : null;
        _selectedAsset = null;
        _pageNumbers[AssetPage.Assets] = 0;
        ShowPage(AssetPage.Assets);
        if (row.IsFolder) return;
        _pageNumbers[AssetPage.Assets] = 0;
        RefreshPage(AssetPage.Assets);
        var selected = FilteredAssets().FirstOrDefault();
        if (selected is not null)
        {
            _selectedAsset = selected;
            if (_assetButtons.TryGetValue(selected.RelativePath, out var button))
            {
                button.Background = Brush("#203442");
                button.BorderBrush = Brush("#4faaa9");
            }
            _ = ShowPreviewAsync(selected);
        }
    }

    void RefreshFolders()
    {
        var watches = _manager.SnapshotWatched();
        var selectedPath = _selectedFolder?.Path;
        _folders.ItemsSource = watches;
        _folders.SelectedItem = watches.FirstOrDefault(f => f.Path == selectedPath) ?? watches.FirstOrDefault();
        if (_folders.SelectedItem is null) SelectFolder(null);
        else if (!ReferenceEquals(_selectedFolder, _folders.SelectedItem)) SelectFolder((AssetFolderWatch)_folders.SelectedItem);
    }

    void SelectFolder(AssetFolderWatch? folder)
    {
        if (ReferenceEquals(_selectedFolder, folder)) return;
        _selectedFolder = folder;
        _progress.IsVisible = false;
        _progressText.Text = "";
        _folderFilter = null; _classFilter = null; _exactAssetPath = null;
        _selectedAsset = null;
        _inventory.Clear(); _hierarchyRows.Clear(); _classRows.Clear();
        ClearPreview();
        _ = RefreshInventoryAsync(folder);
        _pageNumbers.Clear();
        foreach (var page in _pages.Keys) RefreshPage(page);
    }

    async Task RefreshInventoryAsync(AssetFolderWatch? folder)
    {
        var request = Interlocked.Increment(ref _inventoryRequest);
        _summary.Text = folder is null ? "Choose a folder to establish a baseline." : "Refreshing file inventory…";
        try
        {
            var result = await Task.Run(() =>
            {
                var source = folder is null ? null : AssetWatchManager.SnapshotFiles(folder);
                var inventory = source is null
                    ? new List<InventoryRow>()
                    : source.Select(pair => new InventoryRow(pair.Key, pair.Value)).OrderBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
                var hierarchy = BuildHierarchy(inventory);
                var classes = inventory.GroupBy(row => row.Extension, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new ClassRow(group.Key, group.Count(), group.Sum(row => row.Size)))
                    .OrderByDescending(row => row.Count).ThenBy(row => row.Extension, StringComparer.OrdinalIgnoreCase).ToList();
                return (inventory, hierarchy, classes);
            });
            if (_disposed || request != Volatile.Read(ref _inventoryRequest) || !ReferenceEquals(_selectedFolder, folder)) return;
            var previousSelection = _selectedAsset;
            var previousHash = previousSelection?.Sha256;
            _inventory = result.inventory;
            _hierarchyRows = result.hierarchy;
            _classRows = result.classes;
            _selectedAsset = previousSelection is null
                ? null
                : _inventory.FirstOrDefault(row => string.Equals(row.RelativePath, previousSelection.RelativePath, StringComparison.OrdinalIgnoreCase));
            foreach (var page in _pages.Keys) RefreshPage(page);
            RefreshSummary();
            if (_selectedAsset is null) ClearPreview();
            else if (!string.Equals(previousHash, _selectedAsset.Sha256, StringComparison.Ordinal))
            {
                if (_assetButtons.TryGetValue(_selectedAsset.RelativePath, out var button))
                {
                    button.Background = Brush("#203442");
                    button.BorderBrush = Brush("#4faaa9");
                }
                _ = ShowPreviewAsync(_selectedAsset);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && request == Volatile.Read(ref _inventoryRequest))
                _summary.Text = $"Could not refresh file inventory: {ex.Message}";
        }
    }

    void RefreshSummary()
    {
        var visibleCount = _selectedFolder is null ? 0 : FilteredAssets().Count();
        _summary.Text = _selectedFolder is null
            ? "Choose a folder to establish a baseline."
            : $"{visibleCount:N0} files in inventory · {AssetWatchManager.ChangeCount(_selectedFolder):N0} recent changes (up to 1,000 retained) · {_selectedFolder.Path}";
    }

    static List<HierarchyRow> BuildHierarchy(IReadOnlyList<InventoryRow> inventory)
    {
        var rows = new List<HierarchyRow>();
        var folderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inventory)
        {
            var parts = item.RelativePath.Split('/');
            var folder = "";
            for (var i = 0; i < parts.Length - 1; i++)
            {
                folder = i == 0 ? parts[i] : $"{folder}/{parts[i]}";
                folderCounts[folder] = folderCounts.GetValueOrDefault(folder) + 1;
            }
        }
        foreach (var (path, count) in folderCounts)
        {
            var depth = path.Count(c => c == '/') + 1;
            rows.Add(new HierarchyRow(path, path.Split('/')[^1], depth, true, count));
        }
        foreach (var item in inventory)
        {
            var parent = System.IO.Path.GetDirectoryName(item.RelativePath)?.Replace('\\', '/') ?? "";
            rows.Add(new HierarchyRow(item.RelativePath, System.IO.Path.GetFileName(item.RelativePath), parent.Length == 0 ? 0 : parent.Count(c => c == '/') + 1, false, 0));
        }
        return rows.OrderBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.IsFolder ? 0 : 1).ToList();
    }

    async Task ShowPreviewAsync(InventoryRow? row)
    {
        if (row is null || _selectedFolder is null) { if (row is null) ClearPreview(); return; }
        var folder = _selectedFolder;
        var request = Interlocked.Increment(ref _previewRequest);
        var path = System.IO.Path.Combine(folder.Path, row.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        _detailImage.Source = null;
        _previewBitmap?.Dispose(); _previewBitmap = null;
        _detailTitle.Text = row.RelativePath;
        _detailMeta.Text = $"{row.ExtensionLabel} · {row.Size:N0} bytes · SHA-256 {row.Sha256}";
        _detailHint.Text = "Loading preview…"; _detailText.Text = ""; _detailImage.IsVisible = false;
        try
        {
            var preview = await Task.Run(() => ReadPreview(path, row.Extension));
            if (_disposed || request != Volatile.Read(ref _previewRequest)) return;
            _detailHint.Text = preview.Hint;
            if (preview.ImageBytes is not null)
            {
                _previewBitmap?.Dispose();
                using var stream = new MemoryStream(preview.ImageBytes);
                _previewBitmap = new Bitmap(stream);
                _detailImage.Source = _previewBitmap;
                _detailImage.IsVisible = true;
                _detailText.Text = "Image preview";
            }
            else _detailText.Text = preview.Text;
        }
        catch (Exception ex)
        {
            if (!_disposed && request == Volatile.Read(ref _previewRequest)) _detailHint.Text = $"Preview unavailable: {ex.Message}";
        }
    }

    static PreviewResult ReadPreview(string path, string extension)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return new PreviewResult("The file is no longer present in the monitored folder.", "", null);
        var imageTypes = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
        if (imageTypes.Contains(extension, StringComparer.OrdinalIgnoreCase) && info.Length <= 8 * 1024 * 1024)
            return new PreviewResult("Image preview", "", File.ReadAllBytes(path));
        var textTypes = new[] { ".txt", ".json", ".xml", ".yaml", ".yml", ".csv", ".shader", ".cginc", ".hlsl", ".glsl", ".md", ".bytes", ".asset", ".html", ".ini", ".cfg", ".manifest", ".meta" };
        if (textTypes.Contains(extension, StringComparer.OrdinalIgnoreCase) && info.Length <= 512 * 1024)
        {
            try
            {
                var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
                if (!text.Any(c => c == '\0')) return new PreviewResult("Text preview · first 512 KB maximum", text, null);
            }
            catch (DecoderFallbackException) { /* binary data with a text-like extension */ }
        }

        var bytes = new byte[Math.Min(256, (int)Math.Min(int.MaxValue, info.Length))];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            _ = stream.Read(bytes, 0, bytes.Length);
        var unityContainer = new[] { ".assets", ".bundle", ".assetbundle", ".unity3d", ".resource" }.Contains(extension, StringComparer.OrdinalIgnoreCase);
        var hint = unityContainer
            ? "Unity serialized file or bundle detected. This view shows its header bytes; listing embedded Unity objects requires a Unity asset parser."
            : info.Length > 16 * 1024 * 1024 ? "File is too large for an inline preview; showing the first 256 bytes." : "Binary preview · first 256 bytes.";
        return new PreviewResult(hint, HexDump(bytes), null);
    }

    static string HexDump(byte[] bytes)
    {
        var sb = new StringBuilder();
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            var count = Math.Min(16, bytes.Length - offset);
            sb.Append(offset.ToString("X8")).Append("  ");
            for (var i = 0; i < 16; i++) sb.Append(i < count ? bytes[offset + i].ToString("X2") : "  ").Append(i == 7 ? "  " : " ");
            sb.Append("  ");
            for (var i = 0; i < count; i++) sb.Append(bytes[offset + i] is >= 32 and <= 126 ? (char)bytes[offset + i] : '.');
            sb.AppendLine();
        }
        return sb.ToString();
    }

    void ClearPreview()
    {
        Interlocked.Increment(ref _previewRequest);
        _detailTitle.Text = "Select a file to inspect it"; _detailMeta.Text = ""; _detailHint.Text = ""; _detailText.Text = "";
        _detailImage.Source = null; _detailImage.IsVisible = false;
        _previewBitmap?.Dispose(); _previewBitmap = null;
    }

    async Task PickFolder()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var selected = await storage.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Choose an asset folder to monitor", AllowMultiple = false });
        if (selected.Count > 0) { _manager.Add(selected[0].Path.LocalPath); RefreshFolders(); }
    }

    async Task Export()
    {
        if (_selectedFolder is null) return;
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
        try { AssetWatchManager.ExportHtml(_selectedFolder, file.Path.LocalPath); }
        catch (Exception ex) { _summary.Text = $"Export failed: {ex.Message}"; }
    }

    static string FormatSize(long size) => size switch
    {
        >= 1_073_741_824 => $"{size / 1_073_741_824.0:N1} GB",
        >= 1_048_576 => $"{size / 1_048_576.0:N1} MB",
        >= 1024 => $"{size / 1024.0:N1} KB",
        _ => $"{size:N0} B",
    };

    static Border Card() => new() { Background = Brush("#141a24"), BorderBrush = Brush("#283142"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12) };
    static Button Button(string label, string cssClass) { var b = new Button { Content = label }; b.Classes.Add(cssClass); return b; }
    static IBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _previewRequest);
        Interlocked.Increment(ref _inventoryRequest);
        if (_watchedChanged is not null) _manager.Watched.CollectionChanged -= _watchedChanged;
        if (_changesRecorded is not null) _manager.ChangesRecorded -= _changesRecorded;
        if (_inventoryUpdated is not null) _manager.InventoryUpdated -= _inventoryUpdated;
        if (_scanProgressChanged is not null) _manager.ScanProgressChanged -= _scanProgressChanged;
        _detailImage.Source = null;
        _previewBitmap?.Dispose(); _previewBitmap = null;
    }

    enum AssetPage { Assets, Hierarchy, Classes, Changes }
    sealed record InventoryRow(string RelativePath, AssetFileState State)
    {
        public string Extension => System.IO.Path.GetExtension(RelativePath);
        public string ExtensionLabel => Extension.Length == 0 ? "[no extension]" : Extension.ToUpperInvariant();
        public long Size => State.Size;
        public string Sha256 => State.Sha256;
    }
    sealed record HierarchyRow(string RelativePath, string Name, int Depth, bool IsFolder, int FileCount);
    sealed record ClassRow(string Extension, int Count, long TotalSize)
    {
        public string ExtensionLabel => Extension.Length == 0 ? "[no extension]" : Extension.ToUpperInvariant();
    }
    sealed record PreviewResult(string Hint, string Text, byte[]? ImageBytes);
}
