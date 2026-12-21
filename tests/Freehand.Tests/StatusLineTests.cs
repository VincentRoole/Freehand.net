using System.Text.Json.Nodes;
using Freehand.Core;
using Xunit;

namespace Freehand.Tests;

/// <summary>个人状态行命令（官方 #739）：配置解析、首行输出、失败清空与空闲刷新。</summary>
public sealed class StatusLineTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-statusline-").FullName;
    private readonly string home;
    private readonly string? previousHome;

    public StatusLineTests()
    {
        this.home = Directory.CreateDirectory(Path.Combine(this.root, "home")).FullName;
        this.previousHome = Environment.GetEnvironmentVariable("FREEHAND_HOME");
        Environment.SetEnvironmentVariable("FREEHAND_HOME", this.home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FREEHAND_HOME", this.previousHome);
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Save(string json) => File.WriteAllText(Path.Combine(this.home, "config.json"), json);

    private static void WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            Thread.Sleep(20);
        }

        Assert.Fail($"条件在限定时间内未满足：{what}");
    }

    [Fact]
    public void Status_Line_Config_Parsing()
    {
        Assert.Null(UserHooks.StatusLine(this.home));

        this.Save("{\"status_line\": \"  echo hi  \"}");
        Assert.Equal(new StatusLineSpec("echo hi", UserHooks.DefaultFooterTimeoutSeconds, null), UserHooks.StatusLine(this.home));

        this.Save("{\"status_line\": {\"command\": \"line.py\", \"timeout_s\": 2.5, \"refresh_s\": 30}}");
        Assert.Equal(new StatusLineSpec("line.py", 2.5, 30.0), UserHooks.StatusLine(this.home));

        this.Save("{\"status_line\": {\"command\": \"   \"}}");
        Assert.Null(UserHooks.StatusLine(this.home));

        this.Save("{\"status_line\": {\"command\": \"echo ok\", \"timeout_s\": \"bad\", \"refresh_s\": -5}}");
        Assert.Equal(new StatusLineSpec("echo ok", UserHooks.DefaultFooterTimeoutSeconds, null), UserHooks.StatusLine(this.home));

        // 会话自己的 config.json 里布尔含义的 status_line 不是命令
        this.Save("{\"status_line\": true}");
        Assert.Null(UserHooks.StatusLine(this.home));

        // footer_command 保持兼容（#27 给它起的名字）
        this.Save("{\"status_line\": null, \"footer_command\": {\"command\": \"echo legacy\", \"timeout_s\": 1.0}}");
        Assert.Equal(new StatusLineSpec("echo legacy", 1.0, null), UserHooks.StatusLine(this.home));

        // 配置损坏时安静地当作没有
        this.Save("{broken");
        Assert.Null(UserHooks.StatusLine(this.home));
    }

    [Theory]
    [InlineData("status_line", "0.001", 1.0)]
    [InlineData("status_line", "0", 0.0)]
    [InlineData("footer_command", "0.001", 1.0)]
    [InlineData("footer_command", "-1", 0.0)]
    [InlineData("status_line", "2.5", 2.5)]
    public void Periodic_Status_Refresh_Has_A_One_Second_Floor(string key, string raw, double expected)
    {
        this.Save($"{{\"{key}\": {{\"command\": \"echo ok\", \"refresh_s\": {raw}}}}}");
        var spec = UserHooks.StatusLine(this.home);
        Assert.NotNull(spec);
        Assert.Equal(expected > 0 ? expected : (double?)null, spec!.RefreshSeconds);
    }

    [Fact]
    public void Status_Line_Takes_The_First_Line_And_Clears_On_Error_Or_Timeout()
    {
        var payloadPath = Path.Combine(this.root, "payload.txt");
        this.Save("{\"status_line\": {\"command\": \"echo m=gpt tok=1234& echo second-line-ignored\", \"timeout_s\": 2.5}}");
        var updates = 0;
        var runner = new StatusLineRunner(
            () => new JsonObject { ["model"] = "gpt-6.1-sol", ["last_context_tokens"] = 1234 },
            this.root,
            onUpdate: () => updates++);
        try
        {
            var t0 = DateTime.UtcNow;
            runner.Trigger();
            Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 300, "trigger 不会等待命令本身");
            WaitUntil(() => runner.Line() == "m=gpt tok=1234", "初始状态行");
            WaitUntil(() => updates >= 1, "重画回调被调用");

            // 负载（JSON）确实送到了命令的 stdin；该命令不打到 stdout，状态行为空
            this.Save("{\"status_line\": {\"command\": \"powershell -NoProfile -Command \\\"$input | Out-File -Encoding utf8 payload.txt\\\"\", \"timeout_s\": 8}}");
            runner.Trigger();
            string? payload = null;
            WaitUntil(() =>
            {
                try
                {
                    payload = File.ReadAllText(payloadPath);
                    return payload.Contains("last_context_tokens");
                }
                catch (IOException)
                {
                    return false;                    // 命令还在写这个文件
                }
            }, "负载到达命令");
            Assert.Contains("\"last_context_tokens\":1234", payload);
            WaitUntil(() => runner.Line() is null, "没有输出时状态行为空");

            // 非零退出 → 清空
            this.Save("{\"status_line\": \"exit 2\"}");
            runner.Trigger();
            WaitUntil(() => runner.Line() is null, "非零退出后清空");

            // 恢复
            this.Save("{\"status_line\": {\"command\": \"echo m=gpt tok=1234& echo second-line-ignored\", \"timeout_s\": 2.5}}");
            runner.Trigger();
            WaitUntil(() => runner.Line() == "m=gpt tok=1234", "恢复状态行");

            // 超时 → 清空（命令还在跑也不等它）
            this.Save("{\"status_line\": {\"command\": \"ping -n 6 127.0.0.1 > nul\", \"timeout_s\": 0.2}}");
            t0 = DateTime.UtcNow;
            runner.Trigger();
            Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 300, "trigger 不会等待慢命令");
            WaitUntil(() => runner.Line() is null, "超时后清空");

            // 空输出 → 保持没有
            this.Save("{\"status_line\": \"echo.\"}");
            runner.Trigger();
            Thread.Sleep(400);
            Assert.Null(runner.Line());
        }
        finally
        {
            runner.Close();
        }
    }

    [Fact]
    public void Refreshes_While_Idle_And_Waits_While_Busy()
    {
        var busy = false;
        this.Save("{\"status_line\": {\"command\": \"echo t-%TIME%\", \"refresh_s\": 0.05}}");
        var runner = new StatusLineRunner(() => new JsonObject(), this.root, idle: () => !busy);
        try
        {
            runner.Trigger();
            WaitUntil(() => runner.Line() is not null, "第一行");
            var first = runner.Line();
            busy = true;
            Thread.Sleep(1300);                    // 超过最小的刷新周期（1 秒）：回合进行中不刷新
            Assert.Equal(first, runner.Line());
            busy = false;
            WaitUntil(() => runner.Line() != first, "回合结束后刷新");
        }
        finally
        {
            runner.Close();
        }
    }
}
