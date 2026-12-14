using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>Реестр скиллов: поиск SKILL.md, приоритет локальных над глобальными, frontmatter и load_skill.</summary>
public sealed class SkillTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-skills-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    [Fact]
    public async Task Discover_FindsLocalAndGlobalSkills_LocalWinsOnDuplicateName()
    {
        var workdir = Path.Combine(this.root, "work");
        var home = Path.Combine(this.root, "home");

        var localDir = Path.Combine(workdir, ".freehand", "skills", "deploy");
        var globalDir = Path.Combine(home, "skills", "deploy");
        var extraDir = Path.Combine(home, "skills", "lint");
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(globalDir);
        Directory.CreateDirectory(extraDir);

        File.WriteAllText(Path.Combine(localDir, "SKILL.md"), """
            ---
            name: deploy
            description: Локальный деплой проекта
            ---
            # Инструкция локального деплоя
            Запусти deploy.sh
            """);

        File.WriteAllText(Path.Combine(globalDir, "SKILL.md"), """
            ---
            name: deploy
            description: Глобальный деплой
            ---
            Глобальная инструкция
            """);

        File.WriteAllText(Path.Combine(extraDir, "SKILL.md"), """
            ---
            name: lint
            description: >
              Проверка стиля кода
              перед коммитом
            ---
            Запусти dotnet format
            """);

        var registry = SkillRegistry.Discover(workdir, home);

        Assert.True(registry.TryGet("deploy", out var deploy));
        Assert.NotNull(deploy);
        Assert.Equal("Локальный деплой проекта", deploy.Description);
        Assert.True(registry.TryGet("lint", out var lint));
        Assert.NotNull(lint);
        Assert.Contains("Проверка стиля кода", lint.Description);

        var prompt = registry.BuildSystemPromptSection();
        Assert.NotNull(prompt);
        Assert.Contains("load_skill", prompt);
        Assert.Contains("deploy", prompt);
        Assert.Contains("lint", prompt);

        var tool = registry.CreateLoadTool();
        var loaded = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "deploy" }),
            TestContext.Current.CancellationToken);
        var loadedText = loaded?.ToString() ?? string.Empty;
        Assert.Contains("Инструкция локального деплоя", loadedText);
        Assert.DoesNotContain("Глобальная инструкция", loadedText);

        var missing = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "unknown" }),
            TestContext.Current.CancellationToken);
        Assert.Contains("not found", missing?.ToString() ?? string.Empty);
    }

    [Fact]
    public void BuildSystemPromptSection_ReturnsNull_WhenNoSkills()
    {
        var registry = new SkillRegistry([]);
        Assert.Null(registry.BuildSystemPromptSection());
    }
}
