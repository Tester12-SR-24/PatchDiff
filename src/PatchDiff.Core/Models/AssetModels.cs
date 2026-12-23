namespace PatchDiff.Models;

using System.Text.Json.Serialization;

public sealed class AssetChange
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime When { get; set; } = DateTime.Now;
    public string RelativePath { get; set; } = "";
    public string Kind { get; set; } = "Modified";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string CapturedPath { get; set; } = "";
}

public sealed class AssetFolderWatch
{
    public required string Path { get; set; }
    public bool BaselineCaptured { get; set; }
    public Dictionary<string, AssetFileState> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AssetChange> Changes { get; set; } = new();

    [JsonIgnore]
    public object SyncRoot { get; } = new();
}

public sealed class AssetFileState
{
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTime LastWriteUtc { get; set; }
}
