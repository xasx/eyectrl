namespace EyeCtrl.Supervisor.Supervision;

/// <summary>
/// Abstracts the subset of <see cref="System.Diagnostics.Process"/> that
/// <see cref="ProcessController"/> uses, so the kill-initiated state machine
/// is unit-testable without a real OS process.
/// </summary>
public interface IProcessHandle
{
    int Id { get; }
    bool HasExited { get; }
    /// <summary>The exit code of an exited process; null while it runs or when it cannot be read.</summary>
    int? ExitCode { get; }
    /// <summary>D8: true until the OS process object is signalled, i.e. until the last thread is gone
    /// and its mutexes are released. Not the inverse of <see cref="HasExited"/>, which can report an
    /// exit code while the process is still being torn down. False when it cannot be read.</summary>
    bool IsStillRunning { get; }
    string? ExePath { get; }
    DateTime? StartTime { get; }
    event Action Exited;
    void Kill(bool entireProcessTree);
    void Dispose();
}
