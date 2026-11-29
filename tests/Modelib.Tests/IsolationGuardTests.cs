namespace Modelib.Tests;

public sealed class IsolationGuardTests
{
    [Theory]
    [InlineData("in_root", true)]
    [InlineData("outside_root", false)]
    [InlineData("symlink_escape", false)]
    [InlineData("missing_env", false)]
    [InlineData("unknown_platform", false)]
    public void EvaluateWriteTarget_CoversFiveIsolationScenarios(string scenario, bool expectedAllowed)
    {
        string scratchBase = Path.Combine(AppContext.BaseDirectory, ".isolation-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratchBase);
        try
        {
            string fakeHomeOwner = Path.Combine(scratchBase, "fake-user");
            string trustedRoot = Path.Combine(fakeHomeOwner, ".local", "share", "sls2", "live", "home");
            string savesDir = Path.Combine(
                trustedRoot,
                "Library",
                "Application Support",
                "SlayTheSpire2",
                "default",
                "1",
                "modded",
                "profile1",
                "saves");
            string outsideDir = Path.Combine(scratchBase, "outside-target");
            Directory.CreateDirectory(savesDir);
            Directory.CreateDirectory(outsideDir);

            string inRootFile = Path.Combine(savesDir, "progress.save");
            string outsideFile = Path.Combine(outsideDir, "progress.save");
            string symlinkDir = Path.Combine(savesDir, "linked-saves");
            Directory.CreateSymbolicLink(symlinkDir, outsideDir);
            string symlinkEscapeFile = Path.Combine(symlinkDir, "progress.save");

            // macOS 与 Windows 各按本机布局校验（Windows 路径为盘符绝对路径、APPDATA 作隔离主目录变量）
            string hostPlatform = IsolationGuard.CurrentPlatformId();
            (string targetPath, string platform, string? expectedEnv, string? homeEnv) = scenario switch
            {
                "in_root" => (inRootFile, hostPlatform, trustedRoot, trustedRoot),
                "outside_root" => (outsideFile, hostPlatform, trustedRoot, trustedRoot),
                "symlink_escape" => (symlinkEscapeFile, hostPlatform, trustedRoot, trustedRoot),
                "missing_env" => (inRootFile, hostPlatform, null, ""),
                "unknown_platform" => (inRootFile, "linux", trustedRoot, trustedRoot),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
            };

            bool allowed = IsolationGuard.EvaluateWriteTarget(
                targetPath,
                platform,
                trustedRoot,
                expectedEnv,
                homeEnv,
                out string reason);

            Assert.Equal(expectedAllowed, allowed);
            if (expectedAllowed)
            {
                Assert.Equal("ok", reason);
                string acctSettings = Path.Combine(
                    trustedRoot,
                    "Library",
                    "Application Support",
                    "SlayTheSpire2",
                    "default",
                    "1",
                    "settings.save");
                string[] settingsVariants = IsolationGuard.ExpandSaveFileVariants(acctSettings);
                Assert.Equal(4, settingsVariants.Length);
                Assert.True(IsolationGuard.EvaluateWriteTargets(
                    settingsVariants,
                    platform,
                    trustedRoot,
                    expectedEnv,
                    homeEnv,
                    out string settingsReason), settingsReason);
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(reason));
                // 越界类必须因"解析后在隔离根之外"被拒，而不是因路径格式解析失败被拒
                if (scenario is "outside_root" or "symlink_escape")
                    Assert.Contains("不在可信隔离根之内", reason);
            }

            if (scenario == "symlink_escape")
            {
                string acctDir = Path.Combine(
                    trustedRoot,
                    "Library",
                    "Application Support",
                    "SlayTheSpire2",
                    "default",
                    "1");
                string acctSettings = Path.Combine(acctDir, "settings.save");
                File.CreateSymbolicLink(acctSettings + ".tmp", Path.Combine(outsideDir, "settings.save.tmp"));
                Assert.False(IsolationGuard.EvaluateWriteTargets(
                    IsolationGuard.ExpandSaveFileVariants(acctSettings),
                    platform,
                    trustedRoot,
                    expectedEnv,
                    homeEnv,
                    out _));
            }
        }
        finally
        {
            if (Directory.Exists(scratchBase))
                Directory.Delete(scratchBase, recursive: true);
        }
    }
}
