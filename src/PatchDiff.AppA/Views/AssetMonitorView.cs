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
    readonly UnityAssetPreviewService _unityPreview = new();
    readonly ListBox _folders = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly StackPanel _assets = new() { Spacing = 0 };
    readonly StackPanel _history = new() { Spacing = 0 };
    readonly StackPanel _hierarchy = new() { Spacing = 0 };
    readonly StackPanel _classes = new() { Spacing = 0 };
    readonly Grid _pageHost = new();
    readonly Dictionary<AssetPage, Control> _pages = new();
    readonly Dictionary<AssetPage, int> _pageNumbers = new();
    readonly Dictionary<AssetPage, TextBlock> _pageLabels = new();
    readonly Dictionary<AssetPage, ScrollViewer> _pageScrollers = new();
    readonly Dictionary<AssetPage, Button> _previousButtons = new();
    readonly Dictionary<AssetPage, Button> _nextButtons = new();
    readonly Dictionary<AssetPage, Button> _tabButtons = new();
    readonly Dictionary<string, Button> _assetButtons = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, UnityAssetPreviewSnapshot> _unityCatalogByFile = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _expandedHierarchyNodes = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, UnityObjectChange>> _unityObjectChangesByFile = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _unityObjectChangeNotes = new(StringComparer.OrdinalIgnoreCase);
    readonly TextBlock _heading = new() { Text = "Asset list", FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _summary = new() { FontSize = 12, Foreground = Brush("#aab5c5"), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _progressText = new() { FontSize = 11, Foreground = Brush("#9aa8bb") };
    readonly ProgressBar _progress = new() { Height = 5, Minimum = 0, Maximum = 1, IsVisible = false };
    readonly TextBlock _detailTitle = new() { Text = "Select a file to inspect it", FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _detailMeta = new() { FontSize = 11, Foreground = Brush("#aab5c5"), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _detailHint = new() { FontSize = 11, Foreground = Brush("#e5b567"), TextWrapping = TextWrapping.Wrap };
    readonly TextBox _detailText = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, monospace"), FontSize = 10, Background = Brush("#10161f"), BorderThickness = new Thickness(0), MinHeight = 90 };
    readonly TextBox _assetSearchBox = new() { Watermark = "Search files and Unity objects…", Height = 36, Padding = new Thickness(10, 7), VerticalContentAlignment = VerticalAlignment.Center };
    readonly ScrollViewer _detailTextScroll = new() { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    readonly Image _detailImage = new() { Stretch = Stretch.Uniform, MaxHeight = 310, IsVisible = false };
    readonly StackPanel _unityObjects = new() { Spacing = 0 };
    readonly TextBlock _unityObjectPageLabel = new() { FontSize = 10, Foreground = Brush("#8491a5"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Button _unityObjectsPrevious = Button("‹", "toolbar");
    readonly Button _unityObjectsNext = Button("›", "toolbar");
    readonly TextBlock _unityObjectCount = new() { FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _unitySelectedObject = new() { FontSize = 11, Foreground = Brush("#95a3b7"), TextWrapping = TextWrapping.Wrap };
    readonly TextBox _unityObjectData = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, monospace"), FontSize = 10, Background = Brush("#10161f"), BorderThickness = new Thickness(0), MinHeight = 80 };
    readonly Grid _unityInspector = new();
    AssetFolderWatch? _selectedFolder;
    List<InventoryRow> _inventory = new();
    List<HierarchyRow> _hierarchyRows = new();
    HierarchyRow[] _hierarchyRoots = Array.Empty<HierarchyRow>();
    Dictionary<string, HierarchyRow[]> _hierarchyChildrenByParent = new(StringComparer.OrdinalIgnoreCase);
    int _hierarchyVisibleCount = -1;
    List<ClassRow> _classRows = new();
    string? _folderFilter;
    string? _classFilter;
    string? _exactAssetPath;
    string _assetSearch = "";
    HashSet<string>? _assetSearchResults;
    CancellationTokenSource? _assetSearchCancellation;
    AssetPage _selectedPage;
    InventoryRow? _selectedAsset;
    UnityAssetPreviewSnapshot? _unitySnapshot;
    UnityAssetObjectSummary? _selectedUnityObject;
    int _unityObjectPage;
    int _unityDataRequest;
    Bitmap? _previewBitmap;
    int _previewRequest;
    int _inventoryRequest;
    int _assetSearchRequest;
    CancellationTokenSource? _unityIndexCancellation;
    bool _disposed;
    NotifyCollectionChangedEventHandler? _watchedChanged;
    Action<AssetFolderWatch, int>? _changesRecorded;
    Action<AssetFolderWatch>? _inventoryUpdated;
    Action<AssetFolderWatch, int, int, string, bool>? _scanProgressChanged;

    public AssetMonitorView()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(18) };
        var title = new StackPanel { Spacing = 4, Margin = new Thickness(2, 0, 0, 12) };
        title.Children.Add(new TextBlock { Text = "ASSET MONITOR", FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Brush("#72dcd0") });
        title.Children.Add(new TextBlock { Text = "Browse tracked files and changes", FontSize = 25, FontWeight = FontWeight.SemiBold });
        title.Children.Add(new TextBlock { Text = "Inspect Unity files, compare recorded changes, and browse the folder tree.", FontSize = 13, Foreground = Brush("#aab5c5"), TextWrapping = TextWrapping.Wrap });
        Grid.SetRow(title, 0); root.Children.Add(title);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*"), ColumnSpacing = 0, Background = Brush("#111721") };
        var left = new Border
        {
            Background = Brush("#121923"), BorderBrush = Brush("#2a3442"), BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(12, 12, 11, 12),
        };
        var leftStack = new DockPanel();
        var folderHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(1, 0, 1, 9) };
        folderHeader.Children.Add(new TextBlock { Text = "WATCHED FOLDERS", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#8491a5"), VerticalAlignment = VerticalAlignment.Center });
        var add = Button("+ Add", "primary"); add.Click += async (_, _) => await PickFolder();
        Grid.SetColumn(add, 1); folderHeader.Children.Add(add);
        DockPanel.SetDock(folderHeader, Dock.Top); leftStack.Children.Add(folderHeader);
        var remove = Button("Remove selected", "link");
        remove.HorizontalAlignment = HorizontalAlignment.Left;
        remove.Margin = new Thickness(0, 8, 0, 0);
        remove.Click += (_, _) => { if (_folders.SelectedItem is AssetFolderWatch f) { _manager.Remove(f); RefreshFolders(); } };
        DockPanel.SetDock(remove, Dock.Bottom); leftStack.Children.Add(remove);
        _folders.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AssetFolderWatch>((folder, _) =>
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("10,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 8, RowSpacing = 3 };
            grid.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = Brush("#72dcd0"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
            var folderName = new TextBlock { Text = System.IO.Path.GetFileName(folder.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)), FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(folderName, 1); grid.Children.Add(folderName);
            var path = new TextBlock { Text = MainWindow.DisplayPath(folder.Path), FontSize = 10, Foreground = Brush("#95a3b7"), TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
            Grid.SetRow(path, 1); Grid.SetColumn(path, 1); grid.Children.Add(path);
            return new Border { Padding = new Thickness(8, 9), Margin = new Thickness(0, 2), Child = grid };
        });
        _folders.SelectionChanged += (_, _) => SelectFolder(_folders.SelectedItem as AssetFolderWatch);
        leftStack.Children.Add(_folders); left.Child = leftStack; Grid.SetColumn(left, 0); body.Children.Add(left);

        var right = new Border { Background = Brush("#10161f"), Padding = new Thickness(16, 12, 14, 12) };
        var rightStack = new DockPanel();
        var header = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 0, 10) };
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 7 };
        var check = Button("Recheck", "toolbar"); check.Click += (_, _) => { if (_selectedFolder is not null) _manager.Recheck(_selectedFolder); };
        var export = Button("Export HTML…", "secondary"); export.Click += async (_, _) => await Export();
        Grid.SetColumn(check, 1); Grid.SetColumn(export, 2); actions.Children.Add(_heading); actions.Children.Add(check); actions.Children.Add(export);
        header.Children.Add(actions);
        header.Children.Add(_summary);
        DockPanel.SetDock(header, Dock.Top); rightStack.Children.Add(header);

        var progressPanel = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 8) };
        progressPanel.Children.Add(_progressText); progressPanel.Children.Add(_progress);
        DockPanel.SetDock(progressPanel, Dock.Top); rightStack.Children.Add(progressPanel);

        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 0, 8) };
        AddTab(tabStrip, AssetPage.Assets, "Asset List");
        AddTab(tabStrip, AssetPage.Hierarchy, "Scene Hierarchy");
        AddTab(tabStrip, AssetPage.Classes, "Asset Classes");
        AddTab(tabStrip, AssetPage.Changes, "Changes");
        DockPanel.SetDock(tabStrip, Dock.Top); rightStack.Children.Add(tabStrip);

        AddPagedPage(AssetPage.Assets, BuildAssetPage());
        AddPagedPage(AssetPage.Hierarchy, BuildHierarchyPage());
        AddPagedPage(AssetPage.Classes, _classes);
        AddPagedPage(AssetPage.Changes, _history);
        rightStack.Children.Add(_pageHost); right.Child = rightStack;
        Grid.SetColumn(right, 1); body.Children.Add(right);
        Grid.SetRow(body, 1); root.Children.Add(body);

        var note = new TextBlock
        {
            Text = "Search file paths or Unity object names in Asset List. Expand folders and Unity files in Scene Hierarchy to review object-level changes.",
            FontSize = 11, Foreground = Brush("#8491a5"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0),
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
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("0.95*,1.05*"), ColumnSpacing = 0 };
        var listPanel = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
        var filterHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 9) };
        filterHeader.Children.Add(new TextBlock { Text = "FILES", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#8491a5"), VerticalAlignment = VerticalAlignment.Center });
        var all = Button("Clear filters", "link");
        all.Click += (_, _) =>
        {
            _folderFilter = null; _classFilter = null; _exactAssetPath = null; _selectedAsset = null;
            _assetSearchBox.Text = "";
            ClearPreview(); _pageNumbers[AssetPage.Assets] = 0; RefreshPage(AssetPage.Assets);
        };
        _assetSearchBox.TextChanged += (_, _) => StartAssetSearch(_assetSearchBox.Text ?? "");
        Grid.SetColumn(all, 1); filterHeader.Children.Add(all);
        DockPanel.SetDock(filterHeader, Dock.Top); listPanel.Children.Add(filterHeader);
        var search = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 7) };
        search.Children.Add(new TextBlock { Text = "⌕", FontSize = 20, Foreground = Brush("#8392a8"), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_assetSearchBox, 1); search.Children.Add(_assetSearchBox);
        DockPanel.SetDock(search, Dock.Top); listPanel.Children.Add(search);
        listPanel.Children.Add(CreatePagedList(AssetPage.Assets, _assets));
        Grid.SetColumn(listPanel, 0); grid.Children.Add(listPanel);

        var inspector = new Border { BorderBrush = Brush("#283342"), BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(15, 0, 0, 0) };
        var detailPanel = new DockPanel { LastChildFill = true };
        var meta = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 10) };
        meta.Children.Add(_detailTitle); meta.Children.Add(_detailMeta); meta.Children.Add(_detailHint);
        DockPanel.SetDock(meta, Dock.Top); detailPanel.Children.Add(meta);
        DockPanel.SetDock(_detailImage, Dock.Top); detailPanel.Children.Add(_detailImage);
        _detailTextScroll.Content = _detailText;
        var previewHost = new Grid();
        previewHost.Children.Add(_detailTextScroll);
        previewHost.Children.Add(BuildUnityInspector());
        detailPanel.Children.Add(previewHost);
        inspector.Child = detailPanel; Grid.SetColumn(inspector, 1); grid.Children.Add(inspector);
        return grid;
    }

    Control BuildHierarchyPage()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 2) };
        var hint = new TextBlock
        {
            Text = "Expand folders and Unity files to inspect objects and see what changed.",
            FontSize = 12, Foreground = Brush("#aab5c5"), VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var collapse = Button("Collapse tree", "toolbar");
        collapse.Click += (_, _) =>
        {
            _expandedHierarchyNodes.Clear();
            _hierarchyRows = BuildAssetHierarchy(_inventory);
            _pageNumbers[AssetPage.Hierarchy] = 0;
            RefreshPage(AssetPage.Hierarchy);
        };
        Grid.SetColumn(collapse, 1);
        toolbar.Children.Add(hint);
        toolbar.Children.Add(collapse);
        grid.Children.Add(toolbar);
        var pagedTree = CreatePagedList(AssetPage.Hierarchy, _hierarchy);
        Grid.SetRow(pagedTree, 1);
        grid.Children.Add(pagedTree);
        return grid;
    }

    Control BuildUnityInspector()
    {
        _unityInspector.RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,1.2*");
        _unityInspector.RowSpacing = 7;

        var objectHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 5 };
        objectHeader.Children.Add(_unityObjectCount);
        Grid.SetColumn(_unityObjectsPrevious, 1); Grid.SetColumn(_unityObjectPageLabel, 2); Grid.SetColumn(_unityObjectsNext, 3);
        objectHeader.Children.Add(_unityObjectsPrevious); objectHeader.Children.Add(_unityObjectPageLabel); objectHeader.Children.Add(_unityObjectsNext);
        _unityObjectsPrevious.Click += (_, _) => MoveUnityObjectPage(-1);
        _unityObjectsNext.Click += (_, _) => MoveUnityObjectPage(1);
        Grid.SetRow(objectHeader, 0); _unityInspector.Children.Add(objectHeader);

        var objectScroll = new ScrollViewer
        {
            Content = _unityObjects,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(objectScroll, 1); _unityInspector.Children.Add(objectScroll);

        Grid.SetRow(_unitySelectedObject, 2); _unityInspector.Children.Add(_unitySelectedObject);
        var dataLabel = new TextBlock { Text = "PARSED OBJECT DATA", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brush("#8491a5") };
        Grid.SetRow(dataLabel, 3); _unityInspector.Children.Add(dataLabel);
        var dataScroll = new ScrollViewer
        {
            Content = _unityObjectData,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        var dataBorder = new Border
        {
            Background = Brush("#0d1219"), BorderBrush = Brush("#263140"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(9), Child = dataScroll,
        };
        Grid.SetRow(dataBorder, 4); _unityInspector.Children.Add(dataBorder);
        _unityInspector.IsVisible = false;
        return _unityInspector;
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
        button.Padding = new Thickness(12, 8);
        button.CornerRadius = new CornerRadius(0);
        button.BorderThickness = new Thickness(0, 0, 0, 2);
        button.BorderBrush = Brushes.Transparent;
        button.Background = Brushes.Transparent;
        button.MinHeight = 38;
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
            var selected = key == page;
            button.Background = selected ? Brush("#171f2a") : Brushes.Transparent;
            button.BorderBrush = selected ? Brush("#a37bd1") : Brushes.Transparent;
            button.Foreground = selected ? Brush("#72dcd0") : Brush("#aab5c5");
        }
        _heading.Text = page switch
        {
            AssetPage.Assets => "Asset List",
            AssetPage.Hierarchy => "Scene Hierarchy · Unity file explorer",
            AssetPage.Classes => "Asset Classes · parsed Unity object types",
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
        object[] pageRows;
        int count;
        int index;
        if (page == AssetPage.Hierarchy)
        {
            count = CountVisibleHierarchyRows();
            var pageCount = Math.Max(1, (count + PageSize - 1) / PageSize);
            index = Math.Clamp(_pageNumbers.GetValueOrDefault(page), 0, pageCount - 1);
            pageRows = GetHierarchyPage(index).Cast<object>().ToArray();
        }
        else
        {
            IEnumerable<object> rows = page switch
            {
                AssetPage.Assets => FilteredAssets().Cast<object>(),
                AssetPage.Classes => _classRows.Cast<object>(),
                _ => (_selectedFolder is null ? Array.Empty<AssetChange>() : AssetWatchManager.SnapshotChanges(_selectedFolder)).Cast<object>(),
            };
            var snapshot = rows.ToArray();
            count = snapshot.Length;
            var pageCount = Math.Max(1, (count + PageSize - 1) / PageSize);
            index = Math.Clamp(_pageNumbers.GetValueOrDefault(page), 0, pageCount - 1);
            pageRows = snapshot.Skip(index * PageSize).Take(PageSize).ToArray();
        }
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
        if (pageRows.Length == 0)
            list.Children.Add(new TextBlock
            {
                Text = page == AssetPage.Changes ? "No recorded changes yet."
                    : page == AssetPage.Assets && _assetSearch.Length > 0 && _assetSearchResults is null ? "Searching…"
                    : page == AssetPage.Assets && _assetSearch.Length > 0 ? "No files or Unity objects match this search."
                    : "No files to show.",
                FontSize = 12, Foreground = Brush("#7f8da2"), Margin = new Thickness(12, 18),
            });
        else
            foreach (var item in pageRows) list.Children.Add(CreatePageRow(page, item));
        var start = count == 0 ? 0 : index * PageSize + 1;
        var end = Math.Min(count, (index + 1) * PageSize);
        _pageLabels[page].Text = count == 0 ? "No items" : $"{start:N0}–{end:N0} of {count:N0}";
        _previousButtons[page].IsEnabled = index > 0;
        _nextButtons[page].IsEnabled = (index + 1) * PageSize < count;
    }

    Control CreatePageRow(AssetPage page, object item) => (page, item) switch
    {
        (AssetPage.Assets, InventoryRow row) => CreateAssetRow(row),
        (AssetPage.Hierarchy, HierarchyRow row) => CreateHierarchyRow(row),
        (AssetPage.Classes, ClassRow row) => CreateClassRow(row),
        (AssetPage.Changes, AssetChange change) => CreateHistoryRow(change),
        _ => new Border(),
    };

    void StartAssetSearch(string query)
    {
        _assetSearch = query.Trim();
        var request = Interlocked.Increment(ref _assetSearchRequest);
        _assetSearchCancellation?.Cancel();
        if (_assetSearch.Length == 0)
        {
            _assetSearchResults = null;
            _pageNumbers[AssetPage.Assets] = 0;
            RefreshPage(AssetPage.Assets);
            return;
        }

        var cancellation = new CancellationTokenSource();
        _assetSearchCancellation = cancellation;
        _assetSearchResults = null;
        _pageNumbers[AssetPage.Assets] = 0;
        RefreshPage(AssetPage.Assets);
        var inventory = _inventory.ToArray();
        var catalogs = new Dictionary<string, UnityAssetPreviewSnapshot>(_unityCatalogByFile, StringComparer.OrdinalIgnoreCase);
        var folder = _selectedFolder;
        var search = _assetSearch;
        _ = Task.Run(() =>
        {
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in inventory)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var found = row.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase);
                if (!found && folder is not null
                    && catalogs.TryGetValue(FullAssetPath(folder, row.RelativePath), out var snapshot))
                {
                    found = snapshot.Objects.Any(item =>
                        item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || item.ClassName.Contains(search, StringComparison.OrdinalIgnoreCase));
                }
                if (found) matches.Add(row.RelativePath);
            }
            return matches;
        }, cancellation.Token).ContinueWith(task => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_disposed || request != Volatile.Read(ref _assetSearchRequest) || !ReferenceEquals(_assetSearchCancellation, cancellation)) return;
                if (task.Status == TaskStatus.RanToCompletion)
                {
                    _assetSearchResults = task.Result;
                    RefreshPage(AssetPage.Assets);
                }
                else if (task.IsFaulted)
                {
                    _assetSearchResults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    RefreshPage(AssetPage.Assets);
                }
            }
            finally
            {
                if (ReferenceEquals(_assetSearchCancellation, cancellation)) _assetSearchCancellation = null;
                cancellation.Dispose();
            }
        }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    IEnumerable<InventoryRow> FilteredAssets()
    {
        IEnumerable<InventoryRow> rows = _inventory;
        if (_assetSearch.Length > 0)
        {
            if (_assetSearchResults is null) return Array.Empty<InventoryRow>();
            rows = rows.Where(row => _assetSearchResults.Contains(row.RelativePath));
        }
        if (!string.IsNullOrEmpty(_folderFilter))
            rows = rows.Where(f => f.RelativePath.StartsWith(_folderFilter, StringComparison.OrdinalIgnoreCase));
        if (_classFilter is not null)
            rows = rows.Where(f => _unityCatalogByFile.TryGetValue(FullAssetPath(_selectedFolder!, f.RelativePath), out var snapshot)
                && snapshot.Objects.Any(item => string.Equals(item.ClassName, _classFilter, StringComparison.OrdinalIgnoreCase)));
        if (_exactAssetPath is not null)
            rows = rows.Where(f => string.Equals(f.RelativePath, _exactAssetPath, StringComparison.OrdinalIgnoreCase));
        return rows;
    }

    Control CreateAssetRow(InventoryRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*,Auto"), ColumnSpacing = 9 };
        var icon = new TextBlock { Text = "▤", FontSize = 15, Foreground = Brush("#8291a7"), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);
        var stack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = row.RelativePath, FontSize = 13, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock { Text = row.ExtensionLabel, FontSize = 10, Foreground = Brush("#95a3b7"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(stack, 1); grid.Children.Add(stack);
        var size = new TextBlock { Text = FormatSize(row.Size), FontSize = 11, Foreground = Brush("#aab5c5"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 2); grid.Children.Add(size);
        var button = RowButton(grid, ReferenceEquals(_selectedAsset, row));
        button.MinHeight = 52;
        button.Padding = new Thickness(9, 7);
        _assetButtons[row.RelativePath] = button;
        button.Click += async (_, _) =>
        {
            _selectedAsset = row;
            foreach (var (path, assetButton) in _assetButtons)
            {
                var selected = string.Equals(path, row.RelativePath, StringComparison.OrdinalIgnoreCase);
                assetButton.Background = Brush(selected ? "#1c2b38" : "Transparent");
                assetButton.BorderBrush = Brush("#263140");
            }
            await ShowPreviewAsync(row);
        };
        return button;
    }

    Control CreateHierarchyRow(HierarchyRow row)
    {
        var outer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 4, Margin = new Thickness(row.Depth * 12, 0, 0, 0) };
        var expander = new Button { Content = row.HasChildren ? (_expandedHierarchyNodes.Contains(row.NodeId) ? "▾" : "▸") : "", Width = 22, Height = 29 };
        expander.Padding = new Thickness(0);
        expander.Background = Brushes.Transparent;
        expander.BorderThickness = new Thickness(0);
        expander.CornerRadius = new CornerRadius(0);
        expander.Foreground = Brush(row.IsFolder ? "#72dcd0" : "#8a98ab");
        expander.IsEnabled = row.HasChildren;
        expander.Click += (_, _) => ToggleHierarchyNode(row);
        outer.Children.Add(expander);

        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        var icon = new TextBlock
        {
            Text = row.IsFolder ? "▰" : row.UnityKey is not null ? "◦" : "▧",
            FontSize = 12,
            Foreground = Brush(row.IsFolder ? "#72dcd0" : row.IsRemoved ? "#f08e97" : "#7e8da3"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(icon);
        var name = new TextBlock
        {
            Text = row.Name,
            FontSize = 12,
            FontWeight = row.IsFolder || row.UnityKey is null ? FontWeight.SemiBold : FontWeight.Medium,
            Foreground = Brush(row.IsRemoved ? "#f08e97" : "#e8edf5"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        content.Children.Add(name);
        var summary = new TextBlock
        {
            Text = row.Summary ?? (row.IsFolder ? $"{row.FileCount:N0} files" : ""),
            FontSize = 9,
            Foreground = Brush("#8491a5"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(summary, 2);
        content.Children.Add(summary);
        if (!string.IsNullOrWhiteSpace(row.ChangeSummary))
        {
            var statusBrush = row.ChangeSummary.ToLowerInvariant() switch
            {
                "removed" => ("#3a1e1e", "#ffb0b0"),
                "added" => ("#1e3a2a", "#8fe0a0"),
                "modified" => ("#3a2f1e", "#ffe0a0"),
                _ => ("#1d2531", "#93a1b5"),
            };
            var badge = new Border
            {
                Background = Brush(statusBrush.Item1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = row.ChangeSummary, FontSize = 9, FontWeight = FontWeight.SemiBold, Foreground = Brush(statusBrush.Item2) },
            };
            Grid.SetColumn(badge, 3);
            content.Children.Add(badge);
        }
        var selected = row.UnityKey is { } selectedKey
            ? _selectedUnityObject?.Key == selectedKey
            : row.SourceRelativePath is { } sourcePath
                && string.Equals(_selectedAsset?.RelativePath, sourcePath, StringComparison.OrdinalIgnoreCase);
        var button = RowButton(content, selected);
        button.MinHeight = 38;
        button.Padding = new Thickness(8, 5);
        button.Click += async (_, _) =>
        {
            if (row.UnityKey is not null) await SelectUnityHierarchyRow(row);
            else if (row.IsRemoved) ShowRemovedFile(row);
            else await SelectHierarchyRow(row);
        };
        Grid.SetColumn(button, 1);
        outer.Children.Add(button);
        return outer;
    }

    void ShowRemovedFile(HierarchyRow row)
    {
        ShowPage(AssetPage.Assets);
        _detailImage.IsVisible = false;
        _unityInspector.IsVisible = false;
        _detailTextScroll.IsVisible = true;
        _detailTitle.Text = $"{row.Name} · Removed";
        _detailMeta.Text = "Unity file no longer exists in the monitored folder.";
        _detailHint.Text = row.ChangeDetail ?? row.ChangeSummary ?? "Objects from the last indexed version are shown as removed in the hierarchy.";
        _detailText.Text = "The source file has been removed. The tree retains its last indexed object names and change status.";
    }

    void ToggleHierarchyNode(HierarchyRow row)
    {
        var expanded = _expandedHierarchyNodes.Add(row.NodeId);
        if (!expanded)
        {
            _expandedHierarchyNodes.Remove(row.NodeId);
            if (!row.IsFolder && row.SourceRelativePath is not null)
            {
            var descendants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Collect(string parentId)
            {
                if (!_hierarchyChildrenByParent.TryGetValue(parentId, out var children)) return;
                foreach (var child in children)
                {
                    if (!descendants.Add(child.NodeId)) continue;
                    Collect(child.NodeId);
                }
            }
            Collect(row.NodeId);
            _hierarchyRows.RemoveAll(item => descendants.Contains(item.NodeId));
            SetHierarchyRows(_hierarchyRows);
            }
        }
        else if (!row.IsFolder && row.SourceRelativePath is not null
            && !_hierarchyChildrenByParent.ContainsKey(row.NodeId))
        {
            _hierarchyRows.AddRange(BuildUnityFileChildren(row));
            SetHierarchyRows(_hierarchyRows);
        }
        _hierarchyVisibleCount = -1;
        RefreshPage(AssetPage.Hierarchy);
    }

    async Task SelectUnityHierarchyRow(HierarchyRow row)
    {
        if (row.UnityKey is not { } key || row.SourceRelativePath is null) return;
        if (_selectedFolder is null) return;
        var file = _inventory.FirstOrDefault(item => string.Equals(item.RelativePath, row.SourceRelativePath, StringComparison.OrdinalIgnoreCase));
        if (file is null)
        {
            ShowPage(AssetPage.Assets);
            _detailImage.IsVisible = false;
            _unityInspector.IsVisible = false;
            _detailTextScroll.IsVisible = true;
            _detailTitle.Text = $"{row.Name} · Removed";
            _detailMeta.Text = $"{row.UnityClassName} · Path ID {key.PathId}";
            _detailHint.Text = row.ChangeDetail ?? "This object was present in the previous indexed file version.";
            _detailText.Text = "The source file has been removed, so its previous object payload is no longer available.";
            return;
        }

        _assetSearchBox.Text = "";
        _folderFilter = null; _classFilter = null; _exactAssetPath = file.RelativePath;
        _pageNumbers[AssetPage.Assets] = 0;
        _selectedAsset = file;
        ShowPage(AssetPage.Assets);
        await ShowPreviewAsync(file);
        if (row.IsRemoved)
        {
            _detailHint.Text = row.ChangeDetail ?? "Object removed from this file.";
            _detailTextScroll.IsVisible = true;
            _unityInspector.IsVisible = false;
            _detailText.Text = "This object was present in the previous indexed file version and is no longer in the current file.";
            return;
        }
        if (!string.IsNullOrWhiteSpace(row.ChangeSummary)) _detailHint.Text = $"{row.ChangeSummary}: {row.ChangeDetail}";
        var objectRow = _unitySnapshot?.Objects.FirstOrDefault(item => item.Key == key);
        if (objectRow is not null)
        {
            _unityObjectPage = _unitySnapshot!.Objects.ToList().FindIndex(item => item.Key == key) / PageSize;
            RefreshUnityObjectRows();
            await ShowUnityObjectAsync(objectRow);
        }
    }

    Control CreateClassRow(ClassRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 14 };
        grid.Children.Add(new TextBlock { Text = row.ClassName, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { Text = $"{row.Count:N0} objects", FontSize = 11, Foreground = Brush("#a3b0c2"), VerticalAlignment = VerticalAlignment.Center };
        var size = new TextBlock { Text = FormatSize(row.TotalSize), FontSize = 11, Foreground = Brush("#72dcd0"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 1); Grid.SetColumn(size, 2); grid.Children.Add(count); grid.Children.Add(size);
        var button = RowButton(grid);
        button.Click += (_, _) =>
        {
            _folderFilter = null; _exactAssetPath = null; _classFilter = row.ClassName; _selectedAsset = null;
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
            Background = Brushes.Transparent, BorderBrush = Brush("#263140"), BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 9), MinHeight = 52, Child = grid,
        };
    }

    static Button RowButton(Control content, bool selected = false) => new()
    {
        Content = content,
        Classes = { "assetRow" },
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(9, 7),
        MinHeight = 48,
        Background = Brush(selected ? "#1c2b38" : "Transparent"),
        BorderBrush = Brush("#263140"),
        BorderThickness = new Thickness(0, 0, 0, 1),
        CornerRadius = new CornerRadius(0),
    };

    async Task SelectHierarchyRow(HierarchyRow row)
    {
        _assetSearchBox.Text = "";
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
                button.Background = Brush("#1c2b38");
                button.BorderBrush = Brush("#263140");
            }
            await ShowPreviewAsync(selected);
            if (!string.IsNullOrWhiteSpace(row.ChangeSummary)) _detailHint.Text = $"{row.ChangeSummary}: {row.ChangeDetail}";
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
        _unityIndexCancellation?.Cancel();
        _selectedFolder = folder;
        _progress.IsVisible = false;
        _progressText.Text = "";
        _folderFilter = null; _classFilter = null; _exactAssetPath = null;
        _selectedAsset = null;
        _assetSearch = "";
        _assetSearchResults = null;
        _assetSearchBox.Text = "";
        _unityCatalogByFile.Clear();
        _expandedHierarchyNodes.Clear();
        _unityObjectChangesByFile.Clear();
        _unityObjectChangeNotes.Clear();
        _inventory.Clear(); _classRows.Clear();
        SetHierarchyRows(new List<HierarchyRow>());
        ClearPreview();
        _ = RefreshInventoryAsync(folder);
        _pageNumbers.Clear();
        foreach (var page in _pages.Keys) RefreshPage(page);
    }

    async Task RefreshInventoryAsync(AssetFolderWatch? folder)
    {
        var request = Interlocked.Increment(ref _inventoryRequest);
        var cancellation = new CancellationTokenSource();
        var previousCancellation = _unityIndexCancellation;
        _unityIndexCancellation = cancellation;
        previousCancellation?.Cancel();
        _summary.Text = folder is null ? "Choose a folder to establish a baseline." : "Refreshing file inventory…";
        try
        {
            var result = await Task.Run(() =>
            {
                var source = folder is null ? null : AssetWatchManager.SnapshotFiles(folder);
                var inventory = source is null
                    ? new List<InventoryRow>()
                    : source.Select(pair => new InventoryRow(pair.Key, pair.Value)).OrderBy(row => row.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
                return inventory;
            });
            if (_disposed || request != Volatile.Read(ref _inventoryRequest) || !ReferenceEquals(_selectedFolder, folder)) return;
            var previousSelection = _selectedAsset;
            var previousHash = previousSelection?.Sha256;
            var previousFiles = _inventory.ToDictionary(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);
            var currentFiles = result.ToDictionary(row => row.RelativePath, StringComparer.OrdinalIgnoreCase);
            var changedFiles = result.Where(row => !previousFiles.TryGetValue(row.RelativePath, out var prior)
                    || prior.Size != row.Size || !string.Equals(prior.Sha256, row.Sha256, StringComparison.Ordinal))
                .ToArray();
            var removedFiles = previousFiles.Keys.Where(path => !currentFiles.ContainsKey(path)).ToArray();
            var priorUnitySnapshots = new Dictionary<string, UnityAssetPreviewSnapshot?>(StringComparer.OrdinalIgnoreCase);
            if (folder is not null)
            {
                foreach (var path in removedFiles)
                {
                    var fullPath = FullAssetPath(folder, path);
                    _unityCatalogByFile.TryGetValue(fullPath, out var priorSnapshot);
                    priorUnitySnapshots[fullPath] = priorSnapshot;
                    _unityCatalogByFile.Remove(fullPath);
                    _unityObjectChangesByFile.Remove(fullPath);
                    _unityObjectChangeNotes.Remove(fullPath);
                    if (priorSnapshot is not null)
                        _unityObjectChangesByFile[fullPath] = CompareUnityObjects(priorSnapshot, null);
                }
                foreach (var row in changedFiles)
                {
                    var fullPath = FullAssetPath(folder, row.RelativePath);
                    _unityCatalogByFile.TryGetValue(fullPath, out var priorSnapshot);
                    priorUnitySnapshots[fullPath] = priorSnapshot;
                    _unityCatalogByFile.Remove(fullPath);
                    _unityObjectChangesByFile.Remove(fullPath);
                    _unityObjectChangeNotes.Remove(fullPath);
                }
            }

            _inventory = result;
            _hierarchyRows = BuildAssetHierarchy(_inventory);
            _classRows = BuildClassRows();
            _selectedAsset = previousSelection is null
                ? null
                : _inventory.FirstOrDefault(row => string.Equals(row.RelativePath, previousSelection.RelativePath, StringComparison.OrdinalIgnoreCase));
            foreach (var page in _pages.Keys) RefreshPage(page);
            RefreshSummary();

            if (folder is not null && changedFiles.Length > 0)
            {
                _progress.IsVisible = true;
                _progress.IsIndeterminate = true;
                _progressText.Text = $"Indexing Unity files · {changedFiles.Length:N0} changed files queued";
                var indexProgress = new Progress<UnityAssetIndexProgress>(state =>
                {
                    if (_disposed || request != Volatile.Read(ref _inventoryRequest) || !ReferenceEquals(_selectedFolder, folder)) return;
                    _progress.Maximum = Math.Max(1, state.Total);
                    _progress.Value = Math.Min(state.Completed, _progress.Maximum);
                    _progress.IsIndeterminate = false;
                    var percent = (int)Math.Clamp(state.Completed * 100.0 / _progress.Maximum, 0, 100);
                    _progressText.Text = $"Indexing Unity files · {percent}% · {state.Completed:N0} of {state.Total:N0} · {state.CandidateFiles:N0} candidates · {state.IndexedObjects:N0} objects · {state.CurrentFile}";
                });
                var paths = changedFiles.Select(row => FullAssetPath(folder, row.RelativePath)).ToArray();
                var scan = await _unityPreview.IndexFilesAsync(paths, indexProgress, cancellation.Token);
                if (_disposed || request != Volatile.Read(ref _inventoryRequest) || !ReferenceEquals(_selectedFolder, folder)) return;
                var fileChanges = AssetWatchManager.SnapshotChanges(folder)
                    .GroupBy(change => change.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.OrderByDescending(change => change.When).First(), StringComparer.OrdinalIgnoreCase);
                foreach (var (path, snapshot) in scan.Files)
                {
                    _unityCatalogByFile[path] = snapshot;
                    priorUnitySnapshots.TryGetValue(path, out var priorSnapshot);
                    var relativePath = System.IO.Path.GetRelativePath(folder.Path, path).Replace('\\', '/');
                    fileChanges.TryGetValue(relativePath, out var latestFileChange);
                    if (priorSnapshot is not null)
                        _unityObjectChangesByFile[path] = CompareUnityObjects(priorSnapshot, snapshot);
                    else if (latestFileChange?.Kind == "Added")
                        _unityObjectChangesByFile[path] = CompareUnityObjects(null, snapshot);
                    else if (latestFileChange?.Kind == "Modified")
                    {
                        var earlier = await ReadPreviousCapturedUnitySnapshotAsync(folder, relativePath, cancellation.Token);
                        if (earlier is not null)
                            _unityObjectChangesByFile[path] = CompareUnityObjects(earlier, snapshot);
                        else
                            _unityObjectChangeNotes[path] = "This file changed before PatchDiff had an object baseline. Its current contents are indexed; later edits will show object-level differences.";
                    }
                }
                _hierarchyRows = BuildAssetHierarchy(_inventory);
                _classRows = BuildClassRows();
                if (_assetSearch.Length > 0) StartAssetSearch(_assetSearch);
                foreach (var page in _pages.Keys) RefreshPage(page);
                RefreshSummary();
                _progress.IsIndeterminate = false;
                _progress.Maximum = Math.Max(1, changedFiles.Length);
                _progress.Value = _progress.Maximum;
                _progressText.Text = $"Unity indexing complete · {scan.Files.Count:N0} files parsed · {scan.IndexedObjects:N0} objects · {scan.FailedFiles:N0} parse failures";
            }
            else if (folder is not null && removedFiles.Length > 0)
            {
                _hierarchyRows = BuildAssetHierarchy(_inventory);
                _classRows = BuildClassRows();
                RefreshPage(AssetPage.Hierarchy);
                RefreshPage(AssetPage.Classes);
                RefreshSummary();
            }

            if (folder is not null)
            {
                await RestoreDeletedAssetObjectChangesAsync(folder, currentFiles.Keys, cancellation.Token);
                _hierarchyRows = BuildAssetHierarchy(_inventory);
                RefreshPage(AssetPage.Hierarchy);
            }

            if (_selectedAsset is null) ClearPreview();
            else if (!string.Equals(previousHash, _selectedAsset.Sha256, StringComparison.Ordinal))
            {
                if (_assetButtons.TryGetValue(_selectedAsset.RelativePath, out var button))
                {
                    button.Background = Brush("#1c2b38");
                    button.BorderBrush = Brush("#263140");
                }
                _ = ShowPreviewAsync(_selectedAsset);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed && request == Volatile.Read(ref _inventoryRequest))
                _summary.Text = $"Could not refresh file inventory: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_unityIndexCancellation, cancellation)) _unityIndexCancellation = null;
            cancellation.Dispose();
        }
    }

    static string FullAssetPath(AssetFolderWatch folder, string relativePath) => System.IO.Path.GetFullPath(System.IO.Path.Combine(folder.Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar)));

    async Task RestoreDeletedAssetObjectChangesAsync(AssetFolderWatch folder, IEnumerable<string> currentPaths, CancellationToken cancellationToken)
    {
        var present = currentPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var latestDeletions = AssetWatchManager.SnapshotChanges(folder)
            .Where(change => change.Kind == "Deleted" && !present.Contains(change.RelativePath) && IsTrackedUnityTreeFile(change.RelativePath))
            .GroupBy(change => change.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(change => change.When).First())
            .Where(change => !_unityObjectChangesByFile.ContainsKey(FullAssetPath(folder, change.RelativePath)))
            .ToArray();
        if (latestDeletions.Length == 0) return;

        var history = AssetWatchManager.SnapshotChanges(folder);
        foreach (var deletion in latestDeletions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = FullAssetPath(folder, deletion.RelativePath);
            var capture = history.Where(change => string.Equals(change.RelativePath, deletion.RelativePath, StringComparison.OrdinalIgnoreCase)
                    && change.CapturedPath.Length > 0 && File.Exists(change.CapturedPath))
                .OrderByDescending(change => change.When)
                .FirstOrDefault();
            if (capture is null) continue;
            try
            {
                var previous = await _unityPreview.IndexFileAsync(capture.CapturedPath, cancellationToken);
                if (previous is not null) _unityObjectChangesByFile[fullPath] = CompareUnityObjects(previous, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { /* a missing or unsupported capture cannot provide an object-level deletion list */ }
        }
    }

    static bool IsTrackedUnityTreeFile(string relativePath)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(relativePath);
        if (name.StartsWith("level", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = name[5..];
            if (suffix.Length > 0 && suffix.All(char.IsDigit)) return true;
        }
        if (name.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = name[12..];
            if (suffix.Length > 0 && suffix.All(char.IsDigit)) return true;
        }
        return false;
    }

    async Task<UnityAssetPreviewSnapshot?> ReadPreviousCapturedUnitySnapshotAsync(AssetFolderWatch folder, string relativePath, CancellationToken cancellationToken)
    {
        var captures = AssetWatchManager.SnapshotChanges(folder)
            .Where(change => string.Equals(change.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)
                && change.CapturedPath.Length > 0 && File.Exists(change.CapturedPath))
            .OrderByDescending(change => change.When)
            .Skip(1)
            .ToArray();
        if (captures.Length == 0) return null;
        try { return await _unityPreview.IndexFileAsync(captures[0].CapturedPath, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    static Dictionary<string, UnityObjectChange> CompareUnityObjects(UnityAssetPreviewSnapshot? previous, UnityAssetPreviewSnapshot? current)
    {
        var oldObjects = previous?.Objects.ToDictionary(item => ObjectChangeKey(item.Key))
            ?? new Dictionary<string, UnityAssetObjectSummary>(StringComparer.Ordinal);
        var newObjects = current?.Objects.ToDictionary(item => ObjectChangeKey(item.Key))
            ?? new Dictionary<string, UnityAssetObjectSummary>(StringComparer.Ordinal);
        var changes = new Dictionary<string, UnityObjectChange>(StringComparer.Ordinal);
        foreach (var item in newObjects.Values)
        {
            var id = ObjectChangeKey(item.Key);
            if (!oldObjects.TryGetValue(id, out var oldItem))
            {
                changes[id] = new UnityObjectChange("Added", null, item, "Object added.");
                continue;
            }

            var dataChanged = !string.Equals(oldItem.ContentHash, item.ContentHash, StringComparison.Ordinal);
            var nameChanged = !string.Equals(oldItem.Name, item.Name, StringComparison.Ordinal);
            var classChanged = !string.Equals(oldItem.ClassName, item.ClassName, StringComparison.Ordinal);
            var sizeChanged = oldItem.Size != item.Size;
            if (!dataChanged && !nameChanged && !classChanged && !sizeChanged) continue;

            var details = new List<string>();
            if (nameChanged) details.Add($"Name: {oldItem.Name} → {item.Name}");
            if (classChanged) details.Add($"Class: {oldItem.ClassName} → {item.ClassName}");
            if (sizeChanged) details.Add($"Size: {FormatSize(oldItem.Size)} → {FormatSize(item.Size)}");
            if (dataChanged) details.Add("Serialized data changed");
            changes[id] = new UnityObjectChange("Modified", oldItem, item, string.Join(" · ", details));
        }

        foreach (var item in oldObjects.Values)
        {
            var id = ObjectChangeKey(item.Key);
            if (!newObjects.ContainsKey(id))
                changes[id] = new UnityObjectChange("Removed", item, null, "Object removed.");
        }
        return changes;
    }

    static string ObjectChangeKey(UnityObjectKey key) => $"{key.FileIndex}:{key.PathId}";

    List<ClassRow> BuildClassRows() => _unityCatalogByFile.Values
        .SelectMany(file => file.Objects)
        .GroupBy(item => item.ClassName, StringComparer.OrdinalIgnoreCase)
        .Select(group => new ClassRow(group.Key, group.Count(), group.Sum(item => (long)item.Size)))
        .OrderByDescending(row => row.Count)
        .ThenBy(row => row.ClassName, StringComparer.OrdinalIgnoreCase)
        .ToList();

    void RefreshSummary()
    {
        var visibleCount = _selectedFolder is null ? 0 : FilteredAssets().Count();
        var unityObjectCount = _unityCatalogByFile.Values.Sum(file => file.Objects.Count);
        _summary.Text = _selectedFolder is null
            ? "Choose a folder to establish a baseline."
            : $"{visibleCount:N0} files in inventory · {unityObjectCount:N0} Unity objects indexed · {AssetWatchManager.ChangeCount(_selectedFolder):N0} recent changes · {_selectedFolder.Path}";
    }

    List<HierarchyRow> BuildAssetHierarchy(IReadOnlyList<InventoryRow> inventory)
    {
        if (_selectedFolder is null) return new List<HierarchyRow>();
        var currentPaths = inventory.Select(item => item.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allPaths = currentPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, changes) in _unityObjectChangesByFile)
        {
            if (!changes.Values.Any(change => change.Kind == "Removed")) continue;
            var relative = System.IO.Path.GetRelativePath(_selectedFolder.Path, fullPath).Replace('\\', '/');
            if (!relative.StartsWith("..", StringComparison.Ordinal)) allPaths.Add(relative);
        }

        var folderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in allPaths)
        {
            var parts = path.Split('/');
            var current = "";
            for (var i = 0; i < parts.Length - 1; i++)
            {
                current = i == 0 ? parts[i] : $"{current}/{parts[i]}";
                folderCounts[current] = folderCounts.GetValueOrDefault(current) + 1;
            }
        }

        var rows = new List<HierarchyRow>();
        var rowIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddRow(HierarchyRow row)
        {
            if (row.ParentId is not null && rowIndexes.TryGetValue(row.ParentId, out var parentIndex))
                rows[parentIndex] = rows[parentIndex] with { HasChildren = true };
            rowIndexes[row.NodeId] = rows.Count;
            rows.Add(row);
        }

        foreach (var (path, count) in folderCounts.OrderBy(pair => pair.Key.Count(ch => ch == '/')).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var parent = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
            AddRow(new HierarchyRow(
                FolderNodeId(path), parent.Length == 0 ? null : FolderNodeId(parent), path,
                System.IO.Path.GetFileName(path), 0, true, count));
        }

        foreach (var relativePath in allPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var parent = System.IO.Path.GetDirectoryName(relativePath)?.Replace('\\', '/') ?? "";
            var fullPath = FullAssetPath(_selectedFolder, relativePath);
            _unityCatalogByFile.TryGetValue(fullPath, out var snapshot);
            _unityObjectChangesByFile.TryGetValue(fullPath, out var changes);
            var isDeleted = !currentPaths.Contains(relativePath);
            var summary = snapshot is not null ? $"{snapshot.Objects.Count:N0} Unity objects" : isDeleted ? "Removed file" : "";
            var changeSummary = changes is null ? "" : SummarizeUnityChanges(changes.Values);
            if (changeSummary.Length == 0 && _unityObjectChangeNotes.TryGetValue(fullPath, out var note)) changeSummary = "Baseline unavailable";
            AddRow(new HierarchyRow(
                FileNodeId(relativePath), parent.Length == 0 ? null : FolderNodeId(parent), relativePath,
                System.IO.Path.GetFileName(relativePath), 0, false, 0,
                SourceRelativePath: relativePath,
                HasChildren: snapshot is not null && snapshot.Objects.Count > 0 || changes is not null && changes.Count > 0,
                Summary: summary,
                ChangeSummary: changeSummary,
                ChangeDetail: _unityObjectChangeNotes.GetValueOrDefault(fullPath),
                IsRemoved: isDeleted));
        }

        foreach (var fileRow in rows.Where(row => !row.IsFolder && row.HasChildren && _expandedHierarchyNodes.Contains(row.NodeId)).ToArray())
            rows.AddRange(BuildUnityFileChildren(fileRow));

        SetHierarchyRows(rows);
        return rows;
    }

    List<HierarchyRow> BuildUnityFileChildren(HierarchyRow fileRow)
    {
        if (_selectedFolder is null || fileRow.SourceRelativePath is null) return new List<HierarchyRow>();
        var fullPath = FullAssetPath(_selectedFolder, fileRow.SourceRelativePath);
        _unityCatalogByFile.TryGetValue(fullPath, out var snapshot);
        _unityObjectChangesByFile.TryGetValue(fullPath, out var changes);
        var fileNodeId = FileNodeId(fileRow.SourceRelativePath);
        var rows = new List<HierarchyRow> { fileRow };
        var rowIndexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [fileNodeId] = 0 };
        void AddRow(HierarchyRow row)
        {
            if (row.ParentId is not null && rowIndexes.TryGetValue(row.ParentId, out var parentIndex))
                rows[parentIndex] = rows[parentIndex] with { HasChildren = true };
            rowIndexes[row.NodeId] = rows.Count;
            rows.Add(row);
        }

        var visibleObjectKeys = new HashSet<UnityObjectKey>();
        void AddObject(UnityAssetObjectSummary item, string parentId)
        {
            visibleObjectKeys.Add(item.Key);
            UnityObjectChange? change = null;
            if (changes is not null) changes.TryGetValue(ObjectChangeKey(item.Key), out change);
            AddRow(new HierarchyRow(
                ObjectNodeId(fileRow.SourceRelativePath, item.Key), parentId,
                $"{fileRow.SourceRelativePath}::{item.Key.FileIndex}:{item.Key.PathId}", item.Name, 0, false, 0,
                item.Key, fileRow.SourceRelativePath, item.ClassName,
                Summary: $"{item.ClassName} · Path ID {item.PathId} · {FormatSize(item.Size)}",
                ChangeSummary: change?.Kind,
                ChangeDetail: change?.Details));
        }

        if (snapshot is not null)
        {
            var objectsByKey = snapshot.Objects.ToDictionary(item => item.Key);
            var sceneKeys = snapshot.SceneObjects.Select(item => item.Key).ToHashSet();
            foreach (var sceneFile in snapshot.SceneObjects.GroupBy(item => item.FileName, StringComparer.OrdinalIgnoreCase))
            {
                var sceneObjects = sceneFile.ToArray();
                var byTransform = sceneObjects.Where(item => item.TransformPathId != 0)
                    .GroupBy(item => item.TransformPathId)
                    .ToDictionary(group => group.Key, group => group.First());
                var children = sceneObjects
                    .Where(item => item.ParentTransformPathId != 0 && byTransform.ContainsKey(item.ParentTransformPathId))
                    .GroupBy(item => item.ParentTransformPathId)
                    .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray());
                var visited = new HashSet<UnityObjectKey>();
                void AddSceneTree(UnitySceneObjectSummary sceneObject, string parentId)
                {
                    if (!visited.Add(sceneObject.Key) || !objectsByKey.TryGetValue(sceneObject.Key, out var item)) return;
                    AddObject(item, parentId);
                    if (sceneObject.TransformPathId == 0 || !children.TryGetValue(sceneObject.TransformPathId, out var descendants)) return;
                    foreach (var child in descendants) AddSceneTree(child, ObjectNodeId(fileRow.SourceRelativePath, sceneObject.Key));
                }

                var roots = sceneObjects
                    .Where(item => item.ParentTransformPathId == 0 || !byTransform.ContainsKey(item.ParentTransformPathId))
                    .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (var item in roots) AddSceneTree(item, fileNodeId);
                foreach (var item in sceneObjects.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                    AddSceneTree(item, fileNodeId);
            }

            foreach (var item in snapshot.Objects.Where(item => !sceneKeys.Contains(item.Key)).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                AddObject(item, fileNodeId);
        }

        if (changes is not null)
        {
            foreach (var change in changes.Values.Where(change => change.Kind == "Removed" && change.Previous is not null))
            {
                var item = change.Previous!;
                if (!visibleObjectKeys.Add(item.Key)) continue;
                AddRow(new HierarchyRow(
                    ObjectNodeId(fileRow.SourceRelativePath, item.Key), fileNodeId,
                    $"{fileRow.SourceRelativePath}::{item.Key.FileIndex}:{item.Key.PathId}", item.Name, 0, false, 0,
                    item.Key, fileRow.SourceRelativePath, item.ClassName,
                    Summary: $"{item.ClassName} · Path ID {item.PathId} · {FormatSize(item.Size)}",
                    ChangeSummary: change.Kind,
                    ChangeDetail: change.Details,
                    IsRemoved: true));
            }
        }
        return rows.Skip(1).ToList();
    }

    void SetHierarchyRows(List<HierarchyRow> rows)
    {
        _hierarchyRows = rows;
        _hierarchyRoots = rows.Where(row => row.ParentId is null)
            .OrderBy(row => row.IsFolder ? 0 : 1).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        _hierarchyChildrenByParent = rows.Where(row => row.ParentId is not null)
            .GroupBy(row => row.ParentId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(row => row.IsFolder ? 0 : 1)
                .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        _hierarchyVisibleCount = -1;
    }

    int CountVisibleHierarchyRows()
    {
        if (_hierarchyVisibleCount >= 0) return _hierarchyVisibleCount;
        var count = 0;
        void Count(HierarchyRow row)
        {
            count++;
            if (!_expandedHierarchyNodes.Contains(row.NodeId) || !_hierarchyChildrenByParent.TryGetValue(row.NodeId, out var children)) return;
            foreach (var child in children) Count(child);
        }
        foreach (var root in _hierarchyRoots) Count(root);
        _hierarchyVisibleCount = count;
        return count;
    }

    IReadOnlyList<HierarchyRow> GetHierarchyPage(int pageIndex)
    {
        var start = pageIndex * PageSize;
        var end = start + PageSize;
        var cursor = 0;
        var page = new List<HierarchyRow>(PageSize);
        void AddVisible(HierarchyRow row, int depth)
        {
            if (cursor >= end) return;
            if (cursor >= start) page.Add(row with { Depth = depth });
            cursor++;
            if (!_expandedHierarchyNodes.Contains(row.NodeId) || !_hierarchyChildrenByParent.TryGetValue(row.NodeId, out var children)) return;
            foreach (var child in children)
            {
                AddVisible(child, depth + 1);
                if (cursor >= end) break;
            }
        }
        foreach (var root in _hierarchyRoots)
        {
            AddVisible(root, 0);
            if (cursor >= end) break;
        }
        return page;
    }

    static string FolderNodeId(string path) => $"folder:{path}";
    static string FileNodeId(string path) => $"file:{path}";
    static string ObjectNodeId(string path, UnityObjectKey key) => $"object:{path}:{ObjectChangeKey(key)}";

    static string SummarizeUnityChanges(IEnumerable<UnityObjectChange> source)
    {
        var counts = source.GroupBy(change => change.Kind, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        if (counts.TryGetValue("Added", out var added)) parts.Add($"{added:N0} added");
        if (counts.TryGetValue("Modified", out var modified)) parts.Add($"{modified:N0} modified");
        if (counts.TryGetValue("Removed", out var removed)) parts.Add($"{removed:N0} removed");
        return string.Join(" · ", parts);
    }

    async Task ShowPreviewAsync(InventoryRow? row)
    {
        if (row is null || _selectedFolder is null) { if (row is null) ClearPreview(); return; }
        var folder = _selectedFolder;
        var request = Interlocked.Increment(ref _previewRequest);
        Interlocked.Increment(ref _unityDataRequest);
        var path = System.IO.Path.Combine(folder.Path, row.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        _detailImage.Source = null;
        _previewBitmap?.Dispose(); _previewBitmap = null;
        _detailTitle.Text = row.RelativePath;
        _detailMeta.Text = $"{row.ExtensionLabel} · {row.Size:N0} bytes · SHA-256 {row.Sha256}";
        _detailHint.Text = "Loading preview…"; _detailText.Text = ""; _detailImage.IsVisible = false;
        _unityInspector.IsVisible = false;
        _detailTextScroll.IsVisible = true;
        _unitySnapshot = null;
        _selectedUnityObject = null;
        try
        {
            var preview = await ReadPreviewAsync(path, row.Extension);
            if (_disposed || request != Volatile.Read(ref _previewRequest)) return;
            _detailHint.Text = preview.Hint;
            _unitySnapshot = preview.UnitySnapshot;
            if (_unitySnapshot is not null)
            {
                _detailTextScroll.IsVisible = false;
                _unityInspector.IsVisible = true;
                _unityObjectData.Text = "Select an embedded object to inspect its fields.";
                _unitySelectedObject.Text = "";
                _unityObjectPage = 0;
                RefreshUnityObjectRows();
            }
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

    async Task<PreviewResult> ReadPreviewAsync(string path, string extension)
    {
        if (UnityAssetPreviewService.LooksLikeUnityFile(path))
        {
            try
            {
                var fullPath = System.IO.Path.GetFullPath(path);
                _unityCatalogByFile.TryGetValue(fullPath, out var snapshot);
                snapshot ??= await _unityPreview.IndexFileAsync(path);
                if (snapshot is not null)
                {
                    _unityCatalogByFile[fullPath] = snapshot;
                    _hierarchyRows = BuildAssetHierarchy(_inventory);
                    _classRows = BuildClassRows();
                    if (_assetSearch.Length > 0) StartAssetSearch(_assetSearch);
                    RefreshPage(AssetPage.Hierarchy);
                    RefreshPage(AssetPage.Classes);
                    var version = string.IsNullOrWhiteSpace(snapshot.Version) ? "Unity version unknown" : $"Unity {snapshot.Version}";
                    return new PreviewResult(
                        $"AssetStudio indexed {snapshot.Objects.Count:N0} objects · {version} · select an object to inspect its data.",
                        "", null, snapshot);
                }
                var unreadable = await Task.Run(() => ReadBasicPreview(path, extension));
                return unreadable with { Hint = $"Unity container detected, but AssetStudio found no readable objects. {unreadable.Hint}" };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var fallback = await Task.Run(() => ReadBasicPreview(path, extension));
                return fallback with { Hint = $"AssetStudio could not parse this file: {ex.Message}. {fallback.Hint}" };
            }
        }

        return await Task.Run(() => ReadBasicPreview(path, extension));
    }

    static PreviewResult ReadBasicPreview(string path, string extension)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return new PreviewResult("The file is no longer present in the monitored folder.", "", null, null);
        var imageTypes = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
        if (imageTypes.Contains(extension, StringComparer.OrdinalIgnoreCase) && info.Length <= 8 * 1024 * 1024)
            return new PreviewResult("Image preview", "", File.ReadAllBytes(path), null);
        var textTypes = new[] { ".txt", ".json", ".xml", ".yaml", ".yml", ".csv", ".shader", ".cginc", ".hlsl", ".glsl", ".md", ".bytes", ".asset", ".html", ".ini", ".cfg", ".manifest", ".meta" };
        if (textTypes.Contains(extension, StringComparer.OrdinalIgnoreCase) && info.Length <= 512 * 1024)
        {
            try
            {
                var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
                if (!text.Any(c => c == '\0')) return new PreviewResult("Text preview · first 512 KB maximum", text, null, null);
            }
            catch (DecoderFallbackException) { /* binary data with a text-like extension */ }
        }

        var bytes = new byte[Math.Min(256, (int)Math.Min(int.MaxValue, info.Length))];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            _ = stream.Read(bytes, 0, bytes.Length);
        var unityContainer = new[] { ".assets", ".bundle", ".assetbundle", ".unity3d", ".resource" }.Contains(extension, StringComparer.OrdinalIgnoreCase);
        var hint = unityContainer
            ? "Unity file detected, but no objects could be listed. Showing the first 256 bytes."
            : info.Length > 16 * 1024 * 1024 ? "File is too large for an inline preview; showing the first 256 bytes." : "Binary preview · first 256 bytes.";
        return new PreviewResult(hint, HexDump(bytes), null, null);
    }

    void MoveUnityObjectPage(int delta)
    {
        if (_unitySnapshot is null) return;
        var pageCount = Math.Max(1, (_unitySnapshot.Objects.Count + PageSize - 1) / PageSize);
        _unityObjectPage = Math.Clamp(_unityObjectPage + delta, 0, pageCount - 1);
        RefreshUnityObjectRows();
    }

    void RefreshUnityObjectRows()
    {
        var snapshot = _unitySnapshot;
        _unityObjects.Children.Clear();
        if (snapshot is null)
        {
            _unityObjectCount.Text = "Unity objects";
            _unityObjectPageLabel.Text = "";
            _unityObjectsPrevious.IsEnabled = false;
            _unityObjectsNext.IsEnabled = false;
            return;
        }

        var count = snapshot.Objects.Count;
        var pageCount = Math.Max(1, (count + PageSize - 1) / PageSize);
        _unityObjectPage = Math.Clamp(_unityObjectPage, 0, pageCount - 1);
        var pageRows = snapshot.Objects.Skip(_unityObjectPage * PageSize).Take(PageSize).ToArray();
        _unityObjectCount.Text = $"Embedded objects · {count:N0}";
        var start = count == 0 ? 0 : _unityObjectPage * PageSize + 1;
        var end = Math.Min(count, (_unityObjectPage + 1) * PageSize);
        _unityObjectPageLabel.Text = count == 0 ? "No objects" : $"{start:N0}–{end:N0}";
        _unityObjectsPrevious.IsEnabled = _unityObjectPage > 0;
        _unityObjectsNext.IsEnabled = _unityObjectPage + 1 < pageCount;
        foreach (var row in pageRows) _unityObjects.Children.Add(CreateUnityObjectRow(row));
    }

    Control CreateUnityObjectRow(UnityAssetObjectSummary row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*,Auto"), ColumnSpacing = 8 };
        var icon = new TextBlock { Text = "◦", FontSize = 18, Foreground = Brush("#9b7acb"), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = row.Name, FontSize = 12, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock
        {
            Text = $"{row.ClassName} · Path ID {row.PathId}",
            FontSize = 10, Foreground = Brush("#95a3b7"), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(stack, 1); grid.Children.Add(stack);
        var size = new TextBlock { Text = FormatSize(row.Size), FontSize = 10, Foreground = Brush("#8291a5"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 2); grid.Children.Add(size);
        var button = RowButton(grid, _selectedUnityObject?.Key == row.Key);
        button.MinHeight = 46;
        button.Click += async (_, _) => await ShowUnityObjectAsync(row);
        return button;
    }

    async Task ShowUnityObjectAsync(UnityAssetObjectSummary row)
    {
        var snapshot = _unitySnapshot;
        if (snapshot is null) return;
        _selectedUnityObject = row;
        var request = Interlocked.Increment(ref _unityDataRequest);
        _unitySelectedObject.Text = $"{row.Name} · {row.ClassName} · Path ID {row.PathId} · {FormatSize(row.Size)}";
        _unityObjectData.Text = "Reading parsed fields…";
        RefreshUnityObjectRows();
        try
        {
            var path = _selectedFolder is null ? null : FullAssetPath(_selectedFolder, _selectedAsset?.RelativePath ?? "");
            var data = path is null ? null : await _unityPreview.ReadObjectDataAsync(path, row.Key);
            if (_disposed || request != Volatile.Read(ref _unityDataRequest) || !ReferenceEquals(snapshot, _unitySnapshot)) return;
            _unityObjectData.Text = data ?? "Object data is no longer available. Select the file again to reload it.";
        }
        catch (Exception ex)
        {
            if (!_disposed && request == Volatile.Read(ref _unityDataRequest)) _unityObjectData.Text = $"Could not read object data: {ex.Message}";
        }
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
        _unityInspector.IsVisible = false; _detailTextScroll.IsVisible = true;
        _unitySnapshot = null; _selectedUnityObject = null;
        _unityObjects.Children.Clear(); _unitySelectedObject.Text = ""; _unityObjectData.Text = "";
        Interlocked.Increment(ref _unityDataRequest);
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

    static Button Button(string label, string cssClass) { var b = new Button { Content = label }; b.Classes.Add(cssClass); return b; }
    static IBrush Brush(string value) => new SolidColorBrush(Color.Parse(value));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _previewRequest);
        Interlocked.Increment(ref _inventoryRequest);
        Interlocked.Increment(ref _assetSearchRequest);
        _assetSearchCancellation?.Cancel();
        if (_watchedChanged is not null) _manager.Watched.CollectionChanged -= _watchedChanged;
        if (_changesRecorded is not null) _manager.ChangesRecorded -= _changesRecorded;
        if (_inventoryUpdated is not null) _manager.InventoryUpdated -= _inventoryUpdated;
        if (_scanProgressChanged is not null) _manager.ScanProgressChanged -= _scanProgressChanged;
        _detailImage.Source = null;
        _previewBitmap?.Dispose(); _previewBitmap = null;
        _ = _unityPreview.DisposeAsync();
    }

    enum AssetPage { Assets, Hierarchy, Classes, Changes }
    sealed record InventoryRow(string RelativePath, AssetFileState State)
    {
        public string Extension => System.IO.Path.GetExtension(RelativePath);
        public string ExtensionLabel => Extension.Length == 0 ? "[no extension]" : Extension.ToUpperInvariant();
        public long Size => State.Size;
        public string Sha256 => State.Sha256;
    }
    sealed record HierarchyRow(
        string NodeId,
        string? ParentId,
        string RelativePath,
        string Name,
        int Depth,
        bool IsFolder,
        int FileCount,
        UnityObjectKey? UnityKey = null,
        string? SourceRelativePath = null,
        string? UnityClassName = null,
        bool HasChildren = false,
        string? Summary = null,
        string? ChangeSummary = null,
        string? ChangeDetail = null,
        bool IsRemoved = false);
    sealed record ClassRow(string ClassName, int Count, long TotalSize);
    sealed record UnityObjectChange(string Kind, UnityAssetObjectSummary? Previous, UnityAssetObjectSummary? Current, string Details);
    sealed record PreviewResult(string Hint, string Text, byte[]? ImageBytes, UnityAssetPreviewSnapshot? UnitySnapshot);
}
