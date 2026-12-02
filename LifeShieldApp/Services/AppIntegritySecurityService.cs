using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Real-time integrity verification &amp; anti-tamper engine:
/// - Root binaries &amp; su/busybox artifacts
/// - Magisk / SuperSU &amp; active hooking frameworks (Frida, Xposed, Substrate)
/// - Build tags (test-keys) &amp; writable /system partition checks
/// - Android APK signing certificate SHA-256 verification
/// </summary>
public sealed class AppIntegritySecurityService : IAppIntegritySecurityService
{
    // Pin official release signing certificate SHA-256 (uppercase hex without colons) when shipping signed release APKs.
    private const string ExpectedReleaseSignatureSha256 = "";

    private static readonly string[] RootBinaryPaths =
    [
        "/system/bin/su",
        "/system/xbin/su",
        "/sbin/su",
        "/system/sd/xbin/su",
        "/system/bin/failsafe/su",
        "/data/local/xbin/su",
        "/data/local/bin/su",
        "/data/local/su",
        "/su/bin/su",
        "/system/xbin/busybox",
        "/system/bin/busybox",
        "/sbin/busybox",
        "/sbin/.magisk",
        "/data/adb/magisk"
    ];

    private static readonly string[] HookArtifactPaths =
    [
        "/data/local/tmp/frida-server",
        "/data/local/tmp/re.frida.server",
        "/system/framework/XposedBridge.jar",
        "/system/lib/libsubstrate.so",
        "/system/lib64/libsubstrate.so"
    ];

    private static readonly string[] SuspiciousRootAndHookPackages =
    [
        "com.topjohnwu.magisk",
        "eu.chainfire.supersu",
        "com.noshufou.android.su",
        "com.koushikdutta.superuser",
        "me.phh.superuser",
        "de.robv.android.xposed.installer",
        "org.meowcat.edxposed.manager",
        "org.lsposed.manager",
        "com.saurik.substrate"
    ];

    private static readonly string[] HookMapSignatures =
    [
        "frida",
        "frida-agent",
        "frida-gadget",
        "xposed",
        "libxposed",
        "substrate",
        "libsubstrate"
    ];

    private readonly ILogger<AppIntegritySecurityService> _logger;
    private readonly Lock _lock = new();
    private IntegrityReport _lastReport = new(false, false, false, false, null, [], DateTimeOffset.UtcNow);

    public AppIntegritySecurityService(ILogger<AppIntegritySecurityService> logger)
    {
        _logger = logger;
    }

    public IntegrityReport LastReport
    {
        get
        {
            lock (_lock)
            {
                return _lastReport;
            }
        }
    }

    public IntegrityReport EvaluateIntegrity()
    {
        var findings = new List<IntegrityFinding>();
        bool debuggerAttached = Debugger.IsAttached;
        bool isEmulator = DetectEmulator();
        string? signatureSha256 = null;
        bool hasActiveHook = false;
        bool hasRootArtifact = false;
        bool hasSignatureMismatch = false;

        if (debuggerAttached)
        {
            findings.Add(new IntegrityFinding("DEBUGGER_ATTACHED", "Info", "Managed debugger is attached."));
        }

#if ANDROID
        CheckAndroidFileIndicators(RootBinaryPaths, "ROOT_BINARY", "High", findings, ref hasRootArtifact);
        CheckAndroidFileIndicators(HookArtifactPaths, "HOOK_ARTIFACT", "Critical", findings, ref hasActiveHook);
        CheckAndroidPackages(findings, ref hasRootArtifact, ref hasActiveHook);
        CheckProcMapsForHooks(findings, ref hasActiveHook);
        CheckFridaLocalPort(findings, ref hasActiveHook);
        CheckBuildTagsAndSystemPartition(isEmulator, findings, ref hasRootArtifact);
        signatureSha256 = VerifyAndroidApkSignature(findings, ref hasSignatureMismatch);
#endif

        bool isCompromised = findings.Any(f => f.Severity is "High" or "Critical" or "Medium");

        // Treat active memory hooking, signature mismatch, or verified root on physical non-debug builds as high-risk fail-safe triggers.
        bool isAppDebuggable = IsDebugBuild();
        bool isHighRisk = hasActiveHook || hasSignatureMismatch || (hasRootArtifact && !isEmulator && !isAppDebuggable);

        var report = new IntegrityReport(
            isCompromised,
            isHighRisk,
            debuggerAttached,
            isEmulator,
            signatureSha256,
            findings,
            DateTimeOffset.UtcNow);

        lock (_lock)
        {
            _lastReport = report;
        }

        if (isCompromised)
        {
            _logger.LogWarning("Integrity verification flagged {Count} issue(s): {Summary}", findings.Count, report.Summary);
        }

        return report;
    }

    public void EnforceFailSafeIfCompromised(Action? clearSensitiveRuntimeState = null)
    {
        var report = EvaluateIntegrity();
        if (!report.IsHighRisk)
        {
            return;
        }

        _logger.LogCritical("High-risk integrity violation detected ({Summary}). Zeroing runtime state and terminating.", report.Summary);

        try
        {
            clearSensitiveRuntimeState?.Invoke();
        }
        catch
        {
            // Continue fail-safe termination even if cleanup throws.
        }

#if ANDROID
        global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());
#else
        Environment.Exit(1);
#endif
    }

    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    private static bool DetectEmulator()
    {
#if ANDROID
        string fingerprint = global::Android.OS.Build.Fingerprint ?? string.Empty;
        string model = global::Android.OS.Build.Model ?? string.Empty;
        string hardware = global::Android.OS.Build.Hardware ?? string.Empty;
        string product = global::Android.OS.Build.Product ?? string.Empty;

        return fingerprint.Contains("generic", StringComparison.OrdinalIgnoreCase)
            || fingerprint.Contains("emulator", StringComparison.OrdinalIgnoreCase)
            || model.Contains("Emulator", StringComparison.OrdinalIgnoreCase)
            || model.Contains("Android SDK built for", StringComparison.OrdinalIgnoreCase)
            || hardware.Contains("goldfish", StringComparison.OrdinalIgnoreCase)
            || hardware.Contains("ranchu", StringComparison.OrdinalIgnoreCase)
            || product.Contains("sdk_gphone", StringComparison.OrdinalIgnoreCase);
#else
        return false;
#endif
    }

#if ANDROID
    private static void CheckAndroidFileIndicators(
        string[] paths,
        string code,
        string severity,
        List<IntegrityFinding> findings,
        ref bool flag)
    {
        foreach (string path in paths)
        {
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    flag = true;
                    findings.Add(new IntegrityFinding(code, severity, $"Detected restricted path: {path}"));
                }
            }
            catch
            {
                // Inaccessible path under SELinux is expected.
            }
        }
    }

    private static void CheckAndroidPackages(
        List<IntegrityFinding> findings,
        ref bool hasRoot,
        ref bool hasHook)
    {
        var pm = global::Android.App.Application.Context.PackageManager;
        if (pm is null)
        {
            return;
        }

        foreach (string pkg in SuspiciousRootAndHookPackages)
        {
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                {
                    pm.GetPackageInfo(pkg, global::Android.Content.PM.PackageManager.PackageInfoFlags.Of(0L));
                }
                else
                {
#pragma warning disable CA1422
                    pm.GetPackageInfo(pkg, 0);
#pragma warning restore CA1422
                }

                bool isHookPkg = pkg.Contains("xposed", StringComparison.OrdinalIgnoreCase)
                    || pkg.Contains("lsposed", StringComparison.OrdinalIgnoreCase)
                    || pkg.Contains("substrate", StringComparison.OrdinalIgnoreCase);
                if (isHookPkg)
                {
                    hasHook = true;
                    findings.Add(new IntegrityFinding("HOOK_PACKAGE", "Critical", $"Detected hooking framework package: {pkg}"));
                }
                else
                {
                    hasRoot = true;
                    findings.Add(new IntegrityFinding("ROOT_PACKAGE", "High", $"Detected root management package: {pkg}"));
                }
            }
            catch (global::Android.Content.PM.PackageManager.NameNotFoundException)
            {
                // Not installed.
            }
            catch
            {
                // Package query blocked by package visibility rules.
            }
        }
    }

    private static void CheckProcMapsForHooks(List<IntegrityFinding> findings, ref bool hasHook)
    {
        try
        {
            const string mapsPath = "/proc/self/maps";
            if (!File.Exists(mapsPath))
            {
                return;
            }

            foreach (string line in File.ReadLines(mapsPath))
            {
                foreach (string marker in HookMapSignatures)
                {
                    if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        hasHook = true;
                        findings.Add(new IntegrityFinding("MEMORY_HOOK_DETECTED", "Critical", $"Active hook mapping detected ({marker})."));
                        return;
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable proc entries.
        }
    }

    private static void CheckFridaLocalPort(List<IntegrityFinding> findings, ref bool hasHook)
    {
        try
        {
            using var tcp = new TcpClient();
            var task = tcp.ConnectAsync("127.0.0.1", 27042);
            if (task.Wait(TimeSpan.FromMilliseconds(40)) && tcp.Connected)
            {
                hasHook = true;
                findings.Add(new IntegrityFinding("FRIDA_PORT_OPEN", "Critical", "Detected Frida default RPC listener on 127.0.0.1:27042."));
            }
        }
        catch
        {
            // Expected when no Frida server is listening.
        }
    }

    private static void CheckBuildTagsAndSystemPartition(
        bool isEmulator,
        List<IntegrityFinding> findings,
        ref bool hasRoot)
    {
        string tags = global::Android.OS.Build.Tags ?? string.Empty;
        if (!isEmulator && tags.Contains("test-keys", StringComparison.OrdinalIgnoreCase))
        {
            hasRoot = true;
            findings.Add(new IntegrityFinding("TEST_KEYS_BUILD", "Medium", "Device OS image signed with test-keys."));
        }

        try
        {
            using var sysDir = new Java.IO.File("/system");
            if (sysDir.CanWrite())
            {
                hasRoot = true;
                findings.Add(new IntegrityFinding("SYSTEM_WRITABLE", "High", "/system partition appears writable."));
            }
        }
        catch
        {
            // Read-only as expected.
        }
    }

    private static string? VerifyAndroidApkSignature(List<IntegrityFinding> findings, ref bool hasMismatch)
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var pm = context.PackageManager;
            string? pkg = context.PackageName;
            if (pm is null || string.IsNullOrWhiteSpace(pkg))
            {
                return null;
            }

            byte[]? certBytes = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                var info = pm.GetPackageInfo(pkg, global::Android.Content.PM.PackageInfoFlags.SigningCertificates);
                var signers = info?.SigningInfo?.GetApkContentsSigners();
                certBytes = signers?.FirstOrDefault()?.ToByteArray();
            }
            else
            {
#pragma warning disable CA1422
                var info = pm.GetPackageInfo(pkg, global::Android.Content.PM.PackageInfoFlags.Signatures);
                certBytes = info?.Signatures?.FirstOrDefault()?.ToByteArray();
#pragma warning restore CA1422
            }

            if (certBytes is null || certBytes.Length == 0)
            {
                findings.Add(new IntegrityFinding("APK_SIGNATURE_MISSING", "High", "Unable to extract APK signing certificate."));
                return null;
            }

            string sha256 = Convert.ToHexString(SHA256.HashData(certBytes));
            if (!string.IsNullOrWhiteSpace(ExpectedReleaseSignatureSha256)
                && !string.Equals(sha256, ExpectedReleaseSignatureSha256, StringComparison.OrdinalIgnoreCase))
            {
                hasMismatch = true;
                findings.Add(new IntegrityFinding("APK_SIGNATURE_MISMATCH", "Critical", "Running APK signing hash does not match trusted release certificate."));
            }

            return sha256;
        }
        catch (Exception ex)
        {
            findings.Add(new IntegrityFinding("APK_SIGNATURE_ERROR", "Medium", $"Signature check failed: {ex.Message}"));
            return null;
        }
    }
#endif
}
