using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>找到或保存的技能描述（SKILL.md 格式）。</summary>
/// <param name="Name">技能短名称（slug）。</param>
/// <param name="Description">何时应用该技能的简要说明。</param>
/// <param name="FilePath">技能文件的完整路径。</param>
/// <param name="Directory">技能目录（包括包含程序的 <c>scripts/</c> 子目录）。</param>
/// <param name="Category">用于索引的类别（例如 <c>data</c>、<c>media</c>、<c>automation</c>、<c>pipeline</c>）。</param>
/// <param name="Tags">用于索引搜索的标签。</param>
/// <param name="Chain">组合成链的技能/工具序列。</param>
/// <param name="Entrypoint">用于重现技能的确切启动命令。</param>
public sealed record SkillDefinition(
    string Name,
    string Description,
    string FilePath,
    string Directory,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Chain = null,
    string? Entrypoint = null);

/// <summary>结构化技能索引记录（<c>index.json</c>）。</summary>
public sealed record SkillIndexEntry(
    string Name,
    string Description,
    string? Category,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Chain,
    string? Entrypoint,
    string Directory,
    string FilePath,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// 技能注册表（SKILL.md 标准 + <c>index.json</c> 索引）：在项目和用户目录中查找技能，
/// 为系统提示词构建技能目录，并提供 <c>search_skills</c>、<c>load_skill</c> 和 <c>save_skill</c> 工具
/// 以支持智能体的自我发展（创建工具、组合链条以及将成功的程序保存为技能）。
/// </summary>
public sealed class SkillRegistry
{
    /// <summary>
    /// 用于系统指令的自我发展基本概念（在 <c>HarnessAgent</c> 和宿主中使用）：
    /// 当能力不足时，智能体会查找现有技能、创建程序或安装免费工具，
    /// 将工具组合成链，并将成功的解决方案保存为已索引的技能。
    /// </summary>
    public const string CapabilityExpansionPrompt = """
        Self-Expanding Capabilities and Skill Crystallization:
        1. Check existing skills first: before reinventing a solution, use `search_skills` (by keyword, category, or tag) and `load_skill` to reuse or combine previously saved skills.
        2. Create or acquire missing capabilities: if you lack a built-in capability to solve a task, build a reusable program/script (Python, Bash, PowerShell, C#/.NET, etc.) or download/install a suitable free open-source CLI tool or library from the internet when appropriate.
        3. Compose chains and pipelines: complex tasks often require chaining or combining multiple tools and skills in sequence, feeding the output of one step into the next.
        4. Crystallize successful programs and chains into indexed skills: whenever you create a working reusable program/script or succeed with a repeatable multi-step tool/skill chain, save it via `save_skill` with:
           - a clear unique slug `name`, `category`, and `tags` so the skill index (`index.json`) stays organized and unambiguous;
           - `chain` listing the ordered sequence of skills/tools combined (if it is a composite workflow);
           - `scriptFileName` and `scriptContent` to persist the working program inside the skill directory;
           - `entrypoint` with the exact repeatable command;
           - clear step-by-step `instructions` describing inputs, outputs, prerequisites, and how to replay or compose the skill in future tasks.
        """;

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock gate = new();
    private readonly Dictionary<string, SkillDefinition> byName;
    private readonly List<SkillDefinition> ordered;
    private readonly string? projectSkillsRoot;
    private readonly string? globalSkillsRoot;

    /// <summary>从现成的技能列表创建注册表。</summary>
    public SkillRegistry(
        IEnumerable<SkillDefinition> skills,
        string? projectSkillsRoot = null,
        string? globalSkillsRoot = null)
    {
        this.projectSkillsRoot = string.IsNullOrWhiteSpace(projectSkillsRoot) ? null : Path.GetFullPath(projectSkillsRoot);
        this.globalSkillsRoot = string.IsNullOrWhiteSpace(globalSkillsRoot) ? null : Path.GetFullPath(globalSkillsRoot);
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

    /// <summary>按优先级顺序排列的所有找到和保存的技能。</summary>
    public IReadOnlyList<SkillDefinition> Skills
    {
        get
        {
            lock (this.gate)
            {
                return [.. this.ordered];
            }
        }
    }

    /// <summary>项目技能目录（<c>&lt;workdir&gt;/.freehand/skills</c>），如果已知。</summary>
    public string? ProjectSkillsRoot => this.projectSkillsRoot;

    /// <summary>全局技能目录（<c>~/.freehand/skills</c>），如果已知。</summary>
    public string? GlobalSkillsRoot => this.globalSkillsRoot;

    /// <summary>
    /// 在项目标准目录（<c>.freehand/skills</c>、<c>.claude/skills</c>、
    /// <c>.agents/skills</c>）、全局目录（<c>freehandHome/skills</c>、<c>~/.agents/skills</c>）
    /// 以及附加路径中查找技能。本地技能优先于全局技能。
    /// </summary>
    public static SkillRegistry Discover(
        string workingDirectory,
        string? freehandHome = null,
        IEnumerable<string>? extraDirectories = null)
    {
        var projectRoot = Path.Combine(workingDirectory, ".freehand", "skills");
        var globalRoot = string.IsNullOrWhiteSpace(freehandHome) ? null : Path.Combine(freehandHome, "skills");

        var roots = new List<string>
        {
            projectRoot,
            Path.Combine(workingDirectory, ".claude", "skills"),
            Path.Combine(workingDirectory, ".agents", "skills"),
        };

        if (!string.IsNullOrWhiteSpace(globalRoot))
        {
            roots.Add(globalRoot);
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

            // 1. 包含标准 SKILL.md 的子目录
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

            // 2. 技能目录根下的直接 *.md 文件（如果它们包含 frontmatter）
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

        return new SkillRegistry(found, projectRoot, globalRoot);
    }

    /// <summary>按名称查找技能，不区分大小写。</summary>
    public bool TryGet(string name, out SkillDefinition? skill)
    {
        lock (this.gate)
        {
            return this.byName.TryGetValue(name.Trim(), out skill);
        }
    }

    /// <summary>在注册表索引中按关键词、类别和/或标签搜索技能。</summary>
    public IReadOnlyList<SkillDefinition> Search(string? query = null, string? category = null, string? tag = null)
    {
        var all = this.Skills;
        var tokens = string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var scored = new List<(SkillDefinition Skill, int Score)>();
        foreach (var skill in all)
        {
            if (!string.IsNullOrWhiteSpace(category)
                && !string.Equals(skill.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(tag)
                && (skill.Tags is null || !skill.Tags.Any(t => t.Equals(tag.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            if (tokens.Length == 0)
            {
                scored.Add((skill, 1));
                continue;
            }

            var score = 0;
            foreach (var token in tokens)
            {
                if (skill.Name.Equals(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += 10;
                }
                else if (skill.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += 5;
                }

                if (skill.Category is not null && skill.Category.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += 4;
                }

                if (skill.Tags is not null && skill.Tags.Any(t => t.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 4;
                }

                if (skill.Chain is not null && skill.Chain.Any(c => c.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 3;
                }

                if (skill.Description.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += 2;
                }

                if (skill.Entrypoint is not null && skill.Entrypoint.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    score += 1;
                }
            }

            if (score > 0)
            {
                scored.Add((skill, score));
            }
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Skill.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Skill)
            .ToList();
    }

    /// <summary>
    /// 将成功的程序或工具链保存为结构化技能（<c>SKILL.md</c> + 可选脚本），
    /// 立即将其加入运行时注册表并更新 <c>index.json</c> 索引。
    /// </summary>
    public SkillDefinition SaveSkill(
        string name,
        string description,
        string instructions,
        string? category = null,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<string>? chain = null,
        string? entrypoint = null,
        string? scriptFileName = null,
        string? scriptContent = null,
        string scope = "global")
    {
        var slug = NormalizeSlug(name);
        if (string.IsNullOrEmpty(slug))
        {
            throw new ArgumentException("Имя навыка должно содержать латинские буквы или цифры.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException("Нужно краткое описание навыка (description).", nameof(description));
        }

        if (string.IsNullOrWhiteSpace(instructions))
        {
            throw new ArgumentException("Нужны пошаговые инструкции воспроизведения навыка (instructions).", nameof(instructions));
        }

        var useProject = string.Equals(scope?.Trim(), "project", StringComparison.OrdinalIgnoreCase);
        var targetRoot = useProject
            ? this.projectSkillsRoot ?? this.globalSkillsRoot
            : this.globalSkillsRoot ?? this.projectSkillsRoot;
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new InvalidOperationException("Не задан каталог хранения навыков (projectSkillsRoot/globalSkillsRoot).");
        }

        var skillDir = Path.GetFullPath(Path.Combine(targetRoot, slug));
        Directory.CreateDirectory(skillDir);

        string? savedScriptPath = null;
        if (!string.IsNullOrWhiteSpace(scriptFileName) && scriptContent is not null)
        {
            var safeFileName = Path.GetFileName(scriptFileName.Trim());
            if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or "..")
            {
                throw new ArgumentException($"Некорректное имя файла скрипта «{scriptFileName}».", nameof(scriptFileName));
            }

            var scriptsDir = Path.Combine(skillDir, "scripts");
            Directory.CreateDirectory(scriptsDir);
            savedScriptPath = Path.Combine(scriptsDir, safeFileName);
            File.WriteAllText(savedScriptPath, scriptContent.ReplaceLineEndings("\n"), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    savedScriptPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var cleanCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        var cleanTags = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var cleanChain = chain?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        var cleanEntrypoint = string.IsNullOrWhiteSpace(entrypoint) ? null : entrypoint.Trim();

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(slug);
        sb.Append("description: ").AppendLine(QuoteYaml(description.ReplaceLineEndings(" ").Trim()));
        if (cleanCategory is not null)
        {
            sb.Append("category: ").AppendLine(QuoteYaml(cleanCategory));
        }

        if (cleanTags is { Count: > 0 })
        {
            sb.Append("tags: [").Append(string.Join(", ", cleanTags.Select(QuoteYaml))).AppendLine("]");
        }

        if (cleanChain is { Count: > 0 })
        {
            sb.Append("chain: [").Append(string.Join(", ", cleanChain.Select(QuoteYaml))).AppendLine("]");
        }

        if (cleanEntrypoint is not null)
        {
            sb.Append("entrypoint: ").AppendLine(QuoteYaml(cleanEntrypoint));
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(instructions.Trim());
        if (savedScriptPath is not null)
        {
            sb.AppendLine();
            sb.Append("## Saved Script").AppendLine();
            sb.Append("- `").Append(savedScriptPath).AppendLine("`");
        }

        var skillFile = Path.Combine(skillDir, "SKILL.md");
        File.WriteAllText(skillFile, sb.ToString(), new UTF8Encoding(false));

        var definition = new SkillDefinition(
            slug,
            description.ReplaceLineEndings(" ").Trim(),
            skillFile,
            skillDir,
            cleanCategory,
            cleanTags is { Count: > 0 } ? cleanTags : null,
            cleanChain is { Count: > 0 } ? cleanChain : null,
            cleanEntrypoint);

        lock (this.gate)
        {
            if (this.byName.ContainsKey(slug))
            {
                var idx = this.ordered.FindIndex(s => s.Name.Equals(slug, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    this.ordered[idx] = definition;
                }
            }
            else
            {
                this.ordered.Add(definition);
            }

            this.byName[slug] = definition;
        }

        this.WriteIndex(targetRoot);
        return definition;
    }

    /// <summary>重写指定技能根目录下的结构化索引文件 <c>index.json</c>。</summary>
    public string WriteIndex(string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(fullRoot);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var entries = this.Skills
            .Where(s => s.Directory.StartsWith(rootPrefix, comparison) || s.Directory.Equals(fullRoot, comparison))
            .OrderBy(s => s.Category ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new SkillIndexEntry(
                s.Name,
                s.Description,
                s.Category,
                s.Tags ?? [],
                s.Chain ?? [],
                s.Entrypoint,
                s.Directory,
                s.FilePath,
                DateTimeOffset.UtcNow))
            .ToList();

        var indexPath = Path.Combine(fullRoot, "index.json");
        var tempPath = indexPath + ".tmp";
        var json = JsonSerializer.Serialize(entries, IndexJsonOptions);
        File.WriteAllText(tempPath, json, new UTF8Encoding(false));
        File.Move(tempPath, indexPath, overwrite: true);
        return indexPath;
    }

    /// <summary>读取技能的指令正文（不含 YAML frontmatter）。</summary>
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
    /// 构建包含技能列表的紧凑系统提示词部分（progressive disclosure）。
    /// 如果没有技能，返回 <see langword="null"/>。
    /// </summary>
    public string? BuildSystemPromptSection()
    {
        var current = this.Skills;
        if (current.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Available indexed skills (use `search_skills` to filter or `load_skill` with the exact name to load full replay instructions):");
        foreach (var skill in current)
        {
            var desc = skill.Description.ReplaceLineEndings(" ").Trim();
            if (desc.Length > 240)
            {
                desc = desc[..240] + "…";
            }

            sb.Append("- ").Append(skill.Name);
            if (!string.IsNullOrWhiteSpace(skill.Category))
            {
                sb.Append(" [").Append(skill.Category).Append(']');
            }

            if (!string.IsNullOrEmpty(desc))
            {
                sb.Append(": ").Append(desc);
            }

            if (skill.Chain is { Count: > 0 })
            {
                sb.Append(" (chain: ").Append(string.Join(" -> ", skill.Chain)).Append(')');
            }

            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>为模型创建完整的技能工具集：<c>load_skill</c>、<c>search_skills</c>、<c>save_skill</c>。</summary>
    public IReadOnlyList<AIFunction> CreateTools() =>
        [this.CreateLoadTool(), this.CreateSearchTool(), this.CreateSaveTool()];

    /// <summary>创建工具 <c>load_skill</c>，用于加载技能的完整指令和脚本路径。</summary>
    public AIFunction CreateLoadTool() => AIFunctionFactory.Create(
        ([Description("Exact name of the skill to load from the available skills index.")] string name) =>
        {
            var current = this.Skills;
            if (string.IsNullOrWhiteSpace(name))
            {
                return $"Missing skill name. Available skills: {string.Join(", ", current.Select(s => s.Name))}";
            }

            if (!this.TryGet(name, out var skill) || skill is null)
            {
                return $"Skill '{name}' not found. Available skills: {string.Join(", ", current.Select(s => s.Name))}";
            }

            try
            {
                var body = ReadBody(skill);
                var sb = new StringBuilder();
                sb.Append("# Skill: ").AppendLine(skill.Name);
                sb.Append("Directory: ").AppendLine(skill.Directory);
                if (!string.IsNullOrWhiteSpace(skill.Category))
                {
                    sb.Append("Category: ").AppendLine(skill.Category);
                }

                if (skill.Tags is { Count: > 0 })
                {
                    sb.Append("Tags: ").AppendLine(string.Join(", ", skill.Tags));
                }

                if (skill.Chain is { Count: > 0 })
                {
                    sb.Append("Chain: ").AppendLine(string.Join(" -> ", skill.Chain));
                }

                if (!string.IsNullOrWhiteSpace(skill.Entrypoint))
                {
                    sb.Append("Entrypoint: ").AppendLine(skill.Entrypoint);
                }

                var scriptsDir = Path.Combine(skill.Directory, "scripts");
                if (Directory.Exists(scriptsDir))
                {
                    var scripts = Directory.EnumerateFiles(scriptsDir).Order(StringComparer.OrdinalIgnoreCase).ToList();
                    if (scripts.Count > 0)
                    {
                        sb.Append("Scripts: ").AppendLine(string.Join(", ", scripts));
                    }
                }

                sb.AppendLine().Append(body);
                return sb.ToString();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Failed to read skill '{skill.Name}': {ex.Message}";
            }
        },
        name: "load_skill",
        description: "Load the full replay instructions, chain metadata, entrypoint, and saved scripts of an indexed skill by its exact name.");

    /// <summary>创建工具 <c>search_skills</c>，用于在技能索引中搜索。</summary>
    public AIFunction CreateSearchTool() => AIFunctionFactory.Create(
        (
            [Description("Optional keywords to search across skill names, descriptions, tags, categories, and chains.")] string? query = null,
            [Description("Optional exact category filter (e.g. data, media, automation, pipeline).")] string? category = null,
            [Description("Optional exact tag filter.")] string? tag = null) =>
        {
            var matches = this.Search(query, category, tag);
            if (matches.Count == 0)
            {
                return "No matching skills found in the index.";
            }

            var sb = new StringBuilder();
            sb.Append("Found ").Append(matches.Count).AppendLine(" skill(s):");
            foreach (var s in matches)
            {
                sb.Append("- ").Append(s.Name);
                if (!string.IsNullOrWhiteSpace(s.Category))
                {
                    sb.Append(" [").Append(s.Category).Append(']');
                }

                sb.Append(": ").Append(s.Description);
                if (s.Tags is { Count: > 0 })
                {
                    sb.Append(" | tags: ").Append(string.Join(", ", s.Tags));
                }

                if (s.Chain is { Count: > 0 })
                {
                    sb.Append(" | chain: ").Append(string.Join(" -> ", s.Chain));
                }

                if (!string.IsNullOrWhiteSpace(s.Entrypoint))
                {
                    sb.Append(" | entrypoint: ").Append(s.Entrypoint);
                }

                sb.AppendLine();
            }

            return sb.ToString().TrimEnd();
        },
        name: "search_skills",
        description: "Search the indexed skills catalog by keywords, category, or tag to discover reusable programs and skill chains.");

    /// <summary>创建工具 <c>save_skill</c>，用于将成功的程序和工具链固化为已索引的技能。</summary>
    public AIFunction CreateSaveTool() => AIFunctionFactory.Create(
        (
            [Description("Short unique skill slug (lowercase letters, digits, hyphens, e.g. 'pdf-to-markdown').")] string name,
            [Description("Concise summary of what problem this skill solves and when to apply it.")] string description,
            [Description("Step-by-step replay instructions: prerequisites, inputs, outputs, and how to invoke or combine steps.")] string instructions,
            [Description("Optional category for indexing (e.g. data, media, web, devops, automation, pipeline).")] string? category = null,
            [Description("Optional comma-separated tags for search indexing.")] string? tags = null,
            [Description("Optional comma-separated ordered list of skills/tools combined in sequence (e.g. 'fetch-url, parse-html, summarize').")] string? chain = null,
            [Description("Optional exact repeatable command to run this skill (e.g. 'python scripts/convert.py <input>').")] string? entrypoint = null,
            [Description("Optional filename of a reusable script/program to store inside the skill's scripts/ folder (e.g. 'convert.py').")] string? scriptFileName = null,
            [Description("Optional source code of the reusable script/program to save.")] string? scriptContent = null,
            [Description("Where to store the skill: 'global' (default, available across all projects) or 'project' (current project only).")] string? scope = null) =>
        {
            var tagList = SplitCsv(tags);
            var chainList = SplitCsv(chain);
            var saved = this.SaveSkill(
                name,
                description,
                instructions,
                category,
                tagList,
                chainList,
                entrypoint,
                scriptFileName,
                scriptContent,
                string.IsNullOrWhiteSpace(scope) ? "global" : scope);

            return $"Saved and indexed skill '{saved.Name}' at {saved.FilePath}"
                   + (saved.Category is not null ? $" (category: {saved.Category})" : string.Empty)
                   + (saved.Chain is { Count: > 0 } ? $" (chain: {string.Join(" -> ", saved.Chain)})" : string.Empty)
                   + ".";
        },
        name: "save_skill",
        description: "Save a working reusable program/script or a repeatable tool/skill chain as an indexed skill (SKILL.md + scripts/ + index.json) for future reuse.");

    private static List<string>? SplitCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var parts = value
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0)
            .ToList();
        return parts.Count > 0 ? parts : null;
    }

    private static string NormalizeSlug(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        var prevDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if ((ch is '-' or '_' or ' ' or '.' or '/') && sb.Length > 0 && !prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        return sb.ToString().Trim('-');
    }

    private static string QuoteYaml(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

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
        string? category = null;
        string? entrypoint = null;
        List<string>? tags = null;
        List<string>? chain = null;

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

                    // 多行 YAML 块（| 或 >）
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
                        value = UnquoteYaml(value);
                    }

                    if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        name = value;
                    }
                    else if (key.Equals("description", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        description = value;
                    }
                    else if (key.Equals("category", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        category = value;
                    }
                    else if (key.Equals("entrypoint", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
                    {
                        entrypoint = value;
                    }
                    else if (key.Equals("tags", StringComparison.OrdinalIgnoreCase))
                    {
                        tags = ParseYamlList(value, frontmatter, ref i);
                    }
                    else if (key.Equals("chain", StringComparison.OrdinalIgnoreCase)
                             || key.Equals("depends_on", StringComparison.OrdinalIgnoreCase))
                    {
                        chain = ParseYamlList(value, frontmatter, ref i);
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
        skill = new SkillDefinition(
            finalName,
            description ?? string.Empty,
            Path.GetFullPath(filePath),
            Path.GetFullPath(directory),
            category,
            tags is { Count: > 0 } ? tags : null,
            chain is { Count: > 0 } ? chain : null,
            entrypoint);
        return true;
    }

    private static string UnquoteYaml(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1];
        }

        return value;
    }

    private static List<string>? ParseYamlList(string inlineValue, string[] lines, ref int index)
    {
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(inlineValue))
        {
            var trimmed = inlineValue.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                trimmed = trimmed[1..^1];
            }

            foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleaned = UnquoteYaml(part.Trim());
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    items.Add(cleaned);
                }
            }
        }
        else
        {
            while (index + 1 < lines.Length)
            {
                var next = lines[index + 1].Trim();
                if (!next.StartsWith("- ", StringComparison.Ordinal))
                {
                    break;
                }

                index++;
                var cleaned = UnquoteYaml(next[2..].Trim());
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    items.Add(cleaned);
                }
            }
        }

        return items.Count > 0 ? items : null;
    }
}
