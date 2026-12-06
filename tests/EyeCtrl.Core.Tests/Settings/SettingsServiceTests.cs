namespace EyeCtrl.Core.Tests.Settings;
using System.Text.Json.Nodes;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;

public class SettingsServiceTests
{
    // Box-wide named-kernel-object rule (AGENTS.md): tests that persist never take the
    // production writer mutex — each constructs its service with a GUID-suffixed name.
    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void SaveAndLoad_RoundTrips_AllSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 600;
            settings.Cursor.SmoothingFactor = 0.7;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);
            var loaded = service.Load();
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
            Check.That(loaded.Cursor.SmoothingFactor).IsEqualTo(0.7);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_WhenFileDoesNotExist_ReturnsDefaults()
    {
        var service = new SettingsService("/nonexistent/path.json");
        var settings = service.Load();
        Check.That(settings).IsNotNull();
        Check.That(settings.Dwell.ActivationButtonDwellMs).IsEqualTo(700);
    }

    [Fact]
    public void Load_MalformedLanguagePack_IsSanitizedToEmpty_OtherSettingsSurvive()
    {
        // LanguagePack is a path ingredient (dictionary/trie reads, user-dictionary write): a
        // hand-edited "..\..\evil" must be reset to "" (auto-detect) WITHOUT tripping the
        // whole-file defaults wipe — that would punish one bad string by reverting every
        // configured value the user relies on.
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var json = """
            {
                "keyboard": { "languagePack": "..\\..\\evil", "keySizeMultiplier": 1.5 },
                "dwell": { "activationButtonDwellMs": 800 }
            }
            """;
            File.WriteAllText(tempPath, json);
            var service = new SettingsService(tempPath);
            var settings = service.Load();

            Check.That(settings.Keyboard.LanguagePack).IsEqualTo("");
            Check.That(settings.Keyboard.KeySizeMultiplier).IsEqualTo(1.5);
            Check.That(settings.Dwell.ActivationButtonDwellMs).IsEqualTo(800);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_MigratesDragStartToDrag_InVisibleActions()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var json = """
            {
                "actionMenu": {
                    "visibleActions": ["leftClick", "rightClick", "doubleClick", "dragStart", "scrollUp", "scrollDown", "pinNote"]
                },
                "selectionMode": "ManualSelection",
                "dwell": { "activationButtonDwellMs": 800 }
            }
            """;
            File.WriteAllText(tempPath, json);
            var service = new SettingsService(tempPath);
            var settings = service.Load();

            Check.That(settings.ActionMenu.VisibleActions).Contains(InteractionAction.Drag);
            Check.That(settings.SelectionMode).IsEqualTo(SelectionMode.ManualSelection);
            Check.That(settings.Dwell.ActivationButtonDwellMs).IsEqualTo(800);
        }
        finally { File.Delete(tempPath); }
    }

    // The seed from the deprecated manualSelection.enabled flag (SettingsService.SeedSelectionMode)
    // runs on BOTH load paths — the whole-graph fast path and the per-section repair — but no
    // existing test reaches either: the explicit-key migration test above passes selectionMode
    // and stays green with the seed deleted (review r1 rejection 4). A pre-SelectionMode file
    // carries only the flag; without the seed the app boots in None instead of the user's
    // configured manual selection.
    [Fact]
    public void Load_SeedsSelectionMode_FromTheDeprecatedManualSelectionFlag()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            const string json = """
            {
                "manualSelection": { "enabled": true },
                "dwell": { "activationButtonDwellMs": 800 }
            }
            """;
            File.WriteAllText(tempPath, json);
            var settings = new SettingsService(tempPath).Load();

            Check.That(settings.SelectionMode).IsEqualTo(SelectionMode.ManualSelection);
            Check.That(settings.ManualSelection.Enabled).IsTrue();
            Check.That(settings.Dwell.ActivationButtonDwellMs).IsEqualTo(800);
        }
        finally { File.Delete(tempPath); }
    }

    // The repair path seeds too: a damaged sibling section routes the load through the per-section
    // repair, and the surviving manualSelection section must still promote the mode.
    [Fact]
    public void Load_SeedsSelectionMode_OnTheSectionRepairPath_Too()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            const string json = """
            {
                "keyboard": null,
                "manualSelection": { "enabled": true },
                "dwell": { "activationButtonDwellMs": 800 }
            }
            """;
            File.WriteAllText(tempPath, json);
            var settings = new SettingsService(tempPath).Load();

            Check.That(settings.SelectionMode).IsEqualTo(SelectionMode.ManualSelection);
            Check.That(settings.ManualSelection.Enabled).IsTrue();
            Check.That(settings.Dwell.ActivationButtonDwellMs).IsEqualTo(800);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_MigrationWriteBack_IsAtomic_AndLeavesNoTempFile()
    {
        // The migration rewrite happens during startup. A torn write there leaves the settings file
        // unparseable, and Load answers that with all-defaults — every configured value silently gone.
        // Temp file + rename is the guarantee; this pins its observable consequences.
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var json = """
            {
                "actionMenu": {
                    "visibleActions": ["leftClick", "dragStart", "scrollUp"]
                },
                "dwell": { "activationButtonDwellMs": 800 }
            }
            """;
            File.WriteAllText(tempPath, json);
            var service = new SettingsService(tempPath);
            service.Load();

            Check.That(File.Exists(tempPath + ".tmp")).IsFalse();

            // The migrated form really reached disk: a second Load sees no dragStart to migrate and
            // still returns the user's value rather than the default.
            Check.That(File.ReadAllText(tempPath)).Not.Contains("dragStart");
            Check.That(service.Load().Dwell.ActivationButtonDwellMs).IsEqualTo(800);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_RemovesDragEnd_FromVisibleActions()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var json = """
            {
                "actionMenu": {
                    "visibleActions": ["leftClick", "dragEnd", "scrollUp"]
                }
            }
            """;
            File.WriteAllText(tempPath, json);
            var service = new SettingsService(tempPath);
            var settings = service.Load();

            Check.That(settings.ActionMenu.VisibleActions).Contains(InteractionAction.Drag);
            Check.That(settings.ActionMenu.VisibleActions).HasSize(3);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_MigratesDragStart_CaseInsensitive()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var json = """
            {
                "actionMenu": {
                    "visibleActions": ["leftClick", "DragStart", "scrollUp"]
                }
            }
            """;
            File.WriteAllText(tempPath, json);
            var service = new SettingsService(tempPath);
            var settings = service.Load();

            Check.That(settings.ActionMenu.VisibleActions).Contains(InteractionAction.Drag);
            Check.That(settings.ActionMenu.VisibleActions).HasSize(3);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_ClampsOutOfRangeGazeIndicator_InsteadOfResettingEverything()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 600;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);

            // Hand-edit the file the way a user would: one out-of-range indicator value.
            var root = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            root["manualSelection"]!["gazeIndicatorOuterDiameter"] = 250;
            File.WriteAllText(tempPath, root.ToJsonString());

            var loaded = service.Load();
            Check.That(loaded.ManualSelection.GazeIndicatorOuterDiameter).IsEqualTo(200);
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_ClampsOutOfRangeManualSelectionTargeting_InsteadOfResettingEverything()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 600;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);

            // Hand-edit the file the way a user would: an out-of-range hold radius and a stability
            // window below K (which would otherwise make onset impossible and selection dead).
            var root = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            root["manualSelection"]!["holdRadiusLogical"] = 5000;
            root["manualSelection"]!["stabilityWindowSize"] = 1;
            File.WriteAllText(tempPath, root.ToJsonString());

            var loaded = service.Load();
            Check.That(loaded.ManualSelection.HoldRadiusLogical).IsEqualTo(300);
            Check.That(loaded.ManualSelection.StabilityWindowSize)
                .IsEqualTo(loaded.ManualSelection.StabilitySampleCount);
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_ClampsKeyboardDwellsBelowTheFloor_InsteadOfResettingEverything()
    {
        // The keyboard family's floor rose to 300 (half of it is the 150 ms blink-credit bound). A
        // file saved before that floor — or hand-edited below it — holds 100, which the raised setter
        // guard would now reject DURING deserialisation; Load answers a setter throw with a brand-new
        // EyeCtrlSettings, wiping every configured value over one number that was legal when written.
        // The raw-JSON clamp must lift both keyboard dwells and keep the rest of the file.
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 600;
            settings.Cursor.SmoothingFactor = 0.7;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);

            // Hand-edit the file the way a user would: the three keyboard dwells below the floor.
            var root = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            root["dwell"]!["keyboardKeyDwellMs"] = 100;
            root["dwell"]!["keyboardPredictionDwellMs"] = 150;
            root["dwell"]!["keyboardCompletionDwellMs"] = 120;
            File.WriteAllText(tempPath, root.ToJsonString());

            var loaded = service.Load();
            Check.That(loaded.Dwell.KeyboardKeyDwellMs).IsEqualTo(300);
            Check.That(loaded.Dwell.KeyboardPredictionDwellMs).IsEqualTo(300);
            Check.That(loaded.Dwell.KeyboardCompletionDwellMs).IsEqualTo(300);
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
            Check.That(loaded.Cursor.SmoothingFactor).IsEqualTo(0.7);

            // The lift is persisted: the stale number must not sit on disk to be re-read (or shown
            // by another tool) as the user's setting.
            var onDisk = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            Check.That((int)onDisk["dwell"]!["keyboardKeyDwellMs"]!).IsEqualTo(300);
            Check.That((int)onDisk["dwell"]!["keyboardCompletionDwellMs"]!).IsEqualTo(300);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_AnOldFileWithoutTheCompletionKey_UsesTheNewDefault()
    {
        // F24 adds keyboardCompletionDwellMs. A file written before the key exists must load as
        // the 700 default — the owner's chosen completion look — not as the prediction dwell and
        // not as a whole-file reset.
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.KeyboardCompletionDwellMs = 1200;
            settings.Dwell.ActivationButtonDwellMs = 650;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);

            // Remove the key the way a pre-F24 file lacks it.
            var root = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            Check.That(root["dwell"]!.AsObject().Remove("keyboardCompletionDwellMs")).IsTrue();
            File.WriteAllText(tempPath, root.ToJsonString());

            var loaded = service.Load();
            Check.That(loaded.Dwell.KeyboardCompletionDwellMs).IsEqualTo(700);
            Check.That(loaded.Dwell.KeyboardPredictionDwellMs).IsEqualTo(500);
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(650);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_ClampsAKeyboardDwellAboveTheCeiling_InsteadOfResettingEverything()
    {
        // The other end of the same clamp: a dwell past 1500 would wait past every other surface in
        // the app, and the pre-floor behaviour (whole-file default wipe) is the one outcome the
        // hand-editor must not get for a mistyped digit.
        var tempPath = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 600;
            var service = new SettingsService(tempPath, SettingsWriter.App, TestMutexName());
            service.Save(settings);

            var root = JsonNode.Parse(File.ReadAllText(tempPath))!.AsObject();
            root["dwell"]!["keyboardKeyDwellMs"] = 4000;
            root["dwell"]!["keyboardCompletionDwellMs"] = 4000;
            File.WriteAllText(tempPath, root.ToJsonString());

            var loaded = service.Load();
            Check.That(loaded.Dwell.KeyboardKeyDwellMs).IsEqualTo(1500);
            Check.That(loaded.Dwell.KeyboardCompletionDwellMs).IsEqualTo(1500);
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
        }
        finally { File.Delete(tempPath); }
    }
}
