using Xunit;
using Ctv;

namespace ctv.Tests;

public class SafetyHardeningTests
{
    [Theory]
    [InlineData("rm -rf /tmp")]
    [InlineData("rm -fr /tmp")]
    [InlineData("rm -r -f /tmp")]
    [InlineData("rm --recursive --force /tmp")]
    [InlineData("sudo ls")]
    [InlineData("dd if=/dev/zero of=/dev/sda")]
    [InlineData("chmod 777 /tmp")]
    [InlineData("chown -R user /tmp")]
    public void CheckShellCommand_DetectsDestructiveVariants(string command)
    {
        Assert.True(SafetyPolicies.CheckShellCommand(command).IsDangerous);
    }

    [Fact]
    public void CheckFilePath_DoesNotImplicitlyTrustHome()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"ctv-workspace-{Guid.NewGuid():N}");
        string homeFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"ctv-outside-{Guid.NewGuid():N}");

        var result = SafetyPolicies.CheckFilePath(
            homeFile, new AppConfig(), workspace, Array.Empty<string>());

        Assert.False(result.IsSafe);
    }

    [Fact]
    public void CheckFilePath_AllowsOnlyExplicitlyTrustedOutsideFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), $"ctv-roots-{Guid.NewGuid():N}");
        string workspace = Path.Combine(root, "workspace");
        string trusted = Path.Combine(root, "trusted");
        string candidate = Path.Combine(trusted, "file.txt");

        try
        {
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(trusted);

            var denied = SafetyPolicies.CheckFilePath(
                candidate, new AppConfig(), workspace, Array.Empty<string>());
            var allowed = SafetyPolicies.CheckFilePath(
                candidate, new AppConfig(), workspace, new[] { trusted });

            Assert.False(denied.IsSafe);
            Assert.True(allowed.IsSafe);
            Assert.Equal(SafetyPolicies.CanonicalizePath(candidate), allowed.ResolvedPath);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CheckFilePath_RejectsSymlinkEscape()
    {
        if (OperatingSystem.IsWindows()) return;

        string root = Path.Combine(Path.GetTempPath(), $"ctv-symlink-{Guid.NewGuid():N}");
        string workspace = Path.Combine(root, "workspace");
        string outside = Path.Combine(root, "outside");
        string link = Path.Combine(workspace, "link");

        try
        {
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);
            Directory.CreateSymbolicLink(link, outside);
            string candidate = Path.Combine(link, "secret.txt");

            var result = SafetyPolicies.CheckFilePath(
                candidate, new AppConfig(), workspace, Array.Empty<string>());

            Assert.False(result.IsSafe);
            Assert.Equal(
                SafetyPolicies.CanonicalizePath(Path.Combine(outside, "secret.txt")),
                result.ResolvedPath);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FileReadApprovalKeys_ArePathSpecific()
    {
        string first = SafetyGate.FileReadPathKey("/tmp/first.txt");
        string second = SafetyGate.FileReadPathKey("/tmp/second.txt");

        Assert.NotEqual(first, second);
        Assert.NotEqual(SafetyGate.FileReadKey, first);
        Assert.StartsWith("file:read:", first);
    }

    [Fact]
    public void GitArguments_PreserveQuotedTextWithoutShellInterpretation()
    {
        var args = GitTools.ParseArguments("commit -m \"hello; rm -rf /\" --author='A U Thor'");

        Assert.Equal(
            new[] { "commit", "-m", "hello; rm -rf /", "--author=A U Thor" },
            args);
    }

    [Fact]
    public void SessionNames_RejectTraversal()
    {
        Assert.Throws<ArgumentException>(() => Sessions.PathFor("../escape"));
        Assert.Throws<ArgumentException>(() => Todos.PathFor("/tmp/escape"));
        Assert.Throws<ArgumentException>(() => Questions.PathFor("..\\escape"));
        Assert.False(Skills.Remove("../escape"));
    }

    [Fact]
    public void RawTranscriptOutput_StripsTerminalControls()
    {
        var entry = new TranscriptEntry();
        VibeScreen.AppendRaw(entry, "\x1b[2Jhello\x07");

        var line = Assert.Single(entry.Raw);
        Assert.False(line.Contains('\x1b'));
        Assert.False(line.Contains('\x07'));
    }

    [Fact]
    public async Task GitExecution_DoesNotInvokeShellMetacharacters()
    {
        if (OperatingSystem.IsWindows()) return;

        string root = Path.Combine(Path.GetTempPath(), $"ctv-git-safety-{Guid.NewGuid():N}");
        string oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        string? oldArgsFile = Environment.GetEnvironmentVariable("CTV_TEST_GIT_ARGS");
        string marker = Path.Combine(root, "shell-injection-marker");

        try
        {
            Directory.CreateDirectory(root);
            string script = Path.Combine(root, "git");
            string argsFile = Path.Combine(root, "args.txt");
            File.WriteAllText(script, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$CTV_TEST_GIT_ARGS\"\nprintf 'fake git output'\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + oldPath);
            Environment.SetEnvironmentVariable("CTV_TEST_GIT_ARGS", argsFile);

            var result = await GitTools.ExecuteGitCallsAsync(
                $"<git_diff>; touch {marker}</git_diff>",
                new AppConfig { AutoApprove = true },
                CancellationToken.None);

            Assert.NotNull(result);
            Assert.False(File.Exists(marker));
            string received = await File.ReadAllTextAsync(argsFile);
            Assert.Contains("diff", received);
            Assert.Contains(marker, received);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("CTV_TEST_GIT_ARGS", oldArgsFile);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
