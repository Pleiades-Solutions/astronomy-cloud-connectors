using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AstronomyCloud.ConnectorCore;

public interface ISecureCredentialStore
{
    Task<string?> ReadAsync(string key, CancellationToken cancellationToken = default);

    Task WriteAsync(string key, string value, CancellationToken cancellationToken = default);

    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}

public sealed class MemoryCredentialStore : ISecureCredentialStore
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public Task<string?> ReadAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult(values.GetValueOrDefault(key));
        }
    }

    public Task WriteAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            values[key] = value;
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            values.Remove(key);
        }

        return Task.CompletedTask;
    }
}

public sealed class PlatformSecureCredentialStore : ISecureCredentialStore
{
    private const string ServiceName = "AstronomyCloud.Connectors";
    private readonly ISecureCredentialStore implementation;

    public PlatformSecureCredentialStore()
    {
        implementation = OperatingSystem.IsWindows()
            ? new WindowsCredentialStore()
            : OperatingSystem.IsMacOS()
                ? new MacKeychainCredentialStore()
                : OperatingSystem.IsLinux()
                    ? new LinuxSecretServiceCredentialStore()
                    : throw new PlatformNotSupportedException(
                        "No system credential store is available on this platform.");
    }

    public Task<string?> ReadAsync(
        string key,
        CancellationToken cancellationToken = default) =>
        implementation.ReadAsync(SafeKey(key), cancellationToken);

    public Task WriteAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default) =>
        implementation.WriteAsync(SafeKey(key), value, cancellationToken);

    public Task DeleteAsync(
        string key,
        CancellationToken cancellationToken = default) =>
        implementation.DeleteAsync(SafeKey(key), cancellationToken);

    private static string SafeKey(string key)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return $"{ServiceName}.{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private sealed class MacKeychainCredentialStore : ISecureCredentialStore
    {
        public async Task<string?> ReadAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "/usr/bin/security",
                ["find-generic-password", "-a", key, "-s", ServiceName, "-w"],
                null,
                cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 44 ? null : EnsureSuccess(result).StandardOutput.TrimEnd();
        }

        public async Task WriteAsync(
            string key,
            string value,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "/bin/sh",
                [
                    "-c",
                    "secret=$(cat); exec /usr/bin/security add-generic-password -a \"$ASTRONOMY_ACCOUNT\" -s \"$ASTRONOMY_SERVICE\" -w \"$secret\" -U",
                ],
                value,
                cancellationToken,
                new Dictionary<string, string>
                {
                    ["ASTRONOMY_ACCOUNT"] = key,
                    ["ASTRONOMY_SERVICE"] = ServiceName,
                }).ConfigureAwait(false);
            EnsureSuccess(result);
        }

        public async Task DeleteAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "/usr/bin/security",
                ["delete-generic-password", "-a", key, "-s", ServiceName],
                null,
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode is not (0 or 44))
            {
                throw new InvalidOperationException(
                    $"The macOS Keychain operation failed with exit code {result.ExitCode}.");
            }
        }
    }

    private sealed class LinuxSecretServiceCredentialStore : ISecureCredentialStore
    {
        public async Task<string?> ReadAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "secret-tool",
                ["lookup", "service", ServiceName, "account", key],
                null,
                cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 1 ? null : EnsureSuccess(result).StandardOutput.TrimEnd();
        }

        public async Task WriteAsync(
            string key,
            string value,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "secret-tool",
                [
                    "store",
                    $"--label={ServiceName}",
                    "service",
                    ServiceName,
                    "account",
                    key,
                ],
                value,
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result);
        }

        public async Task DeleteAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            var result = await RunAsync(
                "secret-tool",
                ["clear", "service", ServiceName, "account", key],
                null,
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode is not (0 or 1))
            {
                throw new InvalidOperationException(
                    $"The Secret Service operation failed with exit code {result.ExitCode}.");
            }
        }
    }

    private sealed class WindowsCredentialStore : ISecureCredentialStore
    {
        private const int GenericCredential = 1;
        private const int LocalMachinePersistence = 2;
        private const int NotFoundError = 1168;

        public Task<string?> ReadAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CredRead(key, GenericCredential, 0, out var pointer))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == NotFoundError)
                {
                    return Task.FromResult<string?>(null);
                }

                throw new Win32Exception(error);
            }

            try
            {
                var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
                if (credential.CredentialBlobSize == 0)
                {
                    return Task.FromResult<string?>(string.Empty);
                }

                var bytes = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                var value = Encoding.Unicode.GetString(bytes);
                CryptographicOperations.ZeroMemory(bytes);
                return Task.FromResult<string?>(value);
            }
            finally
            {
                CredFree(pointer);
            }
        }

        public Task WriteAsync(
            string key,
            string value,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = Encoding.Unicode.GetBytes(value);
            var blob = Marshal.AllocCoTaskMem(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                var credential = new NativeCredential
                {
                    Type = GenericCredential,
                    TargetName = key,
                    CredentialBlobSize = bytes.Length,
                    CredentialBlob = blob,
                    Persist = LocalMachinePersistence,
                    UserName = Environment.UserName,
                };
                if (!CredWrite(ref credential, 0))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                Marshal.FreeCoTaskMem(blob);
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(
            string key,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CredDelete(key, GenericCredential, 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != NotFoundError)
                {
                    throw new Win32Exception(error);
                }
            }

            return Task.CompletedTask;
        }

        [DllImport("advapi32", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredRead(
            string target,
            int type,
            int flags,
            out IntPtr credential);

        [DllImport("advapi32", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredWrite(ref NativeCredential credential, int flags);

        [DllImport("advapi32", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredDelete(string target, int type, int flags);

        [DllImport("advapi32", SetLastError = true)]
        private static extern void CredFree(IntPtr buffer);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NativeCredential
        {
            public int Flags;
            public int Type;
            public string? TargetName;
            public string? Comment;
            public long LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string? UserName;
        }
    }

    private static ProcessResult EnsureSuccess(ProcessResult result)
    {
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The system credential store operation failed with exit code {result.ExitCode}.");
        }

        return result;
    }

    private static async Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? standardInput,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The system credential store could not start.");
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            process.StandardInput.Close();
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new ProcessResult(
            process.ExitCode,
            await outputTask.ConfigureAwait(false),
            await errorTask.ConfigureAwait(false));
    }

    private sealed record ProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);
}
