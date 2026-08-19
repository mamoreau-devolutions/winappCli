// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WinApp.Cli.Helpers;
using WinApp.Cli.Services;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

internal sealed record WindowsSandboxAgentPaths(
    string HostAgentDirectory,
    string HostExchangeDirectory,
    string GuestAgentPath,
    string GuestExchangeDirectory,
    string ExchangeNamespace,
    string BinarySha256,
    string BuildVersion,
    string Architecture);

internal interface IWindowsSandboxAgentStager
{
    WindowsSandboxAgentPaths Stage(ExecutionTargetEpoch epoch);
}

internal sealed class WindowsSandboxAgentStager(
    IExecutionTargetStateDirectoryProvider directoryProvider,
    string? sourceExecutable = null) : IWindowsSandboxAgentStager
{
    internal const string AgentFileName = "winapp-guest-agent.exe";
    private const string GuestRoot = @"C:\ProgramData\Microsoft\WinApp";

    public WindowsSandboxAgentPaths Stage(ExecutionTargetEpoch epoch)
    {
        var processPath = sourceExecutable
            ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("The current winapp executable path is unavailable.");
        var processArchitecture = RuntimeInformation.ProcessArchitecture;
        if (processArchitecture != RuntimeInformation.OSArchitecture ||
            processArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new PlatformNotSupportedException(
                "The guest agent requires an x64 or arm64 winapp binary matching the host OS architecture.");
        }

        var hash = HashFile(processPath);
        var architecture = processArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var target = directoryProvider.GetTargetDirectory(ExecutionTargetRef.WindowsSandboxDefault);
        target.Create();

        var agentDirectory = Path.Combine(target.FullName, "agents", hash);
        Directory.CreateDirectory(agentDirectory);
        EnsureSafe(agentDirectory, target.FullName);
        var agentPath = Path.Combine(agentDirectory, AgentFileName);
        if (!File.Exists(agentPath) || !HasExpectedHash(agentPath, hash))
        {
            AtomicFile.Copy(processPath, agentPath);
        }

        var exchangeNamespace = Guid.NewGuid().ToString("N");
        var exchangeDirectory = Path.Combine(target.FullName, "exchange", epoch.Value, exchangeNamespace);
        Directory.CreateDirectory(exchangeDirectory);
        EnsureSafe(exchangeDirectory, target.FullName);

        return new WindowsSandboxAgentPaths(
            agentDirectory,
            exchangeDirectory,
            $@"{GuestRoot}\Agents\{hash}\{exchangeNamespace}\{AgentFileName}",
            $@"{GuestRoot}\Exchange\{exchangeNamespace}",
            exchangeNamespace,
            hash,
            VersionHelper.GetVersionString(),
            architecture);
    }

    private static bool HasExpectedHash(string path, string expected) =>
        string.Equals(HashFile(path), expected, StringComparison.Ordinal);

    private static string HashFile(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void EnsureSafe(string path, string boundary)
    {
        if (PathSafety.HasReparsePointOnPath(path, boundary))
        {
            throw new IOException($"Windows Sandbox agent path '{path}' is unsafe.");
        }
    }
}

internal interface IWindowsSandboxSessionConnector
{
    ILaunchedProcess Connect(string instanceId);
}

internal sealed class WindowsSandboxSessionConnector : IWindowsSandboxSessionConnector
{
    public ILaunchedProcess Connect(string instanceId)
    {
        var startInfo = CreateStartInfo(instanceId);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the Windows Sandbox connection.");
        return new LaunchedProcess(process);
    }

    internal static ProcessStartInfo CreateStartInfo(string instanceId)
    {
        if (!Guid.TryParse(instanceId, out var id))
        {
            throw new ArgumentException("Windows Sandbox instance IDs must be GUIDs.", nameof(instanceId));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "wsb.exe",
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        foreach (var argument in new[] { "connect", "--id", id.ToString("D"), "--raw" })
        {
            startInfo.ArgumentList.Add(argument);
        }
        return startInfo;
    }
}
