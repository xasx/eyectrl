namespace EyeCtrl.App.Tests.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EyeCtrl.App.Services;
using EyeCtrl.App.Startup;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Settings;

/// <summary>
/// Drives the production composition seam against a REAL settings file. Every other App test
/// composes supervision in memory, which is how the original defect — the App's persist discarded
/// by the App writer — survived the suite; these tests exercise the factory <c>App.xaml.cs</c>
/// calls, so the sanctioned write path and the live Run-key predicate are pinned at their source.
/// </summary>
[Collection(SupervisorExeEnvironmentCollection.Name)]
public class SupervisionCompositionTests
{
    private sealed class FakeStartupRegistrar : IStartupRegistrar
    {
        public List<bool> Writes { get; } = new();
        public bool IsRegistered => true;
        public void SetStartOnBoot(bool enabled) => Writes.Add(enabled);
    }

    private sealed class Harness : IDisposable
    {
        public EyeCtrlSettings Settings { get; }
        public FakeStartupRegistrar Registrar { get; } = new();
        public SupervisorBringUp BringUp { get; }
        public SupervisionToggleService Toggle { get; }
        public SupervisorStartupEnsure Ensure { get; }
        public string Path { get; }

        public Harness()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"eyectrl_t04_comp_{Guid.NewGuid()}.json");

            // A VALID on-disk Supervision section with enabled=false — the user's file shape.
            // (The App writer writes the whole snapshot on a fresh file, defaults included.)
            new SettingsService(Path, SettingsWriter.App).Save(new EyeCtrlSettings());

            Settings = new SettingsService(Path, SettingsWriter.App).Load();
            Settings.General.StartOnBoot = true;

            (BringUp, Toggle, Ensure) = SupervisionComposition.Create(
                Settings,
                Path,
                Registrar,
                enablePublishing: () => { },
                launchSupervisor: () => true,
                tryReachSupervisor: () => true,
                isSupervisorInstalled: () => true,
                isLaunchRegistered: () => true,
                isSupervisorConnected: () => true,
                runInBackground: work => work(),
                postToUi: work => work(),
                // Installed-build semantics: a test host is a dev build and a dev build never
                // touches the Run key (the dev guard has its own tests).
                isDevBuild: () => false);
        }

        public bool OnDiskEnabled() =>
            new SettingsService(Path, SettingsWriter.App).Load().Supervision.Enabled;

        public void Dispose()
        {
            File.Delete(Path);
            File.Delete(Path + ".tmp");
        }
    }

    [Fact]
    public void ToggleOn_PersistsThroughTheSanctionedPath_AndHandsOverTheRunKey()
    {
        using var h = new Harness();

        h.Toggle.RequestEnable();

        Check.That(h.Settings.Supervision.Enabled).IsTrue();
        Check.That(h.OnDiskEnabled()).IsTrue();
        // supervised && a registered launch owner && StartOnBoot → the app stops self-registering.
        Check.That(h.Registrar.Writes).ContainsExactly(false);
    }

    [Fact]
    public void RestartBringUp_PersistsThroughTheSanctionedPath()
    {
        using var h = new Harness();

        Check.That(h.BringUp.TryBringUp()).IsEqualTo(SupervisorBringUpOutcome.Reachable);

        Check.That(h.Settings.Supervision.Enabled).IsTrue();
        Check.That(h.OnDiskEnabled()).IsTrue();
    }

    [Fact]
    public void ToggleOff_PersistsFalse_AndReconcilesSelfRegistration()
    {
        using var h = new Harness();

        h.Toggle.RequestEnable();
        h.Toggle.RequestDisable();

        Check.That(h.Settings.Supervision.Enabled).IsFalse();
        Check.That(h.OnDiskEnabled()).IsFalse();
        // enable handed over (false), turn-off restored (true) — the live predicate both times.
        Check.That(h.Registrar.Writes).ContainsExactly(false, true);
    }

    [Fact]
    public void RunKeyReconciler_ReadsTheLiveFlag()
    {
        // F6 pin: the startup StartOnBoot handler reconciles with the CURRENT world, not the
        // supervision value captured when the handler was registered. isDevBuild:false because a
        // test host is a dev build and a dev build never touches the Run key (the dev guard has
        // its own tests) — this one pins the INSTALLED build's reconciliation semantics.
        var settings = new EyeCtrlSettings();
        settings.General.StartOnBoot = true;
        var registrar = new FakeStartupRegistrar();
        var reconcile = SupervisionComposition.CreateRunKeyReconciler(
            settings, registrar, () => true, isDevBuild: () => false);

        settings.Supervision.Enabled = true;
        reconcile();
        settings.Supervision.Enabled = false;
        reconcile();

        Check.That(registrar.Writes).ContainsExactly(false, true);
    }

    // ── D13 review-02 R1: a marked model must never reach the registrar from ANY caller ───────
    // (not just the startup call site — SupervisorBringUp and SupervisionToggleService share the
    // very same Action, so the guard lives inside CreateRunKeyReconciler itself.)

    private static EyeCtrlSettings LoadMarkedSettings(string path, string mutexName)
    {
        var seed = new EyeCtrlSettings();
        seed.General.StartOnBoot = true; // the owner's real on-disk value
        new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);

        using var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var settings = new SettingsService(path, SettingsWriter.App, mutexName).Load();
        Check.That(SettingsService.WasUnreadableAtLoad(settings)).IsTrue();
        Check.That(settings.General.StartOnBoot).IsFalse(); // the defaulted value, confirming the premise
        return settings;
    }

    [Fact]
    public void RunKeyReconciler_MarkedSettings_NeverTouchesTheRegistrar()
    {
        // A model marked unreadable-at-load must never reach the registrar: its StartOnBoot
        // defaults false, and reconciling against it would delete a real "true" Run key entry
        // over a transient read failure — even though the file on disk still says true.
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_t_r1_{Guid.NewGuid()}.json");
        try
        {
            var settings = LoadMarkedSettings(path, $"Local\\EyeCtrl.Settings.Writer.Test.{Guid.NewGuid():N}");

            var registrar = new FakeStartupRegistrar();
            var reconcile = SupervisionComposition.CreateRunKeyReconciler(
                settings, registrar, () => true, isDevBuild: () => false);

            reconcile();

            Check.That(registrar.Writes).IsEmpty(); // SetStartOnBoot never called
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RunKeyReconciler_HealthySettings_StillReconciles()
    {
        // Regression: a normal reconcile must still work exactly as today.
        var settings = new EyeCtrlSettings();
        settings.General.StartOnBoot = true;
        settings.Supervision.Enabled = true;
        var registrar = new FakeStartupRegistrar();
        var reconcile = SupervisionComposition.CreateRunKeyReconciler(
            settings, registrar, () => true, isDevBuild: () => false);

        reconcile();

        Check.That(registrar.Writes).ContainsExactly(false);
    }

    [Fact]
    public void Toggle_RequestEnable_OnAMarkedSession_NeverTouchesTheRegistrar()
    {
        // Review-02 R1's exact probe: a marked session that turns supervision ON through the
        // toggle (not the startup path) must not reconcile the Run key either — before this fix
        // the registrar got a stray `False` even though the file on disk still said `true`.
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_t_r1b_{Guid.NewGuid()}.json");
        try
        {
            var settings = LoadMarkedSettings(path, $"Local\\EyeCtrl.Settings.Writer.Test.{Guid.NewGuid():N}");
            var registrar = new FakeStartupRegistrar();

            var (_, toggle, _) = SupervisionComposition.Create(
                settings,
                path,
                registrar,
                enablePublishing: () => { },
                launchSupervisor: () => true,
                tryReachSupervisor: () => true,
                isSupervisorInstalled: () => true,
                isLaunchRegistered: () => true,
                isSupervisorConnected: () => true,
                runInBackground: work => work(),
                postToUi: work => work(),
                isDevBuild: () => false);

            toggle.RequestEnable();

            Check.That(registrar.Writes).IsEmpty();
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    [Fact]
    public void ProductionOverload_KeepsSelfRegistration_WhenNoLaunchOwnerExists()
    {
        // C1 pin: CreateForProduction binds the REAL registration probe. With StartOnBoot and
        // supervision both on and nothing demonstrably owning launch-at-logon, the app must keep
        // self-registering; a `() => true` binding would surrender the HKCU Run key to a
        // Scheduled Task that does not exist — a lockout at the next logon.
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"eyectrl_t04_prod_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.General.StartOnBoot = true;
            settings.Supervision.Enabled = true;
            var registrar = new FakeStartupRegistrar();

            var (_, toggle, reconcile, _) = SupervisionComposition.CreateForProduction(
                settings, path, registrar,
                publisher: () => null,
                runInBackground: work => work(),
                postToUi: work => work(),
                isDevBuild: () => false);   // installed-build semantics; the dev guard has its own tests

            reconcile();

            Check.That(registrar.Writes).ContainsExactly(
                StartOnBootPolicy.ShouldSelfRegister(
                    supervised: true,
                    startOnBoot: true,
                    supervisorOwnsLaunchAtLogon: SupervisorLaunchRegistration.IsRegistered));

            // And the availability probe is the production one too, not a call-site override.
            Check.That(toggle.IsAvailable).IsEqualTo(SupervisorLauncher.IsExecutablePresent);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }

    // ── Ticket 07 addition A: the crash policy's presence predicate ──────────

    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-9, true)]
    [InlineData(-10, true)]     // exactly at the window still counts (expiry is strictly greater)
    [InlineData(-11, false)]
    public void PresencePredicate_FollowsTheDeliveryFreshnessWindow(int offsetSeconds, bool present)
    {
        var predicate = SupervisionComposition.CreateSupervisorPresencePredicate(
            lastDeliveredUtc: () => Now.AddSeconds(offsetSeconds),
            utcNow: () => Now,
            window: TimeSpan.FromSeconds(10));

        Check.That(predicate()).IsEqualTo(present);
    }

    [Fact]
    public void PresencePredicate_NeverDelivered_IsAbsent()
    {
        var predicate = SupervisionComposition.CreateSupervisorPresencePredicate(
            lastDeliveredUtc: () => null,
            utcNow: () => Now,
            window: TimeSpan.FromSeconds(10));

        Check.That(predicate()).IsFalse();
    }

    [Fact]
    public void PresencePredicate_NeverDeliveredSentinel_IsAbsent()
    {
        // Production binds LastDeliveredUtc, whose never-delivered value is DateTime.MinValue
        // (not null): pin the sentinel production actually sends.
        var predicate = SupervisionComposition.CreateSupervisorPresencePredicate(
            lastDeliveredUtc: () => DateTime.MinValue,
            utcNow: () => Now,
            window: TimeSpan.FromSeconds(10));

        Check.That(predicate()).IsFalse();
    }

    // ── Ticket 07 review F1: one publisher source for everything ─────────────

    [Fact]
    public async Task ProductionComposition_BindsEverythingToThePublisher()
    {
        // F1: publish, probe, presence and the row's connected read all come from the one
        // Func<HeartbeatPublisher?>. Real publisher, GUID pipe name (never the production name):
        // nothing listening ⇒ absent + disconnected; after a delivery ⇒ present + connected.
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"eyectrl_t07_prod_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Supervision.Enabled = true;
            var pipeName = "eyectrl_watch_test_" + Guid.NewGuid().ToString("N");
            // Generous probe wait: 500 ms is a UI budget, not a latency guarantee under a starved
            // thread pool (HeartbeatPublisher.DefaultProbeWait).
            using var publisher = new HeartbeatPublisher(
                supervised: false, pipeName: pipeName, probeWait: TimeSpan.FromSeconds(5))
            {
                TrustAnyServerForTests = true
            };
            var pending = new List<Action>();
            var (_, toggle, _, presence) = SupervisionComposition.CreateForProduction(
                settings, path, new FakeStartupRegistrar(),
                publisher: () => publisher,
                runInBackground: work => pending.Add(work),
                postToUi: work => work());

            // Phase 1: nothing delivered.
            Check.That(presence()).IsFalse();
            Check.That(toggle.IsSupervisorConnected).IsFalse();

            // The startup ensure/retry start through the latch.
            toggle.RequestEnsure();
            Check.That(toggle.InFlight).IsTrue();
            Check.That(toggle.StatusText).StartsWith("Starting the Supervisor");
            Check.That(pending).HasSize(1);

            // Phase 2 (re-check N1): run the QUEUED ensure work against the trusted test server, so
            // the COMPOSED publish and probe bindings are what execute. The composed probe delivers
            // to the server, so Run returns true and the REAL TryLaunch is never reached.
            using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var testToken = TestContext.Current.CancellationToken;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
                    listenCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await server.WaitForConnectionAsync(listenCts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                    received.TrySetResult(await reader.ReadLineAsync() ?? "");
                }
                catch (Exception ex) { received.TrySetException(ex); }
            }, testToken);

            Check.That(pending).HasSize(1);
            pending[0]();   // composed publish -> composed probe (delivered)

            var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(5), testToken));
            Check.That(completed == received.Task).IsTrue();   // F1e: a forced-true probe delivers nothing
            Check.That(await received.Task).Contains("pid");   // the server got the real probe payload
            Check.That(publisher.IsPublishing).IsTrue();       // F1f: the composed publish binding ran

            Check.That(toggle.InFlight).IsFalse();
            Check.That(presence()).IsTrue();
            Check.That(toggle.IsSupervisorConnected).IsTrue();
            Check.That(toggle.StatusText)
                .IsEqualTo("On \u2014 EyeCtrl restarts automatically if it stops responding or crashes.");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
    }
}
