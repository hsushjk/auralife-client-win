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
    string Uid = "", string FileName = "", long Bytes = 0);

public sealed record Page(List<Msg> Messages, long OldestAt, bool HasMore, int FileIndex, int FileTotal);

public sealed class Api : IDisposable
{
    public string Base { get; }
    public string Token { get; set; } = "";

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

    // 从校验回调拿证书再算指纹；失败返回 null。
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
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject { ["ok"] = res.IsSuccessStatusCode };
            try { return JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["ok"] = false }; }
            catch { return new JsonObject { ["ok"] = false, ["reason"] = "服务端回的不是 JSON" }; }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new JsonObject { ["ok"] = false, ["reason"] = "服务端太久了，没等到回应" };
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

    public Task<JsonObject> Logout() => Call(HttpMethod.Post, "api/logout");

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

    private static Msg ParseMsg(JsonObject o) => new(
        S(o, "id"), S(o, "who", "bot"), S(o, "text"), S(o, "kind", "text"),
        o["t"]?.GetValue<long>() ?? 0, S(o, "sticker"), S(o, "name"), S(o, "caption"),
        S(o, "voice"), o["dur"]?.GetValue<int>() ?? 0, S(o, "heard"),
        S(o, "image"), S(o, "imageMime"),
        S(o, "mediaId"), S(o, "mediaMime"),
        o["mediaExpired"] is JsonValue ev && ev.TryGetValue<bool>(out var expired) && expired,
        S(o, "uid"), S(o, "fileName"), o["bytes"]?.GetValue<long>() ?? 0);

    private static string S(JsonObject o, string key, string def = "") =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;

    public Task<JsonObject> SendText(string text) =>
        Call(HttpMethod.Post, "api/messages", new JsonObject { ["text"] = text });

    public Task<JsonObject> SendSticker(string md5) =>
        Call(HttpMethod.Post, "api/messages", new JsonObject { ["sticker"] = md5 });

    public Task<JsonObject> SendVoice(string base64, string mime, int dur) =>
        Call(HttpMethod.Post, "api/messages", new JsonObject
        {
            ["voice"] = new JsonObject
            {
                ["data"] = base64,
                ["mime"] = mime,
                ["dur"] = dur,
            },
        });

    public Task<JsonObject> SendImage(string base64, string mediaType, string name = "image") =>
        Call(HttpMethod.Post, "api/messages", new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject
            {
                ["data"] = base64,
                ["mediaType"] = mediaType,
                ["name"] = name,
            }),
        });

    public Task<JsonObject> SendFiles(IEnumerable<(string Base64, string Name, string Mime)> files) =>
        Call(HttpMethod.Post, "api/messages", new JsonObject
        {
            ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject
            {
                ["data"] = f.Base64,
                ["name"] = f.Name,
                ["mime"] = f.Mime,
            }).ToArray()),
        });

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
            if (!res.IsSuccessStatusCode) return null;
            var bytes = await res.Content.ReadAsByteArrayAsync(ct);
            // 出错也回 200 + JSON，别当图片解
            if (bytes.Length > 1 && bytes[0] == (byte)'{') return null;
            return bytes.Length > 0 ? bytes : null;
        }
        catch { return null; }
    }

    public Task Typing(bool on) =>
        Call(HttpMethod.Post, "api/typing", new JsonObject { ["typing"] = on }).ContinueWith(_ => { });

    public string StickerUrl(string md5) => $"{Base}/api/sticker/{md5}?token={Uri.EscapeDataString(Token)}";

    // mediaId 自带扩展名；拉字节走 MediaBytes。
    public string MediaUrl(string mediaId) => $"{Base}/api/media/{mediaId}?token={Uri.EscapeDataString(Token)}";

    // /api/media 不可变强缓存；404 表示媒体已清理。
    public Task<byte[]?> MediaBytes(string mediaId, CancellationToken ct = default) =>
        FetchBytes("api/media/" + mediaId, ct);

    // 服务端只发 data: 行，event 留空按 message 处理，类型看 JSON 的 type。
    public async Task StreamAsync(Action<Msg> onMessage, Action onOpen, CancellationToken ct, Action<bool>? onTyping = null,
        Action<long, bool>? onHistory = null, Action? onRotate = null, Action<string>? onNudge = null, Action? onAzone = null)
    {
        using var req = Req(HttpMethod.Get, "api/stream?token=" + Uri.EscapeDataString(Token));
        using var res = await _stream.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException("SSE " + (int)res.StatusCode + " " + res.ReasonPhrase);
        onOpen();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string evt = "";
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (line.Length == 0)
            {
                Dispatch(evt, data.ToString(), onMessage, onTyping, onHistory, onRotate, onNudge, onAzone);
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

    private static void Dispatch(string evt, string payload, Action<Msg> onMessage, Action<bool>? onTyping,
        Action<long, bool>? onHistory, Action? onRotate, Action<string>? onNudge, Action? onAzone)
    {
        if (payload.Length == 0) return;
        JsonObject? root;
        try { root = JsonNode.Parse(payload) as JsonObject; }
        catch { return; }
        if (root is null) return;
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
            // 上下文满，服务端归档旧会话开新会话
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
    }

    public void Dispose()
    {
        _stream.Dispose();
        _http.Dispose();
        _slow.Dispose();
    }
}
