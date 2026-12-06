namespace EyeCtrl.App.Services;

/// <summary>
/// D11: the one restore path every <see cref="ICursorCircleOverlay"/> re-show now goes through —
/// shows the ring unless its window has already closed. <c>Show()</c> on a closed window throws
/// <see cref="InvalidOperationException"/>, which the app's dispatcher handler does not mark
/// handled; that is Backstage's 2026-11-30 crash (T08). <c>SettingsUiCoordinator.RestoreCursorRing</c>
/// and the Backstage/ScrollMode inline checks used this exact shape independently before D11; this
/// gives every caller, guarded or not, one place to call instead of repeating the pattern match.
/// </summary>
internal static class CursorRingRestore
{
    public static void ShowIfOpen(this ICursorCircleOverlay cursorCircle)
    {
        if (cursorCircle is IOverlayWindowLifetime { IsClosed: true }) return;
        cursorCircle.Show();
    }
}
