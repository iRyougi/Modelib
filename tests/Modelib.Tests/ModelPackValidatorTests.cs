using System.IO.Compression;
using System.Text.Json;
using Modelib.Protocol;

namespace Modelib.Tests;

public sealed class ModelPackValidatorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ModelibTests_" + Guid.NewGuid().ToString("N"));

    public ModelPackValidatorTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); }
        catch { /* temp cleanup */ }
    }

    private string BuildZip(string name, params (string entryName, byte[] content)[] entries)
    {
        string path = Path.Combine(_tempRoot, name);
        using var fs = File.Create(path);
        using var zf = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            var e = zf.CreateEntry(entryName);
            using var s = e.Open();
            s.Write(content, 0, content.Length);
        }
        return path;
    }

    [Fact]
    public void StageAndCommit_AcceptsPureWeightPack_UnwrapsSingleDir_AndOverwritesCleanly()
    {
        byte[] manifest1 = """
            {
              "id": "demo.silent",
              "name": "Demo Silent",
              "version": "1.0.0",
              "roles": ["play", "advise"],
              "runtime": "alphadefect-torch",
              "weights": "weights/model.pt",
              "characters": ["SILENT"],
              "meta": {"winrate": 0.45}
            }
            """u8.ToArray();
        string zip1 = BuildZip("v1.modelpack",
            ("outer_folder/model.json", manifest1),
            ("outer_folder/weights/model.pt", "pt-v1"u8.ToArray()),
            ("outer_folder/LICENSE", "MIT"u8.ToArray()));

        string userModels = Path.Combine(_tempRoot, "models");
        var staged1 = ModelPackValidator.StageAndValidateUserArchive(zip1, Path.Combine(_tempRoot, "stage1"));
        Assert.Equal("demo.silent", staged1.Id);
        string installed = ModelPackValidator.CommitStagedPack(staged1, userModels);
        Assert.Equal("pt-v1", File.ReadAllText(Path.Combine(installed, "weights", "model.pt")));

        // Second import of same id overwrites cleanly and preserves meta
        string zip2 = BuildZip("v2.modelpack",
            ("model.json", manifest1),
            ("weights/model.pt", "pt-v2"u8.ToArray()));
        var staged2 = ModelPackValidator.StageAndValidateUserArchive(zip2, Path.Combine(_tempRoot, "stage2"));
        string installed2 = ModelPackValidator.CommitStagedPack(staged2, userModels);
        Assert.Equal(installed, installed2);
        Assert.Equal("pt-v2", File.ReadAllText(Path.Combine(installed2, "weights", "model.pt")));

        // A staged folder name that would resolve to the models dir itself must be refused without deleting anything.
        string stray = Path.Combine(_tempRoot, "stray");
        Directory.CreateDirectory(stray);
        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.CommitStagedPack(new ModelPackValidator.StagedPack("x", "...", stray), userModels));
        Assert.True(File.Exists(Path.Combine(installed2, "weights", "model.pt")), "models dir must survive a \"...\" folder name");

        // Hand-copied folders are re-checked at load time: a script dropped next to the weights is reported.
        Assert.Null(ModelPackValidator.FindDisallowedUserPackFile(installed2));
        File.WriteAllText(Path.Combine(installed2, "agent.py"), "print('x')");
        Assert.Equal("agent.py", ModelPackValidator.FindDisallowedUserPackFile(installed2));

        using var doc = JsonDocument.Parse(manifest1);
        var parsed = ModelPackValidator.ParsePackage(doc.RootElement, installed2, "user");
        Assert.Contains("0.45", parsed.MetaJson);
        Assert.True(parsed.Fits("SILENT"));
        Assert.False(parsed.Fits("IRONCLAD"));
    }

    [Theory]
    [InlineData("../escape.json", """{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]     // zip-slip
    [InlineData("runner.exe", """{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]         // exe in archive
    [InlineData("sub/evil.dll", """{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]       // dll in archive
    [InlineData("hook.py", """{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]            // script in archive
    [InlineData("run.bat", """{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]            // batch in archive
    public void StageArchive_RejectsZipSlipAndDisallowedExecutableFiles(string badEntry, string manifestJson)
    {
        string zip = BuildZip("bad_" + Guid.NewGuid().ToString("N") + ".modelpack",
            ("model.json", System.Text.Encoding.UTF8.GetBytes(manifestJson)),
            ("m.pt", "pt"u8.ToArray()),
            (badEntry, "payload"u8.ToArray()));

        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.StageAndValidateUserArchive(zip, Path.Combine(_tempRoot, "stage_" + Guid.NewGuid().ToString("N"))));
    }

    [Theory]
    [InlineData("""{"id":"a","name":"a","version":"1","roles":["play"],"command":["runner.exe"]}""")]                             // command forbidden in user pack
    [InlineData("""{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"../outside.pt"}""")]              // weights path traversal
    [InlineData("""{"id":"a","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"missing.pt"}""")]                 // missing weight file
    [InlineData("""{"modelib_runtime":{"id":"rt","name":"rt","version":"1","command":["r.exe"]}}""")]                              // runtime forbidden in user archive
    [InlineData("""{"id":"...","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]                     // all-dot id resolves to the models dir itself on Windows
    [InlineData("""{"id":"a.","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]                      // trailing dot aliases "a" on Windows
    [InlineData("""{"id":"../x","name":"a","version":"1","roles":["play"],"runtime":"rt","weights":"m.pt"}""")]                    // id used as folder / log name
    public void StageArchive_RejectsCommandRuntimeAndEscapingWeights(string badManifest)
    {
        string zip = BuildZip("badmf_" + Guid.NewGuid().ToString("N") + ".modelpack",
            ("model.json", System.Text.Encoding.UTF8.GetBytes(badManifest)),
            ("m.pt", "pt"u8.ToArray()));

        Assert.Throws<ArgumentException>(() =>
            ModelPackValidator.StageAndValidateUserArchive(zip, Path.Combine(_tempRoot, "stage_" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void ParsePackage_ModSourceAllowsCommandAndEntry_ValidatesPathsAndWorkshopId()
    {
        using var okDoc = JsonDocument.Parse("""{"id":"m","name":"m","version":"1","roles":["play"],"command":["runner/r.exe"],"catalog":"runner/cat"}""");
        var ok = ModelPackValidator.ParsePackage(okDoc.RootElement, _tempRoot, "mod");
        Assert.Equal("runner/r.exe", ok.Command![0]);

        using var onnxDoc = JsonDocument.Parse("""{"id":"o","name":"o","version":"1","roles":["play","advise"],"runtime":"modelib-onnx","entry":"agent.py","runtime_workshop_id":"3848123456"}""");
        var onnx = ModelPackValidator.ParsePackage(onnxDoc.RootElement, _tempRoot, "mod");
        Assert.Equal("agent.py", onnx.Entry);
        Assert.Equal("3848123456", onnx.RuntimeWorkshopId);
        // Same manifest must be refused from user source because it carries an executable Python entry script
        Assert.Throws<ArgumentException>(() => ModelPackValidator.ParsePackage(onnxDoc.RootElement, _tempRoot, "user"));

        using var badEntry = JsonDocument.Parse("""{"id":"o","name":"o","version":"1","roles":["play"],"runtime":"modelib-onnx","entry":"../evil.py"}""");
        Assert.Throws<ArgumentException>(() => ModelPackValidator.ParsePackage(badEntry.RootElement, _tempRoot, "mod"));

        using var badWsId = JsonDocument.Parse("""{"id":"o","name":"o","version":"1","roles":["play"],"runtime":"modelib-onnx","entry":"agent.py","runtime_workshop_id":"123&calc"}""");
        Assert.Throws<ArgumentException>(() => ModelPackValidator.ParsePackage(badWsId.RootElement, _tempRoot, "mod"));

        using var badCatalog = JsonDocument.Parse("""{"id":"m","name":"m","version":"1","roles":["play"],"command":["r.exe"],"catalog":"../../outside"}""");
        Assert.Throws<ArgumentException>(() => ModelPackValidator.ParsePackage(badCatalog.RootElement, _tempRoot, "mod"));

        using var rtDoc = JsonDocument.Parse("""{"id":"rt","name":"rt","version":"1","command":["r.exe"]}""");
        Assert.Throws<ArgumentException>(() => ModelPackValidator.ParseRuntime(rtDoc.RootElement, _tempRoot, "user"));
        Assert.Equal("rt", ModelPackValidator.ParseRuntime(rtDoc.RootElement, _tempRoot, "mod").Id);

        using var multiOsDoc = JsonDocument.Parse("""
            {"id":"rt-multi","name":"Multi","version":"1",
             "commands":{"windows":["runner/windows/r.exe"],"macos":["runner/macos/r"]}}
            """);
        var multi = ModelPackValidator.ParseRuntime(multiOsDoc.RootElement, _tempRoot, "mod");
        Assert.Equal("runner/windows/r.exe", ModelPackValidator.ResolveCommandForPlatform(multi.Commands, multi.Command, "windows", "rt")[0]);
        Assert.Equal("runner/macos/r", ModelPackValidator.ResolveCommandForPlatform(multi.Commands, multi.Command, "macos", "rt")[0]);
        Assert.Throws<PlatformNotSupportedException>(() => ModelPackValidator.ResolveCommandForPlatform(multi.Commands, multi.Command, "linux", "rt"));
    }
}
