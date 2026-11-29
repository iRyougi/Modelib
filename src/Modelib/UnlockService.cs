using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;

namespace Modelib;

internal sealed record CountPair(int Unlocked, int Total);

internal sealed record ActUnlockSummary(int Unlocked, int Discovered, int Total);

internal sealed record AscensionSummary(
    int Unlocked,
    int Total,
    Dictionary<string, int> ByCharacter,
    int SilentMaxAscension,
    bool SilentAscension10Available);

internal sealed record ProfileAuditDto(
    int Wins,
    int Losses,
    int NumberOfRuns,
    int EpochsRevealed,
    int EncounterKeysCount,
    int EncounterFightRecordsCount,
    int DiscoveredActsCount,
    int AncientStatsCount,
    int AncientTotalVisits,
    int EnemyStatsCount,
    int CardStatsCount,
    int DiscoveredCardsCount,
    int DiscoveredRelicsCount,
    int DiscoveredPotionsCount,
    int DiscoveredEventsCount,
    bool EnableFtues,
    int FtueCompletedCount,
    int WongoPoints,
    int TestSubjectKills,
    long ArchitectDamage,
    string UniqueId,
    int MaxMultiplayerAscension,
    int MaxBlitzAscension);

internal sealed record UnlockSummaryDto(
    CountPair Characters,
    Dictionary<string, CountPair> CharacterCards,
    Dictionary<string, CountPair> SharedCardPools,
    CountPair Relics,
    CountPair Potions,
    CountPair Events,
    CountPair Ancients,
    ActUnlockSummary Acts,
    AscensionSummary Ascension,
    CountPair Epochs,
    CountPair EncountersSeen,
    int NumberOfRuns,
    bool AllUnlocked,
    ProfileAuditDto ProfileAudit);

/// <summary>
/// Queries per-category unlock state, enforces symlink-resolved physical root isolation,
/// writes the clean starting profile, and reloads from disk to verify persistence.
/// </summary>
internal static class UnlockService
{
    private static readonly string[] SeenPopupIds =
    {
        "ascension_singleplayer_ftue",
        "blitz_disclaimer",
        "dread_disclaimer",
        "multiplayer_warning",
    };

    public static string GetActiveProgressPhysicalPath()
    {
        var saveMgr = SaveManager.Instance;
        string relInProfile = Path.Combine(UserDataPathProvider.SavesDir, ProgressSaveManager.fileName);
        string godotPath = saveMgr.GetProfileScopedPath(relInProfile);
        return godotPath.StartsWith("user://", StringComparison.Ordinal)
            ? ProjectSettings.GlobalizePath(godotPath)
            : godotPath;
    }

    public static string GetAccountScopedSettingsPhysicalPath()
    {
        string godotPath = UserDataPathProvider.GetAccountScopedBasePath(SettingsSaveManager.settingsSaveFileName);
        return godotPath.StartsWith("user://", StringComparison.Ordinal)
            ? ProjectSettings.GlobalizePath(godotPath)
            : godotPath;
    }

    private static (List<string> BaseTargets, string? HistoryDir) CollectBaseWriteTargets(string rawUserDir)
    {
        string settingsPath = GetAccountScopedSettingsPhysicalPath();
        var targets = new List<string>
        {
            Path.Combine(rawUserDir, ".isolation_probe"),
        };
        targets.AddRange(IsolationGuard.ExpandSaveFileVariants(settingsPath));

        string? historyDir = null;
        if (SaveManager.Instance.IsProfileInitialized)
        {
            string progressPath = GetActiveProgressPhysicalPath();
            string savesDir = Path.GetDirectoryName(progressPath)
                              ?? throw new InvalidOperationException("无法解析存档目录路径。");
            string currentRunPath = Path.Combine(savesDir, "current_run.save");
            string prefsPath = Path.Combine(savesDir, PrefsSaveManager.fileName);
            historyDir = Path.Combine(savesDir, "history");

            foreach (string baseFile in new[] { progressPath, currentRunPath, prefsPath })
                targets.AddRange(IsolationGuard.ExpandSaveFileVariants(baseFile));

            targets.Add(Path.Combine(historyDir, ".isolation_probe"));
        }

        return (targets, historyDir);
    }

    public static bool IsIsolatedUserDataRoot(out string reason)
    {
        if (SteamInitializer.Initialized)
        {
            reason = "Steam 已初始化，拒绝认定为隔离环境。";
            return false;
        }

        string rawUserDir = ProjectSettings.GlobalizePath("user://");
        if (string.IsNullOrWhiteSpace(rawUserDir))
        {
            reason = "无法解析 user:// 路径。";
            return false;
        }

        List<string> baseTargets;
        string? historyDir;
        try
        {
            (baseTargets, historyDir) = CollectBaseWriteTargets(rawUserDir);
        }
        catch (Exception ex)
        {
            reason = $"收集存档写入点失败: {ex.Message}";
            return false;
        }

        string platform = IsolationGuard.CurrentPlatformId();
        string? trustedRoot = IsolationGuard.GetDefaultTrustedRootForCurrentPlatform();
        string? expectedHome = System.Environment.GetEnvironmentVariable("MODELIB_EXPECTED_HOME");
        string? home = IsolationGuard.ReadIsolationHomeEnv();

        // Verify physical paths of base targets (including historyDir/.isolation_probe) BEFORE enumerating historyDir!
        if (!IsolationGuard.EvaluateWriteTargets(baseTargets, platform, trustedRoot, expectedHome, home, out reason))
            return false;

        if (historyDir != null && Directory.Exists(historyDir))
        {
            List<string> historyEntries;
            try
            {
                historyEntries = Directory.EnumerateFileSystemEntries(historyDir).ToList();
            }
            catch (Exception ex)
            {
                reason = $"枚举历史目录失败: {ex.Message}";
                return false;
            }

            if (historyEntries.Count > 0
                && !IsolationGuard.EvaluateWriteTargets(historyEntries, platform, trustedRoot, expectedHome, home, out reason))
            {
                return false;
            }
        }

        return true;
    }

    public static void AssertIsolatedWriteTargets(params string[] extraTargets)
    {
        if (SteamInitializer.Initialized)
            throw new InvalidOperationException("Steam 已初始化，拒绝写盘。");

        string rawUserDir = ProjectSettings.GlobalizePath("user://");
        if (string.IsNullOrWhiteSpace(rawUserDir))
            throw new InvalidOperationException("无法解析 user:// 路径，拒绝写盘。");

        var (allTargets, historyDir) = CollectBaseWriteTargets(rawUserDir);
        foreach (string extra in extraTargets)
        {
            if (!string.IsNullOrWhiteSpace(extra))
                allTargets.Add(extra);
        }

        string platform = IsolationGuard.CurrentPlatformId();
        string? trustedRoot = IsolationGuard.GetDefaultTrustedRootForCurrentPlatform();
        string? expectedHome = System.Environment.GetEnvironmentVariable("MODELIB_EXPECTED_HOME");
        string? home = IsolationGuard.ReadIsolationHomeEnv();

        // Verify physical paths of base targets + extraTargets BEFORE enumerating historyDir!
        if (!IsolationGuard.EvaluateWriteTargets(allTargets, platform, trustedRoot, expectedHome, home, out string reason))
            throw new InvalidOperationException("隔离写盘校验未通过：" + reason);

        if (historyDir != null && Directory.Exists(historyDir))
        {
            var historyEntries = Directory.EnumerateFileSystemEntries(historyDir).ToList();
            if (historyEntries.Count > 0
                && !IsolationGuard.EvaluateWriteTargets(historyEntries, platform, trustedRoot, expectedHome, home, out string histReason))
            {
                throw new InvalidOperationException("隔离历史档校验未通过：" + histReason);
            }
        }
    }

    public static void RestoreStartProfileOrThrow()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("RestoreStartProfileOrThrow 必须在主线程调用。");

        string? startProfilePath = System.Environment.GetEnvironmentVariable("MODELIB_START_PROFILE");
        if (string.IsNullOrWhiteSpace(startProfilePath) || !File.Exists(startProfilePath))
            throw new InvalidOperationException($"固定起始档缺失（MODELIB_START_PROFILE={startProfilePath ?? "<unset>"}），拒绝开局。");

        string? trustedHome = IsolationGuard.GetDefaultTrustedRootForCurrentPlatform();
        if (string.IsNullOrWhiteSpace(trustedHome)
            || !IsolationGuard.TryResolvePhysicalPath(trustedHome, out string physHome, out _, disallowAnySymlink: true))
        {
            throw new InvalidOperationException("无法解析隔离主目录物理路径（或存在符号链接偏移），拒绝恢复起始档。");
        }

        string? liveRoot = Path.GetDirectoryName(physHome);
        if (string.IsNullOrWhiteSpace(liveRoot))
            throw new InvalidOperationException("无法解析隔离根目录物理路径。");
        if (!IsolationGuard.TryResolvePhysicalPath(startProfilePath, out string physStartProfile, out string spErr))
            throw new InvalidOperationException($"无法解析固定起始档物理路径: {spErr}");

        string normLiveRoot = liveRoot.Replace('\\', '/').TrimEnd('/') + "/";
        string normStartProfile = physStartProfile.Replace('\\', '/');
        if (!normStartProfile.StartsWith(normLiveRoot, IsolationGuard.CurrentPathComparison))
            throw new InvalidOperationException("固定起始档不在 ~/.local/share/sls2/live/ 隔离根内，拒绝读取。");

        string progressPath = GetActiveProgressPhysicalPath();
        string savesDir = Path.GetDirectoryName(progressPath)!;
        string runSavePath = Path.Combine(savesDir, "current_run.save");
        AssertIsolatedWriteTargets(
            progressPath,
            progressPath + ".tmp",
            progressPath + ".backup",
            progressPath + ".backup.tmp",
            runSavePath,
            runSavePath + ".tmp",
            runSavePath + ".backup",
            runSavePath + ".backup.tmp");

        Directory.CreateDirectory(savesDir);
        File.Copy(physStartProfile, progressPath, overwrite: true);
        foreach (string stale in new[]
                 {
                     progressPath + ".tmp",
                     progressPath + ".backup",
                     progressPath + ".backup.tmp",
                     runSavePath,
                     runSavePath + ".tmp",
                     runSavePath + ".backup",
                     runSavePath + ".backup.tmp",
                 })
        {
            if (File.Exists(stale))
                File.Delete(stale);
        }

        SaveManager.Instance.Progress = ProgressState.CreateDefault();
        var readRes = SaveManager.Instance.InitProgressData();
        if (!readRes.Success || readRes.SaveData == null)
            throw new InvalidOperationException($"恢复固定起始档后重新读盘失败: status={readRes.Status}");

        Log.Info($"[Modelib] Restored and reloaded fixed start-profile for profile {SaveManager.Instance.CurrentProfileId}.");
    }

    public static UnlockSummaryDto? TryBuildSummary()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("UnlockService.TryBuildSummary 必须在主线程调用。");
        if (!SaveManager.Instance.IsProfileInitialized)
            return null;

        var progress = SaveManager.Instance.Progress;
        var unlockState = SaveManager.Instance.GenerateUnlockStateFromProgress();

        var allChars = ModelDb.AllCharacters.ToList();
        var unlockedCharIds = unlockState.Characters.Select(c => c.Id).ToHashSet();
        var charPair = new CountPair(unlockedCharIds.Count, allChars.Select(c => c.Id).Distinct().Count());

        var charCards = new Dictionary<string, CountPair>(StringComparer.Ordinal);
        foreach (var ch in allChars)
        {
            int total = ch.CardPool.AllCardIds.Count();
            int unlocked = unlockedCharIds.Contains(ch.Id)
                ? ch.CardPool.GetUnlockedCards(unlockState, CardMultiplayerConstraint.None).Select(c => c.Id).Distinct().Count()
                : 0;
            charCards[ch.Id.Entry] = new CountPair(unlocked, total);
        }

        var sharedPools = new Dictionary<string, CountPair>(StringComparer.Ordinal);
        foreach (var pool in ModelDb.AllSharedCardPools)
        {
            int total = pool.AllCardIds.Count();
            int unlocked = pool.GetUnlockedCards(unlockState, CardMultiplayerConstraint.None).Select(c => c.Id).Distinct().Count();
            sharedPools[pool.Id.Entry] = new CountPair(unlocked, total);
        }

        int totalRelics = ModelDb.AllRelics.Select(r => r.Id).Distinct().Count();
        int unlockedRelics = unlockState.Relics
            .Concat(unlockState.Characters.SelectMany(c => c.StartingRelics))
            .Select(r => r.Id)
            .Distinct()
            .Count();
        var relicPair = new CountPair(unlockedRelics, totalRelics);

        int totalPotions = ModelDb.AllPotions.Select(p => p.Id).Distinct().Count();
        int unlockedPotions = unlockState.Potions.Select(p => p.Id).Distinct().Count();
        var potionPair = new CountPair(unlockedPotions, totalPotions);

        var allEventIds = ModelDb.AllEvents.Select(e => e.Id).ToHashSet();
        var unlockedEventIds = new HashSet<ModelId>(allEventIds);
        if (!unlockState.IsEpochRevealed<Event1Epoch>())
            foreach (var ev in Event1Epoch.Events) unlockedEventIds.Remove(ev.Id);
        if (!unlockState.IsEpochRevealed<Event2Epoch>())
            foreach (var ev in Event2Epoch.Events) unlockedEventIds.Remove(ev.Id);
        if (!unlockState.IsEpochRevealed<Event3Epoch>())
            foreach (var ev in Event3Epoch.Events) unlockedEventIds.Remove(ev.Id);
        var eventPair = new CountPair(unlockedEventIds.Count, allEventIds.Count);

        int totalAncients = ModelDb.AllAncients.Select(a => a.Id).Distinct().Count();
        int unlockedAncients = ModelDb.Acts
            .SelectMany(a => a.GetUnlockedAncients(unlockState))
            .Concat(unlockState.SharedAncients)
            .Select(a => a.Id)
            .Distinct()
            .Count();
        var ancientPair = new CountPair(unlockedAncients, totalAncients);

        var allActs = ModelDb.Acts.ToList();
        int totalActs = allActs.Select(a => a.Id).Distinct().Count();
        int unlockedActs = allActs.Where(a => a.IsUnlocked(unlockState)).Select(a => a.Id).Distinct().Count();
        int discoveredActs = allActs.Select(a => a.Id).Distinct().Count(id => progress.DiscoveredActs.Contains(id));
        var actSummary = new ActUnlockSummary(unlockedActs, discoveredActs, totalActs);

        var ascByChar = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ch in allChars)
            ascByChar[ch.Id.Entry] = progress.GetStatsForCharacter(ch.Id)?.MaxAscension ?? 0;
        int silentMaxAsc = progress.GetStatsForCharacter<Silent>()?.MaxAscension ?? 0;
        bool silentA10 = unlockState.IsEpochRevealed<Silent1Epoch>() && silentMaxAsc >= 10;
        var ascSummary = new AscensionSummary(
            SaveManager.Instance.GetAggregateAscensionProgress(),
            SaveManager.GetAggregateAscensionCount(),
            ascByChar,
            silentMaxAsc,
            silentA10);

        int totalEpochs = EpochModel.AllEpochIds.Count();
        var epochPair = new CountPair(unlockState.EpochUnlockCount(), totalEpochs);

        var allEncounters = ModelDb.AllEncounters.DistinctBy(e => e.Id).ToList();
        var encounterPair = new CountPair(allEncounters.Count(e => unlockState.HasSeenEncounter(e)), allEncounters.Count);

        int encounterFightRecords = progress.EncounterStats.Values.Sum(s => s.FightStats.Count);
        int ancientTotalVisits = progress.AncientStats.Values.Sum(s => s.TotalVisits);

        var audit = new ProfileAuditDto(
            Wins: progress.Wins,
            Losses: progress.Losses,
            NumberOfRuns: progress.NumberOfRuns,
            EpochsRevealed: epochPair.Unlocked,
            EncounterKeysCount: progress.EncounterStats.Count,
            EncounterFightRecordsCount: encounterFightRecords,
            DiscoveredActsCount: progress.DiscoveredActs.Count,
            AncientStatsCount: progress.AncientStats.Count,
            AncientTotalVisits: ancientTotalVisits,
            EnemyStatsCount: progress.EnemyStats.Count,
            CardStatsCount: progress.CardStats.Count,
            DiscoveredCardsCount: progress.DiscoveredCards.Count,
            DiscoveredRelicsCount: progress.DiscoveredRelics.Count,
            DiscoveredPotionsCount: progress.DiscoveredPotions.Count,
            DiscoveredEventsCount: progress.DiscoveredEvents.Count,
            EnableFtues: progress.EnableFtues,
            FtueCompletedCount: progress.FtueCompleted.Count,
            WongoPoints: progress.WongoPoints,
            TestSubjectKills: progress.TestSubjectKills,
            ArchitectDamage: progress.ArchitectDamage,
            UniqueId: progress.UniqueId,
            MaxMultiplayerAscension: progress.MaxMultiplayerAscension,
            MaxBlitzAscension: progress.MaxBlitzAscension);

        bool allUnlocked =
            charPair.Unlocked == charPair.Total &&
            charCards.Values.All(p => p.Unlocked == p.Total) &&
            sharedPools.Values.All(p => p.Unlocked == p.Total) &&
            relicPair.Unlocked == relicPair.Total &&
            potionPair.Unlocked == potionPair.Total &&
            eventPair.Unlocked == eventPair.Total &&
            ancientPair.Unlocked == ancientPair.Total &&
            actSummary.Unlocked == actSummary.Total &&
            actSummary.Discovered == actSummary.Total &&
            ascSummary.Unlocked == ascSummary.Total &&
            ascSummary.SilentAscension10Available &&
            epochPair.Unlocked == epochPair.Total &&
            encounterPair.Unlocked == encounterPair.Total &&
            unlockState.NumberOfRuns > 0;

        return new UnlockSummaryDto(
            charPair,
            charCards,
            sharedPools,
            relicPair,
            potionPair,
            eventPair,
            ancientPair,
            actSummary,
            ascSummary,
            epochPair,
            encounterPair,
            unlockState.NumberOfRuns,
            allUnlocked,
            audit);
    }

    public static UnlockSummaryDto ApplyUnlockAllAndSave()
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("UnlockService.ApplyUnlockAllAndSave 必须在主线程调用。");

        if (!SaveManager.Instance.IsProfileInitialized)
            throw new InvalidOperationException("存档尚未完成初始化，无法执行 unlock_all。");
        if (RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null)
            throw new InvalidOperationException("当前存在进行中的对局，unlock_all 只允许在主菜单无对局时执行。");
        var topScreen = ActiveScreenContext.Instance.GetCurrentScreen();
        if (topScreen is not NMainMenu)
            throw new InvalidOperationException($"当前顶层界面为 {topScreen?.GetType().FullName ?? "<null>"}，unlock_all 只允许在主菜单（NMainMenu）执行。");

        // 1. 严格校验实际写入目标文件、父目录、.tmp 与 .backup 的符号链接物理路径
        string progressPath = GetActiveProgressPhysicalPath();
        AssertIsolatedWriteTargets(progressPath);

        // 2. 用全新的空白默认存档替换内存中的 ProgressState（清除一切虚构胜场、先古到访、怪物/遭遇战绩与物品发现记录）
        var saveMgr = SaveManager.Instance;
        var cleanProgress = ProgressState.CreateDefault();
        saveMgr.Progress = cleanProgress;

        // 3. 揭示全部 66 个时间线纪元（开启全角色、全卡池、全遗物、全药水、全事件、全先古之民与交替幕）
        foreach (string epochId in EpochModel.AllEpochIds)
            saveMgr.ObtainEpochOverride(epochId, EpochState.Revealed);

        // 4. 仅将 4 幕标记为已发现（避免单人标准局因存在未发现交替幕而强制覆盖选幕；卡牌/遗物/药水/事件不标已发现）
        foreach (var act in ModelDb.Acts)
            cleanProgress.MarkActAsSeen(act.Id);

        // 5. 为全部 85 个遭遇建空键（FightStats 保持空列表），使 HasSeenEncounter 全为真而不携带任何虚构战绩
        foreach (var encounter in ModelDb.AllEncounters)
        {
            var encStat = cleanProgress.GetOrCreateEncounterStats(encounter.Id);
            encStat.FightStats.Clear();
        }

        // 6. 全角色开放进阶 10，全部角色胜场归零，仅以 1 场败绩维持正局数（NumberOfRuns == 1 > 0）
        var silentId = ModelDb.GetId<Silent>();
        cleanProgress.MaxMultiplayerAscension = 0;
        cleanProgress.MaxBlitzAscension = 0;
        foreach (var ch in ModelDb.AllCharacters)
        {
            var cs = cleanProgress.GetOrCreateCharacterStats(ch.Id);
            cs.MaxAscension = 10;
            cs.PreferredAscension = 10;
            cs.TotalWins = 0;
            cs.TotalLosses = ch.Id == silentId ? 1 : 0;
            cs.BestWinStreak = 0;
            cs.FastestWinTime = -1;
        }

        // 7. 关闭单人首次引导与阻塞弹窗标记
        cleanProgress.EnableFtues = false;
        cleanProgress.PendingCharacterUnlock = ModelId.none;
        foreach (string popupId in SeenPopupIds)
            cleanProgress.MarkFtueAsComplete(popupId);

        // 8. 落盘后先清空内存 Progress，再调用 InitProgressData() 从磁盘重新读回并校验结果
        saveMgr.SaveProgressFile();
        if (!File.Exists(progressPath))
            throw new InvalidOperationException("SaveProgressFile 返回后磁盘目标文件不存在。");

        saveMgr.Progress = ProgressState.CreateDefault();
        var reload = saveMgr.InitProgressData();
        if (!reload.Success || reload.SaveData == null)
            throw new InvalidOperationException($"unlock_all 落盘后重新读回失败: status={reload.Status}");

        var summary = TryBuildSummary() ?? throw new InvalidOperationException("unlock_all 重读后未能生成解锁汇总。");
        if (!summary.AllUnlocked)
            throw new InvalidOperationException("unlock_all 重读后核验未达全解锁状态。");
        if (summary.ProfileAudit.Wins != 0 || summary.ProfileAudit.AncientTotalVisits != 0
            || summary.ProfileAudit.EnemyStatsCount != 0 || summary.ProfileAudit.EncounterFightRecordsCount != 0)
            throw new InvalidOperationException("unlock_all 重读后仍残留非零胜场、先古到访或战绩。");

        Log.Info($"[Modelib] unlock_all persisted and reloaded clean start-profile (profile={saveMgr.CurrentProfileId}, runs={summary.NumberOfRuns}).");
        return summary;
    }
}
