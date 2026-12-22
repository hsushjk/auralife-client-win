using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace AuraLife.Windows;

// 无界面自检（--probe <结果.json>）：给无交互桌面的 CI/会话做协议层冒烟。
// 覆盖：登录 / 取票 / SSE 连接 / 消息与 typing 事件 / rotate / 断线重连 / 会话失效 / 离线退出登录。
public static class SelfTest
{
    public static async Task RunAsync(string[] args)
    {
        string Arg(string name, string def = "")
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }

        var outPath = Arg("--probe");
        var baseUrl = Arg("--base", "http://127.0.0.1:2332").TrimEnd('/');
        var token = Arg("--token");
        var user = Arg("--user");
        var pass = Arg("--pass");
        var ctl = Arg("--ctl").TrimEnd('/');
        var chatId = Arg("--chat", "owner");
        var kill = args.Contains("--kill");

        var steps = new JsonArray();
        var events = new ConcurrentQueue<string>();
        var notes = new List<string>();
        var started = Stopwatch.StartNew();

        void Step(string name, bool ok, long ms, string detail)
        {
            steps.Add(new JsonObject
            {
                ["name"] = name,
                ["ok"] = ok,
                ["ms"] = ms,
                ["detail"] = detail,
            });
            notes.Add($"[{(ok ? "PASS" : "FAIL")}] {name} ({ms}ms) {detail}");
        }

        async Task<T> Timed<T>(string name, Func<Task<T>> fn, Func<T, (bool, string)> check)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var r = await fn();
                var (ok, detail) = check(r);
                Step(name, ok, sw.ElapsedMilliseconds, detail);
                return r;
            }
            catch (Exception ex)
            {
                Step(name, false, sw.ElapsedMilliseconds, ex.GetType().Name + ": " + ex.Message);
                throw;
            }
        }

        Api? api = null;
        CancellationTokenSource? cts = null;
        Task? streamTask = null;
        try
        {
            api = new Api(baseUrl);
            if (token.Length == 0)
            {
                var lr = await Timed("login", () => api.Login(user, pass), r =>
                    (Bool(r["ok"]), Str(r["reason"] ?? r["token"])));
                token = Str(lr["token"]);
            }
            api.Token = token;
            notes.Add("base=" + baseUrl + " token=" + (token.Length > 8 ? token[..8] + "…" : token));

            await Timed("state", () => api.State(), r =>
                (Bool(r["ok"]) && Str(r["version"]).Length > 0,
                    "version=" + Str(r["version"]) + " role=" + Str(r["me"] is JsonObject me ? me["role"] : null)));

            var ticket = await Timed("stream-ticket", () => api.StreamTicketAsync(CancellationToken.None),
                t => (t is { Length: > 0 }, "legacy=" + api.LegacyStream + " ticket=" + (t is null ? "null" : "yes")));

            var msgCount = 0;
            var typingCount = 0;
            var rotateCount = 0;
            var opens = 0;
            var disconnected = 0;
            var firstOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRotate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cts = new CancellationTokenSource();
            var ct = cts.Token;

            streamTask = Task.Run(async () =>
            {
                var retry = 0;
                while (!ct.IsCancellationRequested)
                {
                    var t = ticket;
                    try
                    {
                        if (t is null || (kill && disconnected > 0))
                        {
                            // 重连必须重新取票（ticket 一次性）
                            t = await api.StreamTicketAsync(ct);
                            events.Enqueue("reticket:" + (t is null ? "null" : "ok"));
                        }
                        await api.StreamAsync(t,
                            m => { Interlocked.Increment(ref msgCount); events.Enqueue("message:" + m.Id + ":" + m.Who + ":" + m.Kind); },
                            () =>
                            {
                                var n = Interlocked.Increment(ref opens);
                                events.Enqueue("open#" + n);
                                firstOpen.TrySetResult(true);
                                if (n >= 2) secondOpen.TrySetResult(true);
                                retry = 0;
                            },
                            ct,
                            onTyping: on => { Interlocked.Increment(ref typingCount); events.Enqueue("typing:" + on); },
                            onRotate: () => { Interlocked.Increment(ref rotateCount); events.Enqueue("rotate"); firstRotate.TrySetResult(true); },
                            chatId: chatId);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref disconnected);
                        events.Enqueue("stream-error:" + ex.GetType().Name + ":" + ex.Message);
                    }
                    retry = Math.Min(5, retry + 1);
                    try { await Task.Delay(Math.Min(30000, 1000 * (int)Math.Pow(2, retry)), ct); }
                    catch { break; }
                }
            });

            var opened = await Task.WhenAny(firstOpen.Task, Task.Delay(10000)) == firstOpen.Task;
            Step("sse-open", opened, started.ElapsedMilliseconds, "open=" + opens + " disconnect=" + disconnected);

            if (opened)
            {
                var sw = Stopwatch.StartNew();
                var sent = await api.SendText("probe-" + DateTime.Now.ToString("HHmmss"));
                Step("send-message", Bool(sent["ok"]), sw.ElapsedMilliseconds, Str(sent["reason"]));
                await Task.Delay(1500);
                Step("sse-message", msgCount > 0, 1500, "msg=" + msgCount);

                // v1.91.78 引用：发带 quote 的消息，验证回读快照 + locate（含未命中）
                sw.Restart();
                var lastPage = await api.MessagesPage("last");
                Msg? quoted = null;
                foreach (var m in lastPage.Messages)
                    if (m.Who == "user" && m.Id.Length >= 6) quoted = m;
                if (quoted is null)
                {
                    Step("quote-send", false, sw.ElapsedMilliseconds, "没有可引用的本地消息");
                }
                else
                {
                    var snapText = quoted.Text.Trim().Length > 0 ? quoted.Text.Trim() : "引用测试";
                    var snap = new QuoteRef(quoted.Id, "user", snapText, quoted.T, quoted.Kind);
                    var qs = await api.SendText("probe-quote-" + DateTime.Now.ToString("HHmmss"), Api.QuoteToJson(snap));
                    Step("quote-send", Bool(qs["ok"]), sw.ElapsedMilliseconds,
                        "id=" + quoted.Id[..Math.Min(8, quoted.Id.Length)] + " reason=" + Str(qs["reason"]));

                    sw.Restart();
                    var page2 = await api.MessagesPage("last");
                    QuoteRef? round = null;
                    foreach (var m in page2.Messages)
                        if (m.Quote is not null && m.Quote.Id == quoted.Id) round = m.Quote;
                    Step("quote-roundtrip", round is not null, sw.ElapsedMilliseconds,
                        round is null ? "quote=none" : "who=" + round.Who + " text=" + round.Text + " at=" + round.At);

                    sw.Restart();
                    var loc = await api.Locate(quoted.Id);
                    Step("quote-locate", loc.Message is not null && loc.Message.Id == quoted.Id, sw.ElapsedMilliseconds,
                        "id=" + quoted.Id + " reason=" + loc.Reason);

                    sw.Restart();
                    var prefix = quoted.Id.Length >= 8 ? quoted.Id[..8] : quoted.Id;
                    var locPre = await api.Locate(prefix);
                    Step("quote-locate-prefix", locPre.Message is not null && locPre.Message.Id == quoted.Id,
                        sw.ElapsedMilliseconds,
                        "prefix=" + prefix + " id=" + (locPre.Message is null ? "none" : locPre.Message.Id) + " reason=" + locPre.Reason);

                    sw.Restart();
                    var miss = await api.Locate("00000000-0000-0000-0000-000000000000");
                    Step("quote-locate-missing", miss.Message is null && miss.Reason.Length > 0, sw.ElapsedMilliseconds,
                        "reason=" + miss.Reason + " unsupported=" + miss.Unsupported);
                }

                sw.Restart();
                await api.Typing(true); // 同时验证发送端接口不报错
                if (ctl.Length > 0)
                {
                    await PostJson(ctl + "/emit", new JsonObject
                    {
                        ["type"] = "typing",
                        ["payload"] = new JsonObject { ["chatId"] = chatId, ["on"] = true },
                    });
                }
                await Task.Delay(800);
                Step("sse-typing", typingCount > 0, 800, "typing=" + typingCount);
                await api.Typing(false);
            }

            if (ctl.Length > 0)
            {
                var before = await api.Get("api/messages?file=last");
                var sw = Stopwatch.StartNew();
                var body = new JsonObject
                {
                    ["type"] = "rotate",
                    ["payload"] = new JsonObject
                    {
                        ["chatId"] = chatId,
                        ["at"] = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                        ["tokens"] = 12000,
                        ["window"] = 200000,
                        ["ratio"] = 0.06,
                        ["source"] = "platform",
                    },
                };
                await PostJson(ctl + "/emit", body);
                var rotated = await Task.WhenAny(firstRotate.Task, Task.Delay(5000)) == firstRotate.Task;
                Step("sse-rotate", rotated, sw.ElapsedMilliseconds, "rotate=" + rotateCount);

                sw.Restart();
                var after = await api.Get("api/messages?file=last");
                Step("rotate-keeps-history", CountMsgs(after) >= CountMsgs(before),
                    sw.ElapsedMilliseconds,
                    $"before={CountMsgs(before)} after={CountMsgs(after)}");

                if (kill)
                {
                    sw.Restart();
                    await PostJson(ctl + "/shutdown", new JsonObject());
                    var dead = await WaitFor(() => disconnected > 0, 15000);
                    Step("server-kill-disconnect", dead, sw.ElapsedMilliseconds, "disconnect=" + disconnected);

                    // 外部脚本会在几秒后拉起同一个数据目录的服务端；这里等它重连
                    var reSw = Stopwatch.StartNew();
                    var back = await WaitFor(() => secondOpen.Task.IsCompleted, 45000);
                    Step("reconnect", back, reSw.ElapsedMilliseconds, "opens=" + opens + " reticket events=" +
                        string.Join(",", events.Where(e => e.StartsWith("reticket"))));
                    if (back)
                    {
                        var cSw = Stopwatch.StartNew();
                        var catchup = await api.Get("api/messages?file=last");
                        Step("reconnect-catchup", Bool(catchup["ok"]), cSw.ElapsedMilliseconds,
                            "ok=" + Bool(catchup["ok"]) + " msgs=" + CountMsgs(catchup));
                    }
                }
            }

            // 会话失效：坏 token 调 REST 返回 200 + reason 没登录，也应触发 SessionExpired
            var expiredFired = 0;
            var bad = new Api(baseUrl) { Token = "invalid-token-probe" };
            bad.SessionExpired += () => Interlocked.Increment(ref expiredFired);
            var sw2 = Stopwatch.StartNew();
            var badRes = await bad.Get("api/life");
            await Task.Delay(300);
            Step("session-expired", !Bool(badRes["ok"]) && expiredFired > 0, sw2.ElapsedMilliseconds,
                "ok=" + Bool(badRes["ok"]) + " reason=" + Str(badRes["reason"] ?? badRes["message"]) + " fired=" + expiredFired);
            bad.Dispose();

            // 离线退出登录：连不上时 Api.Logout(4s) 不应耗满超时时长；UI 侧 DoLogout 是本地优先、不 await
            var off = new Api("http://127.0.0.1:9") { Token = token };
            sw2.Restart();
            var offRes = await off.Logout(TimeSpan.FromSeconds(4));
            Step("offline-logout", sw2.ElapsedMilliseconds < 3000, sw2.ElapsedMilliseconds,
                "ok=" + Bool(offRes["ok"]) + " reason=" + Str(offRes["reason"]));
            off.Dispose();
        }
        catch (Exception ex)
        {
            notes.Add("[FATAL] " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { cts?.Cancel(); } catch { }
            try { if (streamTask is not null) await Task.WhenAny(streamTask, Task.Delay(1500)); } catch { }
            api?.Dispose();
        }

        var root = new JsonObject
        {
            ["ok"] = steps.Count > 0 && steps.All(n =>
                n is JsonObject o && o["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b),
            ["totalMs"] = started.ElapsedMilliseconds,
            ["steps"] = steps,
            ["notes"] = new JsonArray(notes.Select(n => (JsonNode)n).ToArray()),
            ["events"] = new JsonArray(events.Select(e => (JsonNode)e).ToArray()),
        };
        var text = root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        try { await File.WriteAllTextAsync(outPath, text, new UTF8Encoding(false)); } catch { }
        Console.WriteLine(text);
    }

    private static async Task<bool> WaitFor(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            await Task.Delay(200);
        }
        return cond();
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static async Task PostJson(string url, JsonObject body)
    {
        using var res = await Http.PostAsync(url,
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    private static int CountMsgs(JsonObject r) => (r["messages"] as JsonArray)?.Count ?? 0;

    private static bool Bool(JsonNode? n)
    {
        try { return n is not null && n.GetValue<bool>(); }
        catch { return false; }
    }

    private static string Str(JsonNode? n)
    {
        try { return n?.GetValue<string>() ?? ""; }
        catch { return n?.ToString() ?? ""; }
    }
}