using System.Text.Json;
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

    [Fact]
    public async Task SaveSkill_WritesSkillMdScriptAndIndexJson_AndIsImmediatelySearchableAndLoadable()
    {
        var workdir = Path.Combine(this.root, "work");
        var home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(workdir);
        Directory.CreateDirectory(home);

        var registry = SkillRegistry.Discover(workdir, home);
        var saveTool = registry.CreateSaveTool();
        var searchTool = registry.CreateSearchTool();
        var loadTool = registry.CreateLoadTool();

        var saveResult = await saveTool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["name"] = "PDF to Markdown Pipeline",
                ["description"] = "Конвертирует PDF в Markdown и очищает таблицы",
                ["instructions"] = "1. Запусти scripts/convert.py input.pdf\n2. Проверь выходной .md",
                ["category"] = "pipeline",
                ["tags"] = "pdf, markdown, converter",
                ["chain"] = "extract-pdf-text, clean-markdown",
                ["entrypoint"] = "python scripts/convert.py <input.pdf>",
                ["scriptFileName"] = "convert.py",
                ["scriptContent"] = "print('ok')\n",
                ["scope"] = "project",
            }),
            TestContext.Current.CancellationToken);

        Assert.Contains("pdf-to-markdown-pipeline", saveResult?.ToString() ?? string.Empty);

        // Проверяем немедленную доступность в индексе, поиске и загрузке.
        var searchByTag = await searchTool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["tag"] = "pdf", ["category"] = "pipeline" }),
            TestContext.Current.CancellationToken);
        var searchText = searchByTag?.ToString() ?? string.Empty;
        Assert.Contains("pdf-to-markdown-pipeline", searchText);
        Assert.Contains("extract-pdf-text -> clean-markdown", searchText);

        var loaded = await loadTool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "pdf-to-markdown-pipeline" }),
            TestContext.Current.CancellationToken);
        var loadedText = loaded?.ToString() ?? string.Empty;
        Assert.Contains("Category: pipeline", loadedText);
        Assert.Contains("Chain: extract-pdf-text -> clean-markdown", loadedText);
        Assert.Contains("Entrypoint: python scripts/convert.py <input.pdf>", loadedText);
        Assert.Contains("convert.py", loadedText);

        // Проверяем файл индекса index.json и повторную загрузку новым SkillRegistry.Discover.
        var indexPath = Path.Combine(workdir, ".freehand", "skills", "index.json");
        Assert.True(File.Exists(indexPath));
        var indexEntries = JsonSerializer.Deserialize<List<SkillIndexEntry>>(File.ReadAllText(indexPath));
        Assert.NotNull(indexEntries);
        var entry = Assert.Single(indexEntries);
        Assert.Equal("pdf-to-markdown-pipeline", entry.Name);
        Assert.Equal("pipeline", entry.Category);
        Assert.Contains("pdf", entry.Tags);
        Assert.Equal(["extract-pdf-text", "clean-markdown"], entry.Chain);

        var reloaded = SkillRegistry.Discover(workdir, home);
        Assert.True(reloaded.TryGet("pdf-to-markdown-pipeline", out var restored));
        Assert.NotNull(restored);
        Assert.Equal("pipeline", restored.Category);
        Assert.Equal(["pdf", "markdown", "converter"], restored.Tags);
        Assert.Equal(["extract-pdf-text", "clean-markdown"], restored.Chain);
        Assert.Equal("python scripts/convert.py <input.pdf>", restored.Entrypoint);
    }

    [Fact]
    public void Prompts_IncludeCapabilityExpansionAndSkillCrystallizationConcept()
    {
        var agent = new Agent(new FakeChatClient(), new AgentOptions
        {
            WorkingDirectory = this.root,
            SessionDirectory = Path.Combine(this.root, "session"),
        });

        Assert.Contains("save_skill", agent.SystemPrompt);
        Assert.Contains("search_skills", agent.SystemPrompt);
        Assert.Contains("save_skill", SkillRegistry.CapabilityExpansionPrompt);
        Assert.Contains("search_skills", SkillRegistry.CapabilityExpansionPrompt);
        Assert.Contains("index.json", SkillRegistry.CapabilityExpansionPrompt);
    }
}
