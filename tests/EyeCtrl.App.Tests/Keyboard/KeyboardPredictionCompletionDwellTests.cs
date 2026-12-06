namespace EyeCtrl.App.Tests.Keyboard;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.Controls;
using EyeCtrl.Core.Adaptation;
using EyeCtrl.Core.Keyboard;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Prediction;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using Microsoft.Extensions.Logging;
using NFluent;
using Xunit;

/// <summary>
/// F24 (owner choice G, 03.12): a suggestion that COMPLETES a typed word gets a longer look —
/// <c>KeyboardCompletionDwellMs</c>, default 700 — while a next-word suggestion (nothing typed:
/// at the start, after a Space, after a pick / the F7 chain) keeps the prediction dwell. The
/// evidence is the F23 replay: the undone picks of 30.11 were almost all mid-word completions,
/// and a 700 ms look prevented about 7 of the 15 while touching no chain pick.
///
/// <para>
/// Same off-screen HwndSource probe as <see cref="KeyboardPredictionRearmLatchTests"/>: no
/// Show(), no visible window, no audio. Every sample is driven through the real
/// <c>UpdateGaze</c> path, so the render, the per-slot target registration, the detector and
/// the outline fill all run. Gaze traces are synthetic: a fixed point on a slot at a 25 ms
/// cadence.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class KeyboardPredictionCompletionDwellTests
{
    private const int WsPopup = unchecked((int)0x80000000);

    private const int KeyDwellMs = 450;
    private const int CooldownMs = 400;
    private const int PredictionDwellMs = 500;
    private const int CompletionDwellMs = 700;
    private const long StepUs = 25_000;

    private sealed class InMemoryDictProvider : IDictionaryProvider
    {
        private readonly Dictionary<string, int> _words;
        public InMemoryDictProvider(Dictionary<string, int> words) => _words = words;
        public Dictionary<string, int> Load() => new(_words);
        public void Save(Dictionary<string, int> words) { }
    }

    /// <summary>Collects the E1 lines the pick assertions read (content-free by contract).</summary>
    private sealed class Capture : ILogger<KeyboardViewModel>
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (!message.StartsWith("KB-E1 ", StringComparison.Ordinal)) return;
            lock (_gate) _lines.Add(message);
        }

        public List<string> All() { lock (_gate) return _lines.ToList(); }
    }

    private sealed record Probe(
        KeyboardWindow Window, KeyboardViewModel Vm, FrameworkElement Content,
        HwndSource Source, WeakReferenceMessenger Messenger, DwellDetector PredictionDetector,
        Capture Log) : IDisposable
    {
        public void Dispose() { Source.Dispose(); Window.Close(); }
    }

    private static KeyboardLayout ShippedQwerty() =>
        KeyboardLayoutLoader.Load(Path.Combine(SourceScanner.RepoRoot().FullName,
            "src", "EyeCtrl.App", "Resources", "Layouts", "qwerty.json"));

    private static DwellDetector PredictionDetector(KeyboardWindow w) =>
        (DwellDetector)typeof(KeyboardWindow)
            .GetField("_predictionDwellDetector", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(w)!;

    private static List<DwellOutlineOverlay?> PredictionOutlines(KeyboardWindow w) =>
        (List<DwellOutlineOverlay?>)typeof(KeyboardWindow)
            .GetField("_predictionOutlines", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(w)!;

    private static Probe Open(Dictionary<string, int> words,
        int predictionDwellMs = PredictionDwellMs, int completionDwellMs = CompletionDwellMs,
        IDwellDetectorRegistry? registry = null)
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        settings.Keyboard.SmartCapitalizationEnabled = false;

        var log = new Capture();
        var vm = new KeyboardViewModel(settings, messenger, logger: log);
        vm.UseE1Recorder(new KeyboardE1Recorder(log, () => 0L, edgeTallyMinFires: 1));
        vm.SetOrchestrator(new PredictionOrchestrator(
            new WordPredictor(new InMemoryDictProvider(words), "QWERTY"), lmPredictor: null));

        var w = new KeyboardWindow(dwellRegistry: registry);
        // The real window is never shown: its content is lifted into the off-screen HwndSource
        // below. Prepare makes that explicit to the no-visible-window guard (Opacity 0, no
        // activation) instead of relying on a waiver.
        InvisibleTestWindow.Prepare(w);
        w.SetViewModel(vm);
        w.LoadLayout(ShippedQwerty(), 1.0,
            keyDwellMs: KeyDwellMs, predictionDwellMs: predictionDwellMs, cooldownMs: CooldownMs,
            completionDwellMs: completionDwellMs);

        var content = (FrameworkElement)w.Content;
        w.Content = null;

        var source = new HwndSource(new HwndSourceParameters("kb-prediction-completion-probe")
        {
            WindowStyle = WsPopup,
            PositionX = -30000,
            PositionY = -30000,
            Width = 1,
            Height = 1,
        });

        var factor = 1.0 / source.CompositionTarget!.TransformToDevice.M11;
        content.LayoutTransform = new ScaleTransform(factor, factor);
        source.RootVisual = content;
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();

        Check.WithCustomMessage(
                "No PresentationSource: UpdateGaze's gate would catch PointToScreen's throw and "
                + "every assertion would pass VACUOUSLY. Fix the environment or the fixture.")
            .That(PresentationSource.FromVisual(content)).IsNotNull();

        return new Probe(w, vm, content, source, messenger, PredictionDetector(w), log);
    }

    /// <summary>
    /// Learns ("hello" → "world") and ("hello" → "there") twice each, then commits one more
    /// "hello": the view-model is left at a word boundary (_previousWord = "hello", empty input),
    /// where the bar offers next-word suggestions.
    /// </summary>
    private static void SeedWords(Probe probe)
    {
        void Commit(string word)
        {
            probe.Vm.CurrentInput = word;
            probe.Vm.HandleSpace();
        }

        for (var round = 0; round < 2; round++)
        {
            Commit("hello");
            Commit("world");
            Commit("hello");
            Commit("there");
        }

        Commit("hello");
    }

    /// <summary>A render with at least one typed letter: the bar shows completions of "hel".</summary>
    private static Probe ShowCompletionBar(Dictionary<string, int>? words = null)
    {
        var probe = Open(words ?? new Dictionary<string, int>
        {
            ["hello"] = 100, ["helmet"] = 80, ["help"] = 60, ["world"] = 50, ["there"] = 40,
        });
        SeedWords(probe);
        probe.Vm.CurrentInput = "hel";
        probe.Window.UpdatePredictions();
        probe.Content.UpdateLayout();
        return probe;
    }

    /// <summary>
    /// The rule's boundary: exactly one typed letter. The first completion state a word can be
    /// in, and the one an off-by-one on <c>prefixlen ≥ 1</c> would silently demote to 500 ms.
    /// </summary>
    private static Probe ShowOneLetterCompletionBar()
    {
        var probe = Open(new Dictionary<string, int>
        {
            ["hello"] = 100, ["helmet"] = 80, ["help"] = 60, ["world"] = 50, ["there"] = 40,
        });
        SeedWords(probe);
        probe.Vm.CurrentInput = "h";
        probe.Window.UpdatePredictions();
        probe.Content.UpdateLayout();
        return probe;
    }

    /// <summary>A render with nothing typed: the bar shows next words after the seeded "hello".</summary>
    private static Probe ShowNextWordBar()
    {
        var probe = Open(new Dictionary<string, int> { ["hello"] = 100, ["world"] = 100, ["there"] = 100 });
        SeedWords(probe);
        probe.Vm.CurrentInput = "";
        probe.Window.UpdatePredictions();
        probe.Content.UpdateLayout();
        return probe;
    }

    private static void PlaceTargets(Probe probe)
        => probe.Window.UpdateGaze(new PhysicalPoint(-99999, -99999), 0);

    private static PhysicalPoint SlotCenter(Probe probe, string id)
        => probe.PredictionDetector.Targets.First(target => target.Id == id).Center;

    private static long TargetDwellUs(Probe probe, string id)
        => probe.PredictionDetector.Targets.First(target => target.Id == id).DwellTimeMicroseconds;

    private static void Feed(Probe probe, PhysicalPoint point, long fromUs, long toUs, bool layout = true)
    {
        for (var ts = fromUs; ts <= toUs; ts += StepUs)
        {
            probe.Window.UpdateGaze(point, ts);
            if (!layout) continue;
            // The real UI thread runs a layout pass between gaze samples. The probe has no
            // dispatcher loop, so run it here or re-rendered cells never acquire a size and
            // UpdatePredictionTargetPositions registers nothing after a render.
            probe.Content.UpdateLayout();
        }
    }

    private static List<string> CollectPicks(Probe probe)
    {
        var picks = new List<string>();
        probe.Messenger.Register<PredictionSelectedMessage>(probe, (_, m) => picks.Add(m.Word));
        return picks;
    }

    // ---- the rule ---------------------------------------------------------------------------

    [StaFact]
    public void ACompletionSlot_Uses700Ms_AndDoesNotFireAt500()
    {
        var probe = ShowCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");
            Check.WithCustomMessage("arrange: the bar must be a completion bar (\"hel\" typed)")
                .That(probe.Vm.CurrentInput).IsEqualTo("hel");
            Check.WithCustomMessage("a completion target must register the completion dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(CompletionDwellMs * 1000L);

            // 525 ms on the slot: past the prediction dwell, short of the completion dwell.
            Feed(probe, slot, 100_000, 625_000);
            Check.WithCustomMessage("a completion fired before its 700 ms look").That(picks).IsEmpty();

            // 25 ms steps from 100 ms: the 19th sample (575 ms after entry) is still short, the
            // 21st (600 ms) is still short of 700, and the fire lands at 800 ms.
            Feed(probe, slot, 650_000, 900_000);
            Check.WithCustomMessage("the completion did not fire").That(picks).HasSize(1);
            Check.That(picks[0]).IsEqualTo("hello");

            var pickLine = probe.Log.All().Single(line => line.StartsWith("KB-E1 pick ", StringComparison.Ordinal));
            Check.WithCustomMessage("the pick line lost the typed prefix: " + pickLine)
                .That(pickLine).Contains("prefixlen=3 ");
            Check.WithCustomMessage("the pick line does not name the effective completion dwell: " + pickLine)
                .That(pickLine).EndsWith($" dwellms={CompletionDwellMs}");
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void AOneLetterPrefix_IsAlreadyACompletion_Uses700Ms_AndDoesNotFireAt500()
    {
        // F24 fixup-01 (review 01, F1): the rule's boundary. Every other fixture types "hel";
        // an off-by-one (`typedLetters == 0` read as `<= 1`) would give the first and most
        // common completion state the old 500 ms with nothing turning red.
        var probe = ShowOneLetterCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");
            Check.WithCustomMessage("arrange: the bar must be a one-letter completion bar (\"h\" typed)")
                .That(probe.Vm.CurrentInput).IsEqualTo("h");
            Check.WithCustomMessage("a one-letter completion must already register the completion dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(CompletionDwellMs * 1000L);

            // 525 ms on the slot: past the prediction dwell, short of the completion dwell.
            Feed(probe, slot, 100_000, 625_000);
            Check.WithCustomMessage("a one-letter completion fired before its 700 ms look")
                .That(picks).IsEmpty();

            // The same cadence as the "hel" test: the fire lands at 800 ms.
            Feed(probe, slot, 650_000, 900_000);
            Check.WithCustomMessage("the one-letter completion did not fire").That(picks).HasSize(1);
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void ANextWordSlot_Uses500Ms()
    {
        var probe = ShowNextWordBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");
            Check.WithCustomMessage("arrange: the bar must be a next-word bar (nothing typed)")
                .That(probe.Vm.CurrentInput).IsEmpty();
            Check.WithCustomMessage("a next-word target must keep the prediction dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(PredictionDwellMs * 1000L);

            // 100 ms + 20 × 25 ms = 600 ms: exactly 500 ms of target time.
            Feed(probe, slot, 100_000, 600_000);
            Check.WithCustomMessage("a next-word suggestion did not fire at 500 ms").That(picks).HasSize(1);
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void AChainPickAfterAPick_Uses500Ms_NotTheCompletionDwell()
    {
        // The F7 fast lane: the first pick is a completion (700); the pick re-renders the bar at a
        // word boundary (prefix 0), and the chain slot must still fire after 500 ms.
        var probe = ShowCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var first = SlotCenter(probe, "pred_0");

            Feed(probe, first, 100_000, 900_000);        // the completion pick fires at 800 ms
            Check.WithCustomMessage("arrange: the completion pick did not happen").That(picks).HasSize(1);
            Check.WithCustomMessage("the pick did not leave a word boundary (prefix 0)")
                .That(probe.Vm.CurrentInput).IsEmpty();

            var second = SlotCenter(probe, "pred_1");
            Check.WithCustomMessage("the after-pick bar has no second slot - the fixture is wrong")
                .That(second).IsNotEqualTo(first);

            // The bar's 400 ms cooldown after the pick, then a 500 ms dwell: fire by ~1725 ms.
            // A chain slot on the 700 ms completion dwell could not fire before ~1925 ms.
            Feed(probe, second, 925_000, 1_775_000);
            Check.WithCustomMessage("the chain pick did not use the 500 ms next-word dwell")
                .That(picks).HasSize(2);

            var picksE1 = probe.Log.All()
                .Where(line => line.StartsWith("KB-E1 pick ", StringComparison.Ordinal)).ToList();
            Check.WithCustomMessage("the chain pick line lost its typed prefix: " + picksE1[^1])
                .That(picksE1[^1]).Contains("prefixlen=0 ");
            Check.WithCustomMessage("the chain pick line does not name the prediction dwell: " + picksE1[^1])
                .That(picksE1[^1]).EndsWith($" dwellms={PredictionDwellMs}");
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void AChainOnTheJustPickedSlot_AfterALeave_Uses500Ms_NotTheCompletionDwell()
    {
        // Review 02, F2: the commonest F7 chain lands the next word in the slot JUST picked
        // (usually slot 0). That slot re-registers while its re-arm latch is still live, so a
        // latch-aware dwell could silently give it the completion time. Leaving the bar past the
        // cooldown and the latch's 120 ms leave must leave it registered on the next-word dwell.
        var probe = ShowCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var pickedSlot = SlotCenter(probe, "pred_0");

            Feed(probe, pickedSlot, 100_000, 900_000);   // the completion pick fires at 800 ms
            Check.WithCustomMessage("arrange: the completion pick did not happen").That(picks).HasSize(1);
            Check.WithCustomMessage("the pick did not leave a word boundary (prefix 0)")
                .That(probe.Vm.CurrentInput).IsEmpty();

            // Off the bar, past the pick cooldown AND the latch's 120 ms continuous leave, so
            // pred_0 is no longer latched when the gaze returns. Its live target must be on the
            // next-word dwell: under a latch-aware 700 it would stay at 700 after the leave.
            Feed(probe, new PhysicalPoint(-99999, -99999), 925_000, 1_350_000);
            Check.WithCustomMessage("the picked slot's next-word target is not on the prediction dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(PredictionDwellMs * 1000L);

            // Back on the same slot: 500 ms after entry (1375 + 500 = 1875). A 700 ms
            // re-registration could not fire before 2075 ms.
            var sameSlot = SlotCenter(probe, "pred_0");
            Feed(probe, sameSlot, 1_375_000, 1_900_000);
            Check.WithCustomMessage("the same-slot chain did not fire on the 500 ms next-word dwell")
                .That(picks).HasSize(2);

            var picksE1 = probe.Log.All()
                .Where(line => line.StartsWith("KB-E1 pick ", StringComparison.Ordinal)).ToList();
            Check.WithCustomMessage("the same-slot chain pick line lost its typed prefix: " + picksE1[^1])
                .That(picksE1[^1]).Contains("prefixlen=0 ");
            Check.WithCustomMessage("the same-slot chain pick line does not name the prediction dwell: " + picksE1[^1])
                .That(picksE1[^1]).EndsWith($" dwellms={PredictionDwellMs}");
        }
        finally { probe.Dispose(); }
    }

    // ---- the state switch -------------------------------------------------------------------

    [StaFact]
    public void A0ToTypedSwitch_OnARender_ReRegistersTheSlotsWith700Ms_AndNeverFiresEarly()
    {
        var probe = ShowNextWordBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");

            // 400 ms of a 500 ms next-word look: no pick yet.
            Feed(probe, slot, 100_000, 500_000);
            Check.That(picks).IsEmpty();

            // The prefix becomes >= 1 on a render: re-register with the completion dwell. The
            // simple rule restarts the look, so nothing may fire at the OLD 500 ms boundary or
            // at the old 700 ms boundary measured from the original entry.
            probe.Vm.CurrentInput = "hel";
            probe.Window.UpdatePredictions();
            probe.Content.UpdateLayout();
            Feed(probe, slot, 525_000, 900_000);
            Check.WithCustomMessage("a kept look fired early across the 0 -> >=1 switch").That(picks).IsEmpty();
            Check.WithCustomMessage("the re-registered slot did not take the completion dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(CompletionDwellMs * 1000L);

            // The restart began at 525 ms; 700 ms later is 1225 ms.
            Feed(probe, slot, 925_000, 1_250_000);
            Check.WithCustomMessage("the restarted completion look did not fire").That(picks).HasSize(1);
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void ATypedTo0Switch_OnARender_GoesBackTo500Ms()
    {
        var probe = ShowCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");

            // 400 ms of a 700 ms completion look: no pick yet.
            Feed(probe, slot, 100_000, 500_000);
            Check.That(picks).IsEmpty();

            // A Space/pick render at the boundary: prefix 0, so re-register with 500 ms. The
            // simple rule restarts the look; a kept target must not fire at either boundary.
            probe.Vm.CurrentInput = "";
            probe.Window.UpdatePredictions();
            probe.Content.UpdateLayout();
            Feed(probe, slot, 525_000, 950_000);
            Check.WithCustomMessage("the look kept its completion dwell across the >=1 -> 0 switch")
                .That(picks).IsEmpty();
            Check.WithCustomMessage("the re-registered slot did not go back to the prediction dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(PredictionDwellMs * 1000L);

            // The restart began at 525 ms; 500 ms later is 1025 ms.
            Feed(probe, slot, 975_000, 1_100_000);
            Check.WithCustomMessage("the restarted next-word look did not fire at 500 ms").That(picks).HasSize(1);
        }
        finally { probe.Dispose(); }
    }

    // ---- F8 and the outline -----------------------------------------------------------------

    [StaFact]
    public void TheLongLookRePick_StaysAt1000MsAfterTheCooldown()
    {
        var probe = ShowCompletionBar();
        try
        {
            var picks = CollectPicks(probe);
            PlaceTargets(probe);
            var slot = SlotCenter(probe, "pred_0");

            // The completion pick at 800 ms latches the slot; the resting gaze starts the long
            // look only after the bar's 400 ms cooldown. 1000 ms of on-slot credit ends at
            // 800 + 400 + 1000 = 2200 ms. At 2175 ms it must not have re-picked.
            Feed(probe, slot, 100_000, 2_175_000);
            Check.WithCustomMessage("the F8 long look re-picked before its 1000 ms").That(picks).HasSize(1);

            Feed(probe, slot, 2_200_000, 2_250_000);
            Check.WithCustomMessage("the F8 long look did not re-pick at 1000 ms after the cooldown")
                .That(picks).HasSize(2);
        }
        finally { probe.Dispose(); }
    }

    [StaFact]
    public void TheOutlineFill_ReachesFullAtTheSlotsOwnDwell()
    {
        var completion = ShowCompletionBar();
        try
        {
            PlaceTargets(completion);
            var slot = SlotCenter(completion, "pred_0");
            Feed(completion, slot, 100_000, 450_000);   // 350 ms of a 700 ms look

            Check.WithCustomMessage("the completion progress is not elapsed/700")
                .That(completion.PredictionDetector.GetProgress("pred_0")).IsCloseTo(0.5, 1e-9);
            Check.WithCustomMessage("the completion outline does not fill at the completion rate")
                .That(PredictionOutlines(completion.Window)[0]!.Outline.StrokeThickness)
                .IsCloseTo(0.5 * DwellOutlineOverlay.MaxThickness, 1e-9);
        }
        finally { completion.Dispose(); }

        var nextWord = ShowNextWordBar();
        try
        {
            PlaceTargets(nextWord);
            var slot = SlotCenter(nextWord, "pred_0");
            Feed(nextWord, slot, 100_000, 450_000);      // 350 ms of a 500 ms look

            Check.WithCustomMessage("the next-word progress is not elapsed/500")
                .That(nextWord.PredictionDetector.GetProgress("pred_0")).IsCloseTo(0.7, 1e-9);
            Check.WithCustomMessage("the next-word outline does not fill at the prediction rate")
                .That(PredictionOutlines(nextWord.Window)[0]!.Outline.StrokeThickness)
                .IsCloseTo(0.7 * DwellOutlineOverlay.MaxThickness, 1e-9);
        }
        finally { nextWord.Dispose(); }
    }

    // ---- adaptation and the ordering rule ---------------------------------------------------

    [StaFact]
    public void ACompletionIsNeverQuickerThanANextWordSuggestion_WhenTheSlidersInvert()
    {
        // KeyboardCompletionDwellMs is bounded by the prediction dwell: a stored 300 with a 900
        // prediction must still use 900 for a completion (DwellSettings' documented max rule).
        var probe = Open(new Dictionary<string, int> { ["hello"] = 100, ["helmet"] = 80, ["help"] = 60 },
            predictionDwellMs: 900, completionDwellMs: 300);
        try
        {
            SeedWords(probe);
            probe.Vm.CurrentInput = "hel";
            probe.Window.UpdatePredictions();
            probe.Content.UpdateLayout();
            PlaceTargets(probe);

            Check.WithCustomMessage("a completion undercut the prediction dwell")
                .That(TargetDwellUs(probe, "pred_0")).IsEqualTo(900_000L);
        }
        finally { probe.Dispose(); }
    }

    /// <summary>
    /// Source pin, the KeyboardFitCapTests model: KeyboardCoordinator.LoadKeyboard is the only
    /// production caller of LoadLayout, so a dwell setting that never reaches its own slot is a
    /// slider that does nothing. The file is read comment-free (<see cref="SourceScanner.StripComments"/>)
    /// and the body of <c>LoadKeyboard</c> whitespace-free, so neither a commented-out argument (its
    /// pair text still inside the comment) nor a line-break reformat can fool the pin. Each slot is
    /// then checked as an exact <c>name:settings.Dwell.…</c> pair together with the terminator that
    /// ends that argument — the comma before the next argument for the prediction slot, the closing
    /// parenthesis of the argument list for the completion slot — because an open substring also
    /// accepts a suffix on the value (for example <c>/ 1000</c>), which compiles and silently turns
    /// the setting off while the pair text stays intact. The two values are positional <c>int</c>s of
    /// the same shape, so swapping the SETTINGS while keeping the names still compiles and is
    /// invisible to a value-only check. The prediction slot must take the prediction setting, the
    /// completion slot the completion setting.
    /// </summary>
    [Fact]
    public void TheProductionLoadKeyboard_PassesTheCompletionDwell()
    {
        var source = SourceScanner.StripComments(File.ReadAllText(Path.Combine(SourceScanner.RepoRoot().FullName,
            "src", "EyeCtrl.App", "Services", "Coordinators", "KeyboardCoordinator.cs")));
        var start = source.IndexOf("public void LoadKeyboard(", StringComparison.Ordinal);
        var end = source.IndexOf("internal bool ReloadIfChanged(", StringComparison.Ordinal);
        Check.WithCustomMessage("The pin's own anchors moved: fix the pin.")
            .That(start >= 0 && end > start).IsTrue();

        var body = Regex.Replace(source[start..end], @"\s+", string.Empty);
        Check.WithCustomMessage(
                "The comment-free, whitespace-free body of LoadKeyboard (from 'public void LoadKeyboard(' "
                + "up to 'internal bool ReloadIfChanged(') does not contain "
                + "'predictionDwellMs:settings.Dwell.KeyboardPredictionDwellMs,' — the prediction "
                + "setting as the whole argument, with the comma that ends it. The terminator is "
                + "required because the pair alone is also contained in a value carrying a suffix "
                + "such as '/ 1000', which compiles and would switch the prediction dwell off. If a "
                + "later change legitimately reorders the call so this argument ends differently, "
                + "update the expected terminator; do not delete this check.")
            .That(body).Contains("predictionDwellMs:settings.Dwell.KeyboardPredictionDwellMs,");
        Check.WithCustomMessage(
                "The comment-free, whitespace-free body of LoadKeyboard (from 'public void LoadKeyboard(' "
                + "up to 'internal bool ReloadIfChanged(') does not contain "
                + "'completionDwellMs:settings.Dwell.KeyboardCompletionDwellMs)' — the completion "
                + "setting as the whole argument, with the closing parenthesis of the argument list "
                + "that ends it. The terminator is required because the pair alone is also contained "
                + "in a value carrying a suffix such as '/ 1000', which compiles and would switch the "
                + "Word Completion slider off. If a later change legitimately appends an argument "
                + "after it, update the expected terminator to the comma that would then end the "
                + "argument; do not delete this check.")
            .That(body).Contains("completionDwellMs:settings.Dwell.KeyboardCompletionDwellMs)");
    }

    [StaFact]
    public void Adaptation_MapsBothBaselinesThroughTheSameRoutedDwell_AndKeepsTheirOrder()
    {
        // The real routing path: KeyboardWindow registers its one prediction detector with
        // DwellContext.KeyboardPrediction; the DwellTimeRouter maps EVERY target's baseline
        // through the same monotone, per-surface-clamped map. A completion base (700) therefore
        // stays above a next-word base (500) after adaptation - no separate adaptive rule.
        var adaptation = new AdaptationSettings { Enabled = true };
        var provider = new EffectiveSettingsProvider(adaptation);
        var registry = new DwellDetectorRegistry();
        using var router = new DwellTimeRouter(provider, registry);

        var probe = Open(new Dictionary<string, int> { ["hello"] = 100, ["helmet"] = 80, ["help"] = 60 },
            registry: registry);
        try
        {
            SeedWords(probe);
            probe.Vm.CurrentInput = "hel";
            probe.Window.UpdatePredictions();
            probe.Content.UpdateLayout();
            PlaceTargets(probe);
            var completionBase = TargetDwellUs(probe, "pred_0");
            Check.That(completionBase).IsEqualTo(CompletionDwellMs * 1000L);

            // The controller's full forgiving fill shortens both baselines by the 0.40 band.
            provider.SetMomentaryFill(AdaptationKnob.DwellTime, DwellContext.Other,
                forgivingFill: 1.0, tighteningFill: 0.0);
            var routedCompletion = TargetDwellUs(probe, "pred_0");
            Check.WithCustomMessage("adaptation did not shorten the completion target")
                .That(routedCompletion).IsEqualTo(420_000L);   // 700 * 0.6

            probe.Vm.CurrentInput = "";
            probe.Window.UpdatePredictions();
            probe.Content.UpdateLayout();
            PlaceTargets(probe);
            var routedNextWord = TargetDwellUs(probe, "pred_0");

            Check.That(routedNextWord).IsEqualTo(300_000L);    // 500 * 0.6, at the family floor
            Check.WithCustomMessage("adaptation inverted the completion/next-word order")
                .That(routedCompletion).IsStrictlyGreaterThan(routedNextWord);
        }
        finally { probe.Dispose(); }
    }
}
