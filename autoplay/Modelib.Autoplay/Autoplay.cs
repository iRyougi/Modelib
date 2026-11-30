using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace Modelib.Autoplay;

/// <summary>
/// Modelib Autoplay: F8 asks the installed model package to play the run in progress (or the next run you start);
/// F8 again takes control back at once, leaving the run as it is. A small line in the top-right corner says what is
/// happening. Built on ModelibApi only; it never touches the run itself.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class Autoplay
{
    private const Key Toggle = Key.F8;
    private const double MessageSeconds = 5;

    private static Label? _label;
    private static bool _keyWasDown;
    private static bool _waitingForNextRun;
    private static string? _message;
    private static double _messageUntil;

    public static void Initialize()
    {
        if (Engine.GetMainLoop() is SceneTree tree)
        {
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnProcessFrame));
            tree.Root.FilesDropped += OnFilesDropped;
        }
        ModelibApi.ModelExited += (id, code) => Say(code == 0 ? $"model {id} stopped" : $"model {id} exited (code {code}), see %APPDATA%/Modelib/logs");
    }

    private static void OnFilesDropped(string[] files)
    {
        foreach (string path in files)
        {
            string ext = System.IO.Path.GetExtension(path);
            if (!ext.Equals(".modelpack", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                continue;
            Say($"Importing {System.IO.Path.GetFileName(path)}…");
            ModelibApi.ImportModelPackAsync(path, (ok, id, err) =>
                Say(ok ? $"Imported weight pack {id} (ready)" : $"Import failed: {err}"));
        }
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private static void Say(string text)
    {
        _message = text;
        _messageUntil = Now + MessageSeconds;
    }

    private static bool ModelActive => ModelibApi.PlayRequested || ModelibApi.Control == ModelibControl.Model || _waitingForNextRun;

    private static void OnProcessFrame()
    {
        bool down = Input.IsPhysicalKeyPressed(Toggle);
        if (down && !_keyWasDown) OnToggle();
        _keyWasDown = down;
        if (_waitingForNextRun && ModelibApi.PlayRequested) _waitingForNextRun = false;

        if (_label == null || !GodotObject.IsInstanceValid(_label)) CreateLabel();
        if (_label == null) return;
        string text;
        if (_message != null && Now < _messageUntil) text = _message;
        else if (ModelibApi.Models.Count == 0) text = "Modelib Autoplay: no model package installed";
        else if (ModelibApi.Control == ModelibControl.Model) text = $"Model playing · {Toggle} to take over";
        else if (ModelibApi.PlayRequested) text = $"Starting the model… · {Toggle} to cancel";
        else if (_waitingForNextRun) text = $"The model will play your next run · {Toggle} to cancel";
        else text = $"{Toggle}: let the model play";
        if (_label.Text != text) _label.Text = text;
    }

    private static void OnToggle()
    {
        if (ModelActive)
        {
            _waitingForNextRun = false;
            ModelibApi.CancelPlay();
            Say("You have control");
            return;
        }
        string? error = ModelibApi.RequestPlay();
        if (error != null)
        {
            Say(error);
            return;
        }
        _waitingForNextRun = !ModelibApi.PlayRequested;
    }

    private static void CreateLabel()
    {
        if (Engine.GetMainLoop() is not SceneTree tree) return;
        var layer = new CanvasLayer { Layer = 128, Name = "ModelibAutoplay" };
        _label = new Label
        {
            Name = "ModelibAutoplayStatus",
            HorizontalAlignment = HorizontalAlignment.Right,
            AnchorLeft = 1, AnchorRight = 1, OffsetLeft = -720, OffsetRight = -12, OffsetTop = 6,
            Modulate = new Color(1, 1, 1, 0.8f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        layer.AddChild(_label);
        tree.Root.CallDeferred(Node.MethodName.AddChild, layer);
    }
}
