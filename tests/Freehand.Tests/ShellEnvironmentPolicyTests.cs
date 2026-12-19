using System.Diagnostics;
using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>环境策略的解析（每个键的合法与非法写法）、过滤（继承、密钥样变量、放行、排除、只保留、附加）与写回。</summary>
public sealed class ShellEnvironmentPolicyTests
{
    private static Dictionary<string, string> Environment => new()
    {
        ["PATH"] = "/bin", ["HOME"] = "/home/u", ["OPENAI_API_KEY"] = "secret", ["MY_TOKEN"] = "t", ["PASSWORD"] = "p",
        ["My_Credential"] = "c", ["APP_VAR"] = "v", ["OTHER"] = "o", ["FREEHAND_SESSION"] = "s1", ["LC_ALL"] = "C",
    };

    private static ShellEnvironmentPolicy Parse(string json) =>
        ShellEnvironmentPolicy.Parse(JsonNode.Parse(json)!)!;

    private static string[] Keys(Dictionary<string, string> environment) =>
        environment.Keys.Order(StringComparer.Ordinal).ToArray();

    private static string ParseError(string json) =>
        Assert.Throws<InvalidOperationException>(() => ShellEnvironmentPolicy.Parse(JsonNode.Parse(json)!)).Message;

    [Fact]
    public void Parse_NullAndEmptyObject_MeanNotConfigured()
    {
        Assert.Null(ShellEnvironmentPolicy.Parse(null));
        Assert.Null(ShellEnvironmentPolicy.Parse(JsonNode.Parse("{}")));
        Assert.Equal("all", Parse("""{"allow":"X"}""").Inherit);
        Assert.Equal("all", Parse("""{"inherit":null}""").Inherit);
    }

    [Fact]
    public void Parse_Inherit_AcceptsAllCoreNone_InAnyCase_AndRejectsOtherValues()
    {
        Assert.Equal("all", Parse("""{"inherit":" ALL "}""").Inherit);
        Assert.Equal("core", Parse("""{"inherit":"Core"}""").Inherit);
        Assert.Equal("none", Parse("""{"inherit":"none"}""").Inherit);
        Assert.Equal("all", Parse("""{"inherit":"   "}""").Inherit);
        Assert.Equal("shell_environment_policy.inherit must be all, core or none", ParseError("""{"inherit":"everything"}"""));
        Assert.Equal("shell_environment_policy.inherit must be all, core or none", ParseError("""{"inherit":1}"""));
    }

    [Fact]
    public void Parse_IgnoreDefaultExcludes_AcceptsBoolOrBoolText()
    {
        Assert.False(Parse("""{"ignore_default_excludes":false}""").IgnoreDefaultExcludes);
        Assert.True(Parse("""{"ignore_default_excludes":true}""").IgnoreDefaultExcludes);
        Assert.True(Parse("""{"ignore_default_excludes":" true "}""").IgnoreDefaultExcludes);
        Assert.False(Parse("""{"ignore_default_excludes":"False"}""").IgnoreDefaultExcludes);
        Assert.Equal("shell_environment_policy.ignore_default_excludes must be true or false", ParseError("""{"ignore_default_excludes":"maybe"}"""));
        Assert.Equal("shell_environment_policy.ignore_default_excludes must be true or false", ParseError("""{"ignore_default_excludes":1}"""));
    }

    [Fact]
    public void Parse_NameLists_AcceptSingleNameOrArray_RejectAnythingElse()
    {
        var policy = Parse("""{"allow":"MY_KEY","exclude":["A_*","B?"],"include_only":["PATH","HOME"]}""");
        Assert.Equal(["MY_KEY"], policy.Allow);
        Assert.Equal(["A_*", "B?"], policy.Exclude);
        Assert.Equal(["PATH", "HOME"], policy.IncludeOnly);
        Assert.Equal([], Parse("""{"allow":[]}""").Allow);

        foreach (var key in new[] { "allow", "exclude", "include_only" })
        {
            Assert.Equal($"shell_environment_policy.{key} must be a variable name or an array of names", ParseError($$"""{"{{key}}":"  "}"""));
            Assert.Equal($"shell_environment_policy.{key} must be a variable name or an array of names", ParseError($$"""{"{{key}}":["A",1]}"""));
            Assert.Equal($"shell_environment_policy.{key} must be a variable name or an array of names", ParseError($$"""{"{{key}}":{"A":"B"}""" + "}"));
            Assert.Equal($"shell_environment_policy.{key} must be a variable name or an array of names", ParseError($$"""{"{{key}}":1}"""));
        }
    }

    [Fact]
    public void Parse_Set_AcceptsStringsBoolsAndNumbers_SkipsNulls_RejectsEmptyNamesAndNonObjects()
    {
        var set = Parse("""{"set":{"A":"1","B":true,"C":false,"D":1.5,"E":null}}""").Set;
        Assert.Equal(["A", "B", "C", "D"], set.Keys.Order());
        Assert.Equal(("1", "True", "False", "1.5"), (set["A"], set["B"], set["C"], set["D"]));
        Assert.Empty(Parse("""{"set":{}}""").Set);
        Assert.Equal("shell_environment_policy.set must be a JSON object of variables", ParseError("""{"set":[]}"""));
        // 显式 null 表示“未设置”，空键名被拒绝。
        Assert.Empty(Parse("""{"set":{"A":null}}""").Set);
        Assert.Equal("shell_environment_policy.set uses variable names as keys", ParseError("""{"set":{"":"1"}}"""));
    }

    [Fact]
    public void Parse_RejectsUnknownSettings_AndNonObject()
    {
        Assert.Equal("shell_environment_policy must be a JSON object", ParseError("[]"));
        Assert.Equal("shell_environment_policy must be a JSON object", ParseError("\"all\""));
        Assert.Equal("unknown shell_environment_policy setting", ParseError("""{"inherit":"all","extra":1}"""));
    }

    [Fact]
    public void Apply_InheritNoneCoreAll()
    {
        var all = new ShellEnvironmentPolicy().Apply(Environment);
        Assert.Equal(["APP_VAR", "FREEHAND_SESSION", "HOME", "LC_ALL", "OTHER", "PATH"], Keys(all));
        Assert.Equal("v", all["APP_VAR"]);

        var core = new ShellEnvironmentPolicy { Inherit = "core" }.Apply(Environment);
        Assert.Equal(["FREEHAND_SESSION", "HOME", "LC_ALL", "PATH"], Keys(core));

        var none = new ShellEnvironmentPolicy { Inherit = "none", Set = new Dictionary<string, string> { ["FIXED"] = "yes" } }.Apply(Environment);
        Assert.Equal("yes", Assert.Single(none).Value);

        // 不移除名字像密钥的变量时，全部继承。
        var everything = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true }.Apply(Environment);
        Assert.Equal(10, everything.Count);
        Assert.Equal("secret", everything["OPENAI_API_KEY"]);
    }

    [Fact]
    public void Apply_DefaultExcludes_IsCaseInsensitive_AndAllowRestoresOneName()
    {
        var filtered = new ShellEnvironmentPolicy { Allow = ["my_token"] }.Apply(Environment);
        Assert.DoesNotContain("OPENAI_API_KEY", filtered.Keys);
        Assert.DoesNotContain("PASSWORD", filtered.Keys);
        Assert.DoesNotContain("My_Credential", filtered.Keys);
        Assert.Equal("t", filtered["my_token"]);

        // 排除列表与默认排除是叠加的；allow 对两者都生效。
        var excluded = new ShellEnvironmentPolicy { Exclude = ["APP_*"], Allow = ["APP_VAR"] }.Apply(Environment);
        Assert.Contains("APP_VAR", excluded.Keys);
        Assert.DoesNotContain("OPENAI_API_KEY", excluded.Keys);

        // 没有任何排除时不放行也没有副作用。
        var nothing = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = [] }.Apply(Environment);
        Assert.Equal(10, nothing.Count);
    }

    [Fact]
    public void Apply_GlobPatterns_CoverStarQuestionAndBrackets()
    {
        Dictionary<string, string> env = new() { ["ABXD"] = "1", ["ABYD"] = "2", ["ABZD"] = "3", ["AB[CD"] = "4", ["X"] = "5", ["abc"] = "6" };

        var bracket = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["AB[XY]D"] }.Apply(env);
        Assert.Equal(["ABZD", "AB[CD", "X", "abc"], Keys(bracket));
        var negated = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["AB[!Z]D"] }.Apply(env);
        Assert.Equal(["ABZD", "AB[CD", "X", "abc"], Keys(negated));
        // 没有闭合的方括号按字面处理。
        var unterminated = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["AB[CD"] }.Apply(env);
        Assert.Equal(["ABXD", "ABYD", "ABZD", "X", "abc"], Keys(unterminated));
        var question = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["AB?D"] }.Apply(env);
        Assert.Equal(["AB[CD", "X", "abc"], Keys(question));
        // 大小写不敏感。
        var insensitive = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["x"] }.Apply(env);
        Assert.DoesNotContain("X", insensitive.Keys);

        var only = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, IncludeOnly = ["AB*D", "x"] }.Apply(env);
        Assert.Equal(["ABXD", "ABYD", "ABZD", "AB[CD", "X"], Keys(only));

        // 模式可以以方括号开头，也可以有多个字符组。
        Dictionary<string, string> pairs = new() { ["AC"] = "1", ["BD"] = "2", ["AB"] = "3", ["AB]"] = "4" };
        var groups = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["[AB][CD]", "[AB]"] }.Apply(pairs);
        Assert.Equal(["AB", "AB]"], Keys(groups));

        // 空的字符组写不出合法的正则：目前抛出 ArgumentException（不是友好的配置错误）。
        var empty = new ShellEnvironmentPolicy { IgnoreDefaultExcludes = true, Exclude = ["[]"] };
        Assert.ThrowsAny<ArgumentException>(() => empty.Apply(pairs));
    }

    [Fact]
    public void Apply_SetWinsOverInheritance_AndIsNotFiltered()
    {
        var policy = new ShellEnvironmentPolicy
        {
            Inherit = "none",
            Set = new Dictionary<string, string> { ["MY_TOKEN"] = "kept", ["PATH"] = "/override" },
        };
        var result = policy.Apply(Environment);
        Assert.Equal("kept", result["MY_TOKEN"]);
        Assert.Equal("/override", result["PATH"]);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Capture_AndReplace_RoundTripTheProcessEnvironment()
    {
        var info = new ProcessStartInfo("x");
        info.Environment["A"] = "1";
        info.Environment["B"] = null;
        info.Environment.Remove("PATH");

        var captured = ShellEnvironmentPolicy.Capture(info);
        Assert.Equal("1", captured["A"]);
        Assert.False(captured.ContainsKey("B"));
        Assert.False(captured.ContainsKey("PATH"));

        ShellEnvironmentPolicy.Replace(info, new Dictionary<string, string> { ["ONLY"] = "yes" });
        Assert.Equal(["ONLY"], info.Environment.Keys);
        Assert.Equal("yes", info.Environment["ONLY"]);
    }

    [Fact]
    public void ToJson_WritesOnlyWhatIsSet()
    {
        var empty = new ShellEnvironmentPolicy().ToJson();
        Assert.Equal("""{"inherit":"all","ignore_default_excludes":false}""", empty.ToJsonString());

        var full = new ShellEnvironmentPolicy
        {
            Inherit = "core",
            IgnoreDefaultExcludes = true,
            Allow = ["A"],
            Exclude = ["B*"],
            IncludeOnly = ["C"],
            Set = new Dictionary<string, string> { ["D"] = "1" },
        };
        Assert.Equal(
            """{"inherit":"core","ignore_default_excludes":true,"allow":["A"],"exclude":["B*"],"include_only":["C"],"set":{"D":"1"}}""",
            full.ToJson().ToJsonString());
        var reparsed = ShellEnvironmentPolicy.Parse(full.ToJson());
        Assert.Equal(full.ToJson().ToJsonString(), reparsed!.ToJson().ToJsonString());
    }
}
