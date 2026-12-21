using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>首条消息的 &lt;context&gt; 块、AGENTS.md 以及已记住的文件夹信任状态。</summary>
public sealed class ProjectContextTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "freehand-core-context-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChatClient model = new();

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static Shell Shell => Shell.Detect();

    private static bool GitAvailable(string directory)
    {
        try
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("core.fsmonitor=false");
            info.ArgumentList.Add("init");
            info.ArgumentList.Add("-q");
            using var process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(10_000);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task ContextBlock_IsPrependedToFirstTask_WithEnvironmentAndUserInstructions()
    {
        var work = Path.Combine(this.root, "work");
        var home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(home);
        var instructions = Path.Combine(home, "AGENTS.md");
        File.WriteAllText(instructions, "GLOBAL RULES");
        var agent = new Agent(this.model, new AgentOptions
        {
            WorkingDirectory = work,
            SessionDirectory = Path.Combine(this.root, "session"),
            IncludeContextBlock = true,
            GlobalInstructionsPath = instructions,
            ProjectInstructions = false,
            TimeProvider = new FixedClock(),
        });
        this.model.Script.Enqueue(_ => FakeChatClient.Reply("ok"));

        await agent.RunTurnAsync("任务", TestContext.Current.CancellationToken);

        var task = this.model.Requests[0].Messages[1].Text;
        Assert.StartsWith(
            $"<context>\n<environment>\ncwd: {Path.GetFullPath(work)}\nos: ",
            task,
            StringComparison.Ordinal);
        Assert.Contains($"\nshell: {agent.Shell.Name} ", task, StringComparison.Ordinal);
        Assert.Contains("\ndate: 2026-12-17\n", task, StringComparison.Ordinal);
        Assert.Contains(
            $"<user_instructions path=\"{instructions}\">\nGLOBAL RULES\n</user_instructions>",
            task,
            StringComparison.Ordinal);
        Assert.DoesNotContain("<project_instructions", task, StringComparison.Ordinal);
        Assert.EndsWith("</context>\n\n任务", task, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectInstructions_AreAddedOnlyForTrustedFolder()
    {
        var work = Path.Combine(this.root, "work");
        Directory.CreateDirectory(work);
        var agents = Path.Combine(work, "AGENTS.md");
        File.WriteAllText(agents, "PROJECT RULES");

        var untrusted = ProjectContext.BuildContextBlock(work, Shell, null, projectInstructions: false);
        Assert.DoesNotContain("PROJECT RULES", untrusted, StringComparison.Ordinal);
        Assert.DoesNotContain("<project_instructions", untrusted, StringComparison.Ordinal);

        var trusted = ProjectContext.BuildContextBlock(work, Shell, null, projectInstructions: true);
        Assert.Contains(
            $"<project_instructions path=\"{agents}\">\nPROJECT RULES\n</project_instructions>",
            trusted,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TruncatedInstructions_EndWithMarkerAndFullPath()
    {
        var work = Path.Combine(this.root, "work");
        Directory.CreateDirectory(work);
        var agents = Path.Combine(work, "AGENTS.md");
        File.WriteAllText(agents, "0123456789ABCDEF");

        var block = ProjectContext.BuildContextBlock(work, Shell, null, projectInstructions: true, maxChars: 10);

        Assert.Contains($"0123456789\n…[truncated; full file: {agents}]", block, StringComparison.Ordinal);
        Assert.DoesNotContain("ABCDEF", block, StringComparison.Ordinal);
    }

    [Fact]
    public void GitRepository_FilesFromRootToCwd_OutermostFirst_AndClaudeFallback()
    {
        var repo = Path.Combine(this.root, "repo");
        var sub = Path.Combine(repo, "sub");
        var deep = Path.Combine(sub, "deep");
        Directory.CreateDirectory(deep);
        if (!GitAvailable(repo))
        {
            Assert.Skip("git 不可用");
        }

        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "root agents");
        File.WriteAllText(Path.Combine(repo, "CLAUDE.md"), "root claude");
        File.WriteAllText(Path.Combine(sub, "CLAUDE.md"), "sub claude");
        File.WriteAllText(Path.Combine(deep, "AGENTS.md"), "deep agents");

        var rootPath = ProjectContext.GitRoot(deep);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)), rootPath);
        var files = ProjectContext.ProjectFiles(deep);
        Assert.Equal(
            new[]
            {
                Path.Combine(repo, "AGENTS.md"),
                Path.Combine(sub, "CLAUDE.md"),
                Path.Combine(deep, "AGENTS.md"),
            },
            files);

        var block = ProjectContext.BuildContextBlock(deep, Shell, null, projectInstructions: true, time: new FixedClock());
        Assert.Contains("git repository: " + rootPath, block, StringComparison.Ordinal);
        Assert.Contains("root agents", block, StringComparison.Ordinal);
        Assert.Contains("sub claude", block, StringComparison.Ordinal);
        Assert.Contains("deep agents", block, StringComparison.Ordinal);
        Assert.DoesNotContain("root claude", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Trust_IsStoredPerProject_AndPreservesOtherSettings()
    {
        var home = Path.Combine(this.root, "home");
        var work = Path.Combine(this.root, "work");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(home, "config.json"), "{\"model\":\"x\",\"projects\":{}}");

        Assert.Null(ProjectContext.Trust(home, work));
        ProjectContext.SetTrust(home, work, true);
        Assert.True(ProjectContext.Trust(home, work));
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config.json")))!.AsObject();
        Assert.Equal("x", data["model"]!.GetValue<string>());
        Assert.Equal("trusted", data["projects"]![ProjectContext.ProjectKey(work)]!.GetValue<string>());

        ProjectContext.SetTrust(home, work, false);
        Assert.False(ProjectContext.Trust(home, work));
        data = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "config.json")))!.AsObject();
        Assert.Equal("untrusted", data["projects"]![ProjectContext.ProjectKey(work)]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(home, "config.json.tmp")));

        data["projects"]![ProjectContext.ProjectKey(work)] = "wrong";
        File.WriteAllText(Path.Combine(home, "config.json"), data.ToJsonString());
        Assert.Null(ProjectContext.Trust(home, work));
    }

    [Fact]
    public void InstructionFallbacks_SettingChoosesFallbackAndTurnsOff()
    {
        var home = Path.Combine(this.root, "home");
        var work = Path.Combine(this.root, "work");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "CLAUDE.md"), "claude rules");
        // 没有 config.json：默认后备
        Assert.Equal(["CLAUDE.md"], ProjectContext.ProjectFiles(work, home).Select(Path.GetFileName));

        // 空数组：关闭后备
        File.WriteAllText(Path.Combine(home, "config.json"), "{\"instruction_fallbacks\":[]}");
        Assert.Empty(ProjectContext.ProjectFiles(work, home));

        // 自定义后备
        File.WriteAllText(Path.Combine(home, "config.json"), "{\"instruction_fallbacks\":[\"RULES.md\"]}");
        File.WriteAllText(Path.Combine(work, "RULES.md"), "r");
        Assert.Equal(["RULES.md"], ProjectContext.ProjectFiles(work, home).Select(Path.GetFileName));

        // 有 AGENTS.md 时只用 AGENTS.md
        File.WriteAllText(Path.Combine(work, "AGENTS.md"), "a");
        Assert.Equal(["AGENTS.md"], ProjectContext.ProjectFiles(work, home).Select(Path.GetFileName));
    }

    [Fact]
    public void InstructionFallbacks_IgnorePathsHiddenNamesAndDuplicates()
    {
        var home = Path.Combine(this.root, "home");
        var work = Path.Combine(this.root, "work");
        var sub = Path.Combine(work, "sub");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(work, "OUTSIDE.md"), "x");
        File.WriteAllText(Path.Combine(sub, "INSIDE.md"), "x");
        File.WriteAllText(Path.Combine(work, ".hidden.md"), "x");
        File.WriteAllText(Path.Combine(work, "RULES.md"), "x");

        // 路径、隐藏名、重复、非字符串都被忽略；合法的名字按顺序追加
        File.WriteAllText(Path.Combine(home, "config.json"), JsonNode.Parse("""
            {"instruction_fallbacks":["sub/INSIDE.md","..","OUT\\\\SLASH",".hidden.md","RULES.md","RULES.md",42,null,"NOTES.md"]}
            """)!.ToJsonString());
        Assert.Equal(
            new[] { "AGENTS.md", "RULES.md", "NOTES.md" },
            ProjectContext.InstructionFileNames(home));

        // 不是数组：回到默认的后备名单
        File.WriteAllText(Path.Combine(home, "config.json"), "{\"instruction_fallbacks\":\"RULES.md\"}");
        Assert.Equal(new[] { "AGENTS.md", "CLAUDE.md" }, ProjectContext.InstructionFileNames(home));

        // config.json 损坏：回到默认的后备名单
        File.WriteAllText(Path.Combine(home, "config.json"), "{oops");
        Assert.Equal(new[] { "AGENTS.md", "CLAUDE.md" }, ProjectContext.InstructionFileNames(home));
    }

    [Fact]
    public void ProjectKey_WithoutGit_IsResolvedDirectory()
    {
        var work = Path.Combine(this.root, "a", "..", "b");
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(work)), ProjectContext.ProjectKey(work));
    }

    [Fact]
    public void Trust_InGitRepository_IsSharedWithSubdirectories()
    {
        var repo = Path.Combine(this.root, "repo");
        var sub = Path.Combine(repo, "sub");
        Directory.CreateDirectory(sub);
        if (!GitAvailable(repo))
        {
            Assert.Skip("git 不可用");
        }

        var home = Path.Combine(this.root, "home");
        ProjectContext.SetTrust(home, sub, true);

        Assert.True(ProjectContext.Trust(home, repo));
        Assert.True(ProjectContext.Trust(home, sub));
    }
}
