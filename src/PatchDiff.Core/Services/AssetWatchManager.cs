using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PatchDiff.Models;

namespace PatchDiff.Services;

/// <summary>Monitors folders as opaque asset trees and records file level changes.</summary>
public sealed class AssetWatchManager : IDisposable
{
    public static readonly AssetWatchManager Instance = new();
    public ObservableCollection<AssetFolderWatch> Watched { get; } = new();
    public event Action<AssetFolderWatch, int>? ChangesRecorded;
    public event Action<AssetFolderWatch>? InventoryUpdated;
    public event Action<AssetFolderWatch, int, int, string, bool>? ScanProgressChanged;
    public event Action<string>? Logged;

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    const int MaxRecordedChanges = 1000;
    const int MaxPendingPaths = 4096;
    static string StoreRoot => Path.Combine(SnapshotStore.DataRoot, "AssetHistory");
    readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, System.Timers.Timer> _debounce = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _fullScanPending = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _debouncedFullScans = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _workQueued = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim _fullScanGate = new(1, 1);
    readonly object _watchedSync = new();
    readonly System.Timers.Timer _poll = new(TimeSpan.FromMinutes(5)) { AutoReset = true };
    volatile bool _disposed;

    AssetWatchManager()
    {
        _poll.Elapsed += (_, _) => { foreach (var folder in SnapshotWatched()) RequestFullScan(folder); };
        _poll.Start();
    }

    public void Restore(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (!Directory.Exists(path)) continue;
            var loaded = Load(path) ?? new AssetFolderWatch { Path = Path.GetFullPath(path) };
            Attach(loaded);
            if (!loaded.BaselineCaptured) RequestFullScan(loaded);
        }
    }

    public void Add(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full) || SnapshotWatched().Any(w => Same(w.Path, full))) return;
        var loaded = Load(full) ?? new AssetFolderWatch { Path = full };
        Attach(loaded);
        RequestFullScan(loaded);
    }

    public void Remove(AssetFolderWatch folder)
    {
        if (_watchers.TryRemove(folder.Path, out var watcher)) watcher.Dispose();
        if (_debounce.TryRemove(folder.Path, out var timer)) timer.Dispose();
        _pendingPaths.TryRemove(folder.Path, out _);
        _fullScanPending.TryRemove(folder.Path, out _);
        _debouncedFullScans.TryRemove(folder.Path, out _);
        lock (_watchedSync) Watched.Remove(folder);
    }

    public AssetFolderWatch[] SnapshotWatched()
    {
        lock (_watchedSync) return Watched.ToArray();
    }

    public void Recheck(AssetFolderWatch folder) => RequestFullScan(folder);

    void RequestFullScan(AssetFolderWatch folder, bool immediate = true)
    {
        if (_disposed) return;
        if (immediate || !_debounce.TryGetValue(folder.Path, out var timer))
        {
            _debouncedFullScans.TryRemove(folder.Path, out _);
            _fullScanPending[folder.Path] = 0;
            StartWorker(folder);
            return;
        }
        _debouncedFullScans[folder.Path] = 0;
        try { timer.Stop(); timer.Start(); }
        catch (ObjectDisposedException)
        {
            _debouncedFullScans.TryRemove(folder.Path, out _);
            _fullScanPending[folder.Path] = 0;
            StartWorker(folder);
        }
    }

    void StartWorker(AssetFolderWatch folder)
    {
        if (_disposed || !_workQueued.TryAdd(folder.Path, 0)) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (!_disposed && IsWatched(folder))
                {
                    if (_fullScanPending.TryRemove(folder.Path, out _))
                    {
                        _fullScanGate.Wait();
                        try { Scan(folder); }
                        finally { _fullScanGate.Release(); }
                    }
                    else if (TryTakePendingPaths(folder, out var paths))
                        ProcessPaths(folder, paths);
                    else break;
                }
            }
            catch (Exception ex) { try { Logged?.Invoke($"Asset scan failed for {folder.Path}: {ex}"); } catch { } }
            finally
            {
                _workQueued.TryRemove(folder.Path, out _);
                if (!_disposed && IsWatched(folder) && HasPendingWork(folder)) StartWorker(folder);
            }
        });
    }

    void Attach(AssetFolderWatch folder)
    {
        lock (_watchedSync)
        {
            if (Watched.Any(w => Same(w.Path, folder.Path))) return;
            Watched.Add(folder);
        }
        _pendingPaths.TryAdd(folder.Path, new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        try
        {
            var watcher = new FileSystemWatcher(folder.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += (_, e) => QueuePath(folder, e.FullPath);
            watcher.Created += (_, e) =>
            {
                if (Directory.Exists(e.FullPath)) RequestFullScan(folder, immediate: false);
                else QueuePath(folder, e.FullPath);
            };
            watcher.Deleted += (_, e) =>
            {
                if (IsTrackedDirectory(folder, e.FullPath)) RequestFullScan(folder, immediate: false);
                else QueuePath(folder, e.FullPath);
            };
            watcher.Renamed += (_, e) =>
            {
                var renamed = (RenamedEventArgs)e;
                if (Directory.Exists(renamed.FullPath) || IsTrackedDirectory(folder, renamed.OldFullPath))
                    RequestFullScan(folder, immediate: false);
                else
                {
                    QueuePath(folder, renamed.OldFullPath);
                    QueuePath(folder, renamed.FullPath);
                }
            };
            watcher.Error += (_, _) => RequestFullScan(folder, immediate: false);
            watcher.EnableRaisingEvents = true;
            _watchers[folder.Path] = watcher;
            var timer = new System.Timers.Timer(350) { AutoReset = false };
            timer.Elapsed += (_, _) =>
            {
                if (_debouncedFullScans.TryRemove(folder.Path, out _)) _fullScanPending[folder.Path] = 0;
                StartWorker(folder);
            };
            _debounce[folder.Path] = timer;
        }
        catch (Exception ex) { Logged?.Invoke($"Asset watcher unavailable for {folder.Path}; polling remains active: {ex.Message}"); }
    }

    void QueuePath(AssetFolderWatch folder, string fullPath)
    {
        if (_disposed || !IsWatched(folder)) return;
        try
        {
            var relative = Path.GetRelativePath(folder.Path, fullPath).Replace('\\', '/');
            if (relative == "." || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                return;
            var pending = _pendingPaths.GetOrAdd(folder.Path, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
            pending[relative] = 0;
            if (pending.Count > MaxPendingPaths)
            {
                pending.Clear();
                RequestFullScan(folder, immediate: false);
                return;
            }
            if (_debounce.TryGetValue(folder.Path, out var timer))
            {
                try { timer.Stop(); timer.Start(); } catch (ObjectDisposedException) { }
            }
        }
        catch (Exception ex) { Logged?.Invoke($"Could not queue asset change under {folder.Path}: {ex.Message}"); }
    }

    bool IsTrackedDirectory(AssetFolderWatch folder, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(folder.Path, fullPath).Replace('\\', '/').TrimEnd('/') + "/";
            lock (folder.SyncRoot) return folder.Files.Keys.Any(path => path.StartsWith(relative, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    bool TryTakePendingPaths(AssetFolderWatch folder, out string[] paths)
    {
        paths = Array.Empty<string>();
        if (!_pendingPaths.TryGetValue(folder.Path, out var pending) || pending.IsEmpty) return false;
        var batch = new List<string>();
        foreach (var path in pending.Keys)
            if (pending.TryRemove(path, out _)) batch.Add(path);
        paths = batch.ToArray();
        return paths.Length > 0;
    }

    bool HasPendingWork(AssetFolderWatch folder) =>
        _fullScanPending.ContainsKey(folder.Path) ||
        (_pendingPaths.TryGetValue(folder.Path, out var pending) && !pending.IsEmpty);

    void ProcessPaths(AssetFolderWatch folder, string[] paths)
    {
        if (_disposed || !IsWatched(folder) || !folder.BaselineCaptured) return;
        var events = new List<AssetChange>();
        foreach (var relative in paths)
        {
            if (_disposed || !IsWatched(folder)) return;
            var source = Path.Combine(folder.Path, relative.Replace('/', Path.DirectorySeparatorChar));
            FileAttributes attributes;
            try { attributes = File.GetAttributes(source); }
            catch (FileNotFoundException) { RemoveTrackedFile(folder, relative, events); continue; }
            catch (DirectoryNotFoundException) { RemoveTrackedFile(folder, relative, events); continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                RequestFullScan(folder, immediate: false);
                continue;
            }

            try
            {
                var info = new FileInfo(source);
                AssetFileState? previous;
                lock (folder.SyncRoot) folder.Files.TryGetValue(relative, out previous);
                if (previous is not null && previous.Size == info.Length && previous.LastWriteUtc == info.LastWriteTimeUtc)
                    continue;
                using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                info.Refresh();
                var state = new AssetFileState { Sha256 = hash, Size = info.Length, LastWriteUtc = info.LastWriteTimeUtc };
                if (previous is null)
                {
                    events.Add(Capture(folder, relative, "Added", state));
                    lock (folder.SyncRoot) folder.Files[relative] = state;
                }
                else
                {
                    if (!string.Equals(previous.Sha256, state.Sha256, StringComparison.Ordinal))
                        events.Add(Capture(folder, relative, "Modified", state));
                    lock (folder.SyncRoot) folder.Files[relative] = state;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next watcher notification or the periodic reconciliation retries it.
            }
        }

        if (events.Count == 0) return;
        lock (folder.SyncRoot)
        {
            foreach (var change in events) folder.Changes.Insert(0, change);
            TrimHistory(folder);
        }
        Save(folder);
        ChangesRecorded?.Invoke(folder, events.Count);
        InventoryUpdated?.Invoke(folder);
    }

    static void RemoveTrackedFile(AssetFolderWatch folder, string relative, List<AssetChange> events)
    {
        lock (folder.SyncRoot)
            if (folder.Files.Remove(relative)) events.Add(new AssetChange { RelativePath = relative, Kind = "Deleted" });
    }

    void Scan(AssetFolderWatch folder)
    {
        if (_disposed || !IsWatched(folder) || !Directory.Exists(folder.Path)) return;
        var initial = !folder.BaselineCaptured;
        // Only this folder's worker writes Files, and it swaps the dictionary only
        // after the walk. Holding the reference avoids another large inventory copy.
        var previousFiles = folder.Files;
        var previousCount = previousFiles.Count;
        var current = new Dictionary<string, AssetFileState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var progressClock = Stopwatch.StartNew();
            var done = 0;
            var visitedDirectories = 0;
            ScanProgressChanged?.Invoke(folder, 0, 0, "Finding files · opening folder tree…", false);
            foreach (var file in EnumerateFiles(folder.Path, (directories, filesFound) =>
            {
                visitedDirectories = directories;
                if (progressClock.ElapsedMilliseconds >= 200)
                {
                    ScanProgressChanged?.Invoke(folder, filesFound, 0,
                        $"Finding files · {directories:N0} folders · {filesFound:N0} files", false);
                    progressClock.Restart();
                }
            }))
            {
                if (_disposed || !IsWatched(folder)) return;
                string? relative = null;
                try
                {
                    relative = Relative(folder.Path, file);
                    var info = new FileInfo(file);
                    string hash;
                    if (previousFiles.TryGetValue(relative, out var previous) &&
                        previous.Size == info.Length && previous.LastWriteUtc == info.LastWriteTimeUtc)
                    {
                        hash = previous.Sha256;
                    }
                    else
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        hash = Convert.ToHexString(SHA256.HashData(stream));
                        info.Refresh();
                    }
                    current[relative] = new AssetFileState { Sha256 = hash, Size = info.Length, LastWriteUtc = info.LastWriteTimeUtc };
                }
                catch
                {
                    // Keep the last known file if it was enumerated but temporarily
                    // unreadable. A later watcher event or reconciliation can retry it.
                    if (relative is not null && previousFiles.TryGetValue(relative, out var previous))
                        current[relative] = previous;
                }

                done++;
                if (progressClock.ElapsedMilliseconds >= 200)
                {
                    var estimate = initial ? 0 : Math.Max(previousCount, done);
                    ScanProgressChanged?.Invoke(folder, done, estimate,
                        initial ? "Building baseline" : "Comparing files", false);
                    progressClock.Restart();
                }
            }

            var events = new List<AssetChange>();
            if (!initial)
                foreach (var (relative, state) in current)
                {
                    if (!previousFiles.TryGetValue(relative, out var old))
                        events.Add(Capture(folder, relative, "Added", state));
                    else if (!string.Equals(old.Sha256, state.Sha256, StringComparison.Ordinal))
                        events.Add(Capture(folder, relative, "Modified", state));
                }
            if (!initial)
                foreach (var old in previousFiles.Keys.Where(p => !current.ContainsKey(p)))
                    events.Add(new AssetChange { RelativePath = old, Kind = "Deleted" });

            lock (folder.SyncRoot)
            {
                folder.Files = current;
                folder.BaselineCaptured = true;
            }
            if (initial) Logged?.Invoke($"Asset baseline captured: {folder.Path} ({current.Count:N0} files).");
            if (initial || events.Count > 0)
            {
                lock (folder.SyncRoot)
                {
                    foreach (var change in events) folder.Changes.Insert(0, change);
                    TrimHistory(folder);
                }
                Save(folder);
            }
            if (events.Count > 0)
                ChangesRecorded?.Invoke(folder, events.Count);
            if (initial || events.Count > 0)
                InventoryUpdated?.Invoke(folder);
            ScanProgressChanged?.Invoke(folder, done, done,
                $"Scan complete · {done:N0} files · {visitedDirectories:N0} folders", true);
        }
        catch (Exception ex) { Logged?.Invoke($"Asset scan failed for {folder.Path}: {ex.Message}"); }
    }

    static void TrimHistory(AssetFolderWatch folder)
    {
        while (folder.Changes.Count > MaxRecordedChanges)
        {
            var expired = folder.Changes[^1];
            folder.Changes.RemoveAt(folder.Changes.Count - 1);
            if (expired.CapturedPath.Length > 0) try { File.Delete(expired.CapturedPath); } catch { }
        }
    }

    bool IsWatched(AssetFolderWatch folder)
    {
        lock (_watchedSync) return Watched.Contains(folder);
    }

    AssetChange Capture(AssetFolderWatch folder, string relative, string kind, AssetFileState state)
    {
        var change = new AssetChange { RelativePath = relative, Kind = kind, Size = state.Size, Sha256 = state.Sha256 };
        var source = Path.Combine(folder.Path, relative);
        if (File.Exists(source))
        {
            var dir = FolderStore(folder.Path);
            var capture = Path.Combine(dir, "files", change.Id + ".bin");
            Directory.CreateDirectory(Path.GetDirectoryName(capture)!);
            try { File.Copy(source, capture, true); change.CapturedPath = capture; }
            catch { /* metadata is still recorded if the file vanishes during capture */ }
        }
        return change;
    }

    public static string ExportHtml(AssetFolderWatch folder, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var changes = SnapshotChanges(folder);
        var files = SnapshotFiles(folder);
        var root = new HtmlTreeNode("");
        HtmlTreeNode GetNode(string relativePath)
        {
            var node = root;
            foreach (var part in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!node.Children.TryGetValue(part, out var next))
                {
                    next = new HtmlTreeNode(part) { Parent = node };
                    node.Children.Add(part, next);
                }
                node = next;
            }
            return node;
        }

        foreach (var (path, state) in files)
            GetNode(path).State = state;
        foreach (var change in changes)
            GetNode(change.RelativePath).Changes.Add(change);

        var sb = new StringBuilder("<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Asset changes</title><style>");
        sb.Append("""
            *{box-sizing:border-box}body{margin:0;background:#0e1219;color:#e8edf5;font:14px 'Segoe UI',Ubuntu,Cantarell,'DejaVu Sans',Arial,sans-serif}
            header{background:#10161f;border-bottom:1px solid #283142;padding:19px 24px}main{max-width:1440px;margin:0 auto;padding:18px 24px}
            h1{font-size:23px;margin:0;font-weight:650}header p{font-size:12px;color:#aab5c5;margin:7px 0 0;overflow-wrap:anywhere}
            .summary{display:flex;gap:8px;flex-wrap:wrap;margin:0 0 14px}.chip{padding:5px 10px;border-radius:6px;font-size:11px;font-weight:650;background:#1b2330;color:#b9c4d4}
            .chip.added,.badge.added{background:#1e392c;color:#8fe0a0}.chip.modified,.badge.modified{background:#3a2f1e;color:#ffe0a0}.chip.deleted,.badge.deleted{background:#3a1e24;color:#ffadb3}
            .toolbar{display:flex;gap:8px;align-items:center;margin:0 0 12px}.toolbar button,.filter{font:12px 'Segoe UI',sans-serif;border:1px solid #303a4b;border-radius:6px;background:#1b2330;color:#dce4ef;padding:8px 11px}
            .toolbar button{cursor:pointer}.toolbar button:hover{background:#293443}.filter{margin-left:auto;min-width:230px;background:#0f141d}
            .tree{border-top:1px solid #263140}.node{border-bottom:1px solid #263140}.node summary{list-style:none;display:flex;align-items:center;gap:9px;min-height:42px;padding:7px 9px;cursor:pointer;user-select:none}
            .node summary::-webkit-details-marker{display:none}.node summary:hover{background:#171f2a}.arrow{color:#8491a5;display:inline-block;width:12px;transition:transform .12s}.node[open]>summary .arrow{transform:rotate(90deg)}
            .kind{font-size:9px;letter-spacing:.05em;font-weight:700;color:#8e9bb0;min-width:42px}.folder>.node-summary .kind{color:#72dcd0}.name{font-weight:550;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.meta{font-size:11px;color:#8795a9;margin-left:auto;white-space:nowrap}.badge{font-size:10px;font-weight:650;border-radius:9px;padding:3px 8px;background:#202a38;color:#aab5c5;white-space:nowrap}
            .children{margin-left:18px;border-left:1px solid #2b3543}.file-events{padding:0 12px 10px 35px}.event{display:grid;grid-template-columns:150px 92px 100px minmax(100px,1fr);gap:10px;padding:7px 0;border-top:1px solid #202936;font-size:11px;color:#aab5c5}.event code{font:10px Consolas,'DejaVu Sans Mono',monospace;color:#8998ad;overflow-wrap:anywhere}.event .event-kind{font-weight:700}.event-kind.added{color:#8fe0a0}.event-kind.modified{color:#ffe0a0}.event-kind.deleted{color:#ffadb3}.empty{padding:10px 0;color:#8491a5;font-size:12px}
            @media(max-width:700px){header{padding:15px}main{padding:13px}.filter{min-width:0;width:100%;margin:0}.toolbar{flex-wrap:wrap}.event{grid-template-columns:1fr 1fr}.event code{grid-column:1/-1}.meta{white-space:normal}}
            """);
        sb.Append("</style></head><body><header><h1>Asset change history</h1><p>").Append(Escape(folder.Path)).Append("</p></header><main>");
        sb.Append("<section class=\"summary\"><span class=\"chip\">").Append(files.Length.ToString("N0")).Append(" files</span>");
        sb.Append("<span class=\"chip added\">").Append(changes.Count(change => IsChangeKind(change.Kind, "Added"))).Append(" added</span>");
        sb.Append("<span class=\"chip modified\">").Append(changes.Count(change => IsChangeKind(change.Kind, "Modified"))).Append(" modified</span>");
        sb.Append("<span class=\"chip deleted\">").Append(changes.Count(change => IsChangeKind(change.Kind, "Deleted"))).Append(" removed</span>");
        sb.Append("<span class=\"chip\">").Append(changes.Length.ToString("N0")).Append(" recent changes</span></section>");
        sb.Append("<div class=\"toolbar\"><button type=\"button\" onclick=\"setExpanded(true)\">Expand all</button><button type=\"button\" onclick=\"setExpanded(false)\">Collapse all</button><input class=\"filter\" type=\"search\" placeholder=\"Search folders and files…\" oninput=\"filterTree(this.value)\"></div><section class=\"tree\">");
        foreach (var child in root.Children.Values.OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase))
            AppendTreeNode(sb, child, root);
        if (root.Children.Count == 0) sb.Append("<div class=\"empty\">No files or recorded changes.</div>");
        sb.Append("</section></main><script>function setExpanded(value){document.querySelectorAll('.node').forEach(node=>node.open=value)}function filterTree(value){const q=value.trim().toLowerCase();const nodes=[...document.querySelectorAll('.node')];for(let i=nodes.length-1;i>=0;i--){const node=nodes[i];const own=node.dataset.search.includes(q);const child=[...node.querySelectorAll(':scope > .children > .node')].some(item=>!item.hidden);node.hidden=!!q&&!own&&!child;if(q&&!node.hidden)node.open=true;}}</script></body></html>");
        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
        return outputPath;
    }

    static void AppendTreeNode(StringBuilder sb, HtmlTreeNode node, HtmlTreeNode root)
    {
        var isFolder = node.Children.Count > 0;
        var events = node.Changes.OrderByDescending(change => change.When).ToArray();
        var latest = events.FirstOrDefault();
        var kind = latest?.Kind ?? (node.State is null ? "Removed" : "Current");
        var cssKind = ChangeCssKind(kind);
        var path = BuildRelativePath(node, root);
        var searchText = Escape($"{path} {kind}");
        var itemCount = isFolder ? CountFiles(node) : 0;
        sb.Append("<details class=\"node ").Append(isFolder ? "folder" : "file").Append("\" data-search=\"").Append(searchText).Append("\"><summary class=\"node-summary\"><span class=\"arrow\">›</span><span class=\"kind\">").Append(isFolder ? "FOLDER" : "FILE").Append("</span><span class=\"name\">").Append(Escape(node.Name)).Append("</span>");
        if (isFolder)
        {
            AppendChangeCount(sb, node, "Added", "+", "added");
            AppendChangeCount(sb, node, "Modified", "~", "modified");
            AppendChangeCount(sb, node, "Deleted", "−", "deleted");
            sb.Append("<span class=\"meta\">").Append(itemCount.ToString("N0")).Append(itemCount == 1 ? " item" : " items").Append("</span>");
            sb.Append("</summary><div class=\"children\">");
            foreach (var child in node.Children.Values.OrderBy(child => child.Children.Count == 0 ? 1 : 0).ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase))
                AppendTreeNode(sb, child, root);
            sb.Append("</div></details>");
            return;
        }

        sb.Append("<span class=\"badge ").Append(cssKind).Append("\">").Append(Escape(kind)).Append("</span>");
        sb.Append("<span class=\"meta\">").Append(node.State is null ? "not in current folder" : FormatSize(node.State.Size)).Append("</span></summary>");
        if (events.Length == 0) sb.Append("<div class=\"file-events empty\">No recorded changes for this file.</div>");
        else
        {
            sb.Append("<div class=\"file-events\">");
            foreach (var change in events)
            {
                var eventKind = ChangeCssKind(change.Kind);
                sb.Append("<div class=\"event\"><span>").Append(Escape(change.When.ToString("yyyy-MM-dd HH:mm:ss"))).Append("</span><span class=\"event-kind ").Append(eventKind).Append("\">").Append(Escape(change.Kind)).Append("</span><span>").Append(change.Size.ToString("N0")).Append(" bytes</span><code>").Append(Escape(change.Sha256)).Append("</code></div>");
            }
            sb.Append("</div>");
        }
        sb.Append("</details>");
    }

    static string BuildRelativePath(HtmlTreeNode node, HtmlTreeNode root)
    {
        var parts = new Stack<string>();
        for (var current = node; current != root; current = current.Parent!) parts.Push(current.Name);
        return string.Join('/', parts);
    }

    static int CountFiles(HtmlTreeNode node) => node.Children.Values.Sum(child => child.Children.Count == 0 ? 1 : CountFiles(child));
    static void AppendChangeCount(StringBuilder sb, HtmlTreeNode node, string kind, string prefix, string cssKind)
    {
        var count = node.Changes.Count(change => IsChangeKind(change.Kind, kind)) + node.Children.Values.Sum(child => CountChanges(child, kind));
        if (count > 0) sb.Append("<span class=\"badge ").Append(cssKind).Append("\">").Append(prefix).Append(count.ToString("N0")).Append("</span>");
    }
    static int CountChanges(HtmlTreeNode node, string kind) => node.Changes.Count(change => IsChangeKind(change.Kind, kind)) + node.Children.Values.Sum(child => CountChanges(child, kind));
    static string ChangeCssKind(string kind) => kind.Equals("Added", StringComparison.OrdinalIgnoreCase) ? "added"
        : kind.Equals("Modified", StringComparison.OrdinalIgnoreCase) ? "modified"
        : kind.Equals("Deleted", StringComparison.OrdinalIgnoreCase) ? "deleted" : "";
    static bool IsChangeKind(string kind, string expected) => kind.Equals(expected, StringComparison.OrdinalIgnoreCase);
    static string FormatSize(long size) => size switch
    {
        >= 1_073_741_824 => $"{size / 1_073_741_824.0:N1} GB",
        >= 1_048_576 => $"{size / 1_048_576.0:N1} MB",
        >= 1024 => $"{size / 1024.0:N1} KB",
        _ => $"{size:N0} B",
    };

    public static AssetChange[] SnapshotChanges(AssetFolderWatch folder)
    {
        lock (folder.SyncRoot) return folder.Changes.ToArray();
    }

    public static KeyValuePair<string, AssetFileState>[] SnapshotFiles(AssetFolderWatch folder)
    {
        lock (folder.SyncRoot) return folder.Files.ToArray();
    }

    public static int ChangeCount(AssetFolderWatch folder)
    {
        lock (folder.SyncRoot) return folder.Changes.Count;
    }

    static string Escape(string value) => System.Net.WebUtility.HtmlEncode(value);
    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    sealed class HtmlTreeNode(string name)
    {
        public string Name { get; } = name;
        public HtmlTreeNode? Parent { get; init; }
        public Dictionary<string, HtmlTreeNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public AssetFileState? State { get; set; }
        public List<AssetChange> Changes { get; } = new();
    }

    static IEnumerable<string> EnumerateFiles(string root, Action<int, int> progress)
    {
        var pending = new Stack<string>(); pending.Push(root);
        var directoriesVisited = 0;
        var filesFound = 0;
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            directoriesVisited++;
            progress(directoriesVisited, filesFound);
            foreach (var sub in SafeEnumerate(dir, directories: true))
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(sub);
                }
                catch { /* a deleted or inaccessible directory is retried on the next scan */ }
            }
            foreach (var file in SafeEnumerate(dir, directories: false))
            {
                filesFound++;
                progress(directoriesVisited, filesFound);
                yield return file;
            }
        }
    }

    static IEnumerable<string> SafeEnumerate(string directory, bool directories)
    {
        IEnumerator<string>? iterator;
        try
        {
            iterator = (directories ? Directory.EnumerateDirectories(directory) : Directory.EnumerateFiles(directory)).GetEnumerator();
        }
        catch { yield break; }

        try
        {
            while (TryMoveNext(iterator, out var value))
                yield return value;
        }
        finally { iterator.Dispose(); }
    }

    static bool TryMoveNext(IEnumerator<string> iterator, out string value)
    {
        try
        {
            if (iterator.MoveNext()) { value = iterator.Current; return true; }
        }
        catch { /* ignore files or folders removed during a scan */ }
        value = "";
        return false;
    }
    static string FolderStore(string path) => Path.Combine(StoreRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..16]);
    static string Manifest(string path) => Path.Combine(FolderStore(path), "manifest.json");
    static AssetFolderWatch? Load(string path)
    {
        try
        {
            var file = Manifest(Path.GetFullPath(path));
            if (!File.Exists(file)) return null;
            using var stream = File.OpenRead(file);
            var loaded = JsonSerializer.Deserialize<AssetFolderWatch>(stream, JsonOptions);
            if (loaded is not null)
            {
                loaded.Files = new Dictionary<string, AssetFileState>(loaded.Files, StringComparer.OrdinalIgnoreCase);
                loaded.Changes ??= new List<AssetChange>();
            }
            return loaded;
        }
        catch { return null; }
    }
    static void Save(AssetFolderWatch folder)
    {
        AssetFolderWatch snapshot;
        lock (folder.SyncRoot)
        {
            snapshot = new AssetFolderWatch
            {
                Path = folder.Path,
                BaselineCaptured = folder.BaselineCaptured,
                Files = new Dictionary<string, AssetFileState>(folder.Files, StringComparer.OrdinalIgnoreCase),
                Changes = folder.Changes.ToList(),
            };
        }
        var file = Manifest(folder.Path);
        var directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, snapshot, JsonOptions);
            try { File.Move(temp, file, true); }
            catch (IOException) when (File.Exists(temp))
            {
                // Some virtualized or removable filesystems reject MoveFileEx even
                // within one directory. Preserve the manifest there with a streamed copy.
                File.Copy(temp, file, true);
            }
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    public void Dispose()
    {
        _disposed = true; _poll.Dispose();
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        foreach (var timer in _debounce.Values) timer.Dispose();
    }
}
