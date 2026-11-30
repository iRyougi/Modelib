using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;

namespace Modelib;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public static void Initialize()
    {
        Log.Info($"[Modelib] ModEntry.Initialize invoked (mainThread={NGame.IsMainThread()}).");
        // Locked before the server starts so status reports it and every mutating op is refused.
        if (LegacyEnvGuard.Check(System.Environment.GetEnvironmentVariables()) is { } legacy)
            LiveRunController.RecordUnrecoverableFault(legacy);
        MainThreadDispatcher.Initialize();
        try
        {
            BridgeServer.Start();
        }
        catch (Exception ex)
        {
            // fail-open: the in-game API (ModelibApi) still installs; the bridge failure is logged and Start records it
            Log.Error($"[Modelib] 本机端口没有打开：{ex}");
        }
        ModelibApi.Install();
    }
}
