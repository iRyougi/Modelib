using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Modelib.Adapters;
using Modelib.Protocol;

namespace Modelib.Tests;

/// <summary>Minimal game-free adapter contract used to test real .NET DLL loading in <see cref="AdapterPluginLoader"/>.</summary>
public interface ITestPluginAdapter
{
    string Id { get; }
}

public sealed class ModAdapterPluginTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "modelib_adapter_tests_" + Guid.NewGuid().ToString("N"));

    public ModAdapterPluginTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); }
        catch (Exception) { }
    }

    private string MakeDir(params string[] parts)
    {
        string dir = Path.Combine(new[] { _tempRoot }.Concat(parts).ToArray());
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string EmitAdapterDll(
        string dllPath,
        string assemblyName,
        params (string TypeName, string AdapterId, bool ThrowInCtor)[] adapters)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dllPath)!);
        var ab = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule(assemblyName);
        ConstructorInfo objCtor = typeof(object).GetConstructor(Type.EmptyTypes)!;
        ConstructorInfo invOpCtor = typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) })!;
        MethodInfo idGetter = typeof(ITestPluginAdapter).GetProperty(nameof(ITestPluginAdapter.Id))!.GetGetMethod()!;

        foreach (var (typeName, adapterId, throwInCtor) in adapters)
        {
            TypeBuilder tb = mb.DefineType(
                typeName,
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object),
                new[] { typeof(ITestPluginAdapter) });

            ConstructorBuilder ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
            ILGenerator ctorIl = ctor.GetILGenerator();
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Call, objCtor);
            if (throwInCtor)
            {
                ctorIl.Emit(OpCodes.Ldstr, "boom:" + adapterId);
                ctorIl.Emit(OpCodes.Newobj, invOpCtor);
                ctorIl.Emit(OpCodes.Throw);
            }
            else
            {
                ctorIl.Emit(OpCodes.Ret);
            }

            MethodBuilder getId = tb.DefineMethod(
                "get_Id",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.NewSlot,
                typeof(string),
                Type.EmptyTypes);
            ILGenerator getIl = getId.GetILGenerator();
            getIl.Emit(OpCodes.Ldstr, adapterId);
            getIl.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(getId, idGetter);
            tb.CreateType();
        }

        if (adapters.Length == 0)
        {
            // Valid .NET assembly containing no ITestPluginAdapter types
            TypeBuilder empty = mb.DefineType("EmptyHelper", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
            empty.CreateType();
        }

        ab.Save(dllPath);
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();
    }

    private string BuildZip(string fileName, params (string EntryName, byte[] Content)[] entries)
    {
        string zipPath = Path.Combine(_tempRoot, fileName);
        using var z = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var e = z.CreateEntry(name);
            using var s = e.Open();
            s.Write(content, 0, content.Length);
        }
        return zipPath;
    }

    private sealed class TestPluginAlc : AssemblyLoadContext
    {
        public TestPluginAlc() : base("ModelibAdapterPluginTest", isCollectible: true) { }
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    [Fact]
    public void ParseAdapterAssemblies_AcceptsSingleAndList_Deduplicates_AndRejectsInvalidDeclarations()
    {
        string modDir = MakeDir("parse_mod");
        string aPath = Path.Combine(modDir, "adapter", "A.dll");
        string bPath = Path.Combine(modDir, "adapter", "B.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(aPath)!);
        File.WriteAllBytes(aPath, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(bPath, new byte[] { 4, 5, 6 });
        File.WriteAllText(Path.Combine(modDir, "adapter", "not_dll.txt"), "hi");

        using (var single = JsonDocument.Parse("""{"assembly":"adapter\\A.dll"}"""))
        {
            var specs = ModelPackValidator.ParseAdapterAssemblies(single.RootElement, modDir, "mod");
            Assert.Single(specs);
            Assert.Equal("adapter/A.dll", specs[0].RelativePath);
            Assert.Equal(Path.GetFullPath(aPath), specs[0].FullPath);
        }

        using (var both = JsonDocument.Parse("""{"assembly":"adapter/A.dll","assemblies":["adapter/A.dll","adapter/B.dll"]}"""))
        {
            var specs = ModelPackValidator.ParseAdapterAssemblies(both.RootElement, modDir, "mod");
            Assert.Equal(2, specs.Count);
            Assert.Equal(new[] { "adapter/A.dll", "adapter/B.dll" }, specs.Select(s => s.RelativePath).ToArray());
        }

        // Security boundary: user source MUST always be rejected
        using (var userDoc = JsonDocument.Parse("""{"assembly":"adapter/A.dll"}"""))
            Assert.Throws<ArgumentException>(() => ModelPackValidator.ParseAdapterAssemblies(userDoc.RootElement, modDir, "user"));

        // Invalid shapes, path traversal, rooted path, wrong extension, missing file
        string[] badJsons =
        {
            """[]""",
            """{}""",
            """{"assembly":""}""",
            """{"assembly":123}""",
            """{"assemblies":[]}""",
            """{"assemblies":["adapter/A.dll",""]}""",
            """{"assembly":"../outside.dll"}""",
            """{"assembly":"adapter/not_dll.txt"}""",
            """{"assembly":"adapter/Missing.dll"}""",
        };
        foreach (string bad in badJsons)
        {
            using var doc = JsonDocument.Parse(bad);
            Assert.Throws<ArgumentException>(() => ModelPackValidator.ParseAdapterAssemblies(doc.RootElement, modDir, "mod"));
        }

        string rootedJson = JsonSerializer.Serialize(new { assembly = Path.GetFullPath(aPath) });
        using (var rootedDoc = JsonDocument.Parse(rootedJson))
            Assert.Throws<ArgumentException>(() => ModelPackValidator.ParseAdapterAssemblies(rootedDoc.RootElement, modDir, "mod"));
    }

    [Fact]
    public void StageAndValidateUserArchive_RejectsModelibAdapterInManifestOrSidecarJson()
    {
        // Case 1: model.json itself declares modelib_adapter
        string zip1 = BuildZip("user_adapter_direct.modelpack",
            ("model.json", Encoding.UTF8.GetBytes("""
                {"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt",
                 "modelib_adapter":{"assembly":"a.dll"}}
                """)),
            ("m.pt", "pt"u8.ToArray()));
        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.StageAndValidateUserArchive(zip1, Path.Combine(_tempRoot, "stage1")));

        // Case 2: valid a_model.json + sidecar z_adapter.json carrying modelib_adapter (must not bypass via early break)
        string zip2 = BuildZip("user_adapter_sidecar.modelpack",
            ("model.json", Encoding.UTF8.GetBytes("""
                {"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}
                """)),
            ("z_adapter.json", Encoding.UTF8.GetBytes("""
                {"id":"sidecar","modelib_adapter":{"assembly":"a.dll"}}
                """)),
            ("m.pt", "pt"u8.ToArray()));
        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.StageAndValidateUserArchive(zip2, Path.Combine(_tempRoot, "stage2")));
    }

    [Fact]
    public void DiscoverModPlugins_SkipsSelfDir_OrdersDeterministically_AndFailsOpenOnBrokenJsonOrBadPath()
    {
        string selfDir = MakeDir("mods", "Modelib");
        File.WriteAllBytes(Path.Combine(selfDir, "Self.dll"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(selfDir, "Modelib.json"), """{"id":"Modelib","modelib_adapter":{"assembly":"Self.dll"}}""");

        string modB = MakeDir("mods", "Mod.B");
        File.WriteAllBytes(Path.Combine(modB, "b.dll"), new byte[] { 2 });
        File.WriteAllText(Path.Combine(modB, "Mod.B.json"), """{"id":"Mod.B","modelib_adapter":{"assembly":"b.dll"}}""");
        // Non-matching JSON and unrelated broken JSON should be ignored silently
        File.WriteAllText(Path.Combine(modB, "other.json"), """{"id":"Other","modelib_adapter":{"assembly":"missing.dll"}}""");
        File.WriteAllText(Path.Combine(modB, "notes.json"), "{not-valid-json");

        string modA = MakeDir("mods", "Mod.A");
        string subA = MakeDir("mods", "Mod.A", "sub");
        File.WriteAllBytes(Path.Combine(subA, "a.dll"), new byte[] { 3 });
        File.WriteAllText(Path.Combine(modA, "Mod.A.json"), """{"id":"Mod.A","modelib_adapter":{"assembly":"sub/a.dll"}}""");

        string modBadJson = MakeDir("mods", "Mod.BadJson");
        File.WriteAllText(Path.Combine(modBadJson, "Mod.BadJson.json"), "{broken");

        string modBadPath = MakeDir("mods", "Mod.BadPath");
        File.WriteAllText(Path.Combine(modBadPath, "Mod.BadPath.json"), """{"id":"Mod.BadPath","modelib_adapter":{"assembly":"../escape.dll"}}""");

        var problems = new List<string>();
        var mods = new[]
        {
            new AdapterPluginLoader.ModDir("Mod.B", modB),
            new AdapterPluginLoader.ModDir("Modelib", selfDir),
            new AdapterPluginLoader.ModDir("Mod.BadPath", modBadPath),
            new AdapterPluginLoader.ModDir("Mod.A", modA),
            new AdapterPluginLoader.ModDir("Mod.BadJson", modBadJson),
        };

        var discovered = AdapterPluginLoader.DiscoverModPlugins(mods, selfDir, problems);
        Assert.Equal(2, discovered.Count);
        Assert.Equal("mod:Mod.A/sub/a.dll", discovered[0].SourceLabel);
        Assert.Equal("mod:Mod.B/b.dll", discovered[1].SourceLabel);
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("Mod.BadJson/Mod.BadJson.json", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Mod.BadPath/Mod.BadPath.json", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadAll_LoadsLocalAndModDlls_EnforcesCompetitionSha256_HandlesDuplicatesAndFailOpenErrors()
    {
        string localPluginDir = MakeDir("self", "adapters");
        string localDll = Path.Combine(localPluginDir, "LocalPlugin.dll");
        string localSha = EmitAdapterDll(localDll, "LocalPluginAsm", ("LocalAdapter", "local.one", false));

        string modGoodDir = MakeDir("mods", "Mod.Good");
        string modGoodDll = Path.Combine(modGoodDir, "adapter", "ModGood.dll");
        string modGoodSha = EmitAdapterDll(modGoodDll, "ModGoodAsm",
            ("GoodAdapter", "mod.good", false),
            ("DupAdapter", "local.one", false),        // collides with local.one -> must skip & record problem
            ("BrokenCtorAdapter", "mod.boom", true));  // ctor throws -> fail-open, GoodAdapter still loads
        File.WriteAllText(Path.Combine(modGoodDir, "Mod.Good.json"),
            """{"id":"Mod.Good","modelib_adapter":{"assembly":"adapter/ModGood.dll"}}""");

        string modEmptyDir = MakeDir("mods", "Mod.Empty");
        string modEmptyDll = Path.Combine(modEmptyDir, "Empty.dll");
        string modEmptySha = EmitAdapterDll(modEmptyDll, "ModEmptyAsm");
        File.WriteAllText(Path.Combine(modEmptyDir, "Mod.Empty.json"),
            """{"id":"Mod.Empty","modelib_adapter":{"assembly":"Empty.dll"}}""");

        string modCorruptDir = MakeDir("mods", "Mod.Corrupt");
        string modCorruptDll = Path.Combine(modCorruptDir, "Corrupt.dll");
        File.WriteAllBytes(modCorruptDll, Encoding.UTF8.GetBytes("not a valid PE assembly"));
        File.WriteAllText(Path.Combine(modCorruptDir, "Mod.Corrupt.json"),
            """{"id":"Mod.Corrupt","modelib_adapter":{"assembly":"Corrupt.dll"}}""");

        var mods = new[]
        {
            new AdapterPluginLoader.ModDir("Mod.Good", modGoodDir),
            new AdapterPluginLoader.ModDir("Mod.Empty", modEmptyDir),
            new AdapterPluginLoader.ModDir("Mod.Corrupt", modCorruptDir),
        };

        // 1. Normal mode: local + modGood load, duplicate & throwing ctor & empty & corrupt fail open into problems
        var entries = new Dictionary<string, (ITestPluginAdapter Adapter, string Source, string Sha)>(StringComparer.Ordinal);
        var problems = new List<string>();
        var alc1 = new TestPluginAlc();
        try
        {
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir,
                mods,
                Path.GetDirectoryName(localPluginDir),
                alc1,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, src, sha) =>
                {
                    if (entries.ContainsKey(a.Id))
                    {
                        problems.Add($"{src}: 适配器 id \"{a.Id}\" 重复，已跳过");
                        return false;
                    }
                    entries[a.Id] = (a, src, sha);
                    return true;
                },
                problems);

            Assert.Equal(2, entries.Count);
            Assert.Equal("plugin:LocalPlugin.dll", entries["local.one"].Source);
            Assert.Equal(localSha, entries["local.one"].Sha);
            Assert.Equal("mod:Mod.Good/adapter/ModGood.dll", entries["mod.good"].Source);
            Assert.Equal(modGoodSha, entries["mod.good"].Sha);

            Assert.Contains(problems, p => p.Contains("mod:Mod.Good/adapter/ModGood.dll", StringComparison.Ordinal) && p.Contains("重复", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("BrokenCtorAdapter", StringComparison.Ordinal) && p.Contains("boom:mod.boom", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("mod:Mod.Empty/Empty.dll", StringComparison.Ordinal) && p.Contains("没有找到", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("mod:Mod.Corrupt/Corrupt.dll", StringComparison.Ordinal) && p.Contains("加载失败", StringComparison.Ordinal));
        }
        finally
        {
            alc1.Unload();
        }

        // 2. Competition mode: ONLY modGoodSha allow-listed -> local & empty & corrupt blocked by SHA-256, modGood loads
        var compEntries = new Dictionary<string, (ITestPluginAdapter Adapter, string Source, string Sha)>(StringComparer.Ordinal);
        var compProblems = new List<string>();
        var allowed = AdapterPluginLoader.ParseAllowList($"  {modGoodSha.ToUpperInvariant()} ,  ");
        var alc2 = new TestPluginAlc();
        try
        {
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir,
                mods,
                Path.GetDirectoryName(localPluginDir),
                alc2,
                competition: true,
                allowedSha256: allowed,
                tryAddAdapter: (a, src, sha) =>
                {
                    if (compEntries.ContainsKey(a.Id))
                    {
                        compProblems.Add($"{src}: 适配器 id \"{a.Id}\" 重复，已跳过");
                        return false;
                    }
                    compEntries[a.Id] = (a, src, sha);
                    return true;
                },
                compProblems);

            // Both GoodAdapter and DupAdapter ("local.one") load from Mod.Good because LocalPlugin was blocked!
            Assert.Equal(2, compEntries.Count);
            Assert.Equal("mod:Mod.Good/adapter/ModGood.dll", compEntries["mod.good"].Source);
            Assert.Equal("mod:Mod.Good/adapter/ModGood.dll", compEntries["local.one"].Source);
            Assert.Contains(compProblems, p => p.Contains("LocalPlugin.dll", StringComparison.Ordinal) && p.Contains(localSha, StringComparison.Ordinal) && p.Contains("白名单", StringComparison.Ordinal));
            Assert.Contains(compProblems, p => p.Contains("mod:Mod.Empty/Empty.dll", StringComparison.Ordinal) && p.Contains(modEmptySha, StringComparison.Ordinal) && p.Contains("白名单", StringComparison.Ordinal));
            Assert.Contains(compProblems, p => p.Contains("mod:Mod.Corrupt/Corrupt.dll", StringComparison.Ordinal) && p.Contains("白名单", StringComparison.Ordinal));
        }
        finally
        {
            alc2.Unload();
        }

        // 3. Missing local adapters/ directory (typical Workshop install): mod plugins still discover and load cleanly
        var noLocalEntries = new Dictionary<string, string>(StringComparer.Ordinal);
        var noLocalProblems = new List<string>();
        var alc3 = new TestPluginAlc();
        try
        {
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                Path.Combine(_tempRoot, "does_not_exist", "adapters"),
                new[] { new AdapterPluginLoader.ModDir("Mod.Good", modGoodDir) },
                selfModDir: null,
                alc3,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, src, _) => noLocalEntries.TryAdd(a.Id, src),
                noLocalProblems);

            Assert.Equal("mod:Mod.Good/adapter/ModGood.dll", noLocalEntries["mod.good"]);
            Assert.Equal("mod:Mod.Good/adapter/ModGood.dll", noLocalEntries["local.one"]);
        }
        finally
        {
            alc3.Unload();
        }
    }

    [Fact]
    public void ResolveContainedPath_EnforcesCaseSensitivityAndBlocksJunctionOrSymlinkEscape()
    {
        // 1. Case-sensitive containment (Linux behavior tested deterministically on all OSes via internal overload)
        string modA = MakeDir("case_root", "ModA");
        string modALower = MakeDir("case_root", "moda");
        File.WriteAllBytes(Path.Combine(modALower, "x.dll"), new byte[] { 1 });
        string insideFile = Path.Combine(modA, "sub", "ok.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(insideFile)!);
        File.WriteAllBytes(insideFile, new byte[] { 2 });

        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.ResolveContainedPath(modA, "../moda/x.dll", "modelib_adapter", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.ResolveContainedPath(modA, "../ModA_sibling/x.dll", "modelib_adapter", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Path.GetFullPath(insideFile),
            ModelPackValidator.ResolveContainedPath(modA, "sub/ok.dll", "modelib_adapter", StringComparison.Ordinal));

        // 2. Real directory junction (Windows, no admin required) or symlink (Unix) pointing outside baseDir
        string outsideDir = MakeDir("outside_target");
        File.WriteAllBytes(Path.Combine(outsideDir, "evil.dll"), new byte[] { 9 });
        string escapeLink = Path.Combine(modA, "junc_escape");
        string realInner = MakeDir("case_root", "ModA", "real_inner");
        File.WriteAllBytes(Path.Combine(realInner, "safe.dll"), new byte[] { 7 });
        string innerLink = Path.Combine(modA, "junc_inner");

        try
        {
            bool createdEscape = TryCreateDirectoryLink(escapeLink, outsideDir);
            bool createdInner = TryCreateDirectoryLink(innerLink, realInner);
            Assert.True(createdEscape, "Expected to create directory junction/symlink for escape test");

            Assert.Throws<ArgumentException>(() =>
                ModelPackValidator.ResolveContainedPath(modA, "junc_escape/evil.dll", "modelib_adapter"));
            Assert.Throws<ArgumentException>(() =>
                ModelPackValidator.ResolveContainedPath(modA, "junc_escape/nested/future.dll", "modelib_adapter"));

            using var escapeDoc = JsonDocument.Parse("""{"assembly":"junc_escape/evil.dll"}""");
            Assert.Throws<ArgumentException>(() =>
                ModelPackValidator.ParseAdapterAssemblies(escapeDoc.RootElement, modA, "mod"));

            if (createdInner)
            {
                // A link whose physical target stays inside baseDir remains permitted
                string resolvedInner = ModelPackValidator.ResolveContainedPath(modA, "junc_inner/safe.dll", "modelib_adapter");
                Assert.EndsWith("safe.dll", resolvedInner, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (Directory.Exists(escapeLink)) Directory.Delete(escapeLink, recursive: false);
            if (Directory.Exists(innerLink)) Directory.Delete(innerLink, recursive: false);
        }
    }

    [Fact]
    public void LoadAll_FailOpenOnDirectoryEnumerationExceptions()
    {
        string localPluginDir = MakeDir("enum_fail", "adapters");
        string badModDir = MakeDir("enum_fail", "mods", "Mod.Unreadable");
        string goodModDir = MakeDir("enum_fail", "mods", "Mod.Healthy");
        string goodDll = Path.Combine(goodModDir, "Healthy.dll");
        EmitAdapterDll(goodDll, "HealthyEnumAsm", ("HealthyAdapter", "mod.healthy", false));
        File.WriteAllText(Path.Combine(goodModDir, "Mod.Healthy.json"),
            """{"id":"Mod.Healthy","modelib_adapter":{"assembly":"Healthy.dll"}}""");

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<string>();
        var alc = new TestPluginAlc();
        try
        {
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir,
                new[]
                {
                    new AdapterPluginLoader.ModDir("Mod.Unreadable", badModDir),
                    new AdapterPluginLoader.ModDir("Mod.Healthy", goodModDir),
                },
                selfModDir: null,
                alc,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, src, _) => entries.TryAdd(a.Id, src),
                problems,
                getFiles: (dir, pattern) =>
                {
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(localPluginDir), StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("simulated denied adapters dir");
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(badModDir), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("simulated vanished mod dir");
                    return Directory.GetFiles(dir, pattern);
                });

            Assert.Single(entries);
            Assert.Equal("mod:Mod.Healthy/Healthy.dll", entries["mod.healthy"]);
            Assert.Contains(problems, p => p.Contains("扫描插件目录失败", StringComparison.Ordinal) && p.Contains("UnauthorizedAccessException", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("mod:Mod.Unreadable", StringComparison.Ordinal) && p.Contains("IOException", StringComparison.Ordinal));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void LoadAll_IncrementalDiscovery_LoadsLateModWithoutDisturbingExistingAdapters()
    {
        string earlyDir = MakeDir("inc", "Mod.Early");
        string earlyDll = Path.Combine(earlyDir, "Early.dll");
        EmitAdapterDll(earlyDll, "EarlyIncAsm", ("EarlyAdapter", "mod.early", false));
        File.WriteAllText(Path.Combine(earlyDir, "Mod.Early.json"),
            """{"id":"Mod.Early","modelib_adapter":{"assembly":"Early.dll"}}""");

        string lateDir = MakeDir("inc", "Mod.Late");
        string lateDll = Path.Combine(lateDir, "Late.dll");
        EmitAdapterDll(lateDll, "LateIncAsm", ("LateAdapter", "mod.late", false));
        File.WriteAllText(Path.Combine(lateDir, "Mod.Late.json"),
            """{"id":"Mod.Late","modelib_adapter":{"assembly":"Late.dll"}}""");

        var state = new AdapterPluginLoader.ScanState();
        var entries = new Dictionary<string, ITestPluginAdapter>(StringComparer.Ordinal);
        var problems = new List<string>();
        int scanCalls = 0;
        var alc = new TestPluginAlc();
        try
        {
            Func<string, string, string[]> countingGetFiles = (dir, pattern) =>
            {
                scanCalls++;
                return Directory.GetFiles(dir, pattern);
            };

            // Pass 1: early read before Mod.Late finishes loading
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir: null,
                new[] { new AdapterPluginLoader.ModDir("Mod.Early", earlyDir) },
                selfModDir: null,
                alc,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, _, _) => entries.TryAdd(a.Id, a),
                problems,
                state: state,
                getFiles: countingGetFiles);

            Assert.Single(entries);
            Assert.True(entries.ContainsKey("mod.early"));
            ITestPluginAdapter earlyInstance = entries["mod.early"];
            Assert.Equal(1, scanCalls);

            // Pass 2: repeated read with no new mods performs zero directory scans
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir: null,
                new[] { new AdapterPluginLoader.ModDir("Mod.Early", earlyDir) },
                selfModDir: null,
                alc,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, _, _) => entries.TryAdd(a.Id, a),
                problems,
                state: state,
                getFiles: countingGetFiles);

            Assert.Equal(1, scanCalls);
            Assert.Empty(problems);

            // Pass 3: Mod.Late finishes loading -> incrementally discovered without touching earlyInstance
            AdapterPluginLoader.LoadAll<ITestPluginAdapter>(
                localPluginDir: null,
                new[]
                {
                    new AdapterPluginLoader.ModDir("Mod.Early", earlyDir),
                    new AdapterPluginLoader.ModDir("Mod.Late", lateDir),
                },
                selfModDir: null,
                alc,
                competition: false,
                allowedSha256: new HashSet<string>(StringComparer.Ordinal),
                tryAddAdapter: (a, _, _) => entries.TryAdd(a.Id, a),
                problems,
                state: state,
                getFiles: countingGetFiles);

            Assert.Equal(2, scanCalls);
            Assert.Equal(2, entries.Count);
            Assert.Same(earlyInstance, entries["mod.early"]);
            Assert.True(entries.ContainsKey("mod.late"));
            Assert.Empty(problems);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void ParseUserDirectoryPack_RejectsModelibAdapterInManifestOrSidecarJson()
    {
        // 1. Direct modelib_adapter in model.json
        string directDir = MakeDir("user_models", "bad_direct");
        File.WriteAllText(Path.Combine(directDir, "model.json"),
            """{"id":"u1","name":"U1","version":"1","roles":["play"],"runtime":"rt","weights":"w.pt","modelib_adapter":{"assembly":"a.dll"}}""");
        var probs1 = new List<string>();
        Assert.Null(ModelPackValidator.ParseUserDirectoryPack(directDir, probs1));
        Assert.Contains(probs1, p => p.Contains("观测适配器插件", StringComparison.Ordinal));

        // 2. Valid pure weight model.json + sidecar json declaring modelib_adapter
        string sidecarDir = MakeDir("user_models", "bad_sidecar");
        File.WriteAllText(Path.Combine(sidecarDir, "model.json"),
            """{"id":"u2","name":"U2","version":"1","roles":["play"],"runtime":"rt","weights":"w.pt"}""");
        File.WriteAllText(Path.Combine(sidecarDir, "extra.json"),
            """{"id":"extra","modelib_adapter":{"assembly":"a.dll"}}""");
        var probs2 = new List<string>();
        Assert.Null(ModelPackValidator.ParseUserDirectoryPack(sidecarDir, probs2));
        Assert.Contains(probs2, p => p.Contains("观测适配器插件", StringComparison.Ordinal));

        // 3. Clean pure weight pack succeeds
        string cleanDir = MakeDir("user_models", "good_pack");
        File.WriteAllText(Path.Combine(cleanDir, "model.json"),
            """{"id":"u3","name":"U3","version":"1","roles":["play"],"runtime":"rt","weights":"w.pt"}""");
        var probs3 = new List<string>();
        var parsed = ModelPackValidator.ParseUserDirectoryPack(cleanDir, probs3);
        Assert.NotNull(parsed);
        Assert.Equal("u3", parsed!.Id);
        Assert.Empty(probs3);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // Directory junctions (`mklink /J`) require no administrator privileges on Windows.
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            proc?.WaitForExit(5000);
            return proc is { ExitCode: 0 } && Directory.Exists(linkPath);
        }
        Directory.CreateSymbolicLink(linkPath, targetPath);
        return Directory.Exists(linkPath);
    }
}
