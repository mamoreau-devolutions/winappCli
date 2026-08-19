// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinApp.Cli.Services;

namespace WinApp.Cli.ExecutionTargets.WindowsSandbox;

internal sealed class WindowsSandboxCli(IProcessRunner processRunner) : IWindowsSandboxCli
{
    private const string ExecutableName = "wsb.exe";

    public async Task<WindowsSandboxCliResult<IReadOnlyList<string>>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var processResult = await RunAsync(["list", "--raw"], cancellationToken);
        if (!processResult.Succeeded)
        {
            return WindowsSandboxCliResult<IReadOnlyList<string>>.Failed(
                processResult.Failure!.Value,
                processResult.Error!);
        }

        try
        {
            var output = JsonSerializer.Deserialize(
                processResult.Value!.StandardOutput,
                WindowsSandboxCliJsonContext.Default.WindowsSandboxListOutput);
            if (output?.WindowsSandboxEnvironments is null)
            {
                return IncompatibleList("The WSB list response did not contain WindowsSandboxEnvironments.");
            }

            var ids = new List<string>(output.WindowsSandboxEnvironments.Count);
            foreach (var environment in output.WindowsSandboxEnvironments)
            {
                if (environment is null || !TryNormalizeId(environment.Id, out var id))
                {
                    return IncompatibleList("The WSB list response contained an invalid sandbox ID.");
                }
                ids.Add(id);
            }

            if (ids.Count != ids.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            {
                return IncompatibleList("The WSB list response contained duplicate sandbox IDs.");
            }

            return WindowsSandboxCliResult<IReadOnlyList<string>>.Success(ids);
        }
        catch (JsonException ex)
        {
            return IncompatibleList($"The WSB list response was not valid JSON: {ex.Message}");
        }
    }

    public async Task<WindowsSandboxCliResult<string>> StartAsync(
        CancellationToken cancellationToken = default)
    {
        var processResult = await RunAsync(["start", "--raw"], cancellationToken);
        if (!processResult.Succeeded)
        {
            return WindowsSandboxCliResult<string>.Failed(
                processResult.Failure!.Value,
                processResult.Error!);
        }

        try
        {
            var output = JsonSerializer.Deserialize(
                processResult.Value!.StandardOutput,
                WindowsSandboxCliJsonContext.Default.WindowsSandboxStartOutput);
            if (output is null || !TryNormalizeId(output.Id, out var id))
            {
                return WindowsSandboxCliResult<string>.Failed(
                    WindowsSandboxCliFailure.IncompatibleOutput,
                    "The WSB start response did not contain a valid sandbox ID.");
            }

            return WindowsSandboxCliResult<string>.Success(id);
        }
        catch (JsonException ex)
        {
            return WindowsSandboxCliResult<string>.Failed(
                WindowsSandboxCliFailure.IncompatibleOutput,
                $"The WSB start response was not valid JSON: {ex.Message}");
        }
    }

    public async Task<WindowsSandboxCliResult<bool>> StopAsync(
        string instanceId,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeId(instanceId, out var normalizedId))
        {
            throw new ArgumentException("Windows Sandbox instance IDs must be GUIDs.", nameof(instanceId));
        }

        var processResult = await RunAsync(
            ["stop", "--id", normalizedId, "--raw"],
            cancellationToken);
        if (!processResult.Succeeded)
        {
            return WindowsSandboxCliResult<bool>.Failed(
                processResult.Failure!.Value,
                processResult.Error!);
        }

        return WindowsSandboxCliResult<bool>.Success(true);
    }

    public async Task<WindowsSandboxCliResult<bool>> ShareFolderAsync(
        string instanceId,
        string hostPath,
        string sandboxPath,
        bool allowWrite,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = NormalizeId(instanceId);
        var normalizedHostPath = Path.GetFullPath(hostPath);
        if (!Path.IsPathFullyQualified(normalizedHostPath) ||
            WinApp.Cli.Helpers.PathSafety.IsNetworkPath(normalizedHostPath))
        {
            throw new ArgumentException("Windows Sandbox host share paths must be fully-qualified local paths.", nameof(hostPath));
        }
        if (!IsAbsoluteGuestPath(sandboxPath))
        {
            throw new ArgumentException("Windows Sandbox guest share paths must be fully-qualified drive paths.", nameof(sandboxPath));
        }

        var arguments = new List<string>
        {
            "share",
            "--id",
            normalizedId,
            "--host-path",
            normalizedHostPath,
            "--sandbox-path",
            sandboxPath,
        };
        if (allowWrite)
        {
            arguments.Add("--allow-write");
        }
        arguments.Add("--raw");

        var result = await RunAsync(arguments, cancellationToken);
        return result.Succeeded
            ? WindowsSandboxCliResult<bool>.Success(true)
            : WindowsSandboxCliResult<bool>.Failed(result.Failure!.Value, result.Error!);
    }

    public async Task<WindowsSandboxCliResult<bool>> BootstrapAgentAsync(
        string instanceId,
        string agentPath,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = NormalizeId(instanceId);
        if (!IsAbsoluteGuestPath(agentPath))
        {
            throw new ArgumentException("The guest agent path must be a fully-qualified drive path.", nameof(agentPath));
        }
        if (!IsAbsoluteGuestPath(workingDirectory))
        {
            throw new ArgumentException("The guest agent working directory must be a fully-qualified drive path.", nameof(workingDirectory));
        }

        var result = await RunAsync(
            [
                "exec",
                "--id",
                normalizedId,
                "--command",
                agentPath,
                "--working-directory",
                workingDirectory,
                "--run-as",
                "ExistingLogin",
                "--raw",
            ],
            cancellationToken);
        return result.Succeeded
            ? WindowsSandboxCliResult<bool>.Success(true)
            : WindowsSandboxCliResult<bool>.Failed(result.Failure!.Value, result.Error!);
    }

    private async Task<WindowsSandboxCliResult<ProcessRunResult>> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await processRunner.RunAsync(
                new ProcessRunRequest(ExecutableName, arguments),
                cancellationToken: cancellationToken);
            if (result.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(result.StandardError)
                    ? $"wsb.exe exited with code {result.ExitCode}."
                    : $"wsb.exe exited with code {result.ExitCode}: {result.StandardError.Trim()}";
                return WindowsSandboxCliResult<ProcessRunResult>.Failed(
                    WindowsSandboxCliFailure.CommandFailed,
                    detail);
            }

            return WindowsSandboxCliResult<ProcessRunResult>.Success(result);
        }
        catch (Win32Exception ex)
        {
            return WindowsSandboxCliResult<ProcessRunResult>.Failed(
                WindowsSandboxCliFailure.ExecutableMissing,
                $"wsb.exe could not be started: {ex.Message}");
        }
    }

    private static bool TryNormalizeId(string? value, out string normalized)
    {
        if (Guid.TryParse(value, out var id))
        {
            normalized = id.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static string NormalizeId(string instanceId)
    {
        if (!TryNormalizeId(instanceId, out var normalized))
        {
            throw new ArgumentException("Windows Sandbox instance IDs must be GUIDs.", nameof(instanceId));
        }
        return normalized;
    }

    private static bool IsAbsoluteGuestPath(string path) =>
        path.Length >= 3 &&
        char.IsAsciiLetter(path[0]) &&
        path[1] == ':' &&
        path[2] is '\\' or '/' &&
        !path.Contains("..", StringComparison.Ordinal);

    private static WindowsSandboxCliResult<IReadOnlyList<string>> IncompatibleList(string error) =>
        WindowsSandboxCliResult<IReadOnlyList<string>>.Failed(
            WindowsSandboxCliFailure.IncompatibleOutput,
            error);
}

internal sealed class WindowsSandboxListOutput
{
    public List<WindowsSandboxEnvironmentOutput?>? WindowsSandboxEnvironments { get; set; }
}

internal sealed class WindowsSandboxEnvironmentOutput
{
    public string? Id { get; set; }
}

internal sealed class WindowsSandboxStartOutput
{
    public string? Id { get; set; }
}

[JsonSerializable(typeof(WindowsSandboxListOutput))]
[JsonSerializable(typeof(WindowsSandboxStartOutput))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = false)]
internal partial class WindowsSandboxCliJsonContext : JsonSerializerContext;
