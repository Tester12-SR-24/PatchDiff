using System.Collections.ObjectModel;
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
    public event Action<AssetFolderWatch, AssetChange>? Changed;
    public event Action<string>? Logged;

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    static string StoreRoot => Path.Combine(SnapshotStore.DataRoot, "AssetHistory");
    readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, System.Timers.Timer> _debounce = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly System.Timers.Timer _poll = new(10000) { AutoReset = true };
    bool _disposed;

    AssetWatchManager()
    {
        _poll.Elapsed += (_, _) => { foreach (var folder in Watched.ToArray()) _ = Task.Run(() => Scan(folder)); };
        _poll.Start();
    }

    public void Restore(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (!Directory.Exists(path)) continue;
            var loaded = Load(path) ?? new AssetFolderWatch { Path = Path.GetFullPath(path) };
            Attach(loaded);
            if (!loaded.BaselineCaptured) _ = Task.Run(() => Scan(loaded, initial: true));
        }
    }

    public void Add(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full) || Watched.Any(w => Same(w.Path, full))) return;
        var loaded = Load(full) ?? new AssetFolderWatch { Path = full };
        Attach(loaded);
        _ = Task.Run(() => Scan(loaded, initial: !loaded.BaselineCaptured));
    }

    public void Remove(AssetFolderWatch folder)
    {
        if (_watchers.Remove(folder.Path, out var watcher)) watcher.Dispose();
        if (_debounce.Remove(folder.Path, out var timer)) timer.Dispose();
        Watched.Remove(folder);
    }

    public void Recheck(AssetFolderWatch folder) => _ = Task.Run(() => Scan(folder));

    void Attach(AssetFolderWatch folder)
    {
        if (Watched.Any(w => Same(w.Path, folder.Path))) return;
        Watched.Add(folder);
        try
        {
            var watcher = new FileSystemWatcher(folder.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += (_, _) => Queue(folder);
            watcher.Created += (_, _) => Queue(folder);
            watcher.Deleted += (_, _) => Queue(folder);
            watcher.Renamed += (_, _) => Queue(folder);
            watcher.Error += (_, _) => Queue(folder);
            watcher.EnableRaisingEvents = true;
            _watchers[folder.Path] = watcher;
            var timer = new System.Timers.Timer(700) { AutoReset = false };
            timer.Elapsed += (_, _) => _ = Task.Run(() => Scan(folder));
            _debounce[folder.Path] = timer;
        }
        catch (Exception ex) { Logged?.Invoke($"Asset watcher unavailable for {folder.Path}; polling remains active: {ex.Message}"); }
    }

    void Queue(AssetFolderWatch folder)
    {
        if (_debounce.TryGetValue(folder.Path, out var timer))
        {
            try { timer.Stop(); timer.Start(); } catch (ObjectDisposedException) { }
        }
    }

    void Scan(AssetFolderWatch folder, bool initial = false)
    {
        if (_disposed || !Watched.Contains(folder) || !Directory.Exists(folder.Path)) return;
        _gate.Wait();
        try
        {
            var current = new Dictionary<string, AssetFileState>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in EnumerateFiles(folder.Path))
            {
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var hash = Convert.ToHexString(SHA256.HashData(stream));
                    var info = new FileInfo(file);
                    current[Relative(folder.Path, file)] = new AssetFileState { Sha256 = hash, Size = info.Length, LastWriteUtc = info.LastWriteTimeUtc };
                }
                catch { /* file is being replaced; the next event or poll retries it */ }
            }

            var events = new List<AssetChange>();
            if (!initial)
                foreach (var (relative, state) in current)
                {
                    if (!folder.Files.TryGetValue(relative, out var old))
                        events.Add(Capture(folder, relative, "Added", state));
                    else if (!string.Equals(old.Sha256, state.Sha256, StringComparison.Ordinal))
                        events.Add(Capture(folder, relative, "Modified", state));
                }
            if (!initial)
                foreach (var old in folder.Files.Keys.Where(p => !current.ContainsKey(p)))
                    events.Add(new AssetChange { RelativePath = old, Kind = "Deleted" });

            folder.Files = current;
            folder.BaselineCaptured = true;
            if (initial) Logged?.Invoke($"Asset baseline captured: {folder.Path} ({current.Count:N0} files).");
            foreach (var change in events)
            {
                folder.Changes.Insert(0, change);
                Changed?.Invoke(folder, change);
            }
            Save(folder);
        }
        catch (Exception ex) { Logged?.Invoke($"Asset scan failed for {folder.Path}: {ex.Message}"); }
        finally { _gate.Release(); }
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
        foreach (var item in folder.Changes.OrderBy(c => c.When))
            sb.Append("<tr><td>").Append(Escape(item.When.ToString("yyyy-MM-dd HH:mm:ss"))).Append("</td><td>").Append(Escape(item.Kind)).Append("</td><td><code>").Append(Escape(item.RelativePath)).Append("</code></td><td>").Append(item.Size.ToString("N0")).Append("</td><td><code>").Append(Escape(item.Sha256)).Append("</code></td></tr>");
        sb.Append("</table></body></html>");
        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
        return outputPath;
    }

    static string Escape(string value) => System.Net.WebUtility.HtmlEncode(value);
    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');
    static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            IEnumerable<string> dirs, files;
            try { dirs = Directory.EnumerateDirectories(dir).ToArray(); files = Directory.EnumerateFiles(dir).ToArray(); }
            catch { continue; }
            foreach (var sub in dirs) pending.Push(sub);
            foreach (var file in files) yield return file;
        }
    }
    static string FolderStore(string path) => Path.Combine(StoreRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..16]);
    static string Manifest(string path) => Path.Combine(FolderStore(path), "manifest.json");
    static AssetFolderWatch? Load(string path)
    {
        try { var file = Manifest(Path.GetFullPath(path)); return File.Exists(file) ? JsonSerializer.Deserialize<AssetFolderWatch>(File.ReadAllText(file), JsonOptions) : null; }
        catch { return null; }
    }
    static void Save(AssetFolderWatch folder)
    {
        var file = Manifest(folder.Path); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(folder, JsonOptions));
    }

    public void Dispose()
    {
        _disposed = true; _poll.Dispose();
        foreach (var watcher in _watchers.Values) watcher.Dispose();
        foreach (var timer in _debounce.Values) timer.Dispose();
        _gate.Dispose();
    }
}
