// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox;

internal sealed class WindowsSandboxTargetState
{
    public const int LegacySchema = 1;
    public const int CurrentSchema = 2;

    public required int Schema { get; set; }

    public required string TargetId { get; set; }

    public string ProviderInstanceId { get; set; } = string.Empty;

    public string Epoch { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string CreatedAtUtc { get; set; } = string.Empty;

    public WindowsSandboxAgentBinding? Agent { get; set; }
}

internal sealed class WindowsSandboxAgentBinding
{
    public string ExchangeNamespace { get; set; } = string.Empty;

    public string GuestBootNonce { get; set; } = string.Empty;

    public int ProtocolVersion { get; set; }

    public string BuildVersion { get; set; } = string.Empty;

    public string BinarySha256 { get; set; } = string.Empty;

    public string Architecture { get; set; } = string.Empty;

    public string[] Capabilities { get; set; } = [];
}

internal enum WindowsSandboxStateReadStatus
{
    Missing,
    Valid,
    Corrupt,
    UnsupportedVersion,
    UnsafePath,
}

internal sealed record WindowsSandboxStateReadResult(
    WindowsSandboxStateReadStatus Status,
    WindowsSandboxTargetState? State,
    string? Error = null);

[JsonSerializable(typeof(WindowsSandboxTargetState))]
[JsonSerializable(typeof(WindowsSandboxAgentBinding))]
[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class WindowsSandboxStateJsonContext : JsonSerializerContext;
