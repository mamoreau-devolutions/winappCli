// Copyright (c) Microsoft Corporation and Contributors. All rights reserved.
// Licensed under the MIT License.

using WinApp.Cli.ExecutionTargets.WindowsSandbox.Guest;

namespace WinApp.Cli.Tests;

[TestClass]
public class WindowsSandboxAgentInfrastructureTests
{
    [TestMethod]
    public void SessionConnector_UsesVisibleStructuredWsbConnect()
    {
        const string id = "7cdaf716-6807-4cb6-b23b-f71244b0ee90";

        var startInfo = WindowsSandboxSessionConnector.CreateStartInfo(id.ToUpperInvariant());

        Assert.AreEqual("wsb.exe", startInfo.FileName);
        Assert.IsFalse(startInfo.UseShellExecute);
        Assert.IsFalse(startInfo.CreateNoWindow);
        CollectionAssert.AreEqual(
            new[] { "connect", "--id", id, "--raw" },
            startInfo.ArgumentList.ToArray());
    }

    [TestMethod]
    public void SessionConnector_RejectsUnvalidatedInstanceId()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            WindowsSandboxSessionConnector.CreateStartInfo("bad --id"));
    }
}
