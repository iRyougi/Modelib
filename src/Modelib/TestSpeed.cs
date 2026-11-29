using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Settings;

namespace Modelib;

/// <summary>
/// 仅供测试的加速开关（默认关闭）。比赛运行不得使用：MODELIB_COMPETITION=1 时任何加速请求都被拒绝。
///   MODELIB_TEST_FAST_MODE=instant   用游戏设置枚举里的 FastModeType.Instant（默认 Fast）
///   MODELIB_TEST_TIMESCALE=N         把 Godot 的 Engine.TimeScale 设为 N（1 到 4，即游戏自带调试调节的范围）
/// 不改规则、数值和随机数，只改演出速度；每局收据通过 status 的 game_speed 记下实际档位。
/// </summary>
internal static class TestSpeed
{
    private const double MaxTimeScale = 4.0;

    private static string Env(string name) => (System.Environment.GetEnvironmentVariable(name) ?? "").Trim();

    public static bool Competition => Env("MODELIB_COMPETITION") == "1";

    public static bool Instant => string.Equals(Env("MODELIB_TEST_FAST_MODE"), "instant", StringComparison.OrdinalIgnoreCase);

    public static double TimeScale
    {
        get
        {
            string raw = Env("MODELIB_TEST_TIMESCALE");
            if (raw.Length == 0) return 1.0;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 1.0 || v > MaxTimeScale)
                throw new InvalidOperationException($"MODELIB_TEST_TIMESCALE 必须是 1 到 {MaxTimeScale} 之间的数，收到 '{raw}'。");
            return v;
        }
    }

    public static string Label
    {
        get
        {
            string mode = Instant ? "instant" : "fast";
            double ts = TimeScale;
            return ts == 1.0 ? mode : $"{mode}-x{ts.ToString("0.##", CultureInfo.InvariantCulture)}";
        }
    }

    /// <summary>reset 时调用（主线程）：返回本局应使用的快速档，并设置引擎速率。</summary>
    public static FastModeType ResolveAndApplyOrThrow()
    {
        string badMode = Env("MODELIB_TEST_FAST_MODE");
        if (badMode.Length != 0 && !Instant && !string.Equals(badMode, "fast", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"MODELIB_TEST_FAST_MODE 只能是 fast 或 instant，收到 '{badMode}'。");
        double ts = TimeScale;
        if (Competition && (Instant || ts != 1.0))
            throw new InvalidOperationException("比赛模式（MODELIB_COMPETITION=1）下拒绝测试加速。");
        if (Engine.TimeScale != ts) Engine.TimeScale = ts;
        return Instant ? FastModeType.Instant : FastModeType.Fast;
    }

    /// <summary>游戏的顿帧效果结束后会把速率恢复成 1；在就绪探测处把测试速率补回去（顿帧进行中不打断）。</summary>
    public static void Reassert()
    {
        double ts;
        try { ts = TimeScale; }
        catch (InvalidOperationException) { return; }   // fail-open: 非法取值已在 reset 时报错，这里只负责补回合法速率
        if (ts != 1.0 && !Competition && Math.Abs(Engine.TimeScale - 1.0) < 1e-6) Engine.TimeScale = ts;
    }
}
