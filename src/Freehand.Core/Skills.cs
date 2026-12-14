using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>Описание найденного скилла (формат SKILL.md).</summary>
/// <param name="Name">Короткое имя скилла.</param>
/// <param name="Description">Краткое описание, когда применять скилл.</param>
/// <param name="FilePath">Полный путь к файлу скилла.</param>
/// <param name="Directory">Каталог скилла (для доступа к вспомогательным файлам).</param>
public sealed record SkillDefinition(string Name, string Description, string FilePath, string Directory);

/// <summary>
/// Реестр скиллов (стандарт SKILL.md): находит скиллы в каталогах проекта и пользователя,
/// формирует краткий каталог для системного промпта и предоставляет инструмент <c>load_skill</c>.
/// </summary>
public sealed class SkillRegistry
{
    private readonly Dictionary<string, SkillDefinition> byName;
    private readonly List<SkillDefinition> ordered;

    /// <summary>Создаёт реестр из готового списка скиллов.</summary>
    public SkillRegistry(IEnumerable<SkillDefinition> skills)
    {
        this.byName = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        this.ordered = [];
        foreach (var skill in skills)
        {
            if (this.byName.TryAdd(skill.Name, skill))
            {
                this.ordered.Add(skill);
            }
        }
    }

    /// <summary>Все найденные скиллы в порядке приоритета.</summary>
    public IReadOnlyList<SkillDefinition> Skills => this.ordered;

    /// <summary>
    /// Ищет скиллы в стандартных каталогах проекта (<c>.freehand/skills</c>, <c>.claude/skills</c>,
    /// <c>.agents/skills</c>), глобальных каталогах (<c>freehandHome/skills</c>, <c>~/.agents/skills</c>)
    /// и дополнительных путях. Локальные скиллы имеют приоритет над глобальными.
    /// </summary>
    public static SkillRegistry Discover(
        string workingDirectory,
        string? freehandHome = null,
        IEnumerable<string>? extraDirectories = null)
    {
        var roots = new List<string>
        {
            Path.Combine(workingDirectory, ".freehand", "skills"),
            Path.Combine(workingDirectory, ".claude", "skills"),
            Path.Combine(workingDirectory, ".agents", "skills"),
        };

        if (!string.IsNullOrWhiteSpace(freehandHome))
        {
            roots.Add(Path.Combine(freehandHome, "skills"));
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            roots.Add(Path.Combine(profile, ".agents", "skills"));
        }

        if (extraDirectories is not null)
        {
            foreach (var dir in extraDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    roots.Add(Path.IsPathRooted(dir) ? dir : Path.Combine(workingDirectory, dir));
                }
            }
        }

        var found = new List<SkillDefinition>();
        var visitedRoots = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var root in roots)
        {
            var fullRoot = Path.GetFullPath(root);
            if (!visitedRoots.Add(fullRoot) || !Directory.Exists(fullRoot))
            {
                continue;
            }

            // 1. Подкаталоги со стандартным SKILL.md
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(fullRoot).Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var skillFile = Path.Combine(subDir, "SKILL.md");
                if (!File.Exists(skillFile))
                {
                    continue;
                }

                if (TryParseSkillFile(skillFile, Path.GetFileName(subDir), out var skill))
                {
                    found.Add(skill);
                }
            }

            // 2. Прямые *.md файлы в корне каталога скиллов (если у них есть frontmatter)
            IEnumerable<string> topFiles;
            try
            {
                topFiles = Directory.EnumerateFiles(fullRoot, "*.md").Order(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var mdFile in topFiles)
            {
                if (TryParseSkillFile(mdFile, Path.GetFileNameWithoutExtension(mdFile), out var skill))
                {
                    found.Add(skill);
                }
            }
        }

        return new SkillRegistry(found);
    }

    /// <summary>Находит скилл по имени без учёта регистра.</summary>
    public bool TryGet(string name, out SkillDefinition? skill) => this.byName.TryGetValue(name.Trim(), out skill);

    /// <summary>Читает тело инструкций скилла (без YAML frontmatter).</summary>
    public static string ReadBody(SkillDefinition skill)
    {
        var content = File.ReadAllText(skill.FilePath, Encoding.UTF8);
        var normalized = content.ReplaceLineEndings("\n");
        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (end >= 0)
            {
                var afterEnd = normalized.IndexOf('\n', end + 4);
                return afterEnd >= 0 ? normalized[(afterEnd + 1)..].Trim() : string.Empty;
            }
        }

        return normalized.Trim();
    }

    /// <summary>
    /// Формирует компактную секцию системного промпта со списком скиллов (progressive disclosure).
    /// Возвращает <see langword="null"/>, если скиллов нет.
    /// </summary>
    public string? BuildSystemPromptSection()
    {
        if (this.ordered.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Available skills (call tool `load_skill` with the skill name when a task matches a skill's description):");
        foreach (var skill in this.ordered)
        {
            var desc = skill.Description.ReplaceLineEndings(" ").Trim();
            if (desc.Length > 240)
            {
                desc = desc[..240] + "…";
            }

            sb.Append("- ").Append(skill.Name);
            if (!string.IsNullOrEmpty(desc))
            {
                sb.Append(": ").Append(desc);
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Создаёт инструмент <c>load_skill</c> для передачи в <see cref="AgentOptions.AdditionalTools"/>.</summary>
    public AIFunction CreateLoadTool() => AIFunctionFactory.Create(
        ([Description("Exact name of the skill to load from the available skills list.")] string name) =>
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return $"Missing skill name. Available skills: {string.Join(", ", this.ordered.Select(s => s.Name))}";
            }

            if (!this.TryGet(name, out var skill) || skill is null)
            {
                return $"Skill '{name}' not found. Available skills: {string.Join(", ", this.ordered.Select(s => s.Name))}";
            }

            try
            {
                var body = ReadBody(skill);
                return $"# Skill: {skill.Name}\nDirectory: {skill.Directory}\n\n{body}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Failed to read skill '{skill.Name}': {ex.Message}";
            }
        },
        name: "load_skill",
        description: "Load the full instructions of an available skill by its name.");

    private static bool TryParseSkillFile(string filePath, string fallbackName, out SkillDefinition skill)
    {
        skill = null!;
        string raw;
        try
        {
            raw = File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var normalized = raw.ReplaceLineEndings("\n");
        string? name = null;
        string? description = null;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (end > 4)
            {
                var frontmatter = normalized[4..end].Split('\n');
                for (var i = 0; i < frontmatter.Length; i++)
                {
                    var line = frontmatter[i];
                    var colon = line.IndexOf(':');
                    if (colon <= 0 || char.IsWhiteSpace(line[0]))
                    {
                        continue;
                    }

                    var key = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();

                    // Многострочный YAML-блок (| или >)
                    if (value is "|" or ">" or "|-" or ">-")
                    {
                        var block = new List<string>();
                        while (i + 1 < frontmatter.Length && (frontmatter[i + 1].StartsWith(' ') || frontmatter[i + 1].StartsWith('\t') || string.IsNullOrWhiteSpace(frontmatter[i + 1])))
                        {
                            i++;
                            block.Add(frontmatter[i].Trim());
                        }

                        value = string.Join(" ", block.Where(b => b.Length > 0));
                    }
                    else if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                    {
                        value = value[1..^1];
                    }

                    if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        name = value;
                    }
                    else if (key.Equals("description", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        description = value;
                    }
                }
            }
        }

        var finalName = string.IsNullOrWhiteSpace(name) ? fallbackName : name;
        if (string.IsNullOrWhiteSpace(finalName))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        skill = new SkillDefinition(finalName, description ?? string.Empty, Path.GetFullPath(filePath), Path.GetFullPath(directory));
        return true;
    }
}
