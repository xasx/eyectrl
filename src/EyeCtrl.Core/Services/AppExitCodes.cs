namespace EyeCtrl.Core.Services;

/// <summary>EyeCtrl.App process exit codes another process reads.</summary>
public static class AppExitCodes
{
    /// <summary>
    /// This instance never started: another one holds the single-instance mutex. The Supervisor
    /// reads it (D8) to tell a refused launch from a crash — a crashed App keeps the mutex while
    /// Windows Error Reporting writes its dumps. Distinct from 0 (ordinary exit), from the CLR's
    /// crash codes and from 259 (still active).
    /// </summary>
    public const int SingleInstanceRefused = 73;
}
