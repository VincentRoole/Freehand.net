using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>&lt;context&gt; 块的精确格式、信任决定的读写边界，以及没有 git 时的项目文件与主键。</summary>
public sealed class ProjectContextBlockTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-context-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static string ShellLine
    {
        get
        {
            var name = Shell.Detect().Name;
            return name == "bash" ? "bash (commands run in bash -lc)" : $"{name} (commands run in {name})";
        }
    }

    [Fact]
    public void ContextBlock_ListsEnvironmentThenInstructions_WithExactFormatting()
    {
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var global = Path.Combine(this.root, "GLOBAL.md");
        File.WriteAllText(global, "  GLOBAL RULES  \n\n");
        File.WriteAllText(Path.Combine(work, "AGENTS.md"), "\nproject rules\n");

        var block = ProjectContext.BuildContextBlock(work, Shell.Detect(), global, projectInstructions: true, time: new FixedClock());
        Assert.Equal(
            "<context>\n"
            + "<environment>\n"
            + $"cwd: {work}\n"
            + $"os: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\n"
            + $"shell: {ShellLine}\n"
            + "date: 2026-12-17\n"
            + "</environment>\n"
            + $"<user_instructions path=\"{global}\">\nGLOBAL RULES\n</user_instructions>\n"
            + $"<project_instructions path=\"{Path.Combine(work, "AGENTS.md")}\">\nproject rules\n</project_instructions>\n"
            + "</context>\n\n",
            block);

        // 不信任项目时没有项目指令；全局指令路径为空或文件不存在时跳过。
        var withoutProjects = ProjectContext.BuildContextBlock(work, Shell.Detect(), " ", projectInstructions: false, time: new FixedClock());
        Assert.Equal($"<context>\n<environment>\ncwd: {work}\nos: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\nshell: {ShellLine}\ndate: 2026-12-17\n</environment>\n</context>\n\n", withoutProjects);
        Assert.Equal(withoutProjects, ProjectContext.BuildContextBlock(work, Shell.Detect(), Path.Combine(this.root, "missing.md"), projectInstructions: false, time: new FixedClock()));
        Assert.DoesNotContain("git repository", withoutProjects, StringComparison.Ordinal);
    }

    [Fact]
    public void ContextBlock_SkipsFilesItCannotRead_AndKeepsMaxCharsBoundaries()
    {
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var locked = Path.Combine(work, "AGENTS.md");
        File.WriteAllText(locked, "locked");
        var claude = Path.Combine(work, "CLAUDE.md");
        File.WriteAllText(claude, "fallback");

        // 读不出来的文件被跳过；同一目录不会再退回到 CLAUDE.md。
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var block = ProjectContext.BuildContextBlock(work, Shell.Detect(), null, projectInstructions: true, time: new FixedClock());
            Assert.DoesNotContain("locked", block, StringComparison.Ordinal);
            Assert.DoesNotContain("fallback", block, StringComparison.Ordinal);
        }

        File.Delete(locked);
        File.WriteAllText(claude, new string('x', 20));
        var exactly = ProjectContext.BuildContextBlock(work, Shell.Detect(), null, projectInstructions: true, maxChars: 20, time: new FixedClock());
        Assert.DoesNotContain("truncated", exactly, StringComparison.Ordinal);
        var limited = ProjectContext.BuildContextBlock(work, Shell.Detect(), null, projectInstructions: true, maxChars: 19, time: new FixedClock());
        Assert.Contains(new string('x', 19) + $"\n…[truncated; full file: {claude}]", limited, StringComparison.Ordinal);
        var zero = ProjectContext.BuildContextBlock(work, Shell.Detect(), null, projectInstructions: true, maxChars: -5, time: new FixedClock());
        Assert.Contains($"<project_instructions path=\"{claude}\">\n…[truncated; full file: {claude}]\n</project_instructions>", zero, StringComparison.Ordinal);
    }

    [Fact]
    public void Trust_ReadsOnlyKnownLevels_FromAnObjectOfStrings()
    {
        var home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var config = Path.Combine(home, "config.json");
        var key = ProjectContext.ProjectKey(work);
        Assert.Null(ProjectContext.Trust(home, work));

        File.WriteAllText(config, "{ not json");
        Assert.Null(ProjectContext.Trust(home, work));
        File.WriteAllText(config, "[1]");
        Assert.Null(ProjectContext.Trust(home, work));
        File.WriteAllText(config, """{"projects": []}""");
        Assert.Null(ProjectContext.Trust(home, work));
        File.WriteAllText(config, $$$"""{"projects": {"{{{key}}}": "maybe", "other": "trusted"}}""");
        Assert.Null(ProjectContext.Trust(home, work));
        File.WriteAllText(config, $$$"""{"projects": {"{{{key}}}": 1}}""");
        Assert.Null(ProjectContext.Trust(home, work));
        File.WriteAllText(config, $$$"""{"projects": {"{{{key}}}": "Trusted"}}""");
        Assert.Null(ProjectContext.Trust(home, work));
        File.Delete(config);
        Directory.CreateDirectory(config);
        Assert.Null(ProjectContext.Trust(home, work));
        Directory.Delete(config);
        Assert.Null(ProjectContext.Trust(Path.Combine(this.root, "nowhere"), work));
    }

    [Fact]
    public void SetTrust_CreatesOrRepairsTheConfig_AndWritesIndentedJson()
    {
        var home = Path.Combine(this.root, "fresh");
        var work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
        var key = ProjectContext.ProjectKey(work);

        ProjectContext.SetTrust(home, work, true);
        var config = Path.Combine(home, "config.json");
        var saved = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        Assert.Equal(["projects"], saved.Select(pair => pair.Key));
        Assert.Equal([key], saved["projects"]!.AsObject().Select(pair => pair.Key));
        Assert.Equal("trusted", saved["projects"]![key]!.GetValue<string>());
        Assert.Matches("\n {2}\"projects\"", File.ReadAllText(config));
        Assert.True(ProjectContext.Trust(home, work));

        // “projects”不是对象时替换它；其他设置与其他项目的决定保留。
        File.WriteAllText(config, """{"model": "x", "projects": "bad"}""");
        ProjectContext.SetTrust(home, work, false);
        var data = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        Assert.Equal("x", data["model"]!.GetValue<string>());
        Assert.Equal([key], data["projects"]!.AsObject().Select(pair => pair.Key));
        Assert.Equal("untrusted", data["projects"]![key]!.GetValue<string>());
        Assert.False(ProjectContext.Trust(home, work));

        data["projects"]!.AsObject()["/elsewhere"] = "trusted";
        File.WriteAllText(config, data.ToJsonString());
        ProjectContext.SetTrust(home, work, true);
        data = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        Assert.Equal([key, "/elsewhere"], data["projects"]!.AsObject().Select(pair => pair.Key));
        Assert.True(ProjectContext.Trust(home, work));
    }

    [Fact]
    public void WithoutGit_RootIsTheDirectoryItself_AndOnlyItsFilesCount()
    {
        var parent = Directory.CreateDirectory(Path.Combine(this.root, "parent")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(parent, "work")).FullName;
        File.WriteAllText(Path.Combine(parent, "AGENTS.md"), "parent");
        File.WriteAllText(Path.Combine(work, "CLAUDE.md"), "claude");
        if (ProjectContext.GitRoot(work) is not null)
        {
            Assert.Skip("临时目录在 git 仓库里");
        }

        Assert.Equal(Path.TrimEndingDirectorySeparator(work), ProjectContext.ProjectKey(work));
        Assert.Equal([Path.Combine(work, "CLAUDE.md")], ProjectContext.ProjectFiles(work));
        File.WriteAllText(Path.Combine(work, "AGENTS.md"), "agents");
        Assert.Equal([Path.Combine(work, "AGENTS.md")], ProjectContext.ProjectFiles(work));
        // 末尾带分隔符的目录不会被算两次。
        Assert.Equal([Path.Combine(work, "AGENTS.md")], ProjectContext.ProjectFiles(work + Path.DirectorySeparatorChar));
        Assert.Null(ProjectContext.GitRoot(Path.Combine(this.root, "missing")));
    }

    [Fact]
    public void InGitRepository_FilesWalkFromTheRootToTheDirectory()
    {
        var repo = Directory.CreateDirectory(Path.Combine(this.root, "repo")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        if (!Init(repo))
        {
            Assert.Skip("git недоступен");
        }

        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "root");
        File.WriteAllText(Path.Combine(sub, "CLAUDE.md"), "sub");
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        Assert.Equal(rootPath, ProjectContext.GitRoot(sub));
        Assert.Equal(rootPath, ProjectContext.ProjectKey(sub));
        Assert.Equal([Path.Combine(repo, "AGENTS.md"), Path.Combine(sub, "CLAUDE.md")], ProjectContext.ProjectFiles(sub));
    }

    private static bool Init(string directory)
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
            return process is not null && process.WaitForExit(60_000) && process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }
}
