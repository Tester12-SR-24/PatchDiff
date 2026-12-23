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
        var sb = new StringBuilder("<!doctype html><html><head><meta charset=\"utf-8\"><title>Asset changes</title><style>body{font:14px Segoe UI,Arial;margin:28px;background:#10151d;color:#e8edf5}h1{font-size:24px}p{color:#9ba9bc}table{border-collapse:collapse;width:100%;margin-top:20px}th,td{text-align:left;padding:9px;border-bottom:1px solid #2a3442}th{color:#72dcd0}code{font-family:Consolas,monospace}</style></head><body>");
        sb.Append("<h1>Asset change history</h1><p>").Append(Escape(folder.Path)).Append("</p><table><tr><th>Time</th><th>Change</th><th>File</th><th>Size</th><th>SHA-256</th></tr>");
        foreach (var item in SnapshotChanges(folder).OrderBy(c => c.When))
            sb.Append("<tr><td>").Append(Escape(item.When.ToString("yyyy-MM-dd HH:mm:ss"))).Append("</td><td>").Append(Escape(item.Kind)).Append("</td><td><code>").Append(Escape(item.RelativePath)).Append("</code></td><td>").Append(item.Size.ToString("N0")).Append("</td><td><code>").Append(Escape(item.Sha256)).Append("</code></td></tr>");
        sb.Append("</table></body></html>");
        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
        return outputPath;
    }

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
