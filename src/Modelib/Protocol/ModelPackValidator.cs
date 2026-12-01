using System.IO.Compression;
using System.Text.Json;

namespace Modelib.Protocol;

/// <summary>
/// Pure manifest parsing, path containment, and <c>.modelpack</c> archive validation (no game or Godot types, linked by Modelib.Tests).
/// <para>Security boundary: executable commands (<c>"command"</c>), script entries (<c>"entry"</c>), shared runtimes
/// (<c>"modelib_runtime"</c>), and observation adapter assemblies (<c>"modelib_adapter"</c>) are accepted ONLY from
/// enabled game mods (<c>source == "mod"</c>). User directories and imported archives (<c>source == "user"</c>) accept
/// pure weight packs ONLY (<c>"runtime"</c> + <c>"weights"</c>, no <c>"command"</c>, <c>"entry"</c>, or
/// <c>"modelib_adapter"</c>, data-file extension allowlist).</para>
/// </summary>
public static class ModelPackValidator
{
    public const string ManifestKey = "modelib_model";
    public const string RuntimeManifestKey = "modelib_runtime";
    public const string AdapterManifestKey = "modelib_adapter";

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

    public sealed record AdapterAssemblySpec(string RelativePath, string FullPath);

    public sealed record StagedPack(string Id, string SafeFolderName, string ContentRoot);

    /// <summary>
    /// Model and runtime ids double as folder names (user model directory) and log file names, so they must be a single
    /// safe path segment: ASCII letters, digits, <c>.</c>, <c>_</c>, <c>-</c>; starting with a letter or digit; not ending
    /// with <c>.</c> (Windows strips trailing dots, so <c>"..."</c> would resolve to the parent directory and <c>"a."</c> to <c>"a"</c>).
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex SafeIdPattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsSafeId(string? id) => id != null && SafeIdPattern.IsMatch(id) && !id.EndsWith('.');

    private static string RequireSafeId(string id, string kind) =>
        IsSafeId(id) ? id : throw new ArgumentException(
            $"{kind} id \"{id}\" 不合法：只能用英文字母、数字、点、下划线、连字符，以字母或数字开头，不能以点结尾，最长 64 个字符。");

    /// <summary>
    /// Resolves <paramref name="relativePath"/> inside <paramref name="baseDir"/> and throws if it is rooted, escapes
    /// <paramref name="baseDir"/> lexically (using platform-native case sensitivity), or escapes via a symlink/junction.
    /// </summary>
    public static string ResolveContainedPath(string baseDir, string relativePath, string fieldName) =>
        ResolveContainedPath(baseDir, relativePath, fieldName,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string ResolveContainedPath(
        string baseDir, string relativePath, string fieldName, StringComparison pathComparison)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException($"{fieldName} 不能为空。");
        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException($"{fieldName} 必须是包内相对路径，不能是绝对路径：{relativePath}");

        string baseFull = EnsureTrailingSeparator(Path.GetFullPath(baseDir));
        string full = Path.GetFullPath(Path.Combine(baseFull, relativePath));
        if (!IsWithinDirectory(full, baseFull, pathComparison))
            throw new ArgumentException($"{fieldName} 不能超出包目录：{relativePath}");

        // Also verify real physical targets (symlinks / Windows directory junctions) along the path cannot escape baseDir.
        string realBase = EnsureTrailingSeparator(ResolveRealPath(baseDir, fieldName, relativePath));
        string realFull = ResolveRealPath(full, fieldName, relativePath);
        if (!IsWithinDirectory(realFull, realBase, pathComparison))
            throw new ArgumentException($"{fieldName} 指向了包目录之外的符号链接或目录联接：{relativePath}");

        return full;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static bool IsWithinDirectory(string candidateFullPath, string baseWithTrailingSep, StringComparison comparison)
    {
        if (candidateFullPath.StartsWith(baseWithTrailingSep, comparison))
            return true;
        string baseNoSep = baseWithTrailingSep.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candNoSep = candidateFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(candNoSep, baseNoSep, comparison);
    }

    private static string ResolveRealPath(string fullPath, string fieldName, string relativePath)
    {
        string path = Path.GetFullPath(fullPath);
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return path;

        string[] parts = path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        string current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo? info = null;
            if (Directory.Exists(current))
                info = new DirectoryInfo(current);
            else if (File.Exists(current))
                info = new FileInfo(current);
            else
            {
                // Detect dangling symlinks / broken junctions (File.Exists & Directory.Exists are both false for them).
                var probe = new FileInfo(current);
                if (probe.LinkTarget != null)
                    info = probe;
            }

            if (info == null)
            {
                for (int j = i + 1; j < parts.Length; j++)
                    current = Path.Combine(current, parts[j]);
                return Path.GetFullPath(current);
            }

            if (info.LinkTarget != null)
            {
                try
                {
                    FileSystemInfo? resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved != null)
                    {
                        current = Path.GetFullPath(resolved.FullName);
                    }
                    else
                    {
                        string parent = Path.GetDirectoryName(current) ?? root;
                        current = Path.GetFullPath(info.LinkTarget, parent);
                    }
                }
                catch (IOException ex)
                {
                    throw new ArgumentException($"{fieldName} 包含无效或循环符号链接：{relativePath}", ex);
                }
            }
        }
        return Path.GetFullPath(current);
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
        return new RuntimeManifest(RequireSafeId(Str(r, "id"), "运行环境"), Str(r, "name"), Str(r, "version"),
            command is { Length: > 0 } ? command : null, Opt(r, "description"), dir, source,
            ParseWorkshopId(r, "workshop_id"), commands);
    }

    /// <summary>
    /// Parses a mod manifest's <c>"modelib_adapter"</c> object declaring one (<c>"assembly"</c>) or more
    /// (<c>"assemblies"</c>) observation-adapter <c>.dll</c> paths contained inside <paramref name="dir"/>.
    /// Accepted ONLY from enabled game mods (<c>source == "mod"</c>).
    /// </summary>
    public static IReadOnlyList<AdapterAssemblySpec> ParseAdapterAssemblies(JsonElement desc, string dir, string source)
    {
        if (!string.Equals(source, "mod", StringComparison.Ordinal))
            throw new ArgumentException("观测适配器插件包含可执行程序集，只能通过游戏 Mod 或创意工坊安装，不支持从用户目录或压缩包加载。");
        if (desc.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{AdapterManifestKey} 必须是对象。");

        var rawPaths = new List<string>();
        if (desc.TryGetProperty("assembly", out var singleProp) && singleProp.ValueKind != JsonValueKind.Null)
        {
            if (singleProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(singleProp.GetString()))
                throw new ArgumentException($"{AdapterManifestKey}.assembly 必须是非空字符串。");
            rawPaths.Add(singleProp.GetString()!.Trim());
        }
        if (desc.TryGetProperty("assemblies", out var listProp) && listProp.ValueKind != JsonValueKind.Null)
        {
            if (listProp.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"{AdapterManifestKey}.assemblies 必须是非空字符串数组。");
            int added = 0;
            foreach (var item in listProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    throw new ArgumentException($"{AdapterManifestKey}.assemblies 只能包含非空字符串。");
                rawPaths.Add(item.GetString()!.Trim());
                added++;
            }
            if (added == 0)
                throw new ArgumentException($"{AdapterManifestKey}.assemblies 不能为空数组。");
        }
        if (rawPaths.Count == 0)
            throw new ArgumentException($"{AdapterManifestKey} 必须提供非空 assembly 或 assemblies 字段。");

        var seen = new HashSet<string>(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var specs = new List<AdapterAssemblySpec>(rawPaths.Count);
        foreach (string rel in rawPaths)
        {
            string full = ResolveContainedPath(dir, rel, AdapterManifestKey);
            if (!full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{AdapterManifestKey} 只允许 .dll 程序集：{rel}");
            if (!File.Exists(full))
                throw new ArgumentException($"{AdapterManifestKey} 声明的程序集不存在：{rel}");
            if (seen.Add(full))
                specs.Add(new AdapterAssemblySpec(rel.Replace('\\', '/'), full));
        }
        return specs;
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
            RequireSafeId(Str(r, "id"), "模型包"), Str(r, "name"), Str(r, "version"), roles.Distinct().ToArray(),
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
            if (doc.RootElement.TryGetProperty(AdapterManifestKey, out _))
                throw new ArgumentException("观测适配器插件包含可执行程序集，只能通过游戏 Mod 或创意工坊安装，不支持直接导入。");

            if (manifest == null && doc.RootElement.TryGetProperty(ManifestKey, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                manifest = ParsePackage(wrapped, contentRoot, "user");
            else if (manifest == null && fname.Equals("model.json", StringComparison.OrdinalIgnoreCase))
                manifest = ParsePackage(doc.RootElement, contentRoot, "user");
        }

        if (manifest == null)
            throw new ArgumentException("压缩包里没有找到合法的 model.json 或 modelib_model 纯权重清单。");

        string weightsFull = ResolveContainedPath(contentRoot, manifest.Weights!, "weights");
        if (!File.Exists(weightsFull))
            throw new ArgumentException($"压缩包缺少声明的权重文件：{manifest.Weights}");

        string safeFolder = SanitizeFolderName(manifest.Id);
        return new StagedPack(manifest.Id, safeFolder, contentRoot);
    }

    /// <summary>
    /// Returns the first file under <paramref name="packDir"/> (relative path) that is not on the pure-data allowlist,
    /// or <c>null</c>. Applied when loading <c>%APPDATA%/Modelib/models</c>, because users can drop folders there by hand
    /// without going through <see cref="StageAndValidateUserArchive"/>.
    /// </summary>
    public static string? FindDisallowedUserPackFile(string packDir)
    {
        foreach (string file in Directory.EnumerateFiles(packDir, "*", SearchOption.AllDirectories))
        {
            if (!IsAllowedUserPackFile(Path.GetFileName(file)))
                return Path.GetRelativePath(packDir, file);
        }
        return null;
    }

    public static string CommitStagedPack(StagedPack staged, string userModelsDir)
    {
        Directory.CreateDirectory(userModelsDir);
        string modelsFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userModelsDir));
        string targetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(modelsFull, staged.SafeFolderName)));
        // Fail closed: the target must be a direct child of the models directory, never the directory itself or outside it.
        if (!IsSafeId(staged.SafeFolderName)
            || !string.Equals(Path.GetDirectoryName(targetDir), modelsFull, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"模型包目录名不合法：\"{staged.SafeFolderName}\"");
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

    /// <summary>
    /// Scans one subdirectory under the user weight-pack directory (<c>%APPDATA%/Modelib/models/&lt;id&gt;</c>),
    /// enforcing the pure-weight trust boundary (rejecting <c>"modelib_runtime"</c> and <c>"modelib_adapter"</c> in
    /// any manifest or sidecar JSON) and recording errors into <paramref name="problems"/> (fail-open).
    /// </summary>
    public static PackageManifest? ParseUserDirectoryPack(string subDir, ICollection<string> problems)
    {
        // Hand-copied folders bypass import validation, so the pure-data allowlist is enforced again at load time.
        string? disallowed;
        try { disallowed = FindDisallowedUserPackFile(subDir); }
        catch (Exception ex)
        {
            // fail-open: unreadable user subdirectory is recorded in problems without blocking other packs.
            problems.Add($"{subDir}: 无法检查目录内容：{ex.Message}");
            return null;
        }
        if (disallowed != null)
        {
            problems.Add($"{subDir}: 用户模型目录只允许纯权重与数据文件，发现不允许的文件 \"{disallowed}\"，已跳过。");
            return null;
        }

        string[] jsonFiles;
        try
        {
            jsonFiles = Directory.GetFiles(subDir, "*.json")
                .OrderBy(f => Path.GetFileName(f).Equals("model.json", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            // fail-open: unreadable user subdirectory is recorded in problems without blocking other packs.
            problems.Add($"{subDir}: 扫描目录失败：{ex.Message}");
            return null;
        }

        PackageManifest? found = null;
        bool rejected = false;
        foreach (string file in jsonFiles)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
            catch (Exception ex) { problems.Add($"{file}: JSON 解析失败：{ex.Message}"); continue; }  // fail-open: broken user JSON recorded in problems
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (doc.RootElement.TryGetProperty(RuntimeManifestKey, out _))
                {
                    problems.Add($"{file}: 运行环境包含可执行程序，只能通过游戏 Mod 或创意工坊安装，不支持从用户目录加载。");
                    rejected = true;
                    continue;
                }
                if (doc.RootElement.TryGetProperty(AdapterManifestKey, out _))
                {
                    problems.Add($"{file}: 观测适配器插件包含可执行程序集，只能通过游戏 Mod 或创意工坊安装，不支持从用户目录加载。");
                    rejected = true;
                    continue;
                }
                if (found != null) continue;

                JsonElement desc;
                if (doc.RootElement.TryGetProperty(ManifestKey, out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                    desc = wrapped;
                else if (Path.GetFileName(file).Equals("model.json", StringComparison.OrdinalIgnoreCase))
                    desc = doc.RootElement;
                else
                    continue;

                try
                {
                    found = ParsePackage(desc, subDir, "user");
                }
                catch (Exception ex)
                {
                    // fail-open: invalid user package manifest is recorded in problems without crashing scan.
                    problems.Add($"{file}: {ex.Message}");
                }
            }
        }
        return rejected ? null : found;
    }

    public static string SanitizeFolderName(string id)
    {
        // Ids are already validated by ParsePackage; this is defence in depth for callers that pass raw strings.
        return IsSafeId(id) ? id : "pack_" + Guid.NewGuid().ToString("N")[..8];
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
