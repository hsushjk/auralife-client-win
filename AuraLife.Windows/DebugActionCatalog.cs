using System.Text.Json.Nodes;

namespace AuraLife.Windows;

public enum DebugFieldKind
{
    Text,
    Number,
    Multiline,
    Select,
}

// 一个动作的结构化参数表单字段（对齐 web 调试台 FORMS：type/label/default/min/max）
public sealed record DebugField(
    string Key,
    string Label,
    DebugFieldKind Kind = DebugFieldKind.Text,
    string Default = "",
    double? Min = null,
    double? Max = null,
    string[]? Options = null,
    string[]? OptionValues = null,
    string? Hint = null);

// 一个调试动作：module.action 契约 + 中文名 + 参数 schema + payload 构造（对齐 web ACTS/FORMS）
public sealed record DebugAction(
    string Module,
    string Action,
    string Title,
    DebugField[] Fields,
    Func<Dictionary<string, string>, JsonObject> Build,
    bool Slow = false,
    bool Dangerous = false);

public sealed record DebugModule(string Name, string Title, DebugAction[] Actions);

// 调试台动作表：逐项对齐 web 调试台（public/app.js:315-370）与服务端 api/debug 契约。
// 全部确定性操作，标 Slow 的才调模型、才烧 token。
public static class DebugActionCatalog
{
    private static readonly string[] SelfFields = { "traits", "values", "boundaries" };
    private static readonly string[] SelfFieldTitles = { "性格（traits）", "看重（values）", "底线（boundaries）" };

    private static double Num(Dictionary<string, string> v, string key, string label, double def, double min, double max)
    {
        var s = v.TryGetValue(key, out var raw) ? raw.Trim() : "";
        if (s.Length == 0) return def;
        if (!double.TryParse(s, out var d)) throw new InvalidOperationException("「" + label + "」要填数字");
        return Math.Clamp(d, min, max);
    }

    private static double? OptNum(Dictionary<string, string> v, string key, string label, double min, double max)
    {
        var s = v.TryGetValue(key, out var raw) ? raw.Trim() : "";
        if (s.Length == 0) return null;
        if (!double.TryParse(s, out var d)) throw new InvalidOperationException("「" + label + "」要填数字");
        return Math.Clamp(d, min, max);
    }

    private static string Str(Dictionary<string, string> v, string key)
        => v.TryGetValue(key, out var raw) ? raw.Trim() : "";

    private static string FieldValue(Dictionary<string, string> v, string key, string fallback = "")
    {
        var s = Str(v, key);
        return s.Length > 0 ? s : fallback;
    }

    private static string SelfField(Dictionary<string, string> v)
    {
        var f = FieldValue(v, "field", "traits");
        if (!SelfFields.Contains(f)) throw new InvalidOperationException("field 只能是 traits/values/boundaries");
        return f;
    }

    private static JsonObject NoArgs(Dictionary<string, string> _) => new();

    public static readonly DebugModule[] Modules =
    {
        new("memory", "记忆", new DebugAction[]
        {
            new("memory", "seed", "种入测试事实", new[]
            {
                new DebugField("facts", "事实（一行一条）", DebugFieldKind.Multiline, "测试事实：主人最近喜欢喝热水"),
                new DebugField("conf", "置信度（0~1）", DebugFieldKind.Number, "0.7", 0, 1),
            }, v =>
            {
                var conf = Num(v, "conf", "置信度", 0.7, 0, 1);
                var facts = new JsonArray();
                foreach (var line in Str(v, "facts").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    facts.Add(new JsonObject { ["text"] = line, ["conf"] = conf });
                if (facts.Count == 0) throw new InvalidOperationException("事实不能为空");
                return new JsonObject { ["facts"] = facts };
            }),
            new("memory", "forget", "忘掉一条（给 id）", new[]
            {
                new DebugField("id", "事实 id", DebugFieldKind.Text, "", Hint: "从「列事实」结果里抄"),
            }, v =>
            {
                var id = Str(v, "id");
                if (id.Length == 0) throw new InvalidOperationException("要忘哪条，给 id");
                return new JsonObject { ["id"] = id };
            }),
            new("memory", "list", "列事实", Array.Empty<DebugField>(), NoArgs),
            new("memory", "consolidate", "整理对话（调模型）", Array.Empty<DebugField>(), NoArgs, Slow: true),
            new("memory", "replay", "记忆重放（调模型）", Array.Empty<DebugField>(), NoArgs, Slow: true),
            new("memory", "clear", "清空（危险）", Array.Empty<DebugField>(), NoArgs, Dangerous: true),
        }),
        new("chemistry", "三激素", new DebugAction[]
        {
            new("chemistry", "set", "设数值", new[]
            {
                new DebugField("dopamine", "多巴胺（留空=不动）", DebugFieldKind.Number, "", 0, 100),
                new DebugField("cortisol", "皮质醇（留空=不动）", DebugFieldKind.Number, "", 0, 100),
                new DebugField("serotonin", "血清素（留空=不动）", DebugFieldKind.Number, "", 0, 100),
            }, v =>
            {
                var o = new JsonObject();
                foreach (var key in new[] { "dopamine", "cortisol", "serotonin" })
                {
                    var n = OptNum(v, key, key, 0, 100);
                    if (n is not null) o[key] = n;
                }
                if (o.Count == 0) throw new InvalidOperationException("三项都留空了，至少要填一项");
                return o;
            }),
            new("chemistry", "reset", "回基线", Array.Empty<DebugField>(), NoArgs),
            new("chemistry", "event", "注入事件", new[]
            {
                new DebugField("dopamine", "多巴胺 ±（留空=0）", DebugFieldKind.Number, "", -50, 50),
                new DebugField("cortisol", "皮质醇 ±（留空=0）", DebugFieldKind.Number, "", -50, 50),
                new DebugField("serotonin", "血清素 ±（留空=0）", DebugFieldKind.Number, "", -50, 50),
            }, v =>
            {
                var d = new JsonObject();
                foreach (var key in new[] { "dopamine", "cortisol", "serotonin" })
                {
                    var n = OptNum(v, key, key, -50, 50);
                    if (n is not null) d[key] = n;
                }
                if (d.Count == 0) throw new InvalidOperationException("三项都留空了，至少要填一项");
                return new JsonObject { ["delta"] = d };
            }),
        }),
        new("energy", "体力", new DebugAction[]
        {
            new("energy", "set", "设数值", new[]
            {
                new DebugField("level", "体力（0~100）", DebugFieldKind.Number, "60", 0, 100),
            }, v => new JsonObject { ["level"] = Num(v, "level", "体力", 60, 0, 100) }),
            new("energy", "reset", "重置", Array.Empty<DebugField>(), NoArgs),
            new("energy", "spend", "扣一点", Array.Empty<DebugField>(), NoArgs),
        }),
        new("wishes", "执念", new DebugAction[]
        {
            new("wishes", "list", "列执念", Array.Empty<DebugField>(), NoArgs),
            new("wishes", "add", "加一条", new[]
            {
                new DebugField("text", "执念内容", DebugFieldKind.Text, "debug 执念"),
                new DebugField("baseTension", "初始张力（0~100）", DebugFieldKind.Number, "80", 0, 100),
            }, v => new JsonObject
            {
                ["text"] = FieldValue(v, "text", "debug 执念"),
                ["baseTension"] = Num(v, "baseTension", "初始张力", 80, 0, 100),
            }),
            new("wishes", "resolve", "了结一条", new[]
            {
                new DebugField("text", "内容关键词或 id（匹配到就了结）"),
            }, v =>
            {
                var text = Str(v, "text");
                if (text.Length == 0) throw new InvalidOperationException("要了结哪条，给内容或 id");
                return new JsonObject { ["text"] = text };
            }),
            new("wishes", "clear", "清空（危险）", Array.Empty<DebugField>(), NoArgs, Dangerous: true),
        }),
        new("self", "自我", new DebugAction[]
        {
            new("self", "list", "列自我", Array.Empty<DebugField>(), NoArgs),
            new("self", "set", "设条目", new[]
            {
                new DebugField("field", "字段", DebugFieldKind.Select, "traits", Options: SelfFieldTitles, OptionValues: SelfFields),
                new DebugField("label", "条目", DebugFieldKind.Text, "debug 条目"),
                new DebugField("conf", "置信度（0~1）", DebugFieldKind.Number, "0.7", 0, 1),
            }, v =>
            {
                var label = FieldValue(v, "label", "debug 条目");
                var entries = new JsonArray
                {
                    new JsonObject { ["label"] = label, ["conf"] = Num(v, "conf", "置信度", 0.7, 0, 1) },
                };
                return new JsonObject { ["field"] = SelfField(v), ["entries"] = entries };
            }),
            new("self", "remove", "删一条", new[]
            {
                new DebugField("field", "字段", DebugFieldKind.Select, "traits", Options: SelfFieldTitles, OptionValues: SelfFields),
                new DebugField("label", "要删的条目（完整）"),
            }, v =>
            {
                var label = Str(v, "label");
                if (label.Length == 0) throw new InvalidOperationException("要删哪条，把完整内容填上");
                return new JsonObject { ["field"] = SelfField(v), ["label"] = label };
            }),
            new("self", "reset", "回滚出厂", Array.Empty<DebugField>(), NoArgs),
        }),
        new("identity", "人格", new DebugAction[]
        {
            new("identity", "set", "设身份", new[]
            {
                new DebugField("name", "Ta 的名字（留空=不动）"),
                new DebugField("ownerName", "Ta 对你的称呼（留空=不动）"),
                new DebugField("body", "底色（整段替换，留空=不动）", DebugFieldKind.Multiline),
            }, v =>
            {
                var o = new JsonObject();
                foreach (var key in new[] { "name", "ownerName", "body" })
                {
                    var s = Str(v, key);
                    if (s.Length > 0) o[key] = s;
                }
                if (o.Count == 0) throw new InvalidOperationException("全留空了，等于不改。想清空请用「清空回种子」。");
                return o;
            }),
            new("identity", "reset", "清空回种子", Array.Empty<DebugField>(), NoArgs, Dangerous: true),
        }),
        new("alarm", "闹钟", new DebugAction[]
        {
            new("alarm", "list", "列闹钟", Array.Empty<DebugField>(), NoArgs),
            new("alarm", "set", "设一个", new[]
            {
                new DebugField("in_minutes", "几分钟后响", DebugFieldKind.Number, "1", 0, 100000),
                new DebugField("reason", "理由", DebugFieldKind.Text, "debug 闹钟"),
            }, v => new JsonObject
            {
                ["in_minutes"] = Num(v, "in_minutes", "几分钟后响", 1, 0, 100000),
                ["reason"] = FieldValue(v, "reason", "debug 闹钟"),
            }),
            new("alarm", "cancel", "取消一个", new[]
            {
                new DebugField("id", "闹钟 id", DebugFieldKind.Text, "", Hint: "从「列闹钟」结果里抄"),
            }, v =>
            {
                var id = Str(v, "id");
                if (id.Length == 0) throw new InvalidOperationException("取消哪个闹钟，给 id");
                return new JsonObject { ["id"] = id };
            }),
            new("alarm", "clear", "清空（危险）", Array.Empty<DebugField>(), NoArgs, Dangerous: true),
        }),
        new("chat", "聊天记录", new DebugAction[]
        {
            new("chat", "inject", "注入消息", new[]
            {
                new DebugField("who", "身份", DebugFieldKind.Select, "user", Options: new[] { "用户", "Ta" }, OptionValues: new[] { "user", "bot" }),
                new DebugField("text", "内容", DebugFieldKind.Multiline, "debug 假消息"),
            }, v => new JsonObject
            {
                ["who"] = FieldValue(v, "who", "user"),
                ["text"] = FieldValue(v, "text", "debug 假消息"),
            }),
            new("chat", "prune", "清空（危险）", Array.Empty<DebugField>(), NoArgs, Dangerous: true),
        }),
    };
}