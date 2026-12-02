using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Enterprise AES-256-GCM authenticated vault encryption service:
/// - 256-bit master key persisted in SecureStorage (Android KeyStore / iOS Keychain)
/// - Windows unpackaged DPAPI (Windows.Security.Cryptography.DataProtection) protection when SecureStorage is unavailable
/// - Envelope format: Magic("LSV1", 4 bytes) | Nonce(12 bytes) | Tag(16 bytes) | Ciphertext(N bytes)
/// </summary>
public sealed class VaultEncryptionService : IVaultEncryptionService, IDisposable
{
    private const string MasterKeyStorageKey = "lifeshield_vault_aes256_master_key_v1";
    private const string SecretPrefPrefix = "lifeshield_sec_v1_";
    private const int KeySizeBytes = 32; // AES-256
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private static readonly byte[] MagicHeader = "LSV1"u8.ToArray();

    private readonly ILogger<VaultEncryptionService> _logger;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private byte[]? _cachedMasterKey;

    public VaultEncryptionService(ILogger<VaultEncryptionService> logger)
    {
        _logger = logger;
    }

    public bool IsInitialized => _cachedMasterKey is not null;

    public async Task<byte[]> EncryptBytesAsync(
        ReadOnlyMemory<byte> plaintext,
        ReadOnlyMemory<byte>? associatedData = null,
        CancellationToken cancellationToken = default)
    {
        byte[] key = await GetOrCreateMasterKeyAsync(cancellationToken).ConfigureAwait(false);
        byte[] output = new byte[MagicHeader.Length + NonceSizeBytes + TagSizeBytes + plaintext.Length];

        MagicHeader.CopyTo(output.AsSpan(0, MagicHeader.Length));
        Span<byte> nonce = output.AsSpan(MagicHeader.Length, NonceSizeBytes);
        Span<byte> tag = output.AsSpan(MagicHeader.Length + NonceSizeBytes, TagSizeBytes);
        Span<byte> cipher = output.AsSpan(MagicHeader.Length + NonceSizeBytes + TagSizeBytes);

        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(
            nonce,
            plaintext.Span,
            cipher,
            tag,
            associatedData.HasValue ? associatedData.Value.Span : ReadOnlySpan<byte>.Empty);

        return output;
    }

    public async Task<byte[]> DecryptBytesAsync(
        ReadOnlyMemory<byte> protectedPayload,
        ReadOnlyMemory<byte>? associatedData = null,
        CancellationToken cancellationToken = default)
    {
        int minLen = MagicHeader.Length + NonceSizeBytes + TagSizeBytes;
        if (protectedPayload.Length < minLen)
        {
            throw new CryptographicException("Encrypted vault payload is truncated.");
        }

        if (!protectedPayload.Span[..MagicHeader.Length].SequenceEqual(MagicHeader))
        {
            throw new CryptographicException("Encrypted vault payload header mismatch.");
        }

        byte[] key = await GetOrCreateMasterKeyAsync(cancellationToken).ConfigureAwait(false);
        ReadOnlySpan<byte> span = protectedPayload.Span;
        ReadOnlySpan<byte> nonce = span.Slice(MagicHeader.Length, NonceSizeBytes);
        ReadOnlySpan<byte> tag = span.Slice(MagicHeader.Length + NonceSizeBytes, TagSizeBytes);
        ReadOnlySpan<byte> cipher = span[(MagicHeader.Length + NonceSizeBytes + TagSizeBytes)..];

        byte[] plaintext = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(
            nonce,
            cipher,
            tag,
            plaintext,
            associatedData.HasValue ? associatedData.Value.Span : ReadOnlySpan<byte>.Empty);

        return plaintext;
    }

    public async Task<string> EncryptStringAsync(
        string plaintext,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[]? aad = string.IsNullOrEmpty(context) ? null : Encoding.UTF8.GetBytes(context);

        try
        {
            byte[] encrypted = await EncryptBytesAsync(plainBytes, aad, cancellationToken).ConfigureAwait(false);
            return Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public async Task<string> DecryptStringAsync(
        string cipherBase64,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cipherBase64);
        byte[] payload = Convert.FromBase64String(cipherBase64);
        byte[]? aad = string.IsNullOrEmpty(context) ? null : Encoding.UTF8.GetBytes(context);
        byte[] plainBytes = await DecryptBytesAsync(payload, aad, cancellationToken).ConfigureAwait(false);

        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public async Task ProtectFileAsync(
        string sourcePath,
        string encryptedOutputPath,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptedOutputPath);

        byte[] plainBytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        byte[]? aad = string.IsNullOrEmpty(context) ? null : Encoding.UTF8.GetBytes(context);
        try
        {
            byte[] encrypted = await EncryptBytesAsync(plainBytes, aad, cancellationToken).ConfigureAwait(false);
            string? dir = Path.GetDirectoryName(encryptedOutputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllBytesAsync(encryptedOutputPath, encrypted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public async Task UnprotectFileAsync(
        string encryptedPath,
        string outputPath,
        string? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptedPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        byte[] cipherBytes = await File.ReadAllBytesAsync(encryptedPath, cancellationToken).ConfigureAwait(false);
        byte[]? aad = string.IsNullOrEmpty(context) ? null : Encoding.UTF8.GetBytes(context);
        byte[] plainBytes = await DecryptBytesAsync(cipherBytes, aad, cancellationToken).ConfigureAwait(false);

        try
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllBytesAsync(outputPath, plainBytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public async Task SetProtectedSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(secret);

        string encryptedEnvelope = await EncryptStringAsync(secret, key, cancellationToken).ConfigureAwait(false);
        try
        {
            await SecureStorage.Default.SetAsync(key, encryptedEnvelope).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SecureStorage unavailable; persisting AES-GCM sealed secret in app preferences.");
        }

        Preferences.Default.Set(SecretPrefPrefix + key, encryptedEnvelope);
    }

    public async Task<string?> GetProtectedSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        string? envelope = null;
        try
        {
            envelope = await SecureStorage.Default.GetAsync(key).ConfigureAwait(false);
        }
        catch
        {
            // Fall through to app preferences copy.
        }

        envelope ??= Preferences.Default.Get<string?>(SecretPrefPrefix + key, null);
        if (string.IsNullOrWhiteSpace(envelope))
        {
            return null;
        }

        try
        {
            return await DecryptStringAsync(envelope, key, cancellationToken).ConfigureAwait(false);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Protected secret decryption failed for key {Key}.", key);
            return null;
        }
    }

    public void RemoveProtectedSecret(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        try
        {
            SecureStorage.Default.Remove(key);
        }
        catch
        {
            // Ignore when SecureStorage is unavailable.
        }

        Preferences.Default.Remove(SecretPrefPrefix + key);
    }

    public async Task<string> ComputeIntegrityTagAsync(
        ReadOnlyMemory<byte> data,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        byte[] master = await GetOrCreateMasterKeyAsync(cancellationToken).ConfigureAwait(false);
        byte[] purposeBytes = Encoding.UTF8.GetBytes(purpose ?? "vault-mac");
        byte[] macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySizeBytes, null, purposeBytes);

        try
        {
            byte[] tag = HMACSHA256.HashData(macKey, data.Span);
            return Convert.ToHexString(tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    private async Task<byte[]> GetOrCreateMasterKeyAsync(CancellationToken cancellationToken)
    {
        if (_cachedMasterKey is not null)
        {
            return _cachedMasterKey;
        }

        await _keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedMasterKey is not null)
            {
                return _cachedMasterKey;
            }

            byte[]? loaded = await TryLoadMasterKeyAsync().ConfigureAwait(false);
            if (loaded is { Length: KeySizeBytes })
            {
                _cachedMasterKey = loaded;
                return _cachedMasterKey;
            }

            byte[] generated = RandomNumberGenerator.GetBytes(KeySizeBytes);
            await PersistMasterKeyAsync(generated).ConfigureAwait(false);
            _cachedMasterKey = generated;
            return _cachedMasterKey;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private async Task<byte[]?> TryLoadMasterKeyAsync()
    {
        try
        {
            string? b64 = await SecureStorage.Default.GetAsync(MasterKeyStorageKey).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(b64))
            {
                return Convert.FromBase64String(b64);
            }
        }
        catch
        {
            // Fallback below (e.g., unpackaged Windows without package identity).
        }

#if WINDOWS
        try
        {
            string keyFile = GetWindowsDpapiKeyPath();
            if (File.Exists(keyFile))
            {
                byte[] protectedBytes = await File.ReadAllBytesAsync(keyFile).ConfigureAwait(false);
                var provider = new global::Windows.Security.Cryptography.DataProtection.DataProtectionProvider();
                var buffer = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(protectedBytes);
                var unprotected = await provider.UnprotectAsync(buffer);
                return System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(unprotected);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Windows DPAPI key unprotect failed.");
        }
#endif
        string? prefB64 = Preferences.Default.Get<string?>(MasterKeyStorageKey, null);
        return string.IsNullOrWhiteSpace(prefB64) ? null : Convert.FromBase64String(prefB64);
    }

    private async Task PersistMasterKeyAsync(byte[] keyBytes)
    {
        string b64 = Convert.ToBase64String(keyBytes);
        try
        {
            await SecureStorage.Default.SetAsync(MasterKeyStorageKey, b64).ConfigureAwait(false);
            return;
        }
        catch
        {
            // Fallback below for environments without SecureStorage support.
        }

#if WINDOWS
        try
        {
            var provider = new global::Windows.Security.Cryptography.DataProtection.DataProtectionProvider("LOCAL=user");
            var buffer = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(keyBytes);
            var protectedBuffer = await provider.ProtectAsync(buffer);
            byte[] protectedBytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(protectedBuffer);

            string keyFile = GetWindowsDpapiKeyPath();
            string? dir = Path.GetDirectoryName(keyFile);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllBytesAsync(keyFile, protectedBytes).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Windows DPAPI key protection fallback failed.");
        }
#endif
        Preferences.Default.Set(MasterKeyStorageKey, b64);
    }

#if WINDOWS
    private static string GetWindowsDpapiKeyPath() =>
        Path.Combine(FileSystem.AppDataDirectory, "Vault", ".masterkey.dpapi");
#endif

    public void Dispose()
    {
        if (_cachedMasterKey is not null)
        {
            CryptographicOperations.ZeroMemory(_cachedMasterKey);
            _cachedMasterKey = null;
        }

        _keyLock.Dispose();
    }
}
