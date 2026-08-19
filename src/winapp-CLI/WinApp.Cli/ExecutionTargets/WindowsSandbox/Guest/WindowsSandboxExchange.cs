// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WinApp.Cli.ExecutionTargets.Guest;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal sealed class WindowsSandboxExchange(string rootPath)
{
    internal const int MaximumEnvelopeBytes = GuestProtocolLimits.MaximumFrameBytes;
    internal const int MaximumFiles = 4096;
    internal const long MaximumExchangeBytes = 256L * 1024 * 1024;

    public DirectoryInfo Root { get; } = new(Path.GetFullPath(rootPath));

    public async Task WriteAsync<T>(
        string name,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var path = Resolve(name);
        Root.Create();
        EnsureSafe(path);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        if (bytes.Length > MaximumEnvelopeBytes)
        {
            throw new InvalidDataException($"Guest protocol envelope exceeds {MaximumEnvelopeBytes} bytes.");
        }

        await AtomicFile.WriteAllBytesAsync(path, bytes, cancellationToken);
        EnforceDirectoryQuota();
    }

    public async Task<T?> TryReadAsync<T>(
        string name,
        JsonTypeInfo<T> typeInfo,
        bool deleteAfterRead,
        CancellationToken cancellationToken)
    {
        var path = Resolve(name);
        if (!File.Exists(path))
        {
            return default;
        }

        EnsureSafe(path);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Guest exchange file '{path}' is a reparse point.");
        }
        if (stream.Length > MaximumEnvelopeBytes)
        {
            throw new InvalidDataException($"Guest protocol envelope exceeds {MaximumEnvelopeBytes} bytes.");
        }

        var buffer = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        T? value;
        try
        {
            value = JsonSerializer.Deserialize(buffer, typeInfo);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Guest protocol file '{name}' is not a valid envelope.", ex);
        }

        if (deleteAfterRead)
        {
            stream.Close();
            File.Delete(path);
        }
        return value;
    }

    public IReadOnlyList<string> Enumerate(string prefix)
    {
        ValidateName(prefix, allowPrefix: true);
        if (!Root.Exists)
        {
            return [];
        }
        EnsureSafe(Root.FullName);
        return Root.EnumerateFiles(prefix + "*.json", SearchOption.TopDirectoryOnly)
            .Where(static file => !file.Name.Contains(".tmp", StringComparison.Ordinal))
            .Select(static file => file.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public void Delete(string name)
    {
        var path = Resolve(name);
        if (!File.Exists(path))
        {
            return;
        }
        EnsureSafe(path);
        File.Delete(path);
    }

    public void DeleteNamespace()
    {
        if (!Root.Exists)
        {
            return;
        }
        EnsureSafe(Root.FullName);
        foreach (var file in Root.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            EnsureSafe(file.FullName);
            file.Delete();
        }
        Root.Delete();
    }

    private string Resolve(string name)
    {
        ValidateName(name, allowPrefix: false);
        var path = Path.GetFullPath(Path.Combine(Root.FullName, name));
        var boundary = Root.FullName.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Guest exchange path escaped its managed root.");
        }
        return path;
    }

    private void EnsureSafe(string path)
    {
        if (PathSafety.HasReparsePointOnPath(path, Root.FullName))
        {
            throw new IOException($"Guest exchange path '{path}' is unsafe.");
        }
    }

    private void EnforceDirectoryQuota()
    {
        long total = 0;
        var count = 0;
        foreach (var file in Root.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            if (++count > MaximumFiles)
            {
                throw new IOException($"Guest exchange contains more than {MaximumFiles} files.");
            }
            total = checked(total + file.Length);
            if (total > MaximumExchangeBytes)
            {
                throw new IOException($"Guest exchange exceeds {MaximumExchangeBytes} bytes.");
            }
        }
    }

    private static void ValidateName(string name, bool allowPrefix)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 160)
        {
            throw new ArgumentException("Guest exchange names must contain 1-160 characters.", nameof(name));
        }
        if (!allowPrefix && !name.EndsWith(".json", StringComparison.Ordinal))
        {
            throw new ArgumentException("Guest exchange files must use the .json extension.", nameof(name));
        }
        if (name.Any(static c =>
                !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.')))
        {
            throw new ArgumentException("Guest exchange names contain an unsupported character.", nameof(name));
        }
        if (name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Guest exchange names cannot contain traversal segments.", nameof(name));
        }
    }
}
