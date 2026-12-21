using Freehand.Agents.Host;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>用户命令消息：/init、/review、自己的文件和技能（usercommands.py 的移植）。</summary>
public sealed class UserCommandsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-usercommands-").FullName;
    private readonly string home;
    private readonly string work;

    public UserCommandsTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.work = Directory.CreateDirectory(Path.Combine(this.root, "work")).FullName;
    }

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Builtins_ExpandArguments_AndUnknownIsNull()
    {
        var init = UserCommands.Expand(this.work, "/init", home: this.home);
        Assert.NotNull(init);
        Assert.StartsWith("Look through this repository and write an AGENTS.md", init);
        Assert.DoesNotContain("$ARGUMENTS", init);

        var withArgs = UserCommands.Expand(this.work, "  /review check only tests  ", home: this.home);
        Assert.NotNull(withArgs);
        Assert.StartsWith("Review my uncommitted changes", withArgs);
        Assert.EndsWith("Do not change any file.\n\ncheck only tests", withArgs);

        Assert.Null(UserCommands.Expand(this.work, "/unknown-command", home: this.home));
        Assert.Equal("just text", UserCommands.Expand(this.work, "just text", home: this.home));
        Assert.Null(UserCommands.Expand(this.work, "/", home: this.home));
    }

    [Fact]
    public void A_Skill_Named_In_The_Middle_Of_A_Message_Is_Expanded()
    {
        var skill = new SkillDefinition("deploy", "ship it", Path.Combine(this.home, "skills", "deploy", "SKILL.md"), Path.Combine(this.home, "skills", "deploy"));

        var out_ = UserCommands.Expand(this.work, "please /deploy staging", project: false, skills: [skill], home: this.home);
        Assert.NotNull(out_);
        Assert.StartsWith("please /deploy staging", out_);
        Assert.Contains("Use the `deploy` skill", out_);

        // 不是技能的 /词、路径片段与代码里的名字都不展开
        Assert.Equal("see /nothing and a/deploy and /usr/bin",
            UserCommands.ExpandInline(this.work, "see /nothing and a/deploy and /usr/bin", project: false, skills: [skill], home: this.home));
        Assert.Equal("x\n```\n/deploy\n```",
            UserCommands.ExpandInline(this.work, "x\n```\n/deploy\n```", project: false, skills: [skill], home: this.home));
        Assert.Equal(["deploy", "x-y"], UserCommands.InlineNames("a /deploy /Deploy\n`b` /x-y"));
    }

    [Fact]
    public void Skill_Combinations_And_Code_Examples()
    {
        var skills = new List<SkillDefinition>();
        foreach (var name in new[] { "audit", "deploy" })
        {
            skills.Add(new SkillDefinition(name, "demo", Path.Combine(this.home, "skills", name, "SKILL.md"), Path.Combine(this.home, "skills", name)));
        }

        foreach (var text in new[] { "/audit then /deploy and /audit", "/audit\n/deploy", "check /audit\n/deploy" })
        {
            var out_ = UserCommands.Expand(this.work, text, skills: skills, home: this.home);
            Assert.NotNull(out_);
            Assert.Equal(1, out_.Split("Use the `audit` skill").Length - 1);
            Assert.Equal(1, out_.Split("Use the `deploy` skill").Length - 1);
        }

        foreach (var text in new[] { "show `run /deploy now`", "``code ` /deploy ` ``", "example\n~~~~\n```\n /deploy\n~~~~" })
        {
            Assert.Empty(UserCommands.InlineNames(text));
        }
    }

    [Fact]
    public void CustomCommands_FrontMatterDescription_ArgumentsReplaceOrAppend()
    {
        this.WriteFile(
            Path.Combine(this.home, "commands", "deploy.md"),
            "---\nname: deploy\ndescription: deploy the service to staging\n---\n# Deploy\nDeploy $ARGUMENTS now.\n");
        this.WriteFile(Path.Combine(this.home, "commands", "plain.md"), "# Plain command\n\nDo the plain thing.\n");
        this.WriteFile(Path.Combine(this.home, "commands", "Bad Name.md"), "ignored");

        var available = UserCommands.Available(this.work, project: false, home: this.home);
        var deploy = Assert.Single(available, c => c.Name == "deploy");
        Assert.Equal("deploy the service to staging", deploy.Description);
        Assert.Equal("file", deploy.Kind);
        Assert.Equal(Path.Combine(this.home, "commands", "deploy.md"), deploy.Path);
        Assert.DoesNotContain(available, c => c.Name == "Bad Name");
        Assert.Contains(available, c => c.Name == "init" && c.Kind == "builtin");
        Assert.Contains(available, c => c.Name == "review" && c.Kind == "builtin");

        var expanded = UserCommands.Expand(this.work, "/deploy prod", home: this.home);
        Assert.Equal("# Deploy\nDeploy prod now.", expanded);

        var appended = UserCommands.Expand(this.work, "/PLAIN more words", home: this.home);
        Assert.Equal("# Plain command\n\nDo the plain thing.\n\nmore words", appended);

        var withoutArgs = UserCommands.Expand(this.work, "/PLAIN", home: this.home);
        Assert.Equal("# Plain command\n\nDo the plain thing.", withoutArgs);
    }

    [Fact]
    public void Precedence_ProjectOverridesHome_AndTakenNamesAreExcluded()
    {
        this.WriteFile(Path.Combine(this.home, "commands", "same.md"), "home version");
        this.WriteFile(Path.Combine(this.work, ".freehand", "commands", "same.md"), "work version");
        this.WriteFile(Path.Combine(this.home, "commands", "taken.md"), "never");

        Assert.Equal("home version", UserCommands.Expand(this.work, "/same", project: false, home: this.home));
        Assert.Equal("work version", UserCommands.Expand(this.work, "/same", home: this.home));
        Assert.Null(UserCommands.Expand(this.work, "/taken", taken: ["/taken"], home: this.home));

        var available = UserCommands.Available(this.work, taken: ["/same"], home: this.home);
        Assert.DoesNotContain(available, c => c.Name == "same");
    }

    [Fact]
    public void ProjectCommands_FoundAtGitRootAndCwd_WithCwdWinning()
    {
        Directory.CreateDirectory(Path.Combine(this.work, ".git"));
        var nested = Directory.CreateDirectory(Path.Combine(this.work, "sub", "dir")).FullName;
        this.WriteFile(Path.Combine(this.work, ".freehand", "commands", "root.md"), "root");
        this.WriteFile(Path.Combine(this.work, ".freehand", "commands", "both.md"), "root both");
        this.WriteFile(Path.Combine(nested, ".freehand", "commands", "both.md"), "cwd both");
        this.WriteFile(Path.Combine(nested, ".freehand", "commands", "local.md"), "local");

        Assert.Equal("root", UserCommands.Expand(nested, "/root", home: this.home));
        Assert.Equal("local", UserCommands.Expand(nested, "/local", home: this.home));
        Assert.Equal("cwd both", UserCommands.Expand(nested, "/both", home: this.home));
        Assert.Null(UserCommands.Expand(nested, "/root", project: false, home: this.home));
    }

    [Fact]
    public void Skills_AreOfferedByName_AndExpandToUseInstruction()
    {
        var skill = new SkillDefinition("myskill", new string('x', 250), Path.Combine(this.root, "skills", "myskill", "SKILL.md"), Path.Combine(this.root, "skills", "myskill"));
        var available = UserCommands.Available(this.work, skills: [skill], home: this.home);
        var found = Assert.Single(available, c => c.Name == "myskill");
        Assert.Equal("skill", found.Kind);
        Assert.Equal(200, found.Description.Length);
        Assert.Equal(skill.FilePath, found.Path);

        var expanded = UserCommands.Expand(this.work, "/myskill do it", skills: [skill], home: this.home);
        Assert.Equal($"Use the `myskill` skill: read {skill.FilePath} first and follow it.\n\ndo it", expanded);
    }

    [Fact]
    public void FrontMatterAndWithoutFrontMatter_MatchOriginalParsing()
    {
        var front = UserCommands.FrontMatter("---\ndescription: \"quoted value\"\nother: >\n  line one\n  line two\n---\nbody");
        Assert.Equal("quoted value", front["description"]);
        Assert.Equal("line one line two", front["other"]);
        Assert.Equal("body", UserCommands.WithoutFrontMatter("---\ndescription: x\n---\nbody"));
        Assert.Equal("no front", UserCommands.WithoutFrontMatter("no front"));
    }
}
