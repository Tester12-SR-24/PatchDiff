using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;

namespace PatchDiff.Services;

/// <summary>Loads one selected Unity file at a time and exposes AssetStudio's parsed objects.</summary>
public sealed class UnityAssetPreviewService
{
    const long MaximumUnityFileSize = 512L * 1024 * 1024;
    const uint MaximumTypeTreeObjectSize = 64 * 1024;
    const int MaximumDumpCharacters = 50_000;
    static readonly MethodInfo ReadAssetsMethod = typeof(AssetsManager).GetMethod("ReadAssets", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(AssetsManager).FullName, "ReadAssets");
    static readonly MethodInfo ProcessAssetsMethod = typeof(AssetsManager).GetMethod("ProcessAssets", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(AssetsManager).FullName, "ProcessAssets");

    readonly SemaphoreSlim _gate = new(1, 1);
    int _disposed;

    public static bool LooksLikeUnityFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 20 || info.Length > MaximumUnityFileSize) return false;

            Span<byte> header = stackalloc byte[64];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var count = stream.Read(header);
            if (count < 7) return false;

            var signature = Encoding.ASCII.GetString(header[..Math.Min(count, 16)]);
            if (signature.StartsWith("UnityFS", StringComparison.Ordinal)
                || signature.StartsWith("UnityWeb", StringComparison.Ordinal)
                || signature.StartsWith("UnityRaw", StringComparison.Ordinal)
                || signature.StartsWith("UnityArchive", StringComparison.Ordinal))
                return true;

            if (count < 48) return false;

            // SerializedFile starts with metadata size, file size, format version and data offset.
            // Accept both byte orders because older Unity releases wrote different header variants.
            return IsSerializedHeader(header, info.Length, bigEndian: true)
                || IsSerializedHeader(header, info.Length, bigEndian: false);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool IsSerializedHeader(ReadOnlySpan<byte> header, long actualLength, bool bigEndian)
    {
        uint version = ReadUInt32(header.Slice(8, 4), bigEndian);
        if (version is < 1 or > 30) return false;

        ulong metadataSize;
        ulong declaredSize;
        ulong dataOffset;
        if (version >= 22)
        {
            metadataSize = ReadUInt32(header.Slice(20, 4), bigEndian);
            declaredSize = ReadUInt64(header.Slice(24, 8), bigEndian);
            dataOffset = ReadUInt64(header.Slice(32, 8), bigEndian);
        }
        else
        {
            metadataSize = ReadUInt32(header[..4], bigEndian);
            declaredSize = ReadUInt32(header.Slice(4, 4), bigEndian);
            dataOffset = ReadUInt32(header.Slice(12, 4), bigEndian);
        }

        if (declaredSize < 20 || declaredSize > (ulong)actualLength) return false;
        if (metadataSize == 0 || metadataSize > (ulong)actualLength || dataOffset < 16 || dataOffset >= (ulong)actualLength) return false;
        return true;
    }

    static uint ReadUInt32(ReadOnlySpan<byte> value, bool bigEndian) => bigEndian
        ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(value)
        : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(value);

    static ulong ReadUInt64(ReadOnlySpan<byte> value, bool bigEndian) => bigEndian
        ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(value)
        : System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value);

    public async Task<UnityAssetPreviewSnapshot?> IndexFileAsync(string path, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        LoadedUnityFile? loaded = null;
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            loaded = await Task.Run(() => LoadCore(path, includeContentHashes: true), cancellationToken).ConfigureAwait(false);
            if (loaded is null) return null;
            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested) return null;
            return new UnityAssetPreviewSnapshot(loaded.Version, loaded.Summaries.Values
                .OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.ClassName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.PathId)
                .ToArray(), loaded.SceneObjects);
        }
        finally
        {
            try
            {
                if (loaded is not null) await Task.Run(loaded.Manager.Clear).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }

    public async Task<UnityAssetScanResult> IndexFilesAsync(
        IReadOnlyList<string> paths,
        IProgress<UnityAssetIndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var indexed = new Dictionary<string, UnityAssetPreviewSnapshot>(StringComparer.OrdinalIgnoreCase);
        var candidates = 0;
        var failures = 0;
        var objects = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[i];
            var parsedFile = false;
            if (LooksLikeUnityFile(path))
            {
                candidates++;
                try
                {
                    var result = await IndexFileAsync(path, cancellationToken).ConfigureAwait(false);
                    if (result is not null)
                    {
                        indexed[path] = result;
                        objects += result.Objects.Count;
                        parsedFile = true;
                    }
                    else failures++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    failures++;
                }
            }

            progress?.Report(new UnityAssetIndexProgress(i + 1, paths.Count, Path.GetFileName(path), candidates, objects, failures, parsedFile));
        }

        return new UnityAssetScanResult(indexed, candidates, objects, failures);
    }

    static LoadedUnityFile? LoadCore(string path, bool includeContentHashes)
    {
        var manager = new AssetsManager
        {
            Game = GameManager.GetGame(GameType.Normal),
            Silent = true,
            SkipProcess = true,
            ResolveDependencies = false,
        };

        try
        {
            manager.LoadFiles(path);
            var loadedFiles = manager.assetsFileList.ToArray();
            var fullPath = Path.GetFullPath(path);
            var selectedFiles = loadedFiles.Where(file =>
            {
                var source = file.originalPath ?? file.fullName;
                return !string.IsNullOrWhiteSpace(source)
                    && string.Equals(Path.GetFullPath(source), fullPath, StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            if (selectedFiles.Length == 0)
            {
                manager.Clear();
                return null;
            }

            // AssetStudio normally materialises every object from every referenced file. For
            // a monitor preview, keep only the selected file's objects and leave dependencies
            // as metadata so a single click cannot balloon into a whole-game load.
            manager.assetsFileList.Clear();
            manager.assetsFileList.AddRange(selectedFiles);
            try
            {
                ReadAssetsMethod.Invoke(manager, null);
                ProcessAssetsMethod.Invoke(manager, null);
            }
            finally
            {
                manager.assetsFileList.Clear();
                manager.assetsFileList.AddRange(loadedFiles);
            }

            var objects = new Dictionary<UnityObjectKey, AssetStudio.Object>();
            var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var fileIndex = 0; fileIndex < selectedFiles.Length; fileIndex++)
            {
                var file = selectedFiles[fileIndex];
                versions.Add(file.unityVersion);
                foreach (var value in file.Objects)
                {
                    var key = new UnityObjectKey(fileIndex, value.m_PathID);
                    objects[key] = value;
                }
            }

            if (objects.Count == 0)
            {
                manager.Clear();
                return null;
            }

            using var objectHasher = includeContentHashes ? SHA256.Create() : null;
            var hashBuffer = includeContentHashes ? new byte[64 * 1024] : Array.Empty<byte>();
            var summaries = objects.ToDictionary(pair => pair.Key, pair =>
            {
                var value = pair.Value;
                string name;
                try { name = value.Name?.Trim() ?? ""; }
                catch { name = ""; }
                return new UnityAssetObjectSummary(
                    pair.Key,
                    string.IsNullOrWhiteSpace(name) ? $"{value.type} #{value.m_PathID}" : name,
                    value.type.ToString(),
                    value.m_PathID,
                    value.byteSize,
                    value.assetsFile.fileName,
                    objectHasher is null ? "" : HashObjectContents(value, objectHasher, hashBuffer));
            });

            var keyByObject = objects.ToDictionary(pair => pair.Value, pair => pair.Key);
            var gameObjects = objects.Values.OfType<GameObject>().ToArray();
            var sceneObjects = gameObjects.Select(item =>
            {
                var parentTransformPathId = item.m_Transform?.m_Father?.m_PathID ?? 0;
                return new UnitySceneObjectSummary(
                    keyByObject[item],
                    string.IsNullOrWhiteSpace(item.m_Name) ? $"GameObject #{item.m_PathID}" : item.m_Name,
                    item.m_Transform?.m_PathID ?? 0,
                    parentTransformPathId,
                    item.assetsFile.fileName);
            }).ToArray();

            return new LoadedUnityFile(manager, objects, summaries, sceneObjects,
                string.Join(" · ", versions.Where(v => !string.IsNullOrWhiteSpace(v)).OrderBy(v => v, StringComparer.OrdinalIgnoreCase)));
        }
        catch
        {
            manager.Clear();
            throw;
        }
    }

    static string HashObjectContents(AssetStudio.Object value, SHA256 hasher, byte[] buffer)
    {
        var reader = value.reader;
        lock (reader.BaseStream)
        {
            var savedPosition = reader.Position;
            try
            {
                hasher.Initialize();
                reader.Position = reader.byteStart;
                var remaining = (long)reader.byteSize;
                while (remaining > 0)
                {
                    var count = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (count <= 0) break;
                    hasher.TransformBlock(buffer, 0, count, null, 0);
                    remaining -= count;
                }
                hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return Convert.ToHexString(hasher.Hash!);
            }
            finally { reader.Position = savedPosition; }
        }
    }

    public async Task<string?> ReadObjectDataAsync(string path, UnityObjectKey key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        LoadedUnityFile? loaded = null;
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            loaded = await Task.Run(() => LoadCore(path, includeContentHashes: false), cancellationToken).ConfigureAwait(false);
            if (loaded is null || !loaded.ObjectValues.TryGetValue(key, out var value)) return null;
            return await Task.Run(() => BuildObjectData(value), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (loaded is not null) await Task.Run(loaded.Manager.Clear).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }

    static string BuildObjectData(AssetStudio.Object value)
    {
        if (value.byteSize <= MaximumTypeTreeObjectSize)
        {
            try
            {
                var dump = value.Dump();
                if (!string.IsNullOrWhiteSpace(dump)) return Bound(dump);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return BuildFieldSummary(value, $"Type-tree read failed: {ex.Message}");
            }
        }

        return BuildFieldSummary(value, value.byteSize > MaximumTypeTreeObjectSize
            ? "Large payload: showing parsed top-level fields and collection sizes to keep the preview responsive."
            : "No type tree is available: showing parsed class fields.");
    }

    static string BuildFieldSummary(AssetStudio.Object value, string note)
    {
        var sb = new StringBuilder();
        sb.AppendLine(note).AppendLine();
        var fieldsWritten = 0;
        for (var type = value.GetType(); type is not null && type != typeof(AssetStudio.Object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (fieldsWritten++ >= 80)
                {
                    sb.AppendLine("… additional fields omitted");
                    return Bound(sb.ToString());
                }
                try
                {
                    sb.Append(field.Name).Append(" = ").AppendLine(FormatValue(field.GetValue(value), 0));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    sb.Append(field.Name).Append(" = <unavailable>").AppendLine();
                }
            }
        }

        return Bound(sb.ToString());
    }

    static string FormatValue(object? value, int depth)
    {
        if (value is null) return "null";
        if (value is string text) return '"' + (text.Length > 2048 ? text[..2048] + "…" : text).Replace("\r", "\\r").Replace("\n", "\\n") + '"';
        if (value is byte[] bytes) return $"byte[{bytes.Length}]";
        if (value is Array array) return $"{value.GetType().GetElementType()?.Name ?? "item"}[{array.Length}]";
        if (value is ICollection collection) return $"{value.GetType().Name}[{collection.Count}]";

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is decimal) return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (depth >= 2) return type.Name;

        var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Take(8).ToArray();
        if (fields.Length == 0) return value.ToString() ?? type.Name;
        return "{ " + string.Join(", ", fields.Select(field =>
        {
            try { return $"{field.Name}: {FormatValue(field.GetValue(value), depth + 1)}"; }
            catch { return $"{field.Name}: <unavailable>"; }
        })) + " }";
    }

    static string Bound(string value) => value.Length <= MaximumDumpCharacters
        ? value
        : value[..MaximumDumpCharacters] + Environment.NewLine + "… preview truncated";

    public async Task DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    sealed record LoadedUnityFile(
        AssetsManager Manager,
        Dictionary<UnityObjectKey, AssetStudio.Object> ObjectValues,
        Dictionary<UnityObjectKey, UnityAssetObjectSummary> Summaries,
        IReadOnlyList<UnitySceneObjectSummary> SceneObjects,
        string Version);
}

public readonly record struct UnityObjectKey(int FileIndex, long PathId);
public sealed record UnityAssetObjectSummary(UnityObjectKey Key, string Name, string ClassName, long PathId, uint Size, string FileName, string ContentHash);
public sealed record UnitySceneObjectSummary(UnityObjectKey Key, string Name, long TransformPathId, long ParentTransformPathId, string FileName);
public sealed record UnityAssetPreviewSnapshot(string Version, IReadOnlyList<UnityAssetObjectSummary> Objects, IReadOnlyList<UnitySceneObjectSummary> SceneObjects);
public sealed record UnityAssetIndexProgress(int Completed, int Total, string CurrentFile, int CandidateFiles, int IndexedObjects, int FailedFiles, bool ParsedFile);
public sealed record UnityAssetScanResult(IReadOnlyDictionary<string, UnityAssetPreviewSnapshot> Files, int CandidateFiles, int IndexedObjects, int FailedFiles);
