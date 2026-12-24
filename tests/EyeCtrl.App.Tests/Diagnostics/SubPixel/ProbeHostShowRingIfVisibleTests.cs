namespace EyeCtrl.App.Tests.Diagnostics.SubPixel;

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Diagnostics.SubPixel;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Tests.Services;
using EyeCtrl.Core;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

/// <summary>
/// T09: <see cref="ProbeHost.ShowRingIfVisible"/> is step 6 of <c>SubPixelProbeCoordinator</c>'s
/// restore (<c>SubPixelProbeCoordinator.cs:1161</c>). <c>CursorVM.IsVisible</c> tracks the view
/// model, not the window, so an exit teardown can close the real ring window while that flag is
/// still true; unfixed, the delegated <c>Show()</c> throws WPF's "after a Window has been closed"
/// <see cref="InvalidOperationException"/>, which <c>RestoreStep</c> catches and logs at Error —
/// a false fault line for an expected, harmless skip. The fix tests
/// <see cref="IOverlayWindowLifetime.IsClosed"/> itself (for this Information line) and then routes the
/// actual show through <see cref="CursorRingRestore.ShowIfOpen"/>, the one guard every other ring
/// re-show already uses.
/// <para>
/// The ring is a REAL <see cref="CursorCircleWindow"/> (prepared invisible), not a fake — same
/// fixture <see cref="RingWindowProbe"/> the D7 Settings/guide/scroll lifetime tests use — so the
/// closed-window race is the real WPF condition, not a stand-in for it.
/// </para>
/// <para>
/// EXCLUSIVE collection: swaps the process-global <see cref="Log.Logger"/>, same as
/// <c>ScrollModeControllerLoggingTests</c>.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class ProbeHostShowRingIfVisibleTests
{
    /// <summary>A minimal, real <see cref="ProbeHost"/>: every dependency beyond the ring and the
    /// cursor view model is a cheap real object <see cref="ProbeHost.ShowRingIfVisible"/> never
    /// touches, built the same way <c>EventCoordinator.Initialize</c> (<c>EventCoordinator.cs:253</c>)
    /// builds the production one at its <c>new ProbeHost(</c> call (<c>EventCoordinator.cs:371</c>).
    /// </summary>
    private sealed class Harness : IDisposable
    {
        public EyeCtrlSettings Settings { get; } = new();
        public WeakReferenceMessenger Messenger { get; } = new();
        public ModalInteractionState Modal { get; } = new();
        public CursorCircleViewModel CursorVm { get; }
        public CursorCircleWindow Ring { get; }
        public RingWindowProbe RingProbe { get; }
        public GazeEngine Engine { get; }
        public ToolbarViewModel ToolbarVm { get; }
        public ModesMenuViewModel ModesMenuVm { get; }
        public TaskSwitcherViewModel TaskSwitcherVm { get; }
        public QuickActionsGridViewModel QuickActionsGridVm { get; }
        public ProbeHost Host { get; }

        public Harness(bool cursorVisible)
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            Ring = InvisibleTestWindow.PrepareRing(new CursorCircleWindow());
            Ring.Show();                      // the app-lifetime ring exists
            RingProbe = new RingWindowProbe(Ring);

            CursorVm = new CursorCircleViewModel(Settings, Messenger) { IsVisible = cursorVisible };
            Engine = new GazeEngine(
                new TestFakes.FakeGazeProvider(), new TestFakes.FakeInputSimulator(), Settings);
            ToolbarVm = new ToolbarViewModel(Settings, Messenger);
            ModesMenuVm = new ModesMenuViewModel(Settings, Messenger);
            TaskSwitcherVm = new TaskSwitcherViewModel(
                new TestFakes.FakeWindowActionManager(), Settings, Messenger);
            QuickActionsGridVm = new QuickActionsGridViewModel(
                new NoOpQuickActionsStore(), Settings, Messenger);

            var quickActions = new QuickActionsCoordinator(Modal);
            var toolbarLifecycle = new ToolbarLifecycleCoordinator(Modal);
            var keyboard = new KeyboardCoordinator(Modal, quickActions, toolbarLifecycle);

            Host = new ProbeHost(
                Modal, Engine, RingProbe, CursorVm, ToolbarVm, toolbarLifecycle, keyboard,
                quickActions, ModesMenuVm, TaskSwitcherVm, QuickActionsGridVm, Messenger, Settings);
        }

        public void Dispose()
        {
            if (!Ring.IsClosed) Ring.Close();
            Engine.Dispose();
            ToolbarVm.Dispose();
            ModesMenuVm.Dispose();
            TaskSwitcherVm.Dispose();
            QuickActionsGridVm.Dispose();
            CursorVm.Dispose();
        }
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public List<string> Messages { get; } = new();
        public List<(LogEventLevel Level, string Message)> LevelledMessages { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            var message = logEvent.RenderMessage();
            Messages.Add(message);
            LevelledMessages.Add((logEvent.Level, message));
        }
    }

    private static (CapturingSink Sink, ILogger Previous) SwapLogger()
    {
        var sink = new CapturingSink();
        var previous = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        return (sink, previous);
    }

    private const string RestoreStepErrorMessage = "Sub-pixel probe restore: could not show the ring";

    /// <summary>
    /// The defect this ticket exists for: a closed ring window plus a view model that still says
    /// visible must not throw and must log the skip at Information, rather than the pre-T09 bare
    /// <c>Show()</c> throwing <see cref="InvalidOperationException"/> out through RestoreStep's
    /// catch (the old Error line, now removed). This test calls <c>ShowRingIfVisible()</c>
    /// directly, not through <c>RestoreStep</c> — the Error-line-absent assertion below holds
    /// because nothing in THIS call path ever reaches RestoreStep's catch to log it, not because
    /// this test re-proves RestoreStep's own pre-existing catch-and-log behaviour.
    /// <para>
    /// Mutation pair: reverting the production <c>IsClosed</c> guard back to a bare
    /// <c>_cursorCircle.Show()</c> makes WPF throw <see cref="InvalidOperationException"/>
    /// ("...Show...after a Window has been closed") directly out of this call — confirmed RED by
    /// running this exact test against the reverted production code, then restoring the fix and
    /// confirming GREEN again.
    /// </para>
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void ClosedWindowAndVisibleVm_DoesNotThrow_LogsTheSkipNotTheRestoreStepError()
    {
        var (sink, previous) = SwapLogger();
        try
        {
            using var h = new Harness(cursorVisible: true);
            h.Ring.Close();
            Check.That(h.Ring.IsClosed).IsTrue();

            h.Host.ShowRingIfVisible();

            Check.WithCustomMessage(
                    "ShowRingIfVisible called Show() on a window the test had already closed")
                .That(h.RingProbe.Shows).IsEqualTo(0);

            Check.WithCustomMessage($"saw: {string.Join(" | ", sink.Messages)}")
                .That(sink.Messages.Any(m => m.Contains(RestoreStepErrorMessage, StringComparison.Ordinal)))
                .IsFalse();

            Check.WithCustomMessage($"saw: {string.Join(" | ", sink.LevelledMessages.Select(m => $"[{m.Level}] {m.Message}"))}")
                .That(sink.LevelledMessages.Any(m =>
                    m.Level == LogEventLevel.Information
                    && m.Message.Contains("ring", StringComparison.OrdinalIgnoreCase)
                    && m.Message.Contains("closed", StringComparison.OrdinalIgnoreCase)))
                .IsTrue();
        }
        finally
        {
            Log.Logger = previous;
        }
    }

    /// <summary>The live branch: an open window must still be shown, so the guard cannot have
    /// degenerated into an unconditional skip.</summary>
    [StaFact(Timeout = 30000)]
    public void OpenWindowAndVisibleVm_StillShowsTheRing()
    {
        var (sink, previous) = SwapLogger();
        try
        {
            using var h = new Harness(cursorVisible: true);

            h.Host.ShowRingIfVisible();

            Check.WithCustomMessage("a live ring window must still be restored")
                .That(h.RingProbe.Shows).IsEqualTo(1);
            Check.That(h.Ring.IsVisible).IsTrue();
            Check.WithCustomMessage($"saw: {string.Join(" | ", sink.Messages)}")
                .That(sink.Messages.Any(m =>
                    m.Contains("ring", StringComparison.OrdinalIgnoreCase)
                    && m.Contains("closed", StringComparison.OrdinalIgnoreCase)))
                .IsFalse();
        }
        finally
        {
            Log.Logger = previous;
        }
    }

    /// <summary>
    /// <c>IsVisible == false</c> is not the closed-window skip: the ring was never meant to be shown
    /// in the first place, so there must be neither a show NOR the closed-window skip log — only a
    /// genuinely-closed, genuinely-wanted ring logs the skip.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void VmNotVisible_NeitherShowsNorLogsTheClosedSkip_EvenWithAClosedWindow()
    {
        var (sink, previous) = SwapLogger();
        try
        {
            using var h = new Harness(cursorVisible: false);
            h.Ring.Close();

            h.Host.ShowRingIfVisible();

            Check.That(h.RingProbe.Shows).IsEqualTo(0);
            Check.WithCustomMessage($"saw: {string.Join(" | ", sink.Messages)}")
                .That(sink.Messages.Any(m =>
                    m.Contains("ring", StringComparison.OrdinalIgnoreCase)
                    && m.Contains("closed", StringComparison.OrdinalIgnoreCase)))
                .IsFalse();
        }
        finally
        {
            Log.Logger = previous;
        }
    }
}
