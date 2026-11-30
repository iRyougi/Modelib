using System.IO.Compression;
using System.Text.Json;

namespace Modelib.Protocol;

/// <summary>
/// Pure manifest parsing, path containment, and <c>.modelpack</c> archive validation (no game or Godot types, linked by Modelib.Tests).
/// <para>Security boundary: executable commands (<c>"command"</c>), script entries (<c>"entry"</c>), and shared runtimes
/// (<c>"modelib_runtime"</c>) are accepted ONLY from enabled game mods (<c>source == "mod"</c>). User directories and
/// imported archives (<c>source == "user"</c>) accept pure weight packs ONLY (<c>"runtime"</c> + <c>"weights"</c>, no
/// <c>"command"</c> or <c>"entry"</c>, data-file extension allowlist).</para>
/// </summary>
public static class ModelPackValidator
{
    public const string ManifestKey = "modelib_model";
    public const string RuntimeManifestKey = "modelib_runtime";

    /// <summary>Safe data/documentation extensions permitted inside an imported <c>.modelpack</c> / <c>.zip</c> weight pack.</summary>
    public static readonly IReadOnlySet<string> AllowedUserPackExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".pt", ".pth", ".safetensors", ".onnx", ".bin", ".npz", ".txt", ".md", ".png", ".jpg", ".jpeg", ".webp",
    };

    private static readonly IReadOnlySet<string> AllowedExtensionlessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "LICENSE", "NOTICE", "README",
    };

    public sealed record RuntimeManifest(
        string Id, string Name, string Version, string[]? Command, string? Description, string Dir, string Source,
        string? WorkshopId = null, IReadOnlyDictionary<string, string[]>? Commands = null);

    public sealed record PackageManifest(
        string Id, string Name, string Version, string[] Roles, string[]? Command, string? RuntimeId, string? Weights,
        string[]? Characters, string? Description, string Dir, string? Catalog, string? MetaJson, string Source,
        string? Entry = null, string? RuntimeWorkshopId = null, IReadOnlyDictionary<string, string[]>? Commands = null)
    {
        public bool Fits(string? character) =>
            character == null || Characters is not { Length: > 0 } c || c.Contains(character, StringComparer.OrdinalIgnoreCase);
    }

    public sealed record StagedPack(string Id, string SafeFolderName, string ContentRoot);

    /// <summary>
    /// Resolves <paramref name="relativePath"/> inside <paramref name="baseDir"/> and throws if it is rooted or escapes <paramref name="baseDir"/>.
    /// </summary>
    public static string ResolveContainedPath(string baseDir, string relativePath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException($"{fieldName} 不能为空。");
        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException($"{fieldName} 必须是包内相对路径，不能是绝对路径：{relativePath}");

        string baseFull = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(baseFull, relativePath));
        if (!full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{fieldName} 不能超出包目录：{relativePath}");
        return full;
    }

    /// <summary>Validates a Steam Workshop item id (1-20 ASCII digits) so it is safe to embed in steam:// URLs.</summary>
    public static string? ParseWorkshopId(JsonElement r, string key)
    {
        if (!r.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw new ArgumentException($"{key} 必须是数字字符串。");
        string s = v.GetString()!.Trim();
        if (s.Length == 0) return null;
        if (s.Length > 20 || !s.All(char.IsAsciiDigit))
            throw new ArgumentException($"{key} 只能包含 1-20 位数字：{s}");
        return s;
    }

    public static bool IsAllowedUserPackFile(string entryFileName)
    {
        string ext = Path.GetExtension(entryFileName);
        if (string.IsNullOrEmpty(ext))
            return AllowedExtensionlessNames.Contains(entryFileName);
        return AllowedUserPackExtensions.Contains(ext);
    }

    private static readonly IReadOnlySet<string> KnownPlatforms = new HashSet<string>(StringComparer.Ordinal)
    {
        "windows", "macos", "linux",
    };

    public static string CurrentPlatformKey() =>
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsMacOS() ? "macos"
        : "linux";

    public static IReadOnlyDictionary<string, string[]>? ParsePlatformCommands(JsonElement r)
    {
        if (!r.TryGetProperty("commands", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Object) throw new ArgumentException("commands 必须是按平台键（windows / macos / linux）映射的对象。");
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject())
        {
            if (!KnownPlatforms.Contains(p.Name))
                throw new ArgumentException($"commands 平台名未知 \"{p.Name}\"（允许：windows、macos、linux）。");
            if (p.Value.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"commands.{p.Name} 必须是非空字符串数组。");
            var arr = p.Value.EnumerateArray().Select(e => e.GetString() ?? throw new ArgumentException($"commands.{p.Name} 只能包含字符串")).ToArray();
            if (arr.Length == 0 || string.IsNullOrWhiteSpace(arr[0]))
                throw new ArgumentException($"commands.{p.Name} 不能为空。");
            map[p.Name] = arr;
        }
        return map.Count == 0 ? null : map;
    }

    public static string[] ResolveCommandForPlatform(
        IReadOnlyDictionary<string, string[]>? platformCommands, string[]? fallbackCommand, string platform, string ownerLabel)
    {
        if (platformCommands is { Count: > 0 })
        {
            if (platformCommands.TryGetValue(platform, out var cmd)) return cmd;
            if (fallbackCommand is { Length: > 0 }) return fallbackCommand;
            throw new PlatformNotSupportedException($"{ownerLabel} 未提供 {platform} 平台的可执行程序（仅含：{string.Join("、", platformCommands.Keys)}）。");
        }
        if (fallbackCommand is { Length: > 0 }) return fallbackCommand;
        throw new ArgumentException($"{ownerLabel} 缺少可执行命令配置。");
    }

    public static RuntimeManifest ParseRuntime(JsonElement r, string dir, string source)
    {
        if (!string.Equals(source, "mod", StringComparison.Ordinal))
            throw new ArgumentException("运行环境包含可执行程序，只能通过游戏 Mod 或创意工坊安装，不支持从用户目录或压缩包加载。");
        if (r.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{RuntimeManifestKey} 必须是对象");

        string[]? command = Arr(r, "command");
        var commands = ParsePlatformCommands(r);
        if ((command == null || command.Length == 0) && commands == null)
            throw new ArgumentException("必须提供非空 command 或 commands（按平台）字段");
        return new RuntimeManifest(Str(r, "id"), Str(r, "name"), Str(r, "version"),
            command is { Length: > 0 } ? command : null, Opt(r, "description"), dir, source,
            ParseWorkshopId(r, "workshop_id"), commands);
    }

    public static PackageManifest ParsePackage(JsonElement r, string dir, string source)
    {
        if (r.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{ManifestKey} 必须是对象");

        string[] roles = Arr(r, "roles") ?? (Opt(r, "role") is { } one ? new[] { one } : throw new ArgumentException("缺少 roles"));
        if (roles.Length == 0 || roles.Any(x => x is not ("play" or "advise")))
            throw new ArgumentException($"roles 只能包含 play、advise，收到 {string.Join(",", roles)}");

        bool hasCommandProp = (r.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind != JsonValueKind.Null)
                              || (r.TryGetProperty("commands", out var cmdsProp) && cmdsProp.ValueKind != JsonValueKind.Null);
        bool hasEntryProp = r.TryGetProperty("entry", out var entryProp) && entryProp.ValueKind != JsonValueKind.Null;
        if (string.Equals(source, "user", StringComparison.Ordinal) && (hasCommandProp || hasEntryProp))
            throw new ArgumentException("用户目录与导入的模型包只允许纯权重数据（runtime + weights），禁止包含 command / commands 或 entry 脚本配置。");

        string[]? command = Arr(r, "command");
        var commands = ParsePlatformCommands(r);
        string? runtimeId = Opt(r, "runtime");
        string? weights = Opt(r, "weights");
        string? entry = Opt(r, "entry");
        string? catalog = Opt(r, "catalog");
        string? runtimeWorkshopId = ParseWorkshopId(r, "runtime_workshop_id");

        if (string.Equals(source, "user", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(runtimeId) || string.IsNullOrWhiteSpace(weights))
                throw new ArgumentException("纯权重模型包必须同时声明 runtime 与 weights 字段。");
        }
        else
        {
            if ((command == null || command.Length == 0) && commands == null && string.IsNullOrWhiteSpace(runtimeId))
                throw new ArgumentException("必须提供非空 command / commands 或 runtime 字段");
            if (!string.IsNullOrWhiteSpace(runtimeId) && string.IsNullOrWhiteSpace(weights) && string.IsNullOrWhiteSpace(entry))
                throw new ArgumentException("使用共享 runtime 的模型包至少需要提供 weights 或 entry 中的一项。");
        }

        // Enforce intra-package containment on weights, entry, and catalog for ALL sources.
        if (weights != null) _ = ResolveContainedPath(dir, weights, "weights");
        if (entry != null) _ = ResolveContainedPath(dir, entry, "entry");
        if (catalog != null) _ = ResolveContainedPath(dir, catalog, "catalog");

        string? metaJson = r.TryGetProperty("meta", out var metaProp) && metaProp.ValueKind != JsonValueKind.Null
            ? metaProp.GetRawText() : null;

        return new PackageManifest(
            Str(r, "id"), Str(r, "name"), Str(r, "version"), roles.Distinct().ToArray(),
            command is { Length: > 0 } ? command : null, runtimeId, weights,
            Arr(r, "characters"), Opt(r, "description"), dir, catalog, metaJson, source,
            entry, runtimeWorkshopId, commands);
    }

    /// <summary>
    /// Extracts <paramref name="archivePath"/> into <paramref name="stageDir"/>, enforcing zip-slip protection,
    /// the pure-data file extension allowlist, no-command / no-entry / no-runtime rules, and existence of the declared weights file.
    /// Can safely run on a background thread.
    /// </summary>
    public static StagedPack StageAndValidateUserArchive(string archivePath, string stageDir)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException($"找不到文件：{archivePath}");

        Directory.CreateDirectory(stageDir);
        using (var zip = ZipFile.OpenRead(archivePath))
        {
            foreach (var zEntry in zip.Entries)
            {
                if (string.IsNullOrEmpty(zEntry.Name)) continue; // directory entry
                string dest = ResolveContainedPath(stageDir, zEntry.FullName, "压缩包条目");
                if (!IsAllowedUserPackFile(zEntry.Name))
                    throw new ArgumentException($"模型包内不允许包含非数据文件 \"{zEntry.FullName}\"（仅允许权重与 JSON/文本/图片数据文件）。");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                zEntry.ExtractToFile(dest, overwrite: true);
            }
        }

        // Unwrap a single top-level directory if zipped as folder/...
        string contentRoot = stageDir;
        var topFiles = Directory.GetFiles(stageDir);
        var topDirs = Directory.GetDirectories(stageDir);
        if (topFiles.Length == 0 && topDirs.Length == 1)
            contentRoot = topDirs[0];

        PackageManifest? manifest = null;
        foreach (string file in Directory.EnumerateFiles(contentRoot, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            string fname = Path.GetFileName(file);
            if (fname.Equals("runtime.json", StringComparison.OrdinalIgnoreCase)
                || doc.RootElement.TryGetProperty(RuntimeManifestKey, out _))
                throw new ArgumentException("运行环境包含可执行程序，只能通过游戏 Mod 或创意工坊安装，不支持直接导入。");

            if (doc.RootElement.TryGetProperty(ManifestKey, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
            {
                manifest = ParsePackage(wrapped, contentRoot, "user");
                break;
            }
            if (fname.Equals("model.json", StringComparison.OrdinalIgnoreCase))
            {
                manifest = ParsePackage(doc.RootElement, contentRoot, "user");
                break;
            }
        }

        if (manifest == null)
            throw new ArgumentException("压缩包里没有找到合法的 model.json 或 modelib_model 纯权重清单。");

        string weightsFull = ResolveContainedPath(contentRoot, manifest.Weights!, "weights");
        if (!File.Exists(weightsFull))
            throw new ArgumentException($"压缩包缺少声明的权重文件：{manifest.Weights}");

        string safeFolder = SanitizeFolderName(manifest.Id);
        return new StagedPack(manifest.Id, safeFolder, contentRoot);
    }

    public static string CommitStagedPack(StagedPack staged, string userModelsDir)
    {
        Directory.CreateDirectory(userModelsDir);
        string targetDir = Path.Combine(userModelsDir, staged.SafeFolderName);
        if (Directory.Exists(targetDir))
        {
            try
            {
                Directory.Delete(targetDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"无法覆盖旧模型目录（文件正被占用，请先停止正在使用该模型的程序）：{ex.Message}", ex);
            }
        }
        Directory.Move(staged.ContentRoot, targetDir);
        return targetDir;
    }

    public static string SanitizeFolderName(string id)
    {
        string safe = string.Concat(id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        return safe is "." or ".." or "" ? "pack_" + Guid.NewGuid().ToString("N")[..8] : safe;
    }

    private static string Str(JsonElement r, string k) =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s : throw new ArgumentException($"缺少字符串字段 {k}");

    private static string? Opt(JsonElement r, string k) =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string[]? Arr(JsonElement r, string k) =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? throw new ArgumentException($"{k} 只能包含字符串")).ToArray() : null;
}
