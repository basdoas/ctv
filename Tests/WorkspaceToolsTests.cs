using Xunit;
using Ctv;

namespace ctv.Tests;

public class WorkspaceToolsTests
{
    [Fact]
    public async Task WorkspaceTools_SearchGlobAndStructuredWritesWorkTogether()
    {
        string oldCwd = Directory.GetCurrentDirectory();
        string root = Path.Combine(Path.GetTempPath(), $"ctv-workspace-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Directory.SetCurrentDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "needle in a text file");
            await File.WriteAllTextAsync(Path.Combine(root, "nested", "b.cs"), "class B { }");

            string response = $"""
                <write_file path="{root}/created.txt">hello <world> & goodbye</write_file>
                <read_file path="{root}/created.txt" />
                <grep path="{root}" pattern="needle" />
                <glob path="{root}" pattern="**/*.cs" />
                <list_dir path="{root}" />
                """;
            var batch = await NativeAgentRuntime.ExecuteAsync(
                response,
                new AppConfig { AutoApprove = true },
                maxToolCalls: 5,
                CancellationToken.None);

            Assert.Equal(5, batch.Results.Count);
            Assert.All(batch.Results, x => Assert.False(x.IsError));
            Assert.Equal("hello <world> & goodbye", await File.ReadAllTextAsync(Path.Combine(root, "created.txt")));
            Assert.Contains(batch.Results, x => x.Name == "grep" && x.Content.Contains("a.txt:1:needle"));
            Assert.Contains(batch.Results, x => x.Name == "glob" && x.Content.Contains("nested/b.cs"));
            Assert.Contains(batch.Results, x => x.Name == "list_dir" && x.Content.Contains("created.txt"));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldCwd);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceTools_MissingContentDoesNotTruncateExistingFile()
    {
        string oldCwd = Directory.GetCurrentDirectory();
        string root = Path.Combine(Path.GetTempPath(), $"ctv-invalid-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Directory.SetCurrentDirectory(root);
            string file = Path.Combine(root, "existing.txt");
            await File.WriteAllTextAsync(file, "original");
            var call = new AgentToolCall("missing-content", "write_file", $"{{\"path\":\"{file}\"}}");

            var result = await WorkspaceTools.WriteFileAsync(call, new AppConfig { AutoApprove = true }, CancellationToken.None);

            Assert.True(result.IsError);
            Assert.Equal("original", await File.ReadAllTextAsync(file));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldCwd);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceTools_EditReplacesOnlyTheFirstExactMatch()
    {
        string oldCwd = Directory.GetCurrentDirectory();
        string root = Path.Combine(Path.GetTempPath(), $"ctv-edit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Directory.SetCurrentDirectory(root);
            string file = Path.Combine(root, "edit.txt");
            await File.WriteAllTextAsync(file, "one one");
            var call = new AgentToolCall(
                "edit-1",
                "edit_file",
                $"{{\"path\":\"{file}\",\"old\":\"one\",\"new\":\"two\"}}");

            var batch = await NativeAgentRuntime.ExecuteCallsAsync(
                new[] { call }, new AppConfig { AutoApprove = true }, 1, CancellationToken.None);

            Assert.False(Assert.Single(batch.Results).IsError);
            Assert.Equal("two one", await File.ReadAllTextAsync(file));
        }
        finally
        {
            Directory.SetCurrentDirectory(oldCwd);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
