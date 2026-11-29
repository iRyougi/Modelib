using System.Runtime.InteropServices;

namespace Modelib;

/// <summary>
/// Pure isolation path validator with zero dependency on game or Godot assemblies.
/// Verifies platform layout, required environment variables, and segment-by-segment physical paths
/// (expanding symlinks/junctions before applying '..', rejecting root symlink migration, and failing closed on
/// any permission or I/O error) for every write target and its parent directory before any disk mutation occurs.
///
/// Supported layouts:
/// - macOS: POSIX absolute paths, case-sensitive comparison of resolved names; the isolation home variable is
///   <c>HOME</c> (Godot resolves <c>user://</c> under <c>$HOME/Library/Application Support</c>).
/// - Windows: drive-absolute paths (<c>C:\...</c> or <c>C:/...</c>), case-insensitive comparison; the isolation
///   home variable is <c>APPDATA</c> (Godot resolves <c>user://</c> under <c>%APPDATA%</c>). UNC, device
///   (<c>\\?\</c>), alternate-data-stream and Win32-normalized segments (trailing dot/space) are rejected.
/// </summary>
public static class IsolationGuard
{
    public const string MacOsPlatform = "macos";
    public const string WindowsPlatform = "windows";
    public const string IsolatedHomeSuffix = "/.local/share/sls2/live/home";
    private const int MaxSymlinkDepth = 40;
    private static readonly char[] WindowsInvalidSegmentChars = { ':', '<', '>', '"', '|', '?', '*' };

    public static string CurrentPlatformId()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return MacOsPlatform;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return WindowsPlatform;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return "linux";
        return "unknown";
    }

    /// <summary>Environment variable that Godot uses to locate <c>user://</c> on the current platform.</summary>
    public static string IsolationHomeEnvVarName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "APPDATA" : "HOME";

    public static string? ReadIsolationHomeEnv() =>
        Environment.GetEnvironmentVariable(IsolationHomeEnvVarName);

    /// <summary>String comparison for resolved physical paths on the current platform.</summary>
    public static StringComparison CurrentPathComparison =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string? GetDefaultTrustedRootForCurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            string userName = Environment.UserName;
            if (string.IsNullOrWhiteSpace(userName))
                return null;

            return Path.Combine("/Users", userName, ".local", "share", "sls2", "live", "home");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Known-folder lookup (FOLDERID_Profile), not the USERPROFILE variable, so a child environment cannot move it.
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(profile))
                return null;

            return Path.Combine(profile, ".local", "share", "sls2", "live", "home");
        }

        return null;
    }

    public static string[] ExpandSaveFileVariants(string baseFilePath)
    {
        if (string.IsNullOrWhiteSpace(baseFilePath))
            throw new ArgumentException("存档基础路径不能为空。", nameof(baseFilePath));

        return new[]
        {
            baseFilePath,
            baseFilePath + ".tmp",
            baseFilePath + ".backup",
            baseFilePath + ".backup.tmp",
        };
    }

    public static bool EvaluateWriteTarget(
        string? targetPath,
        string? platform,
        string? trustedRoot,
        string? expectedHomeEnv,
        string? homeEnv,
        out string reason)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            reason = "写入目标路径为空。";
            return false;
        }

        return EvaluateWriteTargets(new[] { targetPath }, platform, trustedRoot, expectedHomeEnv, homeEnv, out reason);
    }

    /// <param name="homeEnv">Value of the isolation home variable (<c>HOME</c> on macOS, <c>APPDATA</c> on Windows).</param>
    public static bool EvaluateWriteTargets(
        IReadOnlyList<string>? targetPaths,
        string? platform,
        string? trustedRoot,
        string? expectedHomeEnv,
        string? homeEnv,
        out string reason)
    {
        if (!TryGetFlavor(platform, out bool windows))
        {
            reason = $"平台布局未定义或不受支持: {platform ?? "<null>"}";
            return false;
        }

        string homeVar = windows ? "APPDATA" : "HOME";
        StringComparison cmp = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (string.IsNullOrWhiteSpace(expectedHomeEnv) || string.IsNullOrWhiteSpace(homeEnv))
        {
            reason = $"隔离环境变量缺失（必须同时设置非空的 {homeVar} 与 MODELIB_EXPECTED_HOME）。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(trustedRoot))
        {
            reason = "可信隔离根目录为空。";
            return false;
        }

        if (!TryResolve(trustedRoot, windows, disallowAnySymlink: true, out string physRoot, out string rootErr))
        {
            reason = $"可信隔离根目录物理路径校验未通过（可能存在符号链接偏移或权限错误）: {rootErr}";
            return false;
        }

        if (!Directory.Exists(physRoot))
        {
            reason = "可信隔离根目录在磁盘上不存在。";
            return false;
        }

        string normRoot = NormalizeSlashes(physRoot);
        if (!normRoot.EndsWith(IsolatedHomeSuffix, cmp))
        {
            reason = "可信隔离根目录不符合固定隔离后缀 ~/.local/share/sls2/live/home。";
            return false;
        }

        if (!string.Equals(NormalizeSlashes(trustedRoot), normRoot, StringComparison.OrdinalIgnoreCase))
        {
            reason = "可信隔离根目录发生偏移，拒绝写入。";
            return false;
        }

        if (!TryResolve(expectedHomeEnv, windows, disallowAnySymlink: false, out string physExpected, out string expErr))
        {
            reason = $"无法解析 MODELIB_EXPECTED_HOME 物理路径: {expErr}";
            return false;
        }

        if (!TryResolve(homeEnv, windows, disallowAnySymlink: false, out string physHome, out string homeErr))
        {
            reason = $"无法解析 {homeVar} 物理路径: {homeErr}";
            return false;
        }

        if (!string.Equals(NormalizeSlashes(physExpected), normRoot, cmp))
        {
            reason = "MODELIB_EXPECTED_HOME 解析后的物理路径与可信隔离根不一致。";
            return false;
        }

        if (!string.Equals(NormalizeSlashes(physHome), normRoot, cmp))
        {
            reason = $"{homeVar} 解析后的物理路径与可信隔离根不一致。";
            return false;
        }

        if (targetPaths == null || targetPaths.Count == 0)
        {
            reason = "未提供任何待核验的写入目标路径。";
            return false;
        }

        string rootPrefix = normRoot + "/";
        foreach (string? rawTarget in targetPaths)
        {
            if (string.IsNullOrWhiteSpace(rawTarget))
            {
                reason = "待核验的写入目标路径包含空值。";
                return false;
            }

            if (!IsAbsolute(rawTarget, windows))
            {
                reason = "写入目标路径必须为绝对路径。";
                return false;
            }

            if (!TrySplitRawParent(rawTarget, windows, out string rawParent, out string splitErr))
            {
                reason = $"写入目标缺少有效的父目录: {splitErr}";
                return false;
            }

            if (!TryResolve(rawParent, windows, disallowAnySymlink: false, out string physRawParent, out string parentErr))
            {
                reason = $"无法解析目标父目录物理路径: {parentErr}";
                return false;
            }

            string normRawParent = NormalizeSlashes(physRawParent);
            if (!IsInsideOrEqual(normRawParent, normRoot, rootPrefix, cmp))
            {
                reason = "目标父目录解析符号链接后不在可信隔离根之内。";
                return false;
            }

            if (!TryResolve(rawTarget, windows, disallowAnySymlink: false, out string physTarget, out string targetErr))
            {
                reason = $"无法解析写入目标物理路径: {targetErr}";
                return false;
            }

            string normTarget = NormalizeSlashes(physTarget);
            if (!normTarget.StartsWith(rootPrefix, cmp) || normTarget.Length <= rootPrefix.Length)
            {
                reason = "写入目标解析符号链接后不在可信隔离根之内。";
                return false;
            }

            string? physTargetParent = Path.GetDirectoryName(physTarget);
            if (string.IsNullOrWhiteSpace(physTargetParent))
            {
                reason = "写入目标物理路径缺少父目录。";
                return false;
            }

            string normTargetParent = NormalizeSlashes(physTargetParent);
            if (!IsInsideOrEqual(normTargetParent, normRoot, rootPrefix, cmp))
            {
                reason = "写入目标物理父目录不在可信隔离根之内。";
                return false;
            }
        }

        reason = "ok";
        return true;
    }

    /// <summary>Resolves <paramref name="rawPath"/> with the current platform's path rules.</summary>
    public static bool TryResolvePhysicalPath(
        string? rawPath,
        out string physicalPath,
        out string error,
        bool disallowAnySymlink = false)
    {
        bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        return TryResolve(rawPath, windows, disallowAnySymlink, out physicalPath, out error);
    }

    private static bool TryResolve(
        string? rawPath,
        bool windows,
        bool disallowAnySymlink,
        out string physicalPath,
        out string error)
    {
        physicalPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "路径为空";
            return false;
        }

        if (!IsAbsolute(rawPath, windows))
        {
            error = "不是绝对路径";
            return false;
        }

        return TryResolveSegments(rawPath, windows, 0, disallowAnySymlink, out physicalPath, out error);
    }

    private static bool TryResolveSegments(
        string rawPath,
        bool windows,
        int depth,
        bool disallowAnySymlink,
        out string physicalPath,
        out string error)
    {
        physicalPath = string.Empty;
        if (depth > MaxSymlinkDepth)
        {
            error = "符号链接嵌套层级超过上限";
            return false;
        }

        if (rawPath.Contains('\0') || (!windows && rawPath.Contains('\\')))
        {
            error = "路径包含非法字符";
            return false;
        }

        string root;
        string rest;
        if (windows)
        {
            string p = rawPath.Replace('\\', '/');
            root = char.ToUpperInvariant(p[0]) + ":/";
            rest = p[3..];
        }
        else
        {
            root = "/";
            rest = rawPath;
        }

        string[] segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        bool nonexistentTail = false;

        foreach (string seg in segments)
        {
            if (seg == ".")
                continue;

            if (windows && !IsSafeWindowsSegment(seg))
            {
                error = $"路径段不安全（Win32 规范化可能改变含义）: {seg}";
                return false;
            }

            if (seg == "..")
            {
                if (nonexistentTail)
                {
                    error = "不存在的路径段之后不允许使用 '..'";
                    return false;
                }

                current = ParentOf(current, root);
                continue;
            }

            string candidate = JoinSegment(current, seg);
            if (nonexistentTail)
            {
                current = candidate;
                continue;
            }

            if (!TryInspectSegment(current, seg, out bool exists, out string matchedEntry, out string? linkTarget, out error))
                return false;

            if (!exists)
            {
                nonexistentTail = true;
                current = candidate;
                continue;
            }

            if (linkTarget != null)
            {
                if (disallowAnySymlink)
                {
                    error = $"路径包含不允许的符号链接: {matchedEntry}";
                    return false;
                }

                if (!TryBuildLinkTargetPath(linkTarget, current, root, windows, out string nextRaw, out error))
                    return false;
                if (!TryResolveSegments(nextRaw, windows, depth + 1, disallowAnySymlink: false, out current, out error))
                    return false;
                continue;
            }

            current = windows ? matchedEntry.Replace('\\', '/') : matchedEntry;
        }

        physicalPath = current.Length > root.Length ? current.TrimEnd('/') : root;
        error = string.Empty;
        return true;
    }

    private static string JoinSegment(string current, string seg) =>
        current.EndsWith('/') ? current + seg : current + "/" + seg;

    private static string ParentOf(string current, string root)
    {
        if (current.Length <= root.Length)
            return root;
        string trimmed = current.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        return idx < root.Length ? root : trimmed[..idx];
    }

    private static bool TryBuildLinkTargetPath(
        string linkTarget,
        string current,
        string root,
        bool windows,
        out string nextRaw,
        out string error)
    {
        nextRaw = string.Empty;
        error = string.Empty;
        if (!windows)
        {
            nextRaw = linkTarget.StartsWith('/') ? linkTarget : JoinSegment(current, linkTarget);
            return true;
        }

        string t = linkTarget;
        // Junction/symlink substitute names may carry an NT or Win32 device prefix in front of a drive path.
        // After a device prefix only a drive-absolute path is accepted: \??\UNC\..., \??\Volume{GUID}\...,
        // GLOBALROOT and other device forms would otherwise look like a relative name and fail open.
        foreach (string prefix in new[] { @"\??\", @"\\?\", @"\\.\" })
        {
            if (t.StartsWith(prefix, StringComparison.Ordinal))
            {
                t = t[prefix.Length..];
                if (!IsAbsolute(t, windows: true))
                {
                    error = $"符号链接指向非盘符设备路径，拒绝: {linkTarget}";
                    return false;
                }
                break;
            }
        }

        if (t.StartsWith(@"\\", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal))
        {
            error = $"符号链接指向网络或设备路径，拒绝: {linkTarget}";
            return false;
        }

        if (IsAbsolute(t, windows: true))
        {
            nextRaw = t;
            return true;
        }

        if (t.Length >= 2 && t[1] == ':')
        {
            error = $"符号链接指向驱动器相对路径，拒绝: {linkTarget}";
            return false;
        }

        string rel = t.Replace('\\', '/');
        nextRaw = rel.StartsWith('/') ? root + rel.TrimStart('/') : JoinSegment(current, rel);
        return true;
    }

    /// <summary>
    /// Inspects a single segment inside an existing physical parent directory without silently swallowing
    /// permission or I/O errors.
    /// </summary>
    private static bool TryInspectSegment(
        string physicalParent,
        string entryName,
        out bool exists,
        out string matchedEntry,
        out string? linkTarget,
        out string error)
    {
        exists = false;
        matchedEntry = string.Empty;
        linkTarget = null;
        error = string.Empty;

        try
        {
            if (File.Exists(physicalParent))
            {
                error = $"父路径不是目录: {physicalParent}";
                return false;
            }

            if (!Directory.Exists(physicalParent))
                return true;

            string? exactMatch = null;
            string? ciMatch = null;
            foreach (string fullEntry in Directory.EnumerateFileSystemEntries(physicalParent))
            {
                string name = Path.GetFileName(fullEntry);
                if (string.Equals(name, entryName, StringComparison.Ordinal))
                {
                    exactMatch = fullEntry;
                    break;
                }
                if (ciMatch == null && string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase))
                {
                    ciMatch = fullEntry;
                }
            }

            string? found = exactMatch ?? ciMatch;
            if (found == null)
                return true;

            exists = true;
            matchedEntry = found;

            var fi = new FileInfo(found);
            if (fi.LinkTarget != null)
            {
                linkTarget = fi.LinkTarget;
                return true;
            }

            var di = new DirectoryInfo(found);
            if (di.LinkTarget != null)
            {
                linkTarget = di.LinkTarget;
                return true;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool TrySplitRawParent(string rawPath, bool windows, out string rawParent, out string error)
    {
        rawParent = string.Empty;
        error = string.Empty;
        string p = windows ? rawPath.Replace('\\', '/') : rawPath;
        string root = windows ? p[..3] : "/";
        string trimmed = p.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length < root.Length)
        {
            error = "根路径没有父目录";
            return false;
        }

        int idx = trimmed.LastIndexOf('/');
        rawParent = idx < root.Length ? root : trimmed[..idx];
        return true;
    }

    private static bool IsAbsolute(string path, bool windows)
    {
        if (!windows)
            return path.Length > 0 && path[0] == '/' && !path.Contains('\\');

        // Drive-absolute only: "C:\..." or "C:/...". UNC, device and drive-relative forms are refused.
        return path.Length >= 3
               && char.IsAsciiLetter(path[0])
               && path[1] == ':'
               && (path[2] == '\\' || path[2] == '/');
    }

    private static bool IsSafeWindowsSegment(string seg)
    {
        if (seg == "..")
            return true;
        if (seg.IndexOfAny(WindowsInvalidSegmentChars) >= 0)
            return false;
        // Win32 strips trailing dots and spaces ("..." / ".. " would collapse to another name).
        if (seg.EndsWith('.') || seg.EndsWith(' '))
            return false;
        // 8.3 short-name aliases (e.g. LONGNA~1) are invisible to directory enumeration and could alias a link.
        if (ShortNameAlias.IsMatch(seg))
            return false;
        // Reserved device names open a device instead of a file, with or without an extension.
        return !ReservedDeviceName.IsMatch(seg);
    }

    private static readonly System.Text.RegularExpressions.Regex ShortNameAlias =
        new(@"~\d", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex ReservedDeviceName =
        new(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)(\..*)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool TryGetFlavor(string? platform, out bool windows)
    {
        windows = string.Equals(platform, WindowsPlatform, StringComparison.OrdinalIgnoreCase);
        return windows
               || string.Equals(platform, MacOsPlatform, StringComparison.OrdinalIgnoreCase)
               || string.Equals(platform, "osx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInsideOrEqual(string normCandidate, string normRoot, string rootPrefix, StringComparison cmp) =>
        string.Equals(normCandidate, normRoot, cmp)
        || (normCandidate.StartsWith(rootPrefix, cmp) && normCandidate.Length > rootPrefix.Length);

    private static string NormalizeSlashes(string path)
    {
        string s = path.Replace('\\', '/');
        bool driveRoot = s.Length == 3 && s[1] == ':' && s[2] == '/';
        return s.Length > 1 && !driveRoot ? s.TrimEnd('/') : s;
    }
}
