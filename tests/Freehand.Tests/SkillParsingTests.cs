using System.Text;
using System.Text.Json;
using Freehand.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace Freehand.Tests;

/// <summary>
/// 技能 frontmatter 的解析（键、引号、多行块、列表）、<c>~</c> 无关的目录发现顺序、搜索评分、
/// 保存校验与 SKILL.md/index.json 的生成，以及三个技能工具的输出格式。
/// </summary>
public sealed class SkillParsingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-skills-").FullName;

    public void Dispose() => Directory.Delete(this.root, recursive: true);

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(this.root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private int fileCounter;

    private SkillDefinition Parse(string content, string fallback = "fallback")
    {
        var path = Path.Combine(this.root, "files", $"skill-{this.fileCounter++}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return ParseAt(path, fallback);
    }

    private static SkillDefinition ParseAt(string path, string fallback = "fallback") =>
        SkillRegistry.TryParseSkillFile(path, fallback, out var skill) ? skill : throw new InvalidOperationException("not parsed");

    [Fact]
    public void Frontmatter_ReadsEveryScalarKey_CaseInsensitively_WithOrWithoutQuotes()
    {
        var skill = Parse("""
            ---
            name: "pdf \"to\" md"
            Description: 'Converts PDF: the ''quoted'' way'
            CATEGORY: data
            entrypoint: python scripts/convert.py "a b"
            unknown: ignored
            # comment: ignored
              indented: ignored
            noColonHere
            ---
            Body text
            """);

        Assert.Equal("pdf \"to\" md", skill.Name);
        Assert.Equal("Converts PDF: the ''quoted'' way", skill.Description);
        Assert.Equal("data", skill.Category);
        Assert.Equal("python scripts/convert.py \"a b\"", skill.Entrypoint);
        Assert.Null(skill.Tags);
        Assert.Null(skill.Chain);
        Assert.EndsWith("skill-0.md", skill.FilePath);
        Assert.Equal(Path.GetDirectoryName(skill.FilePath), skill.Directory);
    }

    [Fact]
    public void Frontmatter_FallsBackToTheFileName_WhenNameIsMissingOrBlank()
    {
        Assert.Equal("fallback", Parse("---\ndescription: d\n---\nbody").Name);
        Assert.Equal("fallback", Parse("---\nname:   \ndescription: d\n---\nbody").Name);
        Assert.Equal("fallback", Parse("no frontmatter at all").Name);
        Assert.Equal("fallback", Parse("---\nname: x\nno closing marker\nname: y\n").Name);
        Assert.Equal("", Parse("plain body").Description);
        Assert.Null(Parse("plain body").Category);
        Assert.False(SkillRegistry.TryParseSkillFile(Path.Combine(this.root), "x", out _));
    }

    [Fact]
    public void Frontmatter_BlockScalars_JoinIndentedLines_AndTolerateWindowsLineEndings()
    {
        var skill = Parse("---\r\nname: block\r\ndescription: |\r\n  first line\r\n  second line\r\n\r\n  third\r\nentrypoint: >-\r\n  one\r\n  two\r\n---\r\nbody\r\n");
        Assert.Equal("block", skill.Name);
        Assert.Equal("first line second line third", skill.Description);
        Assert.Equal("one two", skill.Entrypoint);

        var text = Parse("""
            ---
            name: a
            description: >
              folded
              text
            ---
            """);
        Assert.Equal("folded text", text.Description);
    }

    [Fact]
    public void Frontmatter_Lists_AcceptInlineArrays_BareItemsAndBlockItems()
    {
        var inline = Parse("""
            ---
            name: inline
            tags: ["a", 'b', c]
            chain: [x, "y"]
            ---
            """);
        Assert.Equal(["a", "b", "c"], inline.Tags);
        Assert.Equal(["x", "y"], inline.Chain);

        var bare = Parse("""
            ---
            name: bare
            tags: pdf, markdown , ,'q'
            chain: one; two
            ---
            """);
        Assert.Equal(["pdf", "markdown", "q"], bare.Tags);
        Assert.Equal(["one; two"], bare.Chain);

        var block = Parse("""
            ---
            name: block
            tags:
              - "pdf"
              - 'markdown'
              -
            chain:
            - fetch
            - parse
            category: media
            ---
            """);
        Assert.Equal(["pdf", "markdown"], block.Tags);
        Assert.Equal(["fetch", "parse"], block.Chain);
        Assert.Equal("media", block.Category);

        var depends = Parse("""
            ---
            name: depends
            depends_on: [a, b]
            ---
            """);
        Assert.Equal(["a", "b"], depends.Chain);

        var empty = Parse("""
            ---
            name: empty
            tags: []
            chain:
            description: d
            ---
            """);
        Assert.Null(empty.Tags);
        Assert.Null(empty.Chain);
        Assert.Equal("d", empty.Description);
    }

    [Theory]
    [InlineData("My Skill!", "my-skill")]
    [InlineData("  __a__b__  ", "a-b")]
    [InlineData("A_B C.D/E", "a-b-c-d-e")]
    [InlineData("---abc---", "abc")]
    [InlineData("v1.2/3", "v1-2-3")]
    [InlineData("数据 42", "42")]
    [InlineData("日本語", "")]
    [InlineData("", "")]
    public void NormalizeSlug_KeepsLowercaseLettersAndDigits_AndCollapsesSeparators(string raw, string expected)
    {
        Assert.Equal(expected, SkillRegistry.NormalizeSlug(raw));
    }

    [Fact]
    public void YamlHelpers_QuoteAndUnquote()
    {
        Assert.Equal("\"plain\"", SkillRegistry.QuoteYaml("plain"));
        Assert.Equal("\"say \\\"hi\\\" \\\\path\"", SkillRegistry.QuoteYaml("say \"hi\" \\path"));
        Assert.Equal("say \"hi\" \\path", SkillRegistry.UnquoteYaml("\"say \\\"hi\\\" \\\\path\""));
        Assert.Equal("it's", SkillRegistry.UnquoteYaml("'it''s'".Replace("''", "'")));
        Assert.Equal("it''s", SkillRegistry.UnquoteYaml("'it''s'"));
        Assert.Equal("unquoted", SkillRegistry.UnquoteYaml("unquoted"));
        Assert.Equal("\"unbalanced", SkillRegistry.UnquoteYaml("\"unbalanced"));
    }

    [Fact]
    public void ReadBody_ReturnsTextAfterFrontmatter_OrTheWholeFile()
    {
        Assert.Equal("body here", Parse("""
            ---
            name: a
            ---
            body here
            """) is var s ? SkillRegistry.ReadBody(s) : "");
        var noFront = Parse("just text\n");
        Assert.Equal("just text", SkillRegistry.ReadBody(noFront));
        var unclosed = Parse("---\nname: a\nstill body");
        Assert.Equal("---\nname: a\nstill body", SkillRegistry.ReadBody(unclosed));
        var empty = Parse("---\nname: a\n---");
        Assert.Equal("", SkillRegistry.ReadBody(empty));
        // 分隔符不在开头就不是 frontmatter；没有闭合分隔符（或 frontmatter 为空、分隔符连在一起）时也是整篇。
        Assert.Equal("xyzw\n---\nz", SkillRegistry.ReadBody(Parse("xyzw\n---\nz")));
        Assert.Equal("---\n---\nbody", SkillRegistry.ReadBody(Parse("---\n---\nbody")));
        // frontmatter 以空行开头的情形能闭合。
        Assert.Equal("body", SkillRegistry.ReadBody(Parse("---\n\n---\nbody")));
    }

    [Fact]
    public void Discover_WalksProjectThenGlobalThenExtraRoots_LocalWinsOnDuplicateNames()
    {
        var work = Path.Combine(this.root, "work");
        var home = Path.Combine(this.root, "home");
        this.Write("work/.freehand/skills/alpha/SKILL.md", "---\nname: alpha\ndescription: local alpha\n---\n");
        this.Write("work/.freehand/skills/Zeta/SKILL.md", "---\nname: zeta\ndescription: z\n---\n");
        this.Write("work/.freehand/skills/beta.md", "---\nname: beta\ndescription: b\n---\n");
        this.Write("work/.freehand/skills/AA.md", "---\nname: aa\ndescription: aa\n---\n");
        this.Write("work/.freehand/skills/notes.txt", "---\nname: ignored\n---\n");
        this.Write("work/.claude/skills/gamma/SKILL.md", "---\nname: gamma\n---\n");
        this.Write("work/.agents/skills/delta/SKILL.md", "---\nname: delta\n---\n");
        this.Write("work/.agents/skills/plain/SKILL.md", "no frontmatter\n");
        this.Write("home/skills/alpha/SKILL.md", "---\nname: alpha\ndescription: global alpha\n---\n");
        this.Write("home/skills/epsilon.md", "---\nname: epsilon\n---\n");
        this.Write("work/extra/theta/SKILL.md", "---\nname: theta\n---\n");
        this.Write("absolute/iota/SKILL.md", "---\nname: iota\n---\n");

        var registry = SkillRegistry.Discover(work, home, ["extra", Path.Combine(this.root, "absolute"), "  ", work + Path.DirectorySeparatorChar + ".freehand" + Path.DirectorySeparatorChar + "skills"]);
        var names = registry.Skills.Where(s => s.Directory.StartsWith(this.root, StringComparison.OrdinalIgnoreCase)).Select(s => s.Name);
        Assert.Equal(["alpha", "zeta", "aa", "beta", "gamma", "delta", "plain", "epsilon", "theta", "iota"], names);
        Assert.Equal("local alpha", registry.Skills.Single(s => s.Name == "alpha").Description);
        Assert.Equal(Path.Combine(work, ".freehand", "skills"), registry.ProjectSkillsRoot);
        Assert.Equal(Path.Combine(home, "skills"), registry.GlobalSkillsRoot);
        Assert.True(registry.TryGet("  ALPHA ", out var alpha));
        Assert.Equal("alpha", alpha!.Name);
        Assert.False(registry.TryGet("unknown", out _));

        var noHome = SkillRegistry.Discover(work, "  ");
        Assert.Null(noHome.GlobalSkillsRoot);
        // 工作目录不存在时只有全局技能。
        Assert.Equal(["alpha", "epsilon"], SkillRegistry.Discover(Path.Combine(this.root, "missing"), home).Skills.Where(s => s.Directory.StartsWith(this.root, StringComparison.OrdinalIgnoreCase)).Select(s => s.Name));
    }

    private static SkillRegistry Scoring()
    {
        var a = new SkillDefinition("pdf-to-md", "Convert PDF files", "a.md", "a", "data", ["pdf", "convert"], ["extract"], "python run.py");
        var b = new SkillDefinition("markdown-clean", "Clean markdown tables", "b.md", "b", "pipeline", ["md"], ["clean"]);
        var c = new SkillDefinition("report", "Build pdf report", "c.md", "c");
        return new SkillRegistry([a, b, c]);
    }

    [Fact]
    public void Search_ScoresEachFieldPerToken_AndSortsByScoreThenName()
    {
        var registry = Scoring();
        string[] Names(string? query, string? category = null, string? tag = null) => registry.Search(query, category, tag).Select(s => s.Name).ToArray();

        Assert.Equal(["pdf-to-md", "report"], Names("pdf"));
        Assert.Equal(["pdf-to-md", "markdown-clean", "report"], Names("PDF to Markdown"));
        Assert.Equal(["report"], Names("report"));
        Assert.Equal(["pdf-to-md"], Names("extract"));
        Assert.Equal(["pdf-to-md"], Names("run.py"));
        Assert.Equal(["markdown-clean", "report", "pdf-to-md"], Names("pdf,markdown;clean\treport"));
        Assert.Equal(["markdown-clean", "pdf-to-md", "report"], Names(""));
        Assert.Equal(["markdown-clean", "pdf-to-md", "report"], Names(" , ;\t"));
        Assert.Equal([], Names("zzz"));

        Assert.Equal(["pdf-to-md"], Names(null, "Data"));
        Assert.Empty(Names(null, " media"));
        Assert.Equal(["markdown-clean"], Names(null, null, "MD"));
        Assert.Equal(["pdf-to-md"], Names(null, "data", "pdf"));
        Assert.Equal([], Names(null, "pipeline", "pdf"));
        Assert.Equal(["markdown-clean", "pdf-to-md", "report"], Names(null, " "));
    }

    [Fact]
    public void SaveSkill_ValidatesItsInputs_AndRequiresARoot()
    {
        var registry = new SkillRegistry([]);
        Assert.Equal("name", Assert.Throws<ArgumentException>(() => registry.SaveSkill("!!!", "d", "i")).ParamName);
        Assert.Equal("description", Assert.Throws<ArgumentException>(() => registry.SaveSkill("ok", " ", "i")).ParamName);
        Assert.Equal("instructions", Assert.Throws<ArgumentException>(() => registry.SaveSkill("ok", "d", "\n")).ParamName);
        Assert.Throws<InvalidOperationException>(() => registry.SaveSkill("ok", "d", "i"));

        var roots = new SkillRegistry([], Path.Combine(this.root, "project"), Path.Combine(this.root, "global"));
        Assert.Equal("scriptFileName", Assert.Throws<ArgumentException>(() => roots.SaveSkill("ok", "d", "i", scriptFileName: "..", scriptContent: "x")).ParamName);
        Assert.Equal("scriptFileName", Assert.Throws<ArgumentException>(() => roots.SaveSkill("ok", "d", "i", scriptFileName: "dir/..", scriptContent: "x")).ParamName);
    }

    [Theory]
    [InlineData("project", "project")]
    [InlineData(" PROJECT ", "project")]
    [InlineData(" global ", "global")]
    [InlineData("team", "global")]
    [InlineData(null, "global")]
    public void SaveSkill_ScopeSelectsTheRoot_AndFallsBackToTheOtherOne(string? scope, string expected)
    {
        var registry = new SkillRegistry([], Path.Combine(this.root, "project"), Path.Combine(this.root, "global"));
        var saved = registry.SaveSkill("My Skill", "d", "i", scope: scope!);
        Assert.Equal(Path.Combine(this.root, expected, "my-skill"), saved.Directory);

        var onlyGlobal = new SkillRegistry([], null, Path.Combine(this.root, "global"));
        Assert.Equal(Path.Combine(this.root, "global", "my-skill"), onlyGlobal.SaveSkill("My Skill", "d", "i", scope: "project").Directory);
        var onlyProject = new SkillRegistry([], Path.Combine(this.root, "project"));
        Assert.Equal(Path.Combine(this.root, "project", "my-skill"), onlyProject.SaveSkill("My Skill", "d", "i").Directory);
    }

    [Fact]
    public void SaveSkill_WritesFrontmatterBodyScriptAndDefinition()
    {
        var global = Path.Combine(this.root, "global");
        var registry = new SkillRegistry([], Path.Combine(this.root, "project"), global);
        var saved = registry.SaveSkill(
            "PDF to Markdown",
            "Converts PDF\ninto markdown  ",
            "1. Run\r\n2. Check\n",
            category: " pipeline ",
            tags: [" a ", "", "A", "b "],
            chain: [" x ", "", "x"],
            entrypoint: "  python convert.py  ",
            scriptFileName: "tools/convert.py",
            scriptContent: "print('ok')\r\n");

        Assert.Equal("pdf-to-markdown", saved.Name);
        Assert.Equal("Converts PDF into markdown", saved.Description);
        Assert.Equal("pipeline", saved.Category);
        Assert.Equal(["a", "b"], saved.Tags);
        Assert.Equal(["x", "x"], saved.Chain);
        Assert.Equal("python convert.py", saved.Entrypoint);
        Assert.Equal(Path.Combine(global, "pdf-to-markdown"), saved.Directory);
        Assert.Equal(Path.Combine(global, "pdf-to-markdown", "SKILL.md"), saved.FilePath);

        var script = Path.Combine(saved.Directory, "scripts", "convert.py");
        Assert.Equal("print('ok')\n", File.ReadAllText(script));
        Assert.False(File.ReadAllBytes(script).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        var text = File.ReadAllText(saved.FilePath).ReplaceLineEndings("\n");
        Assert.Equal("---\nname: pdf-to-markdown\ndescription: \"Converts PDF into markdown\"\ncategory: \"pipeline\"\ntags: [\"a\", \"b\"]\nchain: [\"x\", \"x\"]\nentrypoint: \"python convert.py\"\n---\n\n1. Run\n2. Check\n\n## Saved Script\n- `" + script + "`\n", text);
        Assert.Equal("1. Run\n2. Check\n\n## Saved Script\n- `" + script + "`", SkillRegistry.ReadBody(saved));
        Assert.False(File.ReadAllBytes(saved.FilePath).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));

        var restored = ParseAt(saved.FilePath);
        Assert.Equal((saved.Name, saved.Description, saved.Category, saved.Entrypoint), (restored.Name, restored.Description, restored.Category, restored.Entrypoint));
        Assert.Equal(saved.Tags, restored.Tags);
        Assert.Equal(saved.Chain, restored.Chain);
        Assert.Equal([saved], registry.Skills);
        Assert.True(registry.TryGet("PDF-TO-MARKDOWN", out var byName));
        Assert.Equal(saved, byName);
    }

    [Fact]
    public void SaveSkill_WithSingleElementLists_WritesThemAll()
    {
        var registry = new SkillRegistry([new SkillDefinition("first", "d", "f.md", "f")], null, Path.Combine(this.root, "global"));
        var saved = registry.SaveSkill("solo", "d", "i", tags: ["only"], chain: ["only"], entrypoint: "run", scriptFileName: "one.py", scriptContent: "x");
        Assert.Equal(["only"], saved.Tags);
        Assert.Equal(["only"], saved.Chain);
        var text = File.ReadAllText(saved.FilePath).ReplaceLineEndings("\n");
        Assert.Contains("tags: [\"only\"]\n", text, StringComparison.Ordinal);
        Assert.Contains("chain: [\"only\"]\n", text, StringComparison.Ordinal);
        Assert.Equal(["only"], ParseAt(saved.FilePath).Tags);
        Assert.Equal(["only"], ParseAt(saved.FilePath).Chain);

        // 索引文件是缩进 JSON。
        // 索引文件是缩进 JSON（属性名按记录的定义大写）。
        Assert.StartsWith("[\r\n  {\r\n    \"Name\": \"solo\",\r\n    \"Description\": \"d\",\r\n", File.ReadAllText(Path.Combine(this.root, "global", "index.json")), StringComparison.Ordinal);

        var rendered = LoadText(registry, "solo");
        Assert.Contains("Tags: only\n", rendered, StringComparison.Ordinal);
        Assert.Contains("Chain: only\n", rendered, StringComparison.Ordinal);
        Assert.Contains($"Scripts: {Path.Combine(saved.Directory, "scripts", "one.py")}\n", rendered, StringComparison.Ordinal);
        Assert.Equal("Found 1 skill(s):\n- solo: d | tags: only | chain: only | entrypoint: run", SearchText(registry, "solo"));
        // 只有一项的逗号分隔列表也要保留。
        Assert.Equal($"Saved and indexed skill 'solo' at {saved.FilePath}.", SaveText(registry, "solo", "d", "i"));
        Assert.Equal($"Saved and indexed skill 'solo' at {saved.FilePath} (chain: single).", SaveText(registry, "solo", "d", "i", tags: "single", chain: "single"));
        Assert.Equal(["single"], registry.Skills.Single(s => s.Name == "solo").Tags);
        Assert.Equal("Found 1 skill(s):\n- solo: d | tags: single | chain: single", SearchText(registry, "solo"));

        // 替换第一个技能时保留它的位置。
        registry.SaveSkill("FIRST", "d2", "i2");
        Assert.Equal(["first", "solo"], registry.Skills.Select(s => s.Name));
        Assert.Equal("d2", registry.Skills[0].Description);
    }

    [Fact]
    public void Renderers_SkipEmptyLists_AndKeepSingleCharacterTexts()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "empty")).FullName;
        Directory.CreateDirectory(Path.Combine(directory, "scripts"));
        File.WriteAllText(Path.Combine(directory, "SKILL.md"), "---\nname: e\ndescription: x\nentrypoint: r\n---\nbody of e\n");
        var emptyLists = new SkillDefinition("e", "x", Path.Combine(directory, "SKILL.md"), directory, null, [], [], "r");
        var registry = new SkillRegistry([emptyLists, new SkillDefinition("b", new string('d', 241), "b.md", "b", null, null, ["c"])]);
        Assert.Equal($"# Skill: e\nDirectory: {directory}\nEntrypoint: r\n\n{SkillRegistry.ReadBody(emptyLists)}", LoadText(registry, "e").ReplaceLineEndings("\n"));
        Assert.Equal("Found 1 skill(s):\n- e: x | entrypoint: r", SearchText(registry, "e"));
        Assert.Equal(
            "Available indexed skills (use `search_skills` to filter or `load_skill` with the exact name to load full replay instructions):\n"
            + "- e: x\n- b: " + new string('d', 240) + "… (chain: c)",
            registry.BuildSystemPromptSection()!.ReplaceLineEndings("\n"));
        var one = new SkillRegistry([], null, Path.Combine(this.root, "g")).SaveSkill("one-char", "y", "body");
        Assert.EndsWith("\n- one-char: y", new SkillRegistry([one]).BuildSystemPromptSection()!.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        // 恰好 240 个字符的描述不加省略号。
        Assert.EndsWith("- exact: " + new string('d', 240), new SkillRegistry([new SkillDefinition("exact", new string('d', 240), "x.md", "x")]).BuildSystemPromptSection()!.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Frontmatter_Lists_KeepItemsThatOnlyEndWithABracket()
    {
        Assert.Equal(["a]"], Parse("---\nname: n\ntags: a]\n---\n").Tags);
        Assert.Equal("'it", SkillRegistry.UnquoteYaml("'it"));
    }

    [Fact]
    public void Frontmatter_IgnoresIndentedKeys_AndReadsEmptyQuotedValues_AsEmpty()
    {
        var skill = Parse("---\n name: indented\ndescription: \"\"\ncategory: ''\n---\n");
        Assert.Equal("fallback", skill.Name);
        // 空的带引号值读成空字符串；空的可选字段仍是 null。
        Assert.Equal("", skill.Description);
        Assert.Null(skill.Category);
        Assert.Equal("", SkillRegistry.UnquoteYaml("\"\""));
        Assert.Equal("", SkillRegistry.UnquoteYaml("''"));
    }

    [Fact]
    public void Frontmatter_UnterminatedArraysKeepTheirBracket_AndBlockListsMayEndTheFrontmatter()
    {
        Assert.Equal(["[a", "b"], Parse("---\nname: n\ntags: [a, b\n---\n").Tags);
        Assert.Equal(["x"], Parse("---\nname: a\ntags:\n  - x\n---\n").Tags);
        Assert.Equal(["y"], Parse("---\nname: a\nchain:\n  - y\n---\n").Chain);
        // 制表符缩进的块标量同样并入一行。
        Assert.Equal("first second", Parse("---\nname: tabs\ndescription: |\n\tfirst\n\tsecond\n---\n").Description);
    }

    [Fact]
    public void Search_WeightsEachField_Differently()
    {
        SkillDefinition S(string name, string description, string? category = null, string[]? tags = null, string[]? chain = null, string? entrypoint = null) =>
            new(name, description, name + ".md", name, category, tags, chain, entrypoint);
        var registry = new SkillRegistry([
            S("plain", "nothing at all", entrypoint: "token"),              // 入口命令 1
            S("desc", "token in description only"),                          // 描述 2
            S("chain", "nothing here", chain: ["token"]),                    // 链条 3
            S("tagged", "nothing here", tags: ["token"]),                    // 标签 4
            S("categorised", "nothing here", category: "token"),             // 类别 4
            S("contains-token", "nothing here"),                             // 名字包含 5
            S("token", "nothing here"),                                      // 名字完全匹配 10
        ]);
        Assert.Equal(["token", "contains-token", "categorised", "tagged", "chain", "desc", "plain"], registry.Search("token").Select(s => s.Name));
    }

    [Fact]
    public void Search_WeightsAreExact_AdjacentTotalsDecideTheOrder()
    {
        // 每个权重都要恰好是文档所说的数值：把“单个字段”与“几个更小字段之和恰好多 1 分”放在同一个注册表里比较。
        SkillDefinition S(string name, string description, string? category = null, string[]? tags = null, string[]? chain = null) =>
            new(name, description, name + ".md", name, category, tags, chain);
        string[] Order(params SkillDefinition[] skills) => new SkillRegistry(skills).Search("tok").Select(s => s.Name).ToArray();

        // 名字完全匹配 10：名字包含 5 + 类别 4 + 描述 2 = 11 排在前面；若权重是 11 则同分按名字排序，顺序反过来。
        Assert.Equal(["ztok-x", "tok"], Order(S("tok", "nothing here"), S("ztok-x", "tok", category: "tok")));
        // 名字包含 5：类别 4 + 描述 2 = 6 排在前面。
        Assert.Equal(["zzz", "atoken"], Order(S("atoken", "nothing here"), S("zzz", "tok", category: "tok")));
        // 描述 2：链条 3 排在前面。
        Assert.Equal(["zzz", "aaa"], Order(S("aaa", "tok"), S("zzz", "nothing here", chain: ["tok"])));
    }

    private static string LoadText(SkillRegistry registry, string name) =>
        registry.CreateLoadTool().InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = name }), CancellationToken.None).GetAwaiter().GetResult()!.ToString()!.ReplaceLineEndings("\n");

    private static string SearchText(SkillRegistry registry, string query) =>
        registry.CreateSearchTool().InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["query"] = query }), CancellationToken.None).GetAwaiter().GetResult()!.ToString()!.ReplaceLineEndings("\n");

    private static string SaveText(SkillRegistry registry, string name, string description, string instructions, string? tags = null, string? chain = null) =>
        registry.CreateSaveTool().InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = name, ["description"] = description, ["instructions"] = instructions, ["tags"] = tags, ["chain"] = chain }), CancellationToken.None).GetAwaiter().GetResult()!.ToString()!;

    [Fact]
    public void SaveSkill_OmitsOptionalFields_AndEscapesYaml()
    {
        var registry = new SkillRegistry([], null, Path.Combine(this.root, "global"));
        var saved = registry.SaveSkill("plain", "He said \"hi\" \\path", "body", tags: [" ", ""], chain: [], scriptFileName: "x.py");
        Assert.Null(saved.Tags);
        Assert.Null(saved.Chain);
        Assert.Null(saved.Category);
        Assert.Null(saved.Entrypoint);
        Assert.False(Directory.Exists(Path.Combine(saved.Directory, "scripts")));
        var text = File.ReadAllText(saved.FilePath).ReplaceLineEndings("\n");
        Assert.Equal("---\nname: plain\ndescription: \"He said \\\"hi\\\" \\\\path\"\n---\n\nbody\n", text);

        var contentOnly = registry.SaveSkill("content-only", "d", "body", scriptContent: "x");
        Assert.False(Directory.Exists(Path.Combine(contentOnly.Directory, "scripts")));
    }

    [Fact]
    public void SaveSkill_OverwritesAnExistingSkillInPlace()
    {
        var registry = new SkillRegistry([], null, Path.Combine(this.root, "global"));
        registry.SaveSkill("first", "d1", "i");
        registry.SaveSkill("dup", "d1", "i");
        var replaced = registry.SaveSkill("DUP", "d2", "i2", category: "c");
        Assert.Equal(["first", "dup"], registry.Skills.Select(s => s.Name));
        Assert.Equal("d2", registry.Skills[1].Description);
        Assert.Equal("i2", SkillRegistry.ReadBody(replaced));
        Assert.Equal("d2", Assert.Single(registry.Search("dup")).Description);
    }

    [Fact]
    public void WriteIndex_ListsOnlySkillsUnderTheRoot_SortedByCategoryThenName()
    {
        var project = Path.Combine(this.root, "project");
        var global = Path.Combine(this.root, "global");
        var registry = new SkillRegistry([], project, global);
        registry.SaveSkill("zeta", "d", "i", category: "media");
        registry.SaveSkill("Alpha", "d", "i", category: "data", scope: "project");
        registry.SaveSkill("beta", "d", "i", category: "Data");
        registry.SaveSkill("gamma", "d", "i", scope: "project");

        var indexPath = registry.WriteIndex(project);
        Assert.Equal(Path.Combine(project, "index.json"), indexPath);
        Assert.False(File.ReadAllBytes(indexPath).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        var entries = JsonSerializer.Deserialize<List<SkillIndexEntry>>(File.ReadAllText(indexPath))!;
        Assert.Equal(["gamma", "alpha"], entries.Select(e => e.Name));
        Assert.Equal([null, "data"], entries.Select(e => e.Category));
        Assert.Equal(Path.Combine(project, "alpha"), entries[1].Directory);
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - entries[0].UpdatedAtUtc).TotalSeconds) < 60);

        var globalIndex = JsonSerializer.Deserialize<List<SkillIndexEntry>>(File.ReadAllText(registry.WriteIndex(global)))!;
        Assert.Equal(["beta", "zeta"], globalIndex.Select(e => e.Name));

        var fresh = Path.Combine(this.root, "fresh");
        Assert.Equal(Path.Combine(fresh, "index.json"), new SkillRegistry([new SkillDefinition("s", "d", "s.md", fresh)]).WriteIndex(fresh));
        Assert.True(File.Exists(Path.Combine(fresh, "index.json")));
    }

    [Fact]
    public void BuildSystemPromptSection_FormatsEachSkill_AndTruncatesLongDescriptions()
    {
        Assert.Null(new SkillRegistry([]).BuildSystemPromptSection());

        var longDescription = new string('d', 300);
        var registry = new SkillRegistry([
            new SkillDefinition("b", longDescription, "b.md", "b", "media", ["t"], ["x", "y"], "cmd"),
            new SkillDefinition("a", "Multi\nline  ", "a.md", "a"),
            new SkillDefinition("c", "", "c.md", "c"),
        ]);
        Assert.Equal(
            "Available indexed skills (use `search_skills` to filter or `load_skill` with the exact name to load full replay instructions):\n"
            + "- b [media]: " + new string('d', 240) + "… (chain: x -> y)\n"
            + "- a: Multi line\n"
            + "- c",
            registry.BuildSystemPromptSection()!.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task LoadTool_ReportsMissingAndUnknownNames_AndRendersTheSkill()
    {
        var directory = Directory.CreateDirectory(Path.Combine(this.root, "skill")).FullName;
        var file = this.Write("skill/SKILL.md", "---\nname: skill\ndescription: d\ncategory: data\ntags: [a, b]\nchain: [x, y]\nentrypoint: cmd\n---\nBody line\n");
        this.Write("skill/scripts/z.sh", "");
        this.Write("skill/scripts/a.py", "");
        var other = this.Write("other/SKILL.md", "---\nname: other\ndescription: o\n---\nOther body\n");
        var registry = new SkillRegistry([ParseAt(file), ParseAt(other)], null, null);
        var load = registry.CreateLoadTool();

        Assert.Equal("Missing skill name. Available skills: skill, other", (await load.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = " " }), TestContext.Current.CancellationToken))?.ToString());
        Assert.Equal("Skill 'zzz' not found. Available skills: skill, other", (await load.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "zzz" }), TestContext.Current.CancellationToken))?.ToString());

        var text = (await load.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "SKILL" }), TestContext.Current.CancellationToken))!.ToString()!.ReplaceLineEndings("\n");
        Assert.Equal(
            $"# Skill: skill\nDirectory: {directory}\nCategory: data\nTags: a, b\nChain: x -> y\nEntrypoint: cmd\n"
            + $"Scripts: {Path.Combine(directory, "scripts", "a.py")}, {Path.Combine(directory, "scripts", "z.sh")}\n\nBody line",
            text);
        var plain = (await load.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "other" }), TestContext.Current.CancellationToken))!.ToString()!.ReplaceLineEndings("\n");
        Assert.Equal($"# Skill: other\nDirectory: {Path.GetDirectoryName(other)}\n\nOther body", plain);

        File.Delete(file);
        Assert.StartsWith("Failed to read skill 'skill': ", (await load.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["name"] = "skill" }), TestContext.Current.CancellationToken))!.ToString());
    }

    [Fact]
    public async Task SearchTool_RendersMatches_OrSaysNothingWasFound()
    {
        var registry = Scoring();
        var search = registry.CreateSearchTool();
        Assert.Equal("No matching skills found in the index.", (await search.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["query"] = "zzz" }), TestContext.Current.CancellationToken))?.ToString());
        Assert.Equal(
            "Found 2 skill(s):\n- pdf-to-md [data]: Convert PDF files | tags: pdf, convert | chain: extract | entrypoint: python run.py\n- report: Build pdf report",
            (await search.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["query"] = "pdf" }), TestContext.Current.CancellationToken))?.ToString()!.ReplaceLineEndings("\n"));
        Assert.Equal("Found 1 skill(s):\n- markdown-clean [pipeline]: Clean markdown tables | tags: md | chain: clean", (await search.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["tag"] = "md" }), TestContext.Current.CancellationToken))?.ToString()!.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task SaveTool_SplitsCommaSeparatedLists_AndDefaultsToGlobalScope()
    {
        var registry = new SkillRegistry([], Path.Combine(this.root, "project"), Path.Combine(this.root, "global"));
        var save = registry.CreateSaveTool();
        var result = (await save.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["name"] = "My Skill", ["description"] = "d", ["instructions"] = "i", ["category"] = "cat",
            ["tags"] = "a, b;c", ["chain"] = "x,y", ["entrypoint"] = "e", ["scope"] = " ",
        }), TestContext.Current.CancellationToken))!.ToString()!;
        Assert.Equal($"Saved and indexed skill 'my-skill' at {Path.Combine(this.root, "global", "my-skill", "SKILL.md")} (category: cat) (chain: x -> y).", result);

        var bare = (await save.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["name"] = "bare", ["description"] = "d", ["instructions"] = "i", ["tags"] = " ", ["chain"] = "",
        }), TestContext.Current.CancellationToken))!.ToString()!;
        Assert.Equal($"Saved and indexed skill 'bare' at {Path.Combine(this.root, "global", "bare", "SKILL.md")}.", bare);
        var saved = registry.Skills.Single(s => s.Name == "my-skill");
        Assert.Equal(["a", "b", "c"], saved.Tags);
        Assert.Equal(["x", "y"], saved.Chain);
        Assert.Null(registry.Skills.Single(s => s.Name == "bare").Tags);

        Assert.Equal(3, registry.CreateTools().Count);
        Assert.Equal(["load_skill", "search_skills", "save_skill"], registry.CreateTools().Select(tool => tool.Name));
    }
}
