// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;
using WinApp.Cli.Helpers;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox;

internal sealed class WindowsSandboxStateStore(
    IExecutionTargetStateDirectoryProvider directoryProvider) : IWindowsSandboxStateStore
{
    private const string StateFileName = "target-state.json";

    public FileInfo GetStateFile() =>
        new(Path.Combine(
            directoryProvider.GetTargetDirectory(ExecutionTargetRef.WindowsSandboxDefault).FullName,
            StateFileName));

    public async Task<WindowsSandboxStateReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        var stateFile = GetStateFile();
        if (IsUnsafe(stateFile))
        {
            return new WindowsSandboxStateReadResult(
                WindowsSandboxStateReadStatus.UnsafePath,
                null,
                $"Windows Sandbox target state path '{stateFile.FullName}' is unsafe.");
        }

        if (!stateFile.Exists)
        {
            return new WindowsSandboxStateReadResult(WindowsSandboxStateReadStatus.Missing, null);
        }

        try
        {
            await using var stream = File.OpenRead(stateFile.FullName);
            var state = await JsonSerializer.DeserializeAsync(
                stream,
                WindowsSandboxStateJsonContext.Default.WindowsSandboxTargetState,
                cancellationToken);

            if (state is null)
            {
                return Corrupt("Windows Sandbox target state deserialized to null.");
            }

            if (state.Schema is < WindowsSandboxTargetState.LegacySchema
                or > WindowsSandboxTargetState.CurrentSchema)
            {
                return new WindowsSandboxStateReadResult(
                    WindowsSandboxStateReadStatus.UnsupportedVersion,
                    null,
                    $"Windows Sandbox target state schema {state.Schema} is not supported by this version of winapp.");
            }

            if (!IsValid(state, out var error))
            {
                return Corrupt(error);
            }

            return new WindowsSandboxStateReadResult(WindowsSandboxStateReadStatus.Valid, state);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Corrupt($"Failed to read Windows Sandbox target state: {ex.Message}");
        }
    }

    public async Task WriteAsync(
        WindowsSandboxTargetState state,
        CancellationToken cancellationToken = default)
    {
        if (!IsValid(state, out var error))
        {
            throw new ArgumentException(error, nameof(state));
        }

        var stateFile = GetStateFile();
        if (IsUnsafe(stateFile))
        {
            throw new IOException($"Windows Sandbox target state path '{stateFile.FullName}' is unsafe.");
        }

        var targetDirectory = directoryProvider.GetTargetDirectory(ExecutionTargetRef.WindowsSandboxDefault);
        targetDirectory.Create();
        if (IsUnsafe(stateFile))
        {
            throw new IOException($"Windows Sandbox target state path '{stateFile.FullName}' is unsafe.");
        }

        var json = JsonSerializer.Serialize(
            state,
            WindowsSandboxStateJsonContext.Default.WindowsSandboxTargetState);
        await PathSafety.AtomicWriteAllTextAsync(
            stateFile.FullName,
            json + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);
    }

    private bool IsUnsafe(FileInfo stateFile) =>
        PathSafety.HasReparsePointOnPath(
            stateFile.FullName,
            directoryProvider.GetStateRoot().FullName);

    private static bool IsValid(WindowsSandboxTargetState state, out string error)
    {
        if (state.Schema is < WindowsSandboxTargetState.LegacySchema
            or > WindowsSandboxTargetState.CurrentSchema)
        {
            error =
                $"Windows Sandbox target state schema must be between {WindowsSandboxTargetState.LegacySchema} and {WindowsSandboxTargetState.CurrentSchema}.";
            return false;
        }

        if (!string.Equals(
                state.TargetId,
                ExecutionTargetRef.WindowsSandboxDefaultId,
                StringComparison.Ordinal))
        {
            error = $"Windows Sandbox target state must target '{ExecutionTargetRef.WindowsSandboxDefaultId}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(state.ProviderInstanceId))
        {
            error = "Windows Sandbox target state must contain a provider instance ID.";
            return false;
        }

        try
        {
            _ = new ExecutionTargetEpoch(state.Epoch);
        }
        catch (ArgumentException)
        {
            error = "Windows Sandbox target state contains an invalid epoch.";
            return false;
        }

        if (state.Revision <= 0)
        {
            error = "Windows Sandbox target state revision is outside the supported range.";
            return false;
        }

        if (!DateTimeOffset.TryParse(
                state.CreatedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out _))
        {
            error = "Windows Sandbox target state contains an invalid creation timestamp.";
            return false;
        }

        if (state.Schema == WindowsSandboxTargetState.LegacySchema && state.Agent is not null)
        {
            error = "Legacy Windows Sandbox target state cannot contain an agent binding.";
            return false;
        }

        if (state.Agent is not null && !IsValidAgentBinding(state.Agent, out error))
        {
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsValidAgentBinding(WindowsSandboxAgentBinding binding, out string error)
    {
        if (!IsLowerHex(binding.ExchangeNamespace, 32))
        {
            error = "Windows Sandbox agent exchange namespace must be 32 lowercase hexadecimal characters.";
            return false;
        }
        if (!IsLowerHex(binding.GuestBootNonce, 32))
        {
            error = "Windows Sandbox guest boot nonce must be 32 lowercase hexadecimal characters.";
            return false;
        }
        if (binding.ProtocolVersion <= 0)
        {
            error = "Windows Sandbox agent protocol version must be positive.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(binding.BuildVersion) || binding.BuildVersion.Length > 128)
        {
            error = "Windows Sandbox agent build version is invalid.";
            return false;
        }
        if (!IsLowerHex(binding.BinarySha256, 64))
        {
            error = "Windows Sandbox agent binary hash must be a lowercase SHA-256 value.";
            return false;
        }
        if (binding.Architecture is not ("x64" or "arm64"))
        {
            error = "Windows Sandbox agent architecture must be x64 or arm64.";
            return false;
        }
        if (binding.Capabilities is null ||
            !binding.Capabilities.SequenceEqual(
                new[] { "guest_execution", "ordered_output", "standard_input" },
                StringComparer.Ordinal))
        {
            error = "Windows Sandbox agent capabilities are invalid.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length &&
        value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static WindowsSandboxStateReadResult Corrupt(string error) =>
        new(WindowsSandboxStateReadStatus.Corrupt, null, error);
}
