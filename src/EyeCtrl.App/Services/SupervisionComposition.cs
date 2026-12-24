namespace EyeCtrl.App.Services;

using System;
using EyeCtrl.App.Startup;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;

/// <summary>
/// The one place the App composes supervision: the shared bring-up and the Settings row's toggle,
/// wired to the sanctioned write path and the launch-at-logon policy. Extracted from
/// <c>App.xaml.cs</c> so a test can drive the REAL production wiring against a real settings file
/// — the original defect (an App-writer persist silently discarding the flip) lived in that
/// wiring and survived the suite because every test composed its own in-memory copy.
/// </summary>
public static class SupervisionComposition
{
    /// <summary>
    /// Builds the launch-at-logon reconciliation from <c>StartOnBootPolicy</c>. It reads the
    /// enable flag and the registration probe LIVE at each call, so a handler that runs after a
    /// row toggle reconciles with the current world — not the value captured at startup.
    /// <para>
    /// A dev build reconciles NOTHING: the <c>HKCU\…\Run\EyeCtrl</c> value is shared machine
    /// state the installed build owns. Applying a dev profile's StartOnBoot would either point
    /// the owner's logon at a worktree exe or DELETE the owner's real registration — a lockout
    /// at the next logon. One log line says it was skipped.
    /// </para>
    /// </summary>
    /// <param name="settings">Live settings; <c>General.StartOnBoot</c> is the user's preference.</param>
    /// <param name="startupRegistrar">Where the reconciled decision is applied.</param>
    /// <param name="isLaunchRegistered">Whether something other than the app is registered to
    /// launch it (see <c>SupervisorLaunchRegistration</c>).</param>
    /// <param name="isDevBuild">Whether Run-key writes are forbidden for this build. Defaults to
    /// the process's resolved profile; injectable so a test can exercise the production logic as
    /// the installed build would run it (a test host is always a dev build).</param>
    public static Action CreateRunKeyReconciler(
        EyeCtrlSettings settings,
        IStartupRegistrar startupRegistrar,
        Func<bool> isLaunchRegistered,
        Func<bool>? isDevBuild = null) =>
        () =>
        {
            if ((isDevBuild ?? DefaultDevGuard)())
            {
                Serilog.Log.Information(
                    "Profile: dev build — Run-key reconciliation skipped; the installed build owns the Run key.");
                return;
            }

            startupRegistrar.SetStartOnBoot(StartOnBootPolicy.ShouldSelfRegister(
                supervised: settings.Supervision.Enabled,
                settings.General.StartOnBoot,
                isLaunchRegistered()));
        };

    /// <summary>The production dev-build guard: this process's resolved profile.</summary>
    private static readonly Func<bool> DefaultDevGuard = () => ProfileLocation.Current.IsDev;

    /// <summary>
    /// Re-runs <paramref name="reconcileRunKey"/> whenever <c>General.StartOnBoot</c> changes —
    /// from the Settings row or from the Supervisor's <c>SetStartOnBoot</c> request alike, so the
    /// Run key follows the live value whichever surface changed it.
    /// </summary>
    /// <param name="settings">Live settings whose <c>General</c> section is watched.</param>
    /// <param name="reconcileRunKey">The reconciler (<see cref="CreateProductionRunKeyReconciler"/>).</param>
    public static void ReconcileRunKeyOnStartOnBootChange(EyeCtrlSettings settings, Action reconcileRunKey) =>
        settings.General.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GeneralSettings.StartOnBoot))
                reconcileRunKey();
        };

    /// <summary>
    /// D13 fixup #G: runs <paramref name="reconcileRunKey"/> unless <paramref name="settings"/>
    /// was unreadable at load (<see cref="SettingsService.WasUnreadableAtLoad"/>).
    /// <c>General.StartOnBoot</c> defaults <c>false</c> on a tainted model, so reconciling against
    /// it immediately would delete the owner's real <c>HKCU\…\Run\EyeCtrl</c> entry over a
    /// transient startup read failure — even though the on-disk file still says <c>true</c>.
    /// The live-toggle subscription (<see cref="ReconcileRunKeyOnStartOnBootChange"/>) is
    /// unaffected: a real in-session <c>StartOnBoot</c> change still reconciles normally, because
    /// that value came from the user's own action, not from a possibly-defaulted startup snapshot.
    /// </summary>
    /// <param name="settings">The startup snapshot the reconciler reads.</param>
    /// <param name="reconcileRunKey">The reconciler to run (or skip).</param>
    /// <param name="logSkip">Receives one line when the reconcile is skipped (production: Error —
    /// install needs this line, and a mere skip must not read as healthy).</param>
    public static void ReconcileRunKeyAtStartupUnlessUnreadable(
        EyeCtrlSettings settings, Action reconcileRunKey, Action<string> logSkip)
    {
        if (SettingsService.WasUnreadableAtLoad(settings))
        {
            logSkip(
                "Settings unreadable at start; skipping the startup StartOnBoot run-key reconcile "
                + "to avoid deleting the owner's real autostart entry over a defaulted snapshot.");
            return;
        }
        reconcileRunKey();
    }

    /// <summary>
    /// Ticket 07 (re-check addition A): the crash policy's presence predicate, produced HERE so the
    /// fault handler only calls it. A mutant forcing presence true/false (or dropping the freshness
    /// window) is then a composition-level mutation covered by tests, not untestable App glue.
    /// </summary>
    /// <param name="lastDeliveredUtc">When a heartbeat was last DELIVERED; null when never.</param>
    /// <param name="utcNow">The clock read at fault time.</param>
    /// <param name="window">The freshness window (<see cref="HeartbeatPublisher.DeliveryFreshnessWindow"/>).</param>
    public static Func<bool> CreateSupervisorPresencePredicate(
        Func<DateTime?> lastDeliveredUtc,
        Func<DateTime> utcNow,
        TimeSpan window) =>
        () => lastDeliveredUtc() is { } last && utcNow() - last <= window;

    /// <summary>
    /// The production Run-key reconciler: binds the real registration probe. App.xaml.cs uses
    /// this for the startup reconciliation and the StartOnBoot handler, and
    /// <see cref="CreateForProduction"/> uses it for both consumers of the composition, so no
    /// call site passes the probe itself.
    /// </summary>
    /// <param name="isDevBuild">The dev-build guard; see <see cref="CreateRunKeyReconciler"/>.</param>
    public static Action CreateProductionRunKeyReconciler(
        EyeCtrlSettings settings,
        IStartupRegistrar startupRegistrar,
        Func<bool>? isDevBuild = null) =>
        CreateRunKeyReconciler(
            settings, startupRegistrar, () => SupervisorLaunchRegistration.IsRegistered, isDevBuild);

    /// <summary>
    /// Composes the bring-up, the toggle and the startup ensure over the given settings file.
    /// Both writers persist through the sanctioned <see cref="SupervisionEnabledWriter.Persist"/>
    /// — the App writer's <see cref="SettingsService.Save"/> would overlay the on-disk Supervision
    /// section and silently discard the flip.
    /// </summary>
    /// <param name="isSupervisorConnected">Cheap cached read of the delivery freshness (no IPC);
    /// the row's truthful status and retry condition. The active pipe probe is
    /// <paramref name="tryReachSupervisor"/>.</param>
    /// <param name="isDevBuild">The Run-key dev-build guard; see
    /// <see cref="CreateRunKeyReconciler"/>. Production omits it (the resolved profile decides);
    /// a test that asserts reconciliation semantics passes <c>() =&gt; false</c>.</param>
    /// <returns>The shared bring-up, the toggle and the write-free startup ensure.</returns>
    public static (SupervisorBringUp BringUp, SupervisionToggleService Toggle, SupervisorStartupEnsure StartupEnsure)
        Create(
        EyeCtrlSettings settings,
        string settingsFilePath,
        IStartupRegistrar startupRegistrar,
        Action enablePublishing,
        Func<bool> launchSupervisor,
        Func<bool> tryReachSupervisor,
        Func<bool> isSupervisorInstalled,
        Func<bool> isLaunchRegistered,
        Func<bool> isSupervisorConnected,
        Action<Action> runInBackground,
        Action<Action> postToUi,
        Func<bool>? isDevBuild = null)
    {
        var reconcileRunKey = CreateRunKeyReconciler(settings, startupRegistrar, isLaunchRegistered, isDevBuild);
        return Compose(
            settings, settingsFilePath, reconcileRunKey, enablePublishing, launchSupervisor,
            tryReachSupervisor, isSupervisorInstalled, isSupervisorConnected, runInBackground, postToUi);
    }

    /// <summary>
    /// The composition <c>App.xaml.cs</c> calls: binds the STATIC production probes itself —
    /// <see cref="SupervisorLauncher.TryLaunch"/>,
    /// <see cref="SupervisorLauncher.IsExecutablePresent"/> and
    /// <c>SupervisorLaunchRegistration.IsRegistered</c> — so a call site cannot accidentally pass
    /// a wrong answer for them (a <c>() =&gt; true</c> registration probe would hand the HKCU Run
    /// key to a Scheduled Task that does not exist: a lockout at the next logon).
    /// </summary>
    /// <param name="publisher">The app's heartbeat publisher, read lazily (null before OnStartup
    /// creates it). Ticket 07 review F1: this is the SINGLE source for publishing, the pipe probe,
    /// the crash handler's presence predicate and the row's connected read — no second hand-written
    /// freshness lambda exists to drift.</param>
    /// <returns>The bring-up, the toggle, the live Run-key reconciler they share, and the presence
    /// predicate <c>App.xaml.cs</c> hands to the crash handler.</returns>
    /// <param name="isDevBuild">The Run-key dev-build guard; see
    /// <see cref="CreateRunKeyReconciler"/>. Production omits it (the resolved profile decides);
    /// a test that asserts reconciliation semantics passes <c>() =&gt; false</c>.</param>
    public static (SupervisorBringUp BringUp, SupervisionToggleService Toggle, Action ReconcileRunKey, Func<bool> IsSupervisorPresent)
        CreateForProduction(
            EyeCtrlSettings settings,
            string settingsFilePath,
            IStartupRegistrar startupRegistrar,
            Func<HeartbeatPublisher?> publisher,
            Action<Action> runInBackground,
            Action<Action> postToUi,
            Func<bool>? isDevBuild = null)
    {
        var reconcileRunKey = CreateProductionRunKeyReconciler(settings, startupRegistrar, isDevBuild);
        var isSupervisorPresent = CreateSupervisorPresencePredicate(
            () => publisher()?.LastDeliveredUtc,
            () => DateTime.UtcNow,
            HeartbeatPublisher.DeliveryFreshnessWindow);
        var (bringUp, toggle, _) = Compose(
            settings, settingsFilePath, reconcileRunKey,
            enablePublishing: () => publisher()?.EnablePublishing(),
            launchSupervisor: SupervisorLauncher.TryLaunch,
            tryReachSupervisor: () => publisher()?.TryReachSupervisor() ?? false,
            isSupervisorInstalled: () => SupervisorLauncher.IsExecutablePresent,
            isSupervisorConnected: isSupervisorPresent,
            runInBackground, postToUi);
        return (bringUp, toggle, reconcileRunKey, isSupervisorPresent);
    }

    private static (SupervisorBringUp BringUp, SupervisionToggleService Toggle, SupervisorStartupEnsure StartupEnsure) Compose(
        EyeCtrlSettings settings,
        string settingsFilePath,
        Action reconcileRunKey,
        Action enablePublishing,
        Func<bool> launchSupervisor,
        Func<bool> tryReachSupervisor,
        Func<bool> isSupervisorInstalled,
        Func<bool> isSupervisorConnected,
        Action<Action> runInBackground,
        Action<Action> postToUi)
    {
        var writer = new SupervisionEnabledWriter(settingsFilePath);

        var bringUp = new SupervisorBringUp(
            settings,
            enablePublishing,
            launchSupervisor,
            writer.Persist,
            reconcileRunKey,
            tryReachSupervisor);

        var startupEnsure = new SupervisorStartupEnsure(
            settings,
            enablePublishing,
            launchSupervisor,
            tryReachSupervisor);

        var toggle = new SupervisionToggleService(
            settings,
            bringUp,
            startupEnsure,
            writer.Persist,
            isSupervisorInstalled,
            isSupervisorConnected,
            reconcileRunKey,
            runInBackground,
            postToUi);

        return (bringUp, toggle, startupEnsure);
    }
}
