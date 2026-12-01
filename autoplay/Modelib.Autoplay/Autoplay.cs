using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace Modelib.Autoplay;

/// <summary>
/// Modelib Autoplay 0.3.0:
/// - F8: ask the selected model package to play the run in progress (or the next run); F8 again takes control back.
/// - F9: open/close the model selector &amp; scope panel (pick Play / Advise model, toggle Full Run vs Combat Only,
///       rescan packs, and one-click open Steam Workshop when a shared runtime is missing).
/// - Drag &amp; drop a pure-weight .modelpack / .zip onto the window for local debug import.
/// Built on ModelibApi only; never touches the run itself.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class Autoplay
{
    private const Key TogglePlayKey = Key.F8;
    private const Key TogglePanelKey = Key.F9;
    private const double MessageSeconds = 5;

    private static CanvasLayer? _layer;
    private static Label? _label;
    private static PanelContainer? _panel;
    private static VBoxContainer? _panelBody;

    private static bool _playKeyWasDown;
    private static bool _panelKeyWasDown;
    private static bool _waitingForNextRun;
    private static string? _message;
    private static double _messageUntil;

    private static string? _playModelId;
    private static string? _adviseModelId;
    private static bool _combatOnly;

    private static string SettingsPath
    {
        get
        {
            string appData = System.Environment.GetEnvironmentVariable("APPDATA") is { Length: > 0 } env
                ? env : System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
            return System.IO.Path.Combine(appData, "Modelib", "autoplay.json");
        }
    }

    public static void Initialize()
    {
        LoadSettings();
        if (Engine.GetMainLoop() is SceneTree tree)
        {
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnProcessFrame));
            tree.Root.FilesDropped += OnFilesDropped;
        }
        ModelibApi.ModelExited += (id, code) =>
        {
            Say(code == 0 ? $"model {id} stopped" : $"model {id} exited (code {code}), see %APPDATA%/Modelib/logs");
            RefreshPanelIfVisible();
        };
        ModelibApi.ModelsChanged += RefreshPanelIfVisible;
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private static void Say(string text)
    {
        _message = text;
        _messageUntil = Now + MessageSeconds;
    }

    private static bool ModelActive => ModelibApi.PlayRequested || ModelibApi.Control == ModelibControl.Model || _waitingForNextRun;

    private static void LoadSettings()
    {
        try
        {
            if (!System.IO.File.Exists(SettingsPath)) return;
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(SettingsPath));
            var r = doc.RootElement;
            if (r.TryGetProperty("play_model", out var pm) && pm.ValueKind == JsonValueKind.String) _playModelId = pm.GetString();
            if (r.TryGetProperty("advise_model", out var am) && am.ValueKind == JsonValueKind.String) _adviseModelId = am.GetString();
            if (r.TryGetProperty("combat_only", out var co) && co.ValueKind is JsonValueKind.True or JsonValueKind.False) _combatOnly = co.GetBoolean();
            ModelibApi.SetPreferredModel("play", _playModelId);
            ModelibApi.SetPreferredModel("advise", _adviseModelId);
        }
        catch (System.Exception) { }  // fail-open: corrupt local UI preference file falls back to defaults
    }

    private static void SaveSettings()
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new { play_model = _playModelId, advise_model = _adviseModelId, combat_only = _combatOnly });
            System.IO.File.WriteAllText(SettingsPath, json);
        }
        catch (System.Exception) { }  // fail-open: inability to persist UI preference must not disrupt gameplay
    }

    private static void OnFilesDropped(string[] files)
    {
        foreach (string path in files)
        {
            string ext = System.IO.Path.GetExtension(path);
            if (!ext.Equals(".modelpack", System.StringComparison.OrdinalIgnoreCase) && !ext.Equals(".zip", System.StringComparison.OrdinalIgnoreCase))
                continue;
            Say($"Importing {System.IO.Path.GetFileName(path)}…");
            ModelibApi.ImportModelPackAsync(path, (ok, id, err) =>
            {
                Say(ok ? $"Imported weight pack {id} (ready)" : $"Import failed: {err}");
                RefreshPanelIfVisible();
            });
        }
    }

    private static void OnProcessFrame()
    {
        bool playDown = Input.IsPhysicalKeyPressed(TogglePlayKey);
        if (playDown && !_playKeyWasDown) OnTogglePlay();
        _playKeyWasDown = playDown;

        bool panelDown = Input.IsPhysicalKeyPressed(TogglePanelKey);
        if (panelDown && !_panelKeyWasDown) OnTogglePanel();
        _panelKeyWasDown = panelDown;

        if (_waitingForNextRun && ModelibApi.PlayRequested) _waitingForNextRun = false;

        EnsureUi();
        if (_label == null) return;

        string scopeTag = _combatOnly ? " [combat]" : "";
        string chosenLabel = ActivePlayModelLabel();
        string text;
        if (_message != null && Now < _messageUntil) text = _message;
        else if (ModelibApi.Models.Count == 0) text = $"Modelib Autoplay: no model installed · {TogglePanelKey}: info";
        else if (ModelibApi.Control == ModelibControl.Model) text = $"Model playing ({chosenLabel}){scopeTag} · {TogglePlayKey} take over · {TogglePanelKey} models";
        else if (ModelibApi.PlayRequested) text = $"Starting {chosenLabel}… · {TogglePlayKey} cancel · {TogglePanelKey} models";
        else if (_waitingForNextRun) text = $"{chosenLabel} will play next run{scopeTag} · {TogglePlayKey} cancel · {TogglePanelKey} models";
        else text = $"{TogglePlayKey}: let {chosenLabel} play{scopeTag} · {TogglePanelKey}: models";

        if (_label.Text != text) _label.Text = text;
    }

    private static string ActivePlayModelLabel()
    {
        string? running = ModelibApi.RunningModel("play");
        var models = ModelibApi.Models;
        if (running != null && models.FirstOrDefault(m => m.Id == running) is { } rm) return rm.Name;
        if (_playModelId != null && models.FirstOrDefault(m => m.Id == _playModelId) is { } pm) return pm.Name;
        return models.FirstOrDefault(m => m.Roles.Contains("play"))?.Name ?? "model";
    }

    private static void OnTogglePlay()
    {
        if (ModelActive)
        {
            _waitingForNextRun = false;
            ModelibApi.CancelPlay();
            Say("You have control");
            RefreshPanelIfVisible();
            return;
        }
        var opts = new ModelibPlayOptions(
            ModelId: _playModelId,
            Kinds: _combatOnly ? new[] { "Combat" } : null);
        string? error = ModelibApi.RequestPlay(opts);
        if (error != null)
        {
            Say(error);
            if (_panel != null && !_panel.Visible && error.Contains("运行环境", System.StringComparison.Ordinal))
                ShowPanel(true);
            else
                RefreshPanelIfVisible();
            return;
        }
        _waitingForNextRun = !ModelibApi.PlayRequested;
        RefreshPanelIfVisible();
    }

    private static void OnTogglePanel()
    {
        EnsureUi();
        if (_panel == null) return;
        ShowPanel(!_panel.Visible);
    }

    private static void ShowPanel(bool visible)
    {
        if (_panel == null) return;
        _panel.Visible = visible;
        if (visible) RebuildPanelContents();
    }

    private static void RefreshPanelIfVisible()
    {
        if (_panel != null && GodotObject.IsInstanceValid(_panel) && _panel.Visible)
            RebuildPanelContents();
    }

    private static void ResetPanelSizeDeferred()
    {
        Callable.From(() =>
        {
            if (_panel != null && GodotObject.IsInstanceValid(_panel))
                _panel.ResetSize();
        }).CallDeferred();
    }

    private static void EnsureUi()
    {
        if (_label != null && GodotObject.IsInstanceValid(_label)) return;
        if (Engine.GetMainLoop() is not SceneTree tree) return;

        _layer = new CanvasLayer { Layer = 128, Name = "ModelibAutoplay" };
        _label = new Label
        {
            Name = "ModelibAutoplayStatus",
            HorizontalAlignment = HorizontalAlignment.Right,
            AnchorLeft = 1, AnchorRight = 1, OffsetLeft = -920, OffsetRight = -16, OffsetTop = 8,
            Modulate = new Color(1, 1, 1, 0.90f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _label.AddThemeFontSizeOverride("font_size", 18);
        _layer.AddChild(_label);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.07f, 0.09f, 0.13f, 0.96f),
            BorderColor = new Color(0.36f, 0.52f, 0.66f, 0.95f),
            BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1,
            CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8, CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
            ContentMarginLeft = 16, ContentMarginRight = 16, ContentMarginTop = 12, ContentMarginBottom = 12,
        };
        _panel = new PanelContainer
        {
            Name = "ModelibSelectorPanel",
            Visible = false,
            AnchorLeft = 1, AnchorRight = 1,
            OffsetLeft = -560, OffsetRight = -16, OffsetTop = 38,
            CustomMinimumSize = new Vector2(544, 0),
        };
        _panel.AddThemeStyleboxOverride("panel", style);

        // Place VBoxContainer directly inside PanelContainer so Godot 4 computes natural content height
        // (ScrollContainer reports vertical minimum height 0 in Godot 4 and collapses auto-sized panels).
        _panelBody = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(512, 0),
        };
        _panelBody.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(_panelBody);
        _layer.AddChild(_panel);

        tree.Root.CallDeferred(Node.MethodName.AddChild, _layer);
    }

    private static void RebuildPanelContents()
    {
        if (_panelBody == null || !GodotObject.IsInstanceValid(_panelBody)) return;
        foreach (Node child in _panelBody.GetChildren())
        {
            _panelBody.RemoveChild(child);
            child.QueueFree();
        }

        // Header bar
        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 8);
        var title = new Label
        {
            Text = "Modelib Models (F8 Play · F9 Close)",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            Modulate = new Color(0.92f, 0.96f, 1.0f),
        };
        title.AddThemeFontSizeOverride("font_size", 17);
        header.AddChild(title);

        var scopeBtn = new Button { Text = _combatOnly ? "Scope: Combat Only" : "Scope: Full Run" };
        scopeBtn.Pressed += () =>
        {
            _combatOnly = !_combatOnly;
            SaveSettings();
            RebuildPanelContents();
        };
        header.AddChild(scopeBtn);

        var rescanBtn = new Button { Text = "Rescan" };
        rescanBtn.Pressed += () => ModelibApi.ReloadModels();
        header.AddChild(rescanBtn);

        var closeBtn = new Button { Text = "X" };
        closeBtn.Pressed += () => ShowPanel(false);
        header.AddChild(closeBtn);
        _panelBody.AddChild(header);

        _panelBody.AddChild(new HSeparator());

        var models = ModelibApi.Models;
        var installedRuntimes = ModelibApi.Runtimes.Select(r => r.Id).ToHashSet(System.StringComparer.Ordinal);

        if (models.Count == 0)
        {
            _panelBody.AddChild(new Label
            {
                Text = "No model packages found.\nSubscribe to a Modelib model on Steam Workshop, enable it in Mods,\nor drop a local .modelpack onto this window for testing.",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                Modulate = new Color(0.8f, 0.82f, 0.86f),
            });
        }
        else
        {
            VBoxContainer listContainer;
            if (models.Count > 8)
            {
                var scroll = new ScrollContainer
                {
                    CustomMinimumSize = new Vector2(512, 360),
                    HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
                };
                listContainer = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                listContainer.AddThemeConstantOverride("separation", 6);
                scroll.AddChild(listContainer);
                _panelBody.AddChild(scroll);
            }
            else
            {
                listContainer = _panelBody;
            }

            // "Auto (match character)" option
            var autoRow = new HBoxContainer();
            autoRow.AddThemeConstantOverride("separation", 6);
            autoRow.AddChild(new Label
            {
                Text = "Auto-select by character",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                Modulate = _playModelId == null ? new Color(0.55f, 0.95f, 0.65f) : new Color(0.75f, 0.78f, 0.82f),
            });
            var autoPlayBtn = new Button
            {
                Text = _playModelId == null ? "[Selected] Play" : "Play",
                Modulate = _playModelId == null ? new Color(0.65f, 1.0f, 0.75f) : Colors.White,
            };
            autoPlayBtn.Pressed += () => SelectModel("play", null);
            autoRow.AddChild(autoPlayBtn);
            var autoAdvBtn = new Button
            {
                Text = _adviseModelId == null ? "[Selected] Advise" : "Advise",
                Modulate = _adviseModelId == null ? new Color(0.65f, 1.0f, 0.75f) : Colors.White,
            };
            autoAdvBtn.Pressed += () => SelectModel("advise", null);
            autoRow.AddChild(autoAdvBtn);
            listContainer.AddChild(autoRow);

            foreach (var m in models)
            {
                var box = new VBoxContainer();
                var row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 6);
                string chars = m.Characters is { Count: > 0 } c
                    ? (c.Count >= 6 ? " [All 6]" : $" [{string.Join(",", c)}]")
                    : "";
                string runningTag = m.Running ? " (running)" : "";
                bool isPlay = _playModelId == m.Id;
                bool isAdv = _adviseModelId == m.Id;

                row.AddChild(new Label
                {
                    Text = $"{m.Name} v{m.Version}{chars}{runningTag}",
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    VerticalAlignment = VerticalAlignment.Center,
                    ClipText = true,
                    Modulate = (m.Running || isPlay) ? new Color(0.55f, 0.95f, 0.65f) : Colors.White,
                });

                if (m.Roles.Contains("play"))
                {
                    var pBtn = new Button
                    {
                        Text = isPlay ? "[Selected] Play" : "Play",
                        Modulate = isPlay ? new Color(0.65f, 1.0f, 0.75f) : Colors.White,
                    };
                    string id = m.Id;
                    pBtn.Pressed += () => SelectModel("play", id);
                    row.AddChild(pBtn);
                }
                if (m.Roles.Contains("advise"))
                {
                    var aBtn = new Button
                    {
                        Text = isAdv ? "[Selected] Advise" : "Advise",
                        Modulate = isAdv ? new Color(0.65f, 1.0f, 0.75f) : Colors.White,
                    };
                    string id = m.Id;
                    aBtn.Pressed += () => SelectModel("advise", id);
                    row.AddChild(aBtn);
                }
                box.AddChild(row);

                // Check missing shared runtime and offer a 1-click jump to Steam Workshop!
                if (!string.IsNullOrWhiteSpace(m.Runtime) && !installedRuntimes.Contains(m.Runtime))
                {
                    var warnRow = new HBoxContainer();
                    warnRow.AddChild(new Label
                    {
                        Text = $"Missing runtime: {m.Runtime}",
                        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                        VerticalAlignment = VerticalAlignment.Center,
                        Modulate = new Color(1.0f, 0.68f, 0.32f),
                    });
                    string? wsId = ModelibApi.MissingRuntimeWorkshopId(m);
                    if (!string.IsNullOrWhiteSpace(wsId))
                    {
                        var subBtn = new Button { Text = "Open Workshop to Subscribe" };
                        string targetWs = wsId;
                        subBtn.Pressed += () => OS.ShellOpen($"steam://url/CommunityFilePage/{targetWs}");
                        warnRow.AddChild(subBtn);
                    }
                    box.AddChild(warnRow);
                }
                listContainer.AddChild(box);
            }
        }

        var problems = ModelibApi.ModelProblems;
        if (problems.Count > 0)
        {
            _panelBody.AddChild(new HSeparator());
            foreach (string prob in problems.Take(3))
            {
                _panelBody.AddChild(new Label
                {
                    Text = "! " + prob,
                    AutowrapMode = TextServer.AutowrapMode.WordSmart,
                    Modulate = new Color(1.0f, 0.55f, 0.55f),
                });
            }
        }

        ResetPanelSizeDeferred();
    }

    private static void SelectModel(string role, string? id)
    {
        if (role == "play") _playModelId = id;
        else _adviseModelId = id;
        ModelibApi.SetPreferredModel(role, id);
        SaveSettings();
        Say($"{role} model: {id ?? "auto"}");
        RebuildPanelContents();
    }
}
