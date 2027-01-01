using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace sif.agent.Services;

/// <summary>
/// Cross-platform secure credential storage for API keys.
/// Uses OS-native credential stores when available, falls back to encrypted file storage.
/// </summary>
public interface ISecureCredentialStore
{
    /// <summary>
    /// Store a credential securely.
    /// </summary>
    Task<bool> StoreAsync(string key, string secret);

    /// <summary>
    /// Retrieve a credential. Returns null if not found.
    /// </summary>
    Task<string?> RetrieveAsync(string key);

    /// <summary>
    /// Delete a credential.
    /// </summary>
    Task<bool> DeleteAsync(string key);

    /// <summary>
    /// Check if a credential exists.
    /// </summary>
    Task<bool> ExistsAsync(string key);

    /// <summary>
    /// Get the storage type being used (for diagnostics).
    /// </summary>
    string StorageType { get; }
}

/// <summary>
/// Factory to create the appropriate credential store for the current platform.
/// </summary>
public static class SecureCredentialStoreFactory
{
    public static ISecureCredentialStore Create()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialStore();
        }
        if (OperatingSystem.IsMacOS())
        {
            return new MacOSCredentialStore();
        }
        if (OperatingSystem.IsLinux())
        {
            return new LinuxCredentialStore();
        }

        // Fallback to encrypted file storage
        return new EncryptedFileCredentialStore();
    }
}

/// <summary>
/// Shared helpers for running the external credential-manager CLIs.
/// All failures are swallowed so callers can fall back gracefully.
/// </summary>
internal static class CredentialProcess
{
    /// <summary>
    /// Run a process and report whether it exited with code 0. Returns false on any error.
    /// </summary>
    public static bool TryRunForExit(string fileName, string arguments, bool redirectStdout = false, bool redirectStderr = false)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = redirectStdout,
                RedirectStandardError = redirectStderr
            });
            process?.WaitForExit();
            return process?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Run a process, returning whether it started and its captured standard output.
    /// Returns (false, "") on any error.
    /// </summary>
    public static (bool Started, string Output) TryRunForOutput(string fileName, string arguments, bool redirectStderr = false)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = redirectStderr
            });
            if (process == null) return (false, "");
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (true, output);
        }
        catch
        {
            return (false, "");
        }
    }
}

/// <summary>
/// Windows Credential Manager store.
/// Calls the Win32 Credential Management API (advapi32) directly, so secrets never
/// appear on a command line and can be read back.
/// </summary>
[SupportedOSPlatform("windows")]
internal class WindowsCredentialStore : ISecureCredentialStore
{
    private const string TargetPrefix = "sif-agent:";
    private const string UserName = "sif-agent";

    private const uint CRED_TYPE_GENERIC = 1;
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;

    public string StorageType => "Windows Credential Manager";

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

#pragma warning disable SYSLIB1054 // LibraryImport would require AllowUnsafeBlocks
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
#pragma warning restore SYSLIB1054

    public Task<bool> StoreAsync(string key, string secret)
    {
        var blob = Encoding.Unicode.GetBytes(secret);
        var targetPtr = IntPtr.Zero;
        var userPtr = IntPtr.Zero;
        var blobPtr = IntPtr.Zero;
        try
        {
            targetPtr = Marshal.StringToCoTaskMemUni(TargetPrefix + key);
            userPtr = Marshal.StringToCoTaskMemUni(UserName);
            blobPtr = Marshal.AllocCoTaskMem(Math.Max(blob.Length, 1));
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var credential = new NativeCredential
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = targetPtr,
                UserName = userPtr,
                CredentialBlob = blobPtr,
                CredentialBlobSize = (uint)blob.Length,
                Persist = CRED_PERSIST_LOCAL_MACHINE
            };
            return Task.FromResult(CredWrite(ref credential, 0));
        }
        catch
        {
            return Task.FromResult(false);
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                // Wipe the unmanaged copy of the secret before releasing it.
                Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
                Marshal.FreeCoTaskMem(blobPtr);
            }
            Array.Clear(blob);
            if (targetPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(targetPtr);
            if (userPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(userPtr);
        }
    }

    public Task<string?> RetrieveAsync(string key)
    {
        var credPtr = IntPtr.Zero;
        try
        {
            if (!CredRead(TargetPrefix + key, CRED_TYPE_GENERIC, 0, out credPtr))
                return Task.FromResult<string?>(null);

            var credential = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
                return Task.FromResult<string?>(null);

            var secret = Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
            return Task.FromResult<string?>(string.IsNullOrEmpty(secret) ? null : secret);
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
        finally
        {
            if (credPtr != IntPtr.Zero) CredFree(credPtr);
        }
    }

    public Task<bool> DeleteAsync(string key)
    {
        try
        {
            // Treat "already gone" as success.
            var deleted = CredDelete(TargetPrefix + key, CRED_TYPE_GENERIC, 0)
                || Marshal.GetLastWin32Error() == ERROR_NOT_FOUND;
            return Task.FromResult(deleted);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public async Task<bool> ExistsAsync(string key)
    {
        return !string.IsNullOrEmpty(await RetrieveAsync(key));
    }
}

/// <summary>
/// macOS Keychain store.
/// Uses the security command-line tool.
/// </summary>
[SupportedOSPlatform("macos")]
internal class MacOSCredentialStore : ISecureCredentialStore
{
    private const string ServiceName = "sif-agent";

    public string StorageType => "macOS Keychain";

    public Task<bool> StoreAsync(string key, string secret)
    {
        return Task.FromResult(CredentialProcess.TryRunForExit(
            "security",
            $"add-generic-password -s {ServiceName} -a {key} -w {secret} -U"));
    }

    public Task<string?> RetrieveAsync(string key)
    {
        var (started, output) = CredentialProcess.TryRunForOutput(
            "security",
            $"find-generic-password -s {ServiceName} -a {key} -w",
            redirectStderr: true);
        if (!started) return Task.FromResult<string?>(null);
        var trimmed = output.Trim();
        return Task.FromResult<string?>(string.IsNullOrEmpty(trimmed) ? null : trimmed);
    }

    public Task<bool> DeleteAsync(string key)
    {
        return Task.FromResult(CredentialProcess.TryRunForExit(
            "security",
            $"delete-generic-password -s {ServiceName} -a {key}"));
    }

    public Task<bool> ExistsAsync(string key)
    {
        return Task.FromResult(CredentialProcess.TryRunForExit(
            "security",
            $"find-generic-password -s {ServiceName} -a {key}",
            redirectStdout: true,
            redirectStderr: true));
    }
}

/// <summary>
/// Linux credential store.
/// Tries libsecret (secret-tool) first, falls back to encrypted file storage.
/// </summary>
[SupportedOSPlatform("linux")]
internal class LinuxCredentialStore : ISecureCredentialStore
{
    private const string SchemaName = "sif-agent";
    private readonly EncryptedFileCredentialStore _fallbackStore = new();
    private bool? _hasSecretTool;

    private bool HasSecretTool()
    {
        if (_hasSecretTool.HasValue) return _hasSecretTool.Value;
        _hasSecretTool = CredentialProcess.TryRunForExit("which", "secret-tool", redirectStdout: true);
        return _hasSecretTool.Value;
    }

    public string StorageType => HasSecretTool() ? "libsecret (secret-tool)" : "Encrypted file storage";

    public async Task<bool> StoreAsync(string key, string secret)
    {
        if (HasSecretTool())
        {
            try
            {
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "secret-tool",
                    Arguments = $"store --label=\"sif-agent {key}\" service {SchemaName} account {key}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true
                });
                if (process != null)
                {
                    await process.StandardInput.WriteLineAsync(secret);
                    process.StandardInput.Close();
                    process.WaitForExit();
                    return process.ExitCode == 0;
                }
            }
            catch
            {
                // Fall through to encrypted file storage
            }
        }
        return await _fallbackStore.StoreAsync(key, secret);
    }

    public async Task<string?> RetrieveAsync(string key)
    {
        if (HasSecretTool())
        {
            try
            {
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "secret-tool",
                    Arguments = $"lookup service {SchemaName} account {key}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                });
                if (process != null)
                {
                    var output = await process.StandardOutput.ReadToEndAsync();
                    process.WaitForExit();
                    // Treat empty string as "not found" (may have been "deleted")
                    if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                        return output.Trim();
                }
            }
            catch
            {
                // Fall through to encrypted file storage
            }
        }
        return await _fallbackStore.RetrieveAsync(key);
    }

    public async Task<bool> DeleteAsync(string key)
    {
        if (HasSecretTool())
        {
            try
            {
                // secret-tool doesn't have a direct delete command.
                // We'll store an empty string to effectively "delete" the secret.
                // The RetrieveAsync method will treat empty as "not found".
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "secret-tool",
                    Arguments = $"store --label=\"sif-agent {key}\" service {SchemaName} account {key}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true
                });
                if (process != null)
                {
                    // Write empty string
                    await process.StandardInput.WriteLineAsync(string.Empty);
                    process.StandardInput.Close();
                    process.WaitForExit();
                    return process.ExitCode == 0;
                }
            }
            catch
            {
                // Fall through to encrypted file storage
            }
        }
        return await _fallbackStore.DeleteAsync(key);
    }

    public async Task<bool> ExistsAsync(string key)
    {
        var value = await RetrieveAsync(key);
        return !string.IsNullOrEmpty(value);
    }
}

/// <summary>
/// Encrypted file storage using DPAPI (Windows) or AES (cross-platform).
/// Used as fallback when OS credential store is not available.
/// </summary>
internal class EncryptedFileCredentialStore : ISecureCredentialStore
{
    private readonly string _storageDir;
    private readonly byte[] _entropy;

    public string StorageType => "Encrypted file storage";

    public EncryptedFileCredentialStore()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _storageDir = Path.Combine(home, ".sif", "credentials");
        Directory.CreateDirectory(_storageDir);

        // Create entropy from machine-specific information
        var machineInfo = Environment.MachineName + Environment.UserName + Environment.OSVersion;
        _entropy = SHA256.HashData(Encoding.UTF8.GetBytes(machineInfo));
    }

    public Task<bool> StoreAsync(string key, string secret)
    {
        try
        {
            var filePath = GetFilePath(key);
            byte[] encryptedData;

            if (OperatingSystem.IsWindows())
            {
                // Use DPAPI on Windows
                encryptedData = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(secret),
                    _entropy,
                    DataProtectionScope.CurrentUser);
            }
            else
            {
                // Use AES on other platforms
                encryptedData = EncryptAes(secret, _entropy);
            }

            File.WriteAllBytes(filePath, encryptedData);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task<string?> RetrieveAsync(string key)
    {
        try
        {
            var filePath = GetFilePath(key);
            if (!File.Exists(filePath))
                return Task.FromResult<string?>(null);

            var encryptedData = File.ReadAllBytes(filePath);
            byte[] decryptedData;

            if (OperatingSystem.IsWindows())
            {
                decryptedData = ProtectedData.Unprotect(
                    encryptedData,
                    _entropy,
                    DataProtectionScope.CurrentUser);
            }
            else
            {
                decryptedData = DecryptAes(encryptedData, _entropy);
            }

            return Task.FromResult<string?>(Encoding.UTF8.GetString(decryptedData));
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
    }

    public Task<bool> DeleteAsync(string key)
    {
        try
        {
            var filePath = GetFilePath(key);
            if (File.Exists(filePath))
                File.Delete(filePath);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task<bool> ExistsAsync(string key)
    {
        return Task.FromResult(File.Exists(GetFilePath(key)));
    }

    private string GetFilePath(string key)
    {
        // Sanitize key for filename
        var safeKey = string.Join("_", key.Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(_storageDir, $"{safeKey}.enc");
    }

    private static byte[] EncryptAes(string plainText, byte[] key)
    {
        using var aes = Aes.Create();
        // Use modern Pbkdf2 method instead of deprecated constructor
        aes.Key = Rfc2898DeriveBytes.Pbkdf2(key, new byte[8], 10000, HashAlgorithmName.SHA256, 32); // 256-bit key
        aes.IV = Rfc2898DeriveBytes.Pbkdf2(key, new byte[8], 10000, HashAlgorithmName.SHA256, 16);  // 128-bit IV

        using var encryptor = aes.CreateEncryptor();
        using var ms = new MemoryStream();
        using var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        cs.Write(plainBytes, 0, plainBytes.Length);
        cs.FlushFinalBlock();
        return ms.ToArray();
    }

    private static byte[] DecryptAes(byte[] cipherText, byte[] key)
    {
        using var aes = Aes.Create();
        // Use modern Pbkdf2 method instead of deprecated constructor
        aes.Key = Rfc2898DeriveBytes.Pbkdf2(key, new byte[8], 10000, HashAlgorithmName.SHA256, 32);
        aes.IV = Rfc2898DeriveBytes.Pbkdf2(key, new byte[8], 10000, HashAlgorithmName.SHA256, 16);

        using var decryptor = aes.CreateDecryptor();
        using var ms = new MemoryStream(cipherText);
        using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
        using var resultMs = new MemoryStream();
        cs.CopyTo(resultMs);
        return resultMs.ToArray();
    }
}

/// <summary>
/// Extension methods for AgentConfig to support secure API key storage.
/// </summary>
internal static class SecureApiKeyExtensions
{
    private const string ApiKeyCredentialName = "default-api-key";

    /// <summary>
    /// Load API key from secure storage if configured to use it.
    /// </summary>
    public static async Task LoadApiKeyFromSecureStore(this AgentConfig config, ISecureCredentialStore? store = null)
    {
        if (!config.UseSecureApiKeyStorage)
            return;

        store ??= SecureCredentialStoreFactory.Create();
        var secureKey = await store.RetrieveAsync(ApiKeyCredentialName);
        if (!string.IsNullOrEmpty(secureKey))
        {
            config.ApiKey = secureKey;
        }
    }

    /// <summary>
    /// Save API key to secure storage and remove from config.
    /// </summary>
    public static async Task<bool> MigrateApiKeyToSecureStore(this AgentConfig config, ISecureCredentialStore? store = null)
    {
        if (string.IsNullOrEmpty(config.ApiKey))
            return false;

        store ??= SecureCredentialStoreFactory.Create();
        var success = await store.StoreAsync(ApiKeyCredentialName, config.ApiKey)
            && await store.RetrieveAsync(ApiKeyCredentialName) == config.ApiKey;

        if (success)
        {
            config.UseSecureApiKeyStorage = true;
            config.ApiKey = null; // Remove from plaintext config
            return true;
        }

        return false;
    }

    /// <summary>
    /// Clear API key from secure storage.
    /// </summary>
    public static async Task<bool> ClearApiKeyFromSecureStore(this AgentConfig config, ISecureCredentialStore? store = null)
    {
        store ??= SecureCredentialStoreFactory.Create();
        var success = await store.DeleteAsync(ApiKeyCredentialName);
        if (success)
        {
            config.UseSecureApiKeyStorage = false;
        }
        return success;
    }
}
