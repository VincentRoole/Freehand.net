using Freehand.Agents.Host;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>Пользовательские команды-сообщения: /init, /review, свои файлы и навыки (порт usercommands.py).</summary>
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
        Assert.Null(UserCommands.Expand(this.work, "just text", home: this.home));
        Assert.Null(UserCommands.Expand(this.work, "/", home: this.home));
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
