using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PatchDiff.Models;

namespace PatchDiff.Services;

/// <summary>
/// Persists one baseline snapshot per watched DLL under
/// %LOCALAPPDATA%\PatchDiff\Snapshots\&lt;key&gt;\manifest.json
/// </summary>
public sealed class SnapshotStore
{
    /// <summary>The base data root: PATCHDIFF_DATA_DIR (portable/demo setups) or the
    /// per-user default. Settings always live here, even when CustomRoot redirects the stores.</summary>
    public static string DefaultDataRoot =>
        Environment.GetEnvironmentVariable("PATCHDIFF_DATA_DIR") is { Length: > 0 } envDir
            ? envDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchDiff");

    /// <summary>Optional user-chosen data folder (settings.json DataFolder). The env var still
    /// wins; must be applied before any store access (the GUI sets it in Program.Main).</summary>
    public static string? CustomRoot { get; set; }

    /// <summary>Data root the stores actually use.</summary>
    public static string DataRoot =>
        Environment.GetEnvironmentVariable("PATCHDIFF_DATA_DIR") is { Length: > 0 } envDir
            ? envDir
            : !string.IsNullOrWhiteSpace(CustomRoot)
                ? CustomRoot
                : DefaultDataRoot;

    static readonly string Root = Path.Combine(DataRoot, "Snapshots");

    public static readonly string ReportsRoot = Path.Combine(DataRoot, "Reports");

    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>Stable per-assembly storage key derived from its full path.
    /// Windows and macOS use case-insensitive filesystems, so the path is lowercased
    /// there to keep "Game.dll" and "game.dll" on one key. Linux filesystems are
    /// case-sensitive — lowercasing there would silently merge two distinct files
    /// into a single snapshot/history folder, so the path is used verbatim.</summary>
    public static string KeyNameFor(string dllPath)
    {
        var full = Path.GetFullPath(dllPath);
        var normalized = IsCaseInsensitiveFileSystem ? full.ToLowerInvariant() : full;
        return Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized)))[..16];
    }

    /// <summary>True on Windows and macOS (case-insensitive by default), false on Linux.</summary>
    static bool IsCaseInsensitiveFileSystem =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static string FolderFor(string dllPath) => Path.Combine(Root, KeyNameFor(dllPath));

    public static AssemblySnapshot? Load(string dllPath)
    {
        var manifest = Path.Combine(FolderFor(dllPath), "manifest.json");
        if (!File.Exists(manifest))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AssemblySnapshot>(File.ReadAllText(manifest), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(AssemblySnapshot snapshot)
    {
        var dir = FolderFor(snapshot.AssemblyPath);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            JsonSerializer.Serialize(snapshot, JsonOpts));
    }

    public static void Delete(string dllPath)
    {
        var dir = FolderFor(dllPath);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    public static string WriteHtmlReport(AssemblyDiffResult diff)
    {
        Directory.CreateDirectory(ReportsRoot);
        var safe = string.Concat(diff.Title
            .Replace('→', '-')
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var path = Path.Combine(ReportsRoot, $"{safe}_{stamp}.html");
        WriteHtmlReportTo(diff, path);
        return path;
    }

    public static void WriteHtmlReportTo(AssemblyDiffResult diff, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder();
        sb.Append("""
<!DOCTYPE html><html><head><meta charset="utf-8"><title>
""");
        sb.Append(Escape(diff.Title));
        sb.Append("</title><style>");
        sb.Append("""
*{box-sizing:border-box}
body{margin:0;background:#0e1219;color:#e8edf5;font:13px 'Segoe UI',Ubuntu,Cantarell,'DejaVu Sans',Arial,sans-serif}
.report-header{background:#10161f;border-bottom:1px solid #283142;padding:16px 20px}
h2{font-size:16px;font-weight:600;margin:0;color:#e8edf5}
.report-body{padding:16px 20px;max-width:1600px;margin:0 auto}
.summary{display:flex;gap:7px;flex-wrap:wrap;margin:10px 0 7px}
.chip{border-radius:9px;padding:4px 9px;font-size:11px;font-weight:600}
.chip-add{background:#1e3a2a;color:#8fe0a0}.chip-rem{background:#3a1e1e;color:#ffb0b0}
.chip-mod{background:#3a2f1e;color:#ffe0a0}.chip-count{background:#1d2531;color:#93a1b5}
.mono{font:11px Consolas,'DejaVu Sans Mono',monospace;color:#748197;margin:0 0 12px}
.toolbar{margin:0 0 12px;display:flex;gap:7px;align-items:center;flex-wrap:wrap}
.toolbar button{font:11px 'Segoe UI',sans-serif;color:#dce4ef;background:#1b2330;border:1px solid #303a4b;border-radius:7px;padding:7px 11px;cursor:pointer}
.toolbar button:hover{background:#2b3545;border-color:#526277}
.filter{margin-left:auto;min-width:220px;background:#0f141d;color:#e6ebf3;border:1px solid #30394a;border-radius:6px;padding:8px 10px;font:12px 'Segoe UI',sans-serif}
.panes-labels{display:grid;grid-template-columns:1fr 1fr;background:#0c1017;border-bottom:1px solid #283142;padding:5px;margin-bottom:8px}
.panes-labels span{justify-self:center;border-radius:4px;padding:2px 6px;background:#1d2531;color:#e09a9f;font-size:10px;font-weight:700}
.panes-labels span+span{color:#8fe0c8}
details.type{border:1px solid #283142;border-radius:7px;margin:8px 0;background:#141a24;overflow:hidden}
details.type>summary{cursor:pointer;list-style:none;padding:9px 12px;font-weight:600;
  display:flex;align-items:center;gap:9px;flex-wrap:wrap;min-height:38px}
details.type>summary::-webkit-details-marker{display:none}
details.type>summary:hover{background:#20262f}
.kind-accent{width:4px;align-self:stretch;margin:-9px 2px -9px -12px;background:var(--accent)}
.arrow{display:inline-block;transition:transform .15s;font-size:11px;color:#8a95a5}
.type-name{font:12px Consolas,'DejaVu Sans Mono',monospace;color:#7fb2e8}
details[open]>summary .arrow{transform:rotate(90deg)}
.badge{font-size:10px;font-weight:600;padding:2px 8px;border-radius:9px}
.b-add{background:#1e3a2a;color:#8fe0a0}.b-rem{background:#3a1e1e;color:#ffb0b0}
.b-mod{background:#3a2f1e;color:#ffe0a0}.b-same{background:#1d2531;color:#93a1b5}
table{border-collapse:collapse;width:100%;table-layout:fixed;font:12px Consolas,'DejaVu Sans Mono',monospace;background:#0f141d}
td{vertical-align:top;padding:0;width:50%;height:22px;border:1px solid #283142;color:#9aa6b5}
td.o{background:#3a1e1e;border-left:4px solid #f26d7a;color:#e2e9f2}
td.n{background:#1e3a2a;border-left:4px solid #3ddc8a;color:#e2e9f2}
td.m{background:#3a2f1e;border-left:4px solid #e5b567;color:#e2e9f2}
td.same{background:#0f141d}
.code-line{display:flex;min-width:0;overflow-x:auto;white-space:pre;padding:1px 6px}
.line-no{display:inline-block;flex:0 0 40px;text-align:right;color:#4d5666;margin-right:8px}
.line-text{white-space:pre;min-width:max-content}
@media(max-width:700px){.report-header{padding:13px}.report-body{padding:12px}td{font-size:11px;padding:2px 5px}}
""");
        sb.Append("</style></head><body><header class=\"report-header\">");
        sb.Append($"<h2>{Escape(diff.Title)}</h2></header><main class=\"report-body\">");
        // Line counts, exactly like the app's Overview. Reporting type counts here made
        // the page disagree with the app ("~6 modified" vs "~18 lines modified").
        var totals = DiffService.LineDeltas(diff);
        var typeCount = diff.Added + diff.Removed + diff.Modified;
        sb.Append("<div class=\"summary\">");
        sb.Append($"<span class=\"chip chip-add\">+{totals.Added} lines added</span>");
        sb.Append($"<span class=\"chip chip-rem\">−{totals.Removed} lines removed</span>");
        sb.Append($"<span class=\"chip chip-mod\">~{totals.Modified} lines modified</span>");
        sb.Append($"<span class=\"chip chip-count\">{typeCount} type{(typeCount == 1 ? "" : "s")} changed</span></div>");
        sb.Append($"<p class=\"mono\">baseline {Escape(diff.OldSha)} → current {Escape(diff.NewSha)}</p>");
        sb.Append("<div class=\"toolbar\"><button onclick=\"document.querySelectorAll('details.type').forEach(d=>d.open=true)\">Expand all</button>"
                  + "<button onclick=\"document.querySelectorAll('details.type').forEach(d=>d.open=false)\">Collapse all</button>"
                  + "<input class=\"filter\" type=\"search\" placeholder=\"Filter types…\" oninput=\"filterTypes(this.value)\"></div>");
        sb.Append("<div class=\"panes-labels\"><span>PREV</span><span>NOW</span></div>");
        sb.Append("<script>function filterTypes(q){q=q.toLowerCase();document.querySelectorAll('details.type').forEach(d=>d.hidden=!d.querySelector('.type-name').textContent.toLowerCase().includes(q));}</script>");

        foreach (var td in diff.TypeDiffs.Where(d => d.Change != ChangeKind.None))
        {
            var (addLines, remLines, modLines) = LineCounts(td);
            var accent = td.Change switch
            {
                ChangeKind.Added => "#3ddc8a",
                ChangeKind.Removed => "#f26d7a",
                _ => "#e5b567",
            };
            sb.Append($"<details class=\"type\" style=\"--accent:{accent}\">");
            sb.Append($"<summary><span class=\"kind-accent\"></span><span class=\"arrow\">▶</span><span class=\"type-name\">{Escape(td.FullName)}</span>");
            if (addLines > 0) sb.Append($"<span class=\"badge b-add\">+{addLines}</span>");
            if (remLines > 0) sb.Append($"<span class=\"badge b-rem\">−{remLines}</span>");
            if (modLines > 0) sb.Append($"<span class=\"badge b-mod\">~{modLines}</span>");
            if (addLines + remLines + modLines == 0)
                sb.Append("<span class=\"badge b-same\">whitespace only</span>");
            sb.Append($"<span class=\"badge b-same\">{td.DisplayChange}</span>");
            sb.Append("</summary><table>");
            foreach (var r in DiffService.SideBySide(td))
            {
                sb.Append("<tr>");
                sb.Append($"<td class=\"{CellClass(r.Old)}\"><div class=\"code-line\"><span class=\"line-no\">{Escape(r.Old?.Position?.ToString() ?? "—")}</span><span class=\"line-text\">{Escape(r.Old?.Text ?? " ")}</span></div></td>");
                sb.Append($"<td class=\"{CellClass(r.New)}\"><div class=\"code-line\"><span class=\"line-no\">{Escape(r.New?.Position?.ToString() ?? "—")}</span><span class=\"line-text\">{Escape(r.New?.Text ?? " ")}</span></div></td>");
                sb.Append("</tr>");
            }
            sb.Append("</table></details>");
        }
        sb.Append("</main></body></html>");
        File.WriteAllText(path, sb.ToString());

        static (int added, int removed, int modified) LineCounts(Models.TypeDiff td)
        {
            int added = 0, removed = 0, modified = 0;
            foreach (var r in DiffService.SideBySide(td))
            {
                var ot = r.Old?.Type.ToString();
                var nt = r.New?.Type.ToString();
                if (ot == "Deleted") removed++;
                if (nt == "Inserted") added++;
                if (ot == "Modified" || nt == "Modified") modified++;
            }
            return (added, removed, Math.Max(0, modified - added));
        }

        static string CellClass(DiffPlex.DiffBuilder.Model.DiffPiece? piece) =>
            piece?.Type switch
            {
                DiffPlex.DiffBuilder.Model.ChangeType.Deleted => "o",
                DiffPlex.DiffBuilder.Model.ChangeType.Inserted => "n",
                DiffPlex.DiffBuilder.Model.ChangeType.Modified => "m",
                DiffPlex.DiffBuilder.Model.ChangeType.Unchanged => "same",
                _ => "same",
            };

        static string Escape(string? s) => s is null ? "" :
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }
}
