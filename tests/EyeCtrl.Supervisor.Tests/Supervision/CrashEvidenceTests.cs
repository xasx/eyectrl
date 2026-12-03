namespace EyeCtrl.Supervisor.Tests.Supervision;

using System.Linq;
using EyeCtrl.Supervisor.Supervision;
using NFluent;
using Xunit;

/// <summary>D8: reading "did the previous instance crash?" from Application Error 1000 records.</summary>
public class CrashEvidenceTests
{
    private const string ExePath = @"C:\Program Files\EyeCtrl\EyeCtrl.App.exe";

    /// <summary>The field layout of the 01.12 records: [0] app name, [8] faulting pid.</summary>
    private static IReadOnlyList<object?> Record(string app, object? pid) =>
        new object?[] { app, "1.14.0.0", "6ae3a285", "KERNELBASE.dll", "10.0", "x", "e0434352", "0", pid, "0", ExePath };

    private static CrashEvidence With(params IReadOnlyList<object?>[] records) =>
        new(ExePath, () => records);

    [Fact]
    public void ARecordForOneOfThePids_IsEvidence()
    {
        var evidence = With(Record("other.exe", 5), Record("eyectrl.app.exe", 23764));

        Check.That(evidence.HasCrashRecord(23764, null)).IsTrue();
        Check.That(evidence.HasCrashRecord(null, 23764)).IsTrue();
    }

    [Fact]
    public void AHexTextPid_IsRead() =>
        Check.That(With(Record("EyeCtrl.App.exe", "0x5cd4")).HasCrashRecord(23764)).IsTrue();

    [Fact]
    public void AnotherPidAnotherAppOrAShortRecord_IsNoEvidence()
    {
        Check.That(With(Record("EyeCtrl.App.exe", 111)).HasCrashRecord(23764)).IsFalse();
        Check.That(With(Record("EyeCtrl.Setup.exe", 23764)).HasCrashRecord(23764)).IsFalse();
        Check.That(With(new object?[] { "EyeCtrl.App.exe" }).HasCrashRecord(23764)).IsFalse();
        Check.That(With().HasCrashRecord(23764)).IsFalse();
    }

    [Fact]
    public void WithNoPidToLookFor_TheLogIsNotRead()
    {
        var reads = 0;
        var evidence = new CrashEvidence(ExePath, () => { reads++; return []; });

        Check.That(evidence.HasCrashRecord(null, null)).IsFalse();
        Check.That(reads).IsEqualTo(0);
    }

    [Fact]
    public void AnUnreadableLog_IsNoEvidence_AndDoesNotThrow()
    {
        var evidence = new CrashEvidence(ExePath, () => throw new UnauthorizedAccessException("no"));

        Check.That(evidence.HasCrashRecord(23764)).IsFalse();
    }

    /// <summary>The production query against this machine's real log (read only): a malformed query
    /// or missing access would throw here, where production swallows it into "no evidence".</summary>
    [Fact]
    public void TheProductionQuery_IsAcceptedByTheApplicationLog()
    {
        var records = CrashEvidence.ReadRecentApplicationErrors().Take(1).ToList();

        Check.That(records.Count).IsStrictlyLessThan(2);
    }
}
