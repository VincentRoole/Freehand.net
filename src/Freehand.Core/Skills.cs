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
        var visitedRoots = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var found = new List<SkillDefinition>();
        foreach (var root in Roots(workingDirectory, globalRoot, extraDirectories))
        {
            var fullRoot = Path.GetFullPath(root);
            if (visitedRoots.Add(fullRoot) && Directory.Exists(fullRoot))
            {
                FindInRoot(fullRoot, found);
            }
        }

        return new SkillRegistry(found, projectRoot, globalRoot);
    }

    /// <summary>技能目录的查找顺序：项目的三个标准目录、全局目录、<c>~/.agents/skills</c>，然后是附加路径（相对路径基于工作目录）。</summary>
    private static IEnumerable<string> Roots(string workingDirectory, string? globalRoot, IEnumerable<string>? extraDirectories)
    {
        yield return Path.Combine(workingDirectory, ".freehand", "skills");
        yield return Path.Combine(workingDirectory, ".claude", "skills");
        yield return Path.Combine(workingDirectory, ".agents", "skills");
        if (globalRoot is not null)
        {
            yield return globalRoot;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            yield return Path.Combine(profile, ".agents", "skills");
        }

        if (extraDirectories is null)
        {
            yield break;
        }

        foreach (var dir in extraDirectories)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                yield return Path.IsPathRooted(dir) ? dir : Path.Combine(workingDirectory, dir);
            }
        }
    }

    /// <summary>先收带 <c>SKILL.md</c> 的子目录，再收根目录下带 frontmatter 的 <c>*.md</c>；目录无法枚举时跳过。</summary>
    private static void FindInRoot(string root, List<SkillDefinition> found)
    {
        List<string> subDirectories;
        List<string> topFiles;
        try
        {
            subDirectories = Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase).ToList();
            topFiles = Directory.EnumerateFiles(root, "*.md").Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var subDirectory in subDirectories)
        {
            Add(Path.Combine(subDirectory, "SKILL.md"), Path.GetFileName(subDirectory), found);
        }

        foreach (var mdFile in topFiles)
        {
            Add(mdFile, Path.GetFileNameWithoutExtension(mdFile), found);
        }
    }

    /// <summary>文件能读出 frontmatter（或至少有名字）时加入列表。</summary>
    private static void Add(string skillFile, string fallbackName, List<SkillDefinition> found)
    {
        if (TryParseSkillFile(skillFile, fallbackName, out var skill))
        {
            found.Add(skill);
        }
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
        var tokens = Tokens(query);
        var wantedCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        var wantedTag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        return this.Skills
            .Where(skill => MatchesFilters(skill, wantedCategory, wantedTag))
            .Select(skill => (Skill: skill, Score: tokens.Length == 0 ? 1 : Score(skill, tokens)))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Skill.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Skill)
            .ToList();
    }

    /// <summary>类别按不区分大小写的完整匹配过滤；标签同理，没有标签的技能不匹配任何标签。</summary>
    private static bool MatchesFilters(SkillDefinition skill, string? category, string? tag) =>
        (category is null || string.Equals(skill.Category, category, StringComparison.OrdinalIgnoreCase))
        && (tag is null || (skill.Tags?.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)) ?? false));

    /// <summary>关键词按空格、逗号、分号、制表符和换行拆分；只有分隔符时视为没有关键词。</summary>
    private static string[] Tokens(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>每个关键词分别计分：名字完全匹配 10、名字包含 5、类别 4、标签 4、链条 3、描述 2、入口命令 1。</summary>
    private static int Score(SkillDefinition skill, IEnumerable<string> tokens)
    {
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

            if (skill.Category?.Contains(token, StringComparison.OrdinalIgnoreCase) == true)
            {
                score += 4;
            }

            if (skill.Tags?.Any(t => t.Contains(token, StringComparison.OrdinalIgnoreCase)) == true)
            {
                score += 4;
            }

            if (skill.Chain?.Any(c => c.Contains(token, StringComparison.OrdinalIgnoreCase)) == true)
            {
                score += 3;
            }

            if (skill.Description.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }

            if (skill.Entrypoint?.Contains(token, StringComparison.OrdinalIgnoreCase) == true)
            {
                score += 1;
            }
        }

        return score;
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

        var targetRoot = this.RootFor(scope);
        var skillDir = Path.GetFullPath(Path.Combine(targetRoot, slug));
        Directory.CreateDirectory(skillDir);
        var savedScript = WriteScript(skillDir, scriptFileName, scriptContent);

        var fields = new Fields(
            slug,
            description.ReplaceLineEndings(" ").Trim(),
            string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            CleanList(tags, distinct: true),
            CleanList(chain, distinct: false),
            string.IsNullOrWhiteSpace(entrypoint) ? null : entrypoint.Trim());
        var skillFile = Path.Combine(skillDir, "SKILL.md");
        File.WriteAllText(skillFile, RenderSkillFile(fields, instructions.Trim(), savedScript), new UTF8Encoding(false));

        var definition = new SkillDefinition(
            slug,
            fields.Description,
            skillFile,
            skillDir,
            fields.Category,
            fields.Tags is { Count: > 0 } ? fields.Tags : null,
            fields.Chain is { Count: > 0 } ? fields.Chain : null,
            fields.Entrypoint);

        this.Register(definition);
        this.WriteIndex(targetRoot);
        return definition;
    }

    /// <summary><c>project</c> 存到项目目录（没有则退回全局目录），其余一律存到全局目录（没有则退回项目目录）。</summary>
    private string RootFor(string scope)
    {
        var useProject = string.Equals(scope?.Trim(), "project", StringComparison.OrdinalIgnoreCase);
        var targetRoot = useProject
            ? this.projectSkillsRoot ?? this.globalSkillsRoot
            : this.globalSkillsRoot ?? this.projectSkillsRoot;
        return targetRoot ?? throw new InvalidOperationException("Не задан каталог хранения навыков (projectSkillsRoot/globalSkillsRoot).");
    }

    /// <summary>把脚本写进技能目录的 <c>scripts/</c>；没有文件名或没有内容时不写。文件名只取最后一段。</summary>
    private static string? WriteScript(string skillDir, string? scriptFileName, string? scriptContent)
    {
        if (string.IsNullOrWhiteSpace(scriptFileName) || scriptContent is null)
        {
            return null;
        }

        var safeFileName = Path.GetFileName(scriptFileName.Trim());
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or "..")
        {
            throw new ArgumentException($"Некорректное имя файла скрипта «{scriptFileName}».", nameof(scriptFileName));
        }

        var scriptsDir = Path.Combine(skillDir, "scripts");
        Directory.CreateDirectory(scriptsDir);
        var savedScriptPath = Path.Combine(scriptsDir, safeFileName);
        File.WriteAllText(savedScriptPath, scriptContent.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                savedScriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return savedScriptPath;
    }

    /// <summary>去掉空白项并修剪；标签按不区分大小写去重，链条保留重复项与顺序。</summary>
    private static List<string>? CleanList(IReadOnlyList<string>? items, bool distinct)
    {
        if (items is null)
        {
            return null;
        }

        var cleaned = items.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim());
        return distinct ? cleaned.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : cleaned.ToList();
    }

    /// <summary><c>SKILL.md</c> 全文：frontmatter、空行、指令正文，以及保存了脚本时的脚本路径。</summary>
    private static string RenderSkillFile(Fields fields, string instructions, string? savedScriptPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(fields.Name);
        sb.Append("description: ").AppendLine(QuoteYaml(fields.Description));
        if (fields.Category is not null)
        {
            sb.Append("category: ").AppendLine(QuoteYaml(fields.Category));
        }

        if (fields.Tags is { Count: > 0 })
        {
            sb.Append("tags: [").Append(string.Join(", ", fields.Tags.Select(QuoteYaml))).AppendLine("]");
        }

        if (fields.Chain is { Count: > 0 })
        {
            sb.Append("chain: [").Append(string.Join(", ", fields.Chain.Select(QuoteYaml))).AppendLine("]");
        }

        if (fields.Entrypoint is not null)
        {
            sb.Append("entrypoint: ").AppendLine(QuoteYaml(fields.Entrypoint));
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(instructions);
        if (savedScriptPath is not null)
        {
            sb.AppendLine();
            sb.Append("## Saved Script").AppendLine();
            sb.Append("- `").Append(savedScriptPath).AppendLine("`");
        }

        return sb.ToString();
    }

    /// <summary>同名（不区分大小写）技能被替换并保留原位置，新技能追加到末尾。</summary>
    private void Register(SkillDefinition definition)
    {
        lock (this.gate)
        {
            var index = this.ordered.FindIndex(s => s.Name.Equals(definition.Name, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                this.ordered[index] = definition;
            }
            else
            {
                this.ordered.Add(definition);
            }

            this.byName[definition.Name] = definition;
        }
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
        AtomicFile.Write(indexPath, new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(entries, IndexJsonOptions)));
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
        ([Description("Exact name of the skill to load from the available skills index.")] string name) => this.LoadSkillText(name),
        name: "load_skill",
        description: "Load the full replay instructions, chain metadata, entrypoint, and saved scripts of an indexed skill by its exact name.");

    /// <summary><c>load_skill</c> 的结果：技能的元数据、<c>scripts/</c> 里的文件和正文；找不到时列出可用技能。</summary>
    private string LoadSkillText(string name)
    {
        var available = string.Join(", ", this.Skills.Select(s => s.Name));
        if (string.IsNullOrWhiteSpace(name))
        {
            return $"Missing skill name. Available skills: {available}";
        }

        if (!this.TryGet(name, out var skill) || skill is null)
        {
            return $"Skill '{name}' not found. Available skills: {available}";
        }

        try
        {
            return RenderSkill(skill, ReadBody(skill));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Failed to read skill '{skill.Name}': {ex.Message}";
        }
    }

    /// <summary><c>load_skill</c> 的正文头：元数据行、排序后的脚本路径，然后空行加指令正文。</summary>
    private static string RenderSkill(SkillDefinition skill, string body)
    {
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

    /// <summary>创建工具 <c>search_skills</c>，用于在技能索引中搜索。</summary>
    public AIFunction CreateSearchTool() => AIFunctionFactory.Create(
        (
            [Description("Optional keywords to search across skill names, descriptions, tags, categories, and chains.")] string? query = null,
            [Description("Optional exact category filter (e.g. data, media, automation, pipeline).")] string? category = null,
            [Description("Optional exact tag filter.")] string? tag = null) => this.SearchSkillText(query, category, tag),
        name: "search_skills",
        description: "Search the indexed skills catalog by keywords, category, or tag to discover reusable programs and skill chains.");

    /// <summary><c>search_skills</c> 的结果：命中数加每个技能一行。</summary>
    private string SearchSkillText(string? query, string? category, string? tag)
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
            sb.AppendLine(SearchLine(s));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>搜索结果里的一行：<c>- name [category]: description | tags: … | chain: … | entrypoint: …</c>。</summary>
    private static string SearchLine(SkillDefinition s)
    {
        var sb = new StringBuilder();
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

        return sb.ToString();
    }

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
            this.SaveSkillText(name, description, instructions, category, tags, chain, entrypoint, scriptFileName, scriptContent, scope),
        name: "save_skill",
        description: "Save a working reusable program/script or a repeatable tool/skill chain as an indexed skill (SKILL.md + scripts/ + index.json) for future reuse.");

    /// <summary><c>save_skill</c> 的结果：保存后的路径，以及类别和链条（如果有）。</summary>
    private string SaveSkillText(
        string name,
        string description,
        string instructions,
        string? category,
        string? tags,
        string? chain,
        string? entrypoint,
        string? scriptFileName,
        string? scriptContent,
        string? scope)
    {
        var saved = this.SaveSkill(
            name,
            description,
            instructions,
            category,
            SplitCsv(tags),
            SplitCsv(chain),
            entrypoint,
            scriptFileName,
            scriptContent,
            string.IsNullOrWhiteSpace(scope) ? "global" : scope);

        return $"Saved and indexed skill '{saved.Name}' at {saved.FilePath}"
               + (saved.Category is not null ? $" (category: {saved.Category})" : string.Empty)
               + (saved.Chain is { Count: > 0 } ? $" (chain: {string.Join(" -> ", saved.Chain)})" : string.Empty)
               + ".";
    }

    internal static List<string>? SplitCsv(string? value)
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

    internal static string NormalizeSlug(string raw)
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

    internal static string QuoteYaml(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    /// <summary>SKILL.md 顶部 frontmatter 里认得的字段；<see langword="null"/> 表示没有写出。</summary>
    private sealed record Fields(string? Name, string Description, string? Category, List<string>? Tags, List<string>? Chain, string? Entrypoint);

    internal static bool TryParseSkillFile(string filePath, string fallbackName, out SkillDefinition skill)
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

        var fields = ParseFrontmatter(raw);
        var name = string.IsNullOrWhiteSpace(fields.Name) ? fallbackName : fields.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        skill = new SkillDefinition(
            name,
            fields.Description,
            Path.GetFullPath(filePath),
            Path.GetFullPath(directory),
            fields.Category,
            fields.Tags is { Count: > 0 } ? fields.Tags : null,
            fields.Chain is { Count: > 0 } ? fields.Chain : null,
            fields.Entrypoint);
        return true;
    }

    /// <summary>
    /// 解析开头 <c>---</c> 到下一个 <c>---</c> 之间的平铺 YAML：只认顶层键（<c>name</c>、<c>description</c>、
    /// <c>category</c>、<c>entrypoint</c>、<c>tags</c>、<c>chain</c>/<c>depends_on</c>），不区分大小写；没有 frontmatter 时全部为空。
    /// </summary>
    private static Fields ParseFrontmatter(string content)
    {
        var normalized = content.ReplaceLineEndings("\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new Fields(null, string.Empty, null, null, null, null);
        }

        var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end <= 4)
        {
            return new Fields(null, string.Empty, null, null, null, null);
        }

        string? name = null, category = null, entrypoint = null;
        var description = string.Empty;
        List<string>? tags = null, chain = null;
        var lines = normalized[4..end].Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0 || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = Scalar(lines, line[(colon + 1)..].Trim(), ref i);
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name = string.IsNullOrWhiteSpace(value) ? name : value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description = string.IsNullOrWhiteSpace(value) ? description : value;
            }
            else if (key.Equals("category", StringComparison.OrdinalIgnoreCase))
            {
                category = string.IsNullOrWhiteSpace(value) ? category : value;
            }
            else if (key.Equals("entrypoint", StringComparison.OrdinalIgnoreCase))
            {
                entrypoint = string.IsNullOrWhiteSpace(value) ? entrypoint : value;
            }
            else if (key.Equals("tags", StringComparison.OrdinalIgnoreCase))
            {
                tags = ParseYamlList(value, lines, ref i);
            }
            else if (key.Equals("chain", StringComparison.OrdinalIgnoreCase) || key.Equals("depends_on", StringComparison.OrdinalIgnoreCase))
            {
                chain = ParseYamlList(value, lines, ref i);
            }
        }

        return new Fields(name, description, category, tags, chain, entrypoint);
    }

    /// <summary>
    /// 单个键的值：块标量（<c>|</c>、<c>&gt;</c>、<c>|-</c>、<c>&gt;-</c>）把后续缩进行并用空格连成一行，
    /// 带引号的值去掉引号并还原转义，其余原样返回。<paramref name="index"/> 在读取块时向后移动。
    /// </summary>
    private static string Scalar(string[] lines, string value, ref int index)
    {
        if (value is "|" or ">" or "|-" or ">-")
        {
            var block = new List<string>();
            while (index + 1 < lines.Length && (lines[index + 1].StartsWith(' ') || lines[index + 1].StartsWith('\t') || string.IsNullOrWhiteSpace(lines[index + 1])))
            {
                index++;
                block.Add(lines[index].Trim());
            }

            return string.Join(" ", block.Where(part => part.Length > 0));
        }

        return value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            ? UnquoteYaml(value)
            : value;
    }

    internal static string UnquoteYaml(string value)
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

    internal static List<string>? ParseYamlList(string inlineValue, string[] lines, ref int index)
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
