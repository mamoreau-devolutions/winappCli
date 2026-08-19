// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Security.Cryptography;

namespace WinApp.Cli.ExecutionTargets.Guest;

internal static class GuestProtocolLimits
{
    public const int MaximumFrameBytes = 1024 * 1024;
    public const int MaximumChunkBytes = 64 * 1024;
    public const int MaximumArguments = 128;
    public const int MaximumEnvironmentVariables = 64;
    public const int MaximumConcurrentOperations = 4;
    public const int MaximumOutstandingFrames = 256;
    public const int MaximumStringLength = 32 * 1024;
    public const int MaximumBuildValueLength = 128;
    public const long MaximumInputBytesPerOperation = 16L * 1024 * 1024;
    public const long MaximumOutputBytesPerOperation = 64L * 1024 * 1024;
}

internal static class GuestProtocolValidation
{
    public static void ValidateFrameSize(int byteCount)
    {
        if (byteCount < 1 || byteCount > GuestProtocolLimits.MaximumFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(byteCount),
                $"Guest protocol frames must be between 1 and {GuestProtocolLimits.MaximumFrameBytes} bytes.");
        }
    }

    public static void Validate(GuestProtocolHello message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateCommon(message);
        if (message.MinimumProtocol > message.MaximumProtocol ||
            message.MinimumProtocol > GuestProtocolVersion.V1 ||
            message.MaximumProtocol < GuestProtocolVersion.V1)
        {
            throw new ArgumentException("The hello protocol range must include protocol version 1.", nameof(message));
        }

        ValidateBuild(message.Build);
    }

    public static void Validate(GuestProtocolReady message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateCommon(message);
        ValidateToken(message.GuestBootNonce, nameof(message.GuestBootNonce));
        if (message.Protocol != GuestProtocolVersion.V1)
        {
            throw new ArgumentException("Only guest protocol version 1 is supported.", nameof(message));
        }

        ValidateBuild(message.Build);
    }

    public static void Validate(GuestProtocolHeartbeat message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateGuestMessage(message);
    }

    public static void Validate(GuestProtocolControl message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateGuestMessage(message);

        switch (message.Kind)
        {
            case GuestProtocolControlKind.Start:
                if (message.Execution is null || message.StandardInput is not null ||
                    message.StandardInputSha256 is not null)
                {
                    throw new ArgumentException("Start controls require execution details and no standard input.", nameof(message));
                }

                ValidateExecution(message.Execution);
                break;
            case GuestProtocolControlKind.StandardInput:
                if (message.Execution is not null || message.StandardInput is not { Length: > 0 } ||
                    message.StandardInputSha256 is null)
                {
                    throw new ArgumentException("Standard-input controls require a non-empty input chunk only.", nameof(message));
                }

                ValidateChunk(message.StandardInput, nameof(message.StandardInput));
                ValidateHash(message.StandardInput, message.StandardInputSha256, nameof(message.StandardInputSha256));
                break;
            case GuestProtocolControlKind.StandardInputEof:
            case GuestProtocolControlKind.Cancel:
            case GuestProtocolControlKind.Shutdown:
                if (message.Execution is not null || message.StandardInput is not null ||
                    message.StandardInputSha256 is not null)
                {
                    throw new ArgumentException("EOF and cancel controls cannot carry a payload.", nameof(message));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(message), "Unknown guest protocol control kind.");
        }
    }

    public static void Validate(GuestProtocolEvent message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateGuestMessage(message);

        switch (message.Kind)
        {
            case GuestProtocolEventKind.ProcessStarted:
                if (message.ProcessId is not > 0 || message.Data is not null ||
                    message.DataSha256 is not null || message.Error is not null)
                {
                    throw new ArgumentException("Process-started events require a positive PID and no data.", nameof(message));
                }

                break;
            case GuestProtocolEventKind.StandardOutput:
            case GuestProtocolEventKind.StandardError:
                if (message.ProcessId is not null || message.Data is not { Length: > 0 } ||
                    message.DataSha256 is null || message.Error is not null)
                {
                    throw new ArgumentException("Output events require a non-empty data chunk and no PID.", nameof(message));
                }

                ValidateChunk(message.Data, nameof(message.Data));
                ValidateHash(message.Data, message.DataSha256, nameof(message.DataSha256));
                break;
            case GuestProtocolEventKind.Error:
                if (message.ProcessId is not null || message.Data is not null ||
                    message.DataSha256 is not null || string.IsNullOrWhiteSpace(message.Error))
                {
                    throw new ArgumentException("Error events require only an error message.", nameof(message));
                }
                ValidateText(message.Error, nameof(message.Error));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(message), "Unknown guest protocol event kind.");
        }
    }

    public static void Validate(GuestProtocolResult message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateGuestMessage(message);
        if (message.ProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(message), "Guest process IDs must be positive.");
        }
        if ((message.ExitCode is null) != (message.Error is not null))
        {
            throw new ArgumentException("Guest results require either an exact exit code or a transport error.", nameof(message));
        }
        if (message.Error is not null)
        {
            ValidateText(message.Error, nameof(message.Error));
        }
    }

    public static void ValidateExecution(GuestProtocolExecution execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ValidateText(execution.Executable, nameof(execution.Executable));
        if (execution.Arguments is null || execution.Arguments.Length > GuestProtocolLimits.MaximumArguments)
        {
            throw new ArgumentException($"Guest executions may include at most {GuestProtocolLimits.MaximumArguments} arguments.", nameof(execution));
        }

        foreach (var argument in execution.Arguments)
        {
            ValidateText(argument, nameof(execution.Arguments));
        }

        if (execution.CurrentDirectory is not null)
        {
            ValidateText(execution.CurrentDirectory, nameof(execution.CurrentDirectory));
        }

        if (execution.Environment is not null)
        {
            if (execution.Environment.Count > GuestProtocolLimits.MaximumEnvironmentVariables)
            {
                throw new ArgumentException(
                    $"Guest executions may include at most {GuestProtocolLimits.MaximumEnvironmentVariables} environment variables.",
                    nameof(execution));
            }

            foreach (var pair in execution.Environment)
            {
                ValidateText(pair.Key, nameof(execution.Environment));
                ValidateText(pair.Value, nameof(execution.Environment));
            }
        }
    }

    private static void ValidateCommon(IGuestProtocolMessage message)
    {
        ValidateTargetId(message.TargetId);
        ValidateToken(message.HostEpoch, nameof(message.HostEpoch));
        ValidateToken(message.OperationId, nameof(message.OperationId));
        if (message.Sequence <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(message), "Guest protocol sequences must be positive.");
        }
    }

    private static void ValidateGuestMessage(IGuestProtocolGuestMessage message)
    {
        ValidateCommon(message);
        ValidateToken(message.GuestBootNonce, nameof(message.GuestBootNonce));
        if (message.Protocol != GuestProtocolVersion.V1)
        {
            throw new ArgumentException("The guest message protocol does not match version 1.", nameof(message));
        }
    }

    private static void ValidateTargetId(string targetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        var separator = targetId.IndexOf(':');
        if (separator <= 0)
        {
            throw new ArgumentException("Guest protocol target IDs must be execution target IDs.", nameof(targetId));
        }

        _ = new ExecutionTargetRef(targetId[..separator], targetId);
    }

    private static void ValidateToken(string value, string parameterName)
    {
        if (value is null || value.Length != 32 || !value.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Guest protocol tokens must be 32 hexadecimal characters.", parameterName);
        }
    }

    private static void ValidateBuild(GuestProtocolBuildInfo build)
    {
        ArgumentNullException.ThrowIfNull(build);
        ValidateShortText(build.Version, nameof(build.Version));
        ValidateShortText(build.Hash, nameof(build.Hash));
        ValidateShortText(build.Architecture, nameof(build.Architecture));
    }

    private static void ValidateChunk(byte[] data, string parameterName)
    {
        if (data.Length > GuestProtocolLimits.MaximumChunkBytes)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"Guest protocol chunks may not exceed {GuestProtocolLimits.MaximumChunkBytes} bytes.");
        }
    }

    public static string ComputeSha256(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static void ValidateHash(byte[] data, string hash, string parameterName)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) ||
            !string.Equals(ComputeSha256(data), hash, StringComparison.Ordinal))
        {
            throw new ArgumentException("Guest binary chunk hash does not match its payload.", parameterName);
        }
    }

    private static void ValidateText(string? value, string parameterName)
    {
        if (string.IsNullOrEmpty(value) || value.Length > GuestProtocolLimits.MaximumStringLength || value.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Guest protocol text must be non-empty, bounded, and contain no NUL characters.", parameterName);
        }
    }

    private static void ValidateShortText(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > GuestProtocolLimits.MaximumBuildValueLength || value.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Guest build values must be non-empty, bounded, and contain no NUL characters.", parameterName);
        }
    }
}

internal enum GuestProtocolSessionState
{
    AwaitingHello,
    AwaitingReady,
    Active,
    Completed,
}

internal sealed class GuestProtocolSessionValidator
{
    private string? targetId;
    private string? hostEpoch;
    private string? guestBootNonce;
    private string? operationId;
    private long lastSequence;

    public GuestProtocolSessionState State { get; private set; }

    public void Advance(IGuestProtocolMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateMessage(message);

        if (message.Sequence <= lastSequence)
        {
            throw new InvalidOperationException("Guest protocol sequences must increase monotonically.");
        }

        switch (State)
        {
            case GuestProtocolSessionState.AwaitingHello when message is GuestProtocolHello hello:
                targetId = hello.TargetId;
                hostEpoch = hello.HostEpoch;
                operationId = hello.OperationId;
                State = GuestProtocolSessionState.AwaitingReady;
                break;
            case GuestProtocolSessionState.AwaitingReady when message is GuestProtocolReady ready:
                ValidateBoundIdentity(ready);
                guestBootNonce = ready.GuestBootNonce;
                State = GuestProtocolSessionState.Active;
                break;
            case GuestProtocolSessionState.Active when message is GuestProtocolHeartbeat or GuestProtocolControl or GuestProtocolEvent:
                ValidateBoundIdentity(message);
                break;
            case GuestProtocolSessionState.Active when message is GuestProtocolResult result:
                ValidateBoundIdentity(result);
                State = GuestProtocolSessionState.Completed;
                break;
            default:
                throw new InvalidOperationException($"Guest protocol message is not valid while in {State}.");
        }

        lastSequence = message.Sequence;
    }

    private static void ValidateMessage(IGuestProtocolMessage message)
    {
        switch (message)
        {
            case GuestProtocolHello hello:
                GuestProtocolValidation.Validate(hello);
                break;
            case GuestProtocolReady ready:
                GuestProtocolValidation.Validate(ready);
                break;
            case GuestProtocolHeartbeat heartbeat:
                GuestProtocolValidation.Validate(heartbeat);
                break;
            case GuestProtocolControl control:
                GuestProtocolValidation.Validate(control);
                break;
            case GuestProtocolEvent @event:
                GuestProtocolValidation.Validate(@event);
                break;
            case GuestProtocolResult result:
                GuestProtocolValidation.Validate(result);
                break;
            default:
                throw new ArgumentException("Unknown guest protocol message type.", nameof(message));
        }
    }

    private void ValidateBoundIdentity(IGuestProtocolMessage message)
    {
        if (!string.Equals(targetId, message.TargetId, StringComparison.Ordinal) ||
            !string.Equals(hostEpoch, message.HostEpoch, StringComparison.Ordinal) ||
            !string.Equals(operationId, message.OperationId, StringComparison.Ordinal) ||
            (message is not GuestProtocolReady &&
             !string.Equals(guestBootNonce, GetGuestBootNonce(message), StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Guest protocol message identity does not match the active session.");
        }
    }

    private static string GetGuestBootNonce(IGuestProtocolMessage message) =>
        ((IGuestProtocolGuestMessage)message).GuestBootNonce;
}

internal static class GuestProtocolJson
{
    public static string Serialize(GuestProtocolHello message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolHello, GuestProtocolValidation.Validate);

    public static string Serialize(GuestProtocolReady message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolReady, GuestProtocolValidation.Validate);

    public static string Serialize(GuestProtocolHeartbeat message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolHeartbeat, GuestProtocolValidation.Validate);

    public static string Serialize(GuestProtocolControl message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolControl, GuestProtocolValidation.Validate);

    public static string Serialize(GuestProtocolEvent message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolEvent, GuestProtocolValidation.Validate);

    public static string Serialize(GuestProtocolResult message) => Serialize(message, GuestProtocolJsonContext.Default.GuestProtocolResult, GuestProtocolValidation.Validate);

    public static GuestProtocolHello DeserializeHello(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolHello, GuestProtocolValidation.Validate);

    public static GuestProtocolReady DeserializeReady(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolReady, GuestProtocolValidation.Validate);

    public static GuestProtocolHeartbeat DeserializeHeartbeat(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolHeartbeat, GuestProtocolValidation.Validate);

    public static GuestProtocolControl DeserializeControl(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolControl, GuestProtocolValidation.Validate);

    public static GuestProtocolEvent DeserializeEvent(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolEvent, GuestProtocolValidation.Validate);

    public static GuestProtocolResult DeserializeResult(ReadOnlySpan<byte> json) => Deserialize(json, GuestProtocolJsonContext.Default.GuestProtocolResult, GuestProtocolValidation.Validate);

    private static string Serialize<T>(T message, JsonTypeInfo<T> typeInfo, Action<T> validate)
    {
        validate(message);
        return JsonSerializer.Serialize(message, typeInfo);
    }

    private static T Deserialize<T>(ReadOnlySpan<byte> json, JsonTypeInfo<T> typeInfo, Action<T> validate)
    {
        GuestProtocolValidation.ValidateFrameSize(json.Length);
        var message = JsonSerializer.Deserialize(json, typeInfo) ??
            throw new JsonException("Guest protocol message must not be null.");
        validate(message);
        return message;
    }
}
