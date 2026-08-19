// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace WinApp.Cli.ExecutionTargets.Guest;

internal static class GuestProtocolVersion
{
    public const int V1 = 1;
}

internal interface IGuestProtocolMessage
{
    string TargetId { get; }

    string HostEpoch { get; }

    string OperationId { get; }

    long Sequence { get; }
}

internal interface IGuestProtocolGuestMessage : IGuestProtocolMessage
{
    string GuestBootNonce { get; }

    int Protocol { get; }
}

internal sealed record GuestProtocolHello(
    string TargetId,
    string HostEpoch,
    string OperationId,
    long Sequence,
    int MinimumProtocol,
    int MaximumProtocol,
    GuestProtocolCapabilities Capabilities,
    GuestProtocolBuildInfo Build) : IGuestProtocolMessage;

internal sealed record GuestProtocolReady(
    string TargetId,
    string HostEpoch,
    string GuestBootNonce,
    string OperationId,
    long Sequence,
    int SelectedProtocol,
    GuestProtocolCapabilities Capabilities,
    GuestProtocolBuildInfo Build) : IGuestProtocolGuestMessage
{
    [JsonIgnore]
    public int Protocol => SelectedProtocol;
}

internal sealed record GuestProtocolHeartbeat(
    string TargetId,
    string HostEpoch,
    string GuestBootNonce,
    string OperationId,
    long Sequence,
    int Protocol) : IGuestProtocolGuestMessage;

internal sealed record GuestProtocolControl(
    string TargetId,
    string HostEpoch,
    string GuestBootNonce,
    string OperationId,
    long Sequence,
    int Protocol,
    GuestProtocolControlKind Kind,
    GuestProtocolExecution? Execution,
    byte[]? StandardInput,
    string? StandardInputSha256) : IGuestProtocolGuestMessage;

internal sealed record GuestProtocolEvent(
    string TargetId,
    string HostEpoch,
    string GuestBootNonce,
    string OperationId,
    long Sequence,
    int Protocol,
    GuestProtocolEventKind Kind,
    int? ProcessId,
    byte[]? Data,
    string? DataSha256,
    string? Error) : IGuestProtocolGuestMessage;

internal sealed record GuestProtocolResult(
    string TargetId,
    string HostEpoch,
    string GuestBootNonce,
    string OperationId,
    long Sequence,
    int Protocol,
    int ProcessId,
    int? ExitCode,
    bool Cancelled,
    string? Error) : IGuestProtocolGuestMessage;

internal sealed record GuestProtocolExecution(
    string Executable,
    string[] Arguments,
    string? CurrentDirectory,
    Dictionary<string, string>? Environment);

internal sealed record GuestProtocolCapabilities(
    bool GuestExecution,
    bool StandardInput,
    bool OrderedOutput);

internal sealed record GuestProtocolBuildInfo(
    string Version,
    string Hash,
    string Architecture);

[JsonConverter(typeof(JsonStringEnumConverter<GuestProtocolControlKind>))]
internal enum GuestProtocolControlKind
{
    Start,
    StandardInput,
    StandardInputEof,
    Cancel,
    Shutdown,
}

[JsonConverter(typeof(JsonStringEnumConverter<GuestProtocolEventKind>))]
internal enum GuestProtocolEventKind
{
    ProcessStarted,
    StandardOutput,
    StandardError,
    Error,
}
