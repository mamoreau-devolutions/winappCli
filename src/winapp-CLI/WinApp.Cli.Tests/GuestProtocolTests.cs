// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using WinApp.Cli.ExecutionTargets;
using WinApp.Cli.ExecutionTargets.Guest;

namespace WinApp.Cli.Tests;

[TestClass]
public class GuestProtocolTests
{
    private const string TargetId = "test:guest";
    private const string HostEpoch = "0123456789abcdef0123456789abcdef";
    private const string GuestBootNonce = "fedcba9876543210fedcba9876543210";
    private const string OperationId = "11111111111111111111111111111111";

    [TestMethod]
    public void ExecutionTargetRequirements_GuestExecutionMustBeAvailable()
    {
        var withoutGuestExecution = new ExecutionTargetCapabilities(true, false, false, false, false, false);
        var withGuestExecution = new ExecutionTargetCapabilities(true, false, true, false, false, false);

        Assert.IsFalse(withoutGuestExecution.Satisfies(new ExecutionTargetRequirements(GuestExecution: true)));
        Assert.IsTrue(withGuestExecution.Satisfies(new ExecutionTargetRequirements(GuestExecution: true)));

        var instance = new ExecutionTargetInstance(
            new ExecutionTargetRef("test", TargetId),
            "provider-instance",
            new ExecutionTargetEpoch(HostEpoch),
            withGuestExecution);
        Assert.IsNull(instance.GuestConnection);
    }

    [TestMethod]
    public void Json_UsesSourceGeneratedSnakeCaseAndRejectsUnknownMembers()
    {
        var hello = CreateHello();
        var json = GuestProtocolJson.Serialize(hello);

        StringAssert.Contains(json, "\"target_id\"");
        StringAssert.Contains(json, "\"minimum_protocol\"");
        Assert.IsFalse(json.Contains("\"TargetId\"", StringComparison.Ordinal));

        var deserialized = GuestProtocolJson.DeserializeHello(Encoding.UTF8.GetBytes(json));
        Assert.AreEqual(hello, deserialized);

        var ready = new GuestProtocolReady(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            2,
            GuestProtocolVersion.V1,
            new GuestProtocolCapabilities(true, true, true),
            new GuestProtocolBuildInfo("1.0.0", "abc123", "x64"));
        var readyJson = GuestProtocolJson.Serialize(ready);
        Assert.IsFalse(readyJson.Contains("\"protocol\"", StringComparison.Ordinal));
        Assert.AreEqual(ready, GuestProtocolJson.DeserializeReady(Encoding.UTF8.GetBytes(readyJson)));

        var control = new GuestProtocolControl(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            3,
            GuestProtocolVersion.V1,
            GuestProtocolControlKind.Start,
            new GuestProtocolExecution("cmd.exe", ["/c", "exit", "0"], null, null),
            StandardInput: null,
            StandardInputSha256: null);
        var controlJson = GuestProtocolJson.Serialize(control);
        StringAssert.Contains(controlJson, "\"Start\"");
        StringAssert.Contains(controlJson, "\"execution\"");
        var deserializedControl = GuestProtocolJson.DeserializeControl(Encoding.UTF8.GetBytes(controlJson));
        Assert.AreEqual(control.Kind, deserializedControl.Kind);
        Assert.AreEqual(control.OperationId, deserializedControl.OperationId);
        Assert.AreEqual("cmd.exe", deserializedControl.Execution?.Executable);
        CollectionAssert.AreEqual(control.Execution!.Arguments, deserializedControl.Execution?.Arguments);

        var unknownMember = json[..^1] + ",\"unexpected\":true}";
        Assert.ThrowsExactly<JsonException>(
            () => GuestProtocolJson.DeserializeHello(Encoding.UTF8.GetBytes(unknownMember)));
    }

    [TestMethod]
    public void SessionValidator_RequiresOrderedHandshakeIdentityAndResult()
    {
        var validator = new GuestProtocolSessionValidator();

        validator.Advance(CreateHello());
        validator.Advance(new GuestProtocolReady(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            2,
            GuestProtocolVersion.V1,
            new GuestProtocolCapabilities(true, true, true),
            new GuestProtocolBuildInfo("1.0.0", "abc123", "x64")));
        validator.Advance(new GuestProtocolControl(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            3,
            GuestProtocolVersion.V1,
            GuestProtocolControlKind.Start,
            new GuestProtocolExecution("cmd.exe", ["/c", "exit 7"], null, null),
            StandardInput: null,
            StandardInputSha256: null));
        validator.Advance(new GuestProtocolEvent(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            4,
            GuestProtocolVersion.V1,
            GuestProtocolEventKind.ProcessStarted,
            ProcessId: 42,
            Data: null,
            DataSha256: null,
            Error: null));
        validator.Advance(new GuestProtocolResult(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            5,
            GuestProtocolVersion.V1,
            42,
            7,
            Cancelled: false,
            Error: null));

        Assert.AreEqual(GuestProtocolSessionState.Completed, validator.State);
        Assert.ThrowsExactly<InvalidOperationException>(
            () => validator.Advance(new GuestProtocolHeartbeat(
                TargetId,
                HostEpoch,
                GuestBootNonce,
                OperationId,
                6,
                GuestProtocolVersion.V1)));
    }

    [TestMethod]
    public void SessionValidator_RejectsNonMonotonicSequencesAndMismatchedNonce()
    {
        var validator = new GuestProtocolSessionValidator();
        validator.Advance(CreateHello());

        Assert.ThrowsExactly<InvalidOperationException>(
            () => validator.Advance(new GuestProtocolReady(
                TargetId,
                HostEpoch,
                GuestBootNonce,
                OperationId,
                1,
                GuestProtocolVersion.V1,
                new GuestProtocolCapabilities(true, true, true),
                new GuestProtocolBuildInfo("1.0.0", "abc123", "x64"))));

        validator.Advance(new GuestProtocolReady(
            TargetId,
            HostEpoch,
            GuestBootNonce,
            OperationId,
            2,
            GuestProtocolVersion.V1,
            new GuestProtocolCapabilities(true, true, true),
            new GuestProtocolBuildInfo("1.0.0", "abc123", "x64")));

        Assert.ThrowsExactly<InvalidOperationException>(
            () => validator.Advance(new GuestProtocolHeartbeat(
                TargetId,
                HostEpoch,
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                OperationId,
                3,
                GuestProtocolVersion.V1)));
    }

    [TestMethod]
    public void Validation_EnforcesExecutionAndChunkQuotas()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => new GuestExecutionRequest("cmd.exe", Enumerable.Repeat("arg", 129).ToArray()));

        var oversized = new byte[GuestProtocolLimits.MaximumChunkBytes + 1];
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => GuestProtocolValidation.Validate(new GuestProtocolControl(
                TargetId,
                HostEpoch,
                GuestBootNonce,
                OperationId,
                1,
                GuestProtocolVersion.V1,
                GuestProtocolControlKind.StandardInput,
                Execution: null,
                StandardInput: oversized,
                StandardInputSha256: GuestProtocolValidation.ComputeSha256(oversized))));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => GuestProtocolValidation.ValidateFrameSize(GuestProtocolLimits.MaximumFrameBytes + 1));
    }

    private static GuestProtocolHello CreateHello() => new(
        TargetId,
        HostEpoch,
        OperationId,
        1,
        GuestProtocolVersion.V1,
        GuestProtocolVersion.V1,
        new GuestProtocolCapabilities(true, true, true),
        new GuestProtocolBuildInfo("1.0.0", "abc123", "x64"));
}
