namespace LifeShieldApp.Services;

public sealed record IntegrityFinding(
    string Code,
    string Severity,
    string Description);

public sealed record IntegrityReport(
    bool IsCompromised,
    bool IsHighRisk,
    bool IsDebuggerAttached,
    bool IsEmulator,
    string? ApkSignatureSha256,
    IReadOnlyList<IntegrityFinding> Findings,
    DateTimeOffset VerifiedAtUtc)
{
    public string Summary => !IsCompromised
        ? "Verified clean (no root, hooking, or APK tampering detected)."
        : $"{Findings.Count} integrity alert(s): {string.Join("; ", Findings.Select(f => f.Code))}";
}

/// <summary>
/// Runtime anti-tamper, root/jailbreak, hooking defense, and Android APK signing verification engine.
/// </summary>
public interface IAppIntegritySecurityService
{
    IntegrityReport LastReport { get; }

    IntegrityReport EvaluateIntegrity();

    void EnforceFailSafeIfCompromised(Action? clearSensitiveRuntimeState = null);
}
