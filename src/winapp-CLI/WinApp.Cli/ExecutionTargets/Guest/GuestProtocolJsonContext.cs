// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Cli.ExecutionTargets.Guest;

[JsonSerializable(typeof(GuestProtocolHello))]
[JsonSerializable(typeof(GuestProtocolReady))]
[JsonSerializable(typeof(GuestProtocolHeartbeat))]
[JsonSerializable(typeof(GuestProtocolControl))]
[JsonSerializable(typeof(GuestProtocolEvent))]
[JsonSerializable(typeof(GuestProtocolResult))]
[JsonSerializable(typeof(GuestProtocolExecution))]
[JsonSerializable(typeof(GuestProtocolCapabilities))]
[JsonSerializable(typeof(GuestProtocolBuildInfo))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = false,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class GuestProtocolJsonContext : JsonSerializerContext;
