using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace AuraLife.Windows;

public sealed record Msg(
    string Id, string Who, string Text, string Kind, long T,
    string Sticker, string Name, string Caption, string Voice, int Dur, string Heard, string Image, string ImageMime,
    string MediaId = "", string MediaMime = "", bool MediaExpired = false,
    string Uid = "", string FileName = "", long Bytes = 0,
    // 1.91.78 起消息可带引用快照；服务端只认 id+text 非空，其余字段供客户端显示
    QuoteRef? Quote = null);

// 引用快照（pendingQuote 形状照 web）：id 用字符串，at 用消息时间戳
public sealed record QuoteRef(string Id, string Who, string Text, long At, string Kind);

// locate 结果：消息为空时用 Reason 提示；Unsupported=旧服务端不认识这个接口
public sealed record LocateResult(Msg? Message, string Reason, bool Unsupported);

public sealed record Page(List<Msg> Messages, long OldestAt, bool HasMore, int FileIndex, int FileTotal);

// 取票失败（网络/服务端拒绝），与「连接断了」分开提示。
public sealed class StreamTicketException : Exception
{
    public StreamTicketException(string reason) : base(reason) { }
}

public sealed class Api : IDisposable
{
    public string Base { get; }
    public string Token { get; set; } = "";

    // 服务端版本（api/state.version），决定 SSE 走票据还是老 ?token=。
    public string ServerVersion { get; set; } = "";
    // true = 老服务端，没有 /api/stream-ticket，退回 ?token=。
    public bool LegacyStream { get; set; }
    // SSE 读超时：服务端 25s 一次心跳，60s 没数据判定假死。
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    // 会话失效（401 或 200+{ok:false,reason:'没登录'}）只通知一次，避免刷屏。
    public event Action? SessionExpired;
    private int _sessionNotified;

    public void ResetSessionNotified() => Interlocked.Exchange(ref _sessionNotified, 0);

    private void NoteSessionExpired()
    {
        if (Interlocked.Exchange(ref _sessionNotified, 1) == 0) SessionExpired?.Invoke();
    }

    // 三档超时：普通 20s、慢接口 180s、SSE 无限。
    private readonly HttpClient _http;
    private readonly HttpClient _slow;
    private readonly HttpClient _stream;

    // insecure=true 时忽略证书错误（仅用户明确信任自签证书后）。
    public Api(string baseUrl, bool insecure = false)
    {
        Base = baseUrl.TrimEnd('/');
        _http = Make(insecure, TimeSpan.FromSeconds(20));
        _slow = Make(insecure, TimeSpan.FromSeconds(180));
        _stream = Make(insecure, Timeout.InfiniteTimeSpan);
    }

    private static HttpClient Make(bool insecure, TimeSpan timeout)
    {
        var handler = new HttpClientHandler();
        if (insecure) handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        return new HttpClient(handler) { Timeout = timeout };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> AcceptedCerts = new();

    public static bool IsCertAccepted(string key) => AcceptedCerts.ContainsKey(key);

    public static void AcceptCert(string key, string fingerprint) => AcceptedCerts[key] = fingerprint;

    public static string? FingerprintOf(X509Certificate2 cert)
    {
        try
        {
            var sha = SHA256.HashData(cert.GetRawCertData());
            return string.Join(":", sha.Select(b => b.ToString("X2")));
        }
        catch { return null; }
    }

    // 从校验回调获取证书并计算指纹；失败返回 null。
    public static async Task<string?> CaptureFingerprintAsync(string url)
    {
        try
        {
            X509Certificate2? got = null;
            var handler = new HttpClientHandler();
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) => { got = cert; return true; };
            using var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            using var res = await c.SendAsync(new HttpRequestMessage(HttpMethod.Get, url));
            await res.Content.ReadAsByteArrayAsync();
            return got is null ? null : FingerprintOf(got);
        }
        catch { return null; }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, JsonNode? body = null)
    {
        var r = new HttpRequestMessage(m, Base + "/" + path.TrimStart('/'));
        if (Token.Length > 0) r.Headers.Add("Authorization", "Bearer " + Token);
        if (body is not null) r.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return r;
    }

    private async Task<JsonObject> Send(HttpClient client, HttpMethod m, string path, JsonNode? body, CancellationToken ct)
    {
        try
        {
            using var res = await client.SendAsync(Req(m, path, body), ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            // /api/stream、/api/media 之外，真正的 401 也代表会话失效
            if ((int)res.StatusCode == 401) NoteSessionExpired();
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject { ["ok"] = res.IsSuccessStatusCode };
            JsonObject parsed;
            try { parsed = JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["ok"] = false }; }
            catch { return new JsonObject { ["ok"] = false, ["reason"] = "服务端返回了非 JSON 内容" }; }
            // 新服务端未登录时返回 200 + {ok:false,reason:'没登录'}，同样按会话失效处理
            if (!Ok(parsed) && ReasonOf(parsed).Contains("没登录")) NoteSessionExpired();
            return parsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new JsonObject { ["ok"] = false, ["reason"] = "服务端响应超时" };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["reason"] = ex.Message };
        }
    }

    private Task<JsonObject> Call(HttpMethod m, string path, JsonNode? body = null, CancellationToken ct = default) =>
        Send(_http, m, path, body, ct);

    private Task<JsonObject> CallSlow(HttpMethod m, string path, JsonNode? body = null) =>
        Send(_slow, m, path, body, CancellationToken.None);

    public Task<JsonObject> Get(string path, CancellationToken ct = default) => Call(HttpMethod.Get, path, null, ct);
    public Task<JsonObject> Post(string path, JsonNode? body = null, CancellationToken ct = default) => Call(HttpMethod.Post, path, body, ct);
    public Task<JsonObject> Patch(string path, JsonNode? body = null) => Call(HttpMethod.Patch, path, body);
    public Task<JsonObject> Delete(string path) => Call(HttpMethod.Delete, path);

    // 慢接口（会调模型）：日记/记忆整理/语音合成/测试。
    public Task<JsonObject> PostSlow(string path, JsonNode? body = null) => CallSlow(HttpMethod.Post, path, body);
    public Task<JsonObject> GetSlow(string path) => CallSlow(HttpMethod.Get, path);

    public Task<JsonObject> Login(string user, string pass) =>
        Call(HttpMethod.Post, "api/login", new JsonObject { ["username"] = user, ["password"] = pass });

    public Task<JsonObject> State() => Call(HttpMethod.Get, "api/state");

    public Task<JsonObject> Logout(CancellationToken ct = default) => Call(HttpMethod.Post, "api/logout", null, ct);

    // 本地优先退出：服务端注销只是 best-effort，断网时最多等几秒，不能阻塞返回登录页
    public async Task<JsonObject> Logout(TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            return await Call(HttpMethod.Post, "api/logout", null, cts.Token);
        }
        catch
        {
            return new JsonObject { ["ok"] = false };
        }
    }

    // mode: last/prev 按文件片取，page 按条数分页（旧接口）。
    public async Task<Page> MessagesPage(string mode = "last", long before = 0, int limit = 100, CancellationToken ct = default)
    {
        var q = new StringBuilder("api/messages?");
        if (mode is "last" or "prev")
        {
            q.Append("file=").Append(mode);
            if (mode == "prev" && before > 0) q.Append("&before=").Append(before);
        }
        else
        {
            q.Append("limit=").Append(Math.Clamp(limit, 1, 100));
            if (before > 0) q.Append("&before=").Append(before);
        }
        var r = await Call(HttpMethod.Get, q.ToString(), null, ct);
        var list = new List<Msg>();
        if (r["messages"] is JsonArray arr)
            foreach (var n in arr)
                if (n is JsonObject o) list.Add(ParseMsg(o));
        var f = r["file"] as JsonObject;
        return new Page(
            list,
            r["droppedBefore"]?.GetValue<long>() ?? r["oldestAt"]?.GetValue<long>() ?? 0,
            r["hasMore"] is JsonValue hv && hv.TryGetValue<bool>(out var hm) && hm,
            f?["index"]?.GetValue<int>() ?? -1,
            f?["total"]?.GetValue<int>() ?? 0);
    }

    public async Task<List<Msg>> Messages(CancellationToken ct = default) =>
        (await MessagesPage("last", 0, 100, ct)).Messages;

    // 点引用块时本地没找到：按完整 id 反查，找到再往前翻页定位。
    public async Task<LocateResult> Locate(string id, CancellationToken ct = default)
    {
        var key = (id ?? "").Trim();
        // 服务端同样要求 id 长度 >= 6，短 id 直接当找不到
        if (key.Length < 6) return new LocateResult(null, "那条消息已经找不到了", false);
        var r = await Call(HttpMethod.Get, "api/messages/locate?id=" + Uri.EscapeDataString(key), null, ct);
        if (Ok(r) && r["message"] is JsonObject o) return new LocateResult(ParseMsg(o), "", false);
        var reason = ReasonOf(r, "那条消息已经找不到了");
        var unsupported = reason.Contains("不认识这个接口") || reason.Contains("没有这个接口") || reason.Contains("Not Found");
        return new LocateResult(null, reason, unsupported);
    }

    private static Msg ParseMsg(JsonObject o) => new(
        S(o, "id"), S(o, "who", "bot"), S(o, "text"), S(o, "kind", "text"),
        o["t"]?.GetValue<long>() ?? 0, S(o, "sticker"), S(o, "name"), S(o, "caption"),
        S(o, "voice"), o["dur"]?.GetValue<int>() ?? 0, S(o, "heard"),
        S(o, "image"), S(o, "imageMime"),
        S(o, "mediaId"), S(o, "mediaMime"),
        o["mediaExpired"] is JsonValue ev && ev.TryGetValue<bool>(out var expired) && expired,
        S(o, "uid"), S(o, "fileName"), o["bytes"]?.GetValue<long>() ?? 0,
        ParseQuote(o["quote"] as JsonObject));

    private static QuoteRef? ParseQuote(JsonObject? o)
    {
        if (o is null) return null;
        var id = S(o, "id").Trim();
        var text = S(o, "text").Trim();
        if (id.Length == 0 || text.Length == 0) return null; // 服务端 cleanQuote 同规则：id/text 均须非空
        return new QuoteRef(id, S(o, "who", "user") == "bot" ? "bot" : "user", text,
            o["at"]?.GetValue<long>() ?? 0, S(o, "kind", "text"));
    }

    // 发送时带完整快照，不能只传 id（服务端 cleanQuote 会把只有 id 的丢掉）
    public static JsonObject QuoteToJson(QuoteRef q) => new()
    {
        ["id"] = q.Id,
        ["who"] = q.Who == "bot" ? "bot" : "user",
        ["text"] = q.Text,
        ["at"] = q.At,
        ["kind"] = q.Kind.Length > 0 ? q.Kind : "text",
    };

    private static JsonObject WithQuote(JsonObject body, JsonNode? quote)
    {
        if (quote is not null) body["quote"] = quote.DeepClone();
        return body;
    }

    private static string S(JsonObject o, string key, string def = "") =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;

    public static bool Ok(JsonObject? r) =>
        r?["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok;

    // 服务端失败字段：memory/organs 等接口用 message，其余用 reason
    public static string ReasonOf(JsonObject? r, string fallback = "")
    {
        if (r?["reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) && !string.IsNullOrWhiteSpace(rs)) return rs;
        if (r?["message"] is JsonValue mv && mv.TryGetValue<string>(out var ms) && !string.IsNullOrWhiteSpace(ms)) return ms;
        return fallback;
    }

    public static int VersionCompare(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length && int.TryParse(pa[i], out var xv) ? xv : 0;
            var y = i < pb.Length && int.TryParse(pb[i], out var yv) ? yv : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    // 新协议：POST /api/stream-ticket 换一次性票据，SSE 用 ?ticket=。
    // 老服务端（version < 1.78.91 或接口不存在）返回 null，调用方退回 ?token=。
    public async Task<string?> StreamTicketAsync(CancellationToken ct = default)
    {
        if (LegacyStream) return null;
        if (ServerVersion.Length > 0 && VersionCompare(ServerVersion, "1.78.91") < 0)
        {
            LegacyStream = true;
            return null;
        }
        var r = await Post("api/stream-ticket", new JsonObject(), ct);
        if (Ok(r))
        {
            var t = S(r, "ticket");
            if (t.Length > 0) return t;
        }
        var reason = ReasonOf(r);
        if (reason.Contains("不认识这个接口") || reason.Contains("没有这个接口") || reason.Contains("Not Found"))
        {
            LegacyStream = true;
            return null;
        }
        throw new StreamTicketException(reason.Length > 0 ? reason : "无法获取实时连接票据");
    }

    public Task<JsonObject> SendText(string text, JsonNode? quote = null) =>
        Call(HttpMethod.Post, "api/messages", WithQuote(new JsonObject { ["text"] = text }, quote));

    public Task<JsonObject> SendSticker(string md5, JsonNode? quote = null) =>
        Call(HttpMethod.Post, "api/messages", WithQuote(new JsonObject { ["sticker"] = md5 }, quote));

    public Task<JsonObject> SendVoice(string base64, string mime, int dur, JsonNode? quote = null) =>
        Call(HttpMethod.Post, "api/messages", WithQuote(new JsonObject
        {
            ["voice"] = new JsonObject
            {
                ["data"] = base64,
                ["mime"] = mime,
                ["dur"] = dur,
            },
        }, quote));

    public Task<JsonObject> SendImage(string base64, string mediaType, string name = "image", JsonNode? quote = null) =>
        Call(HttpMethod.Post, "api/messages", WithQuote(new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject
            {
                ["data"] = base64,
                ["mediaType"] = mediaType,
                ["name"] = name,
            }),
        }, quote));

    public Task<JsonObject> SendFiles(IEnumerable<(string Base64, string Name, string Mime)> files, JsonNode? quote = null) =>
        Call(HttpMethod.Post, "api/messages", WithQuote(new JsonObject
        {
            ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject
            {
                ["data"] = f.Base64,
                ["name"] = f.Name,
                // 服务端读 files[].mediaType（写成 mime 会变成 application/octet-stream，跨端预览异常）
                ["mediaType"] = f.Mime,
            }).ToArray()),
        }, quote));

    public Task<JsonObject> Transcribe(string base64, string mime) =>
        CallSlow(HttpMethod.Post, "api/voice", new JsonObject { ["data"] = base64, ["mime"] = mime });

    public async Task<List<(string Md5, string Name)>> Stickers()
    {
        var r = await Call(HttpMethod.Get, "api/stickers");
        var list = new List<(string, string)>();
        if (r["items"] is not JsonArray arr) return list;
        foreach (var n in arr)
        {
            if (n is not JsonObject o) continue;
            var md5 = S(o, "md5");
            if (md5.Length > 0) list.Add((md5, S(o, "name")));
        }
        return list;
    }

    public async Task<byte[]?> FetchBytes(string url, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url.StartsWith("http") ? url : Base + "/" + url.TrimStart('/'));
            if (Token.Length > 0) req.Headers.Add("Authorization", "Bearer " + Token);
            using var res = await _http.SendAsync(req, ct);
            if ((int)res.StatusCode == 401) NoteSessionExpired();
            if (!res.IsSuccessStatusCode) return null;
            var bytes = await res.Content.ReadAsByteArrayAsync(ct);
            // 出错也返回 200 + JSON，不能按图片解析；反代/网关的 HTML 错误落地页（502/404 页以 '<' 开头）同样不是媒体
            if (bytes.Length > 1 && (bytes[0] == (byte)'{' || bytes[0] == (byte)'<')) return null;
            return bytes.Length > 0 ? bytes : null;
        }
        catch { return null; }
    }

    // 全量备份（2.0.0+）：POST /api/backup 收 zip 字节。
    // 返回 (字节, 服务端文件名, 失败原因)；bytes 为 null 即失败。
    public async Task<(byte[]? Bytes, string FileName, string Reason)> BackupAsync()
    {
        try
        {
            using var req = Req(HttpMethod.Post, "api/backup");
            using var res = await _slow.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if ((int)res.StatusCode == 401) NoteSessionExpired();
            if (!res.IsSuccessStatusCode)
            {
                var text = await res.Content.ReadAsStringAsync();
                var reason = "";
                try
                {
                    if (JsonNode.Parse(text) is JsonObject o) reason = ReasonOf(o);
                }
                catch { }
                return (null, "", reason.Length > 0 ? reason : "备份失败（HTTP " + (int)res.StatusCode + "）");
            }
            var name = "";
            if (res.Content.Headers.TryGetValues("Content-Disposition", out var vals))
            {
                var m = System.Text.RegularExpressions.Regex.Match(vals.FirstOrDefault() ?? "", "filename=\"([^\"]+)\"");
                if (m.Success) name = m.Groups[1].Value;
            }
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0) return (null, "", "备份内容为空");
            return (bytes, name, "");
        }
        catch (Exception ex)
        {
            return (null, "", "备份失败：" + ex.Message);
        }
    }

    public Task Typing(bool on) =>
        Call(HttpMethod.Post, "api/typing", new JsonObject { ["typing"] = on }).ContinueWith(_ => { });

    public string StickerUrl(string md5) => $"{Base}/api/sticker/{md5}?token={Uri.EscapeDataString(Token)}";

    // mediaId 自带扩展名；字节内容经 MediaBytes 获取。
    public string MediaUrl(string mediaId) => $"{Base}/api/media/{mediaId}?token={Uri.EscapeDataString(Token)}";

    // /api/media 不可变强缓存；404 表示媒体已清理。
    public Task<byte[]?> MediaBytes(string mediaId, CancellationToken ct = default) =>
        FetchBytes("api/media/" + mediaId, ct);

    // 服务端只发 data: 行，event 留空按 message 处理，类型看 JSON 的 type。
    // ticket 为 null 表示老服务端，退回 ?token=（新服务端校验 ticket，一次性）。
    public async Task StreamAsync(string? ticket, Action<Msg> onMessage, Action onOpen, CancellationToken ct,
        Action<bool>? onTyping = null, Action<long, bool>? onHistory = null, Action? onRotate = null,
        Action<string>? onNudge = null, Action? onAzone = null, Action<JsonObject>? onAnnouncement = null, string chatId = "")
    {
        var path = ticket is null
            ? "api/stream?token=" + Uri.EscapeDataString(Token)
            : "api/stream?ticket=" + Uri.EscapeDataString(ticket);
        using var req = Req(HttpMethod.Get, path);
        HttpResponseMessage res;
        try
        {
            using var conn = CancellationTokenSource.CreateLinkedTokenSource(ct);
            conn.CancelAfter(TimeSpan.FromSeconds(15));
            res = await _stream.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, conn.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接服务器超时（15 秒无响应）");
        }
        using (res)
        {
            if (!res.IsSuccessStatusCode)
                throw new HttpRequestException("SSE " + (int)res.StatusCode + " " + res.ReasonPhrase);
            onOpen();
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string evt = "";
            var data = new StringBuilder();
            while (true)
            {
                idle.CancelAfter(StreamIdleTimeout);
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(idle.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 心跳每 25s 一次，超时说明连接假死，交给上层重连
                    throw new TimeoutException("连接无响应（" + (int)StreamIdleTimeout.TotalSeconds + " 秒未收到数据）");
                }
                if (line is null) break;
                if (line.Length == 0)
                {
                    Dispatch(evt, data.ToString(), onMessage, onTyping, onHistory, onRotate, onNudge, onAzone, onAnnouncement, chatId);
                    evt = "";
                    data.Clear();
                }
                else if (line[0] == ':')
                {
                    // SSE 注释行（: 开头，如心跳）
                }
                else if (line.StartsWith("event:")) evt = line[6..].Trim();
                else if (line.StartsWith("data:")) data.Append(line[5..].TrimStart());
            }
        }
    }

    private static void Dispatch(string evt, string payload, Action<Msg> onMessage, Action<bool>? onTyping,
        Action<long, bool>? onHistory, Action? onRotate, Action<string>? onNudge, Action? onAzone,
        Action<JsonObject>? onAnnouncement, string chatId)
    {
        if (payload.Length == 0) return;
        JsonObject? root;
        try { root = JsonNode.Parse(payload) as JsonObject; }
        catch { return; }
        if (root is null) return;
        // 事件带 chatId 时只处理本会话的（多端/多会话隔离）
        if (chatId.Length > 0 && root["chatId"] is JsonValue cv && cv.TryGetValue<string>(out var ec)
            && ec.Length > 0 && ec != chatId) return;
        var type = evt.Length > 0 ? evt : S(root, "type");
        if (type == "message")
        {
            if (root["message"] is not JsonObject obj) obj = root;
            onMessage(ParseMsg(obj));
        }
        else if (type == "typing" && onTyping is not null)
        {
            onTyping(root["on"] is JsonValue v && v.TryGetValue<bool>(out var on) && on);
        }
        else if (type == "history" && onHistory is not null)
        {
            // droppedBefore 更早的消息已清理（老服务端用 oldestAt）
            var oldest = root["droppedBefore"]?.GetValue<long>() ?? root["oldestAt"]?.GetValue<long>() ?? 0;
            var more = root["hasMore"] is JsonValue hv && hv.TryGetValue<bool>(out var hm) && hm;
            onHistory(oldest, more);
        }
        else if (type == "rotate" && onRotate is not null)
        {
            // 上下文满，服务端换新会话继续（聊天记录仍保留）
            onRotate();
        }
        else if (type == "nudge" && onNudge is not null)
        {
            onNudge(S(root, "reason", S(root, "wish", "想你了")));
        }
        else if (type == "azone" && onAzone is not null)
        {
            onAzone();
        }
        else if (type == "announcement" && onAnnouncement is not null)
        {
            onAnnouncement(root);
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        _http.Dispose();
        _slow.Dispose();
    }
}
