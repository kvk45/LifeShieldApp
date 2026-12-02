namespace LifeShieldApp.Services;

/// <summary>
/// AES-256-GCM Vault Encryption Engine backed by Android KeyStore / StrongBox (via SecureStorage)
/// and Windows DPAPI, protecting credentials, Parental PINs, offline lecture files, and vault metadata.
/// </summary>
public interface IVaultEncryptionService
{
    bool IsInitialized { get; }

    Task<byte[]> EncryptBytesAsync(ReadOnlyMemory<byte> plaintext, ReadOnlyMemory<byte>? associatedData = null, CancellationToken cancellationToken = default);

    Task<byte[]> DecryptBytesAsync(ReadOnlyMemory<byte> protectedPayload, ReadOnlyMemory<byte>? associatedData = null, CancellationToken cancellationToken = default);

    Task<string> EncryptStringAsync(string plaintext, string? context = null, CancellationToken cancellationToken = default);

    Task<string> DecryptStringAsync(string cipherBase64, string? context = null, CancellationToken cancellationToken = default);

    Task ProtectFileAsync(string sourcePath, string encryptedOutputPath, string? context = null, CancellationToken cancellationToken = default);

    Task UnprotectFileAsync(string encryptedPath, string outputPath, string? context = null, CancellationToken cancellationToken = default);

    Task SetProtectedSecretAsync(string key, string secret, CancellationToken cancellationToken = default);

    Task<string?> GetProtectedSecretAsync(string key, CancellationToken cancellationToken = default);

    void RemoveProtectedSecret(string key);

    Task<string> ComputeIntegrityTagAsync(ReadOnlyMemory<byte> data, string purpose, CancellationToken cancellationToken = default);
}
