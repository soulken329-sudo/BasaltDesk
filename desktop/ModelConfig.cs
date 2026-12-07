using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BasaltDesk;

internal sealed record Field(string Key, string Label, string Unit, decimal Min, decimal Max, bool Fraction = false);

internal sealed class ModelConfig
{
    // A portable install keeps the executable alongside basalt_config.json.
    // BASALTDESK_HOME also supports an existing model library on another drive.
    internal static readonly string Root = Environment.GetEnvironmentVariable("BASALTDESK_HOME") is { Length: > 0 } home
        ? Path.GetFullPath(home)
        : AppContext.BaseDirectory;
    internal const string Alias = "qwen4-35b-a3b";
    internal static readonly string EngineSelection = Path.Combine(Root, "engine", "active-version.txt");
    internal static string EngineTag
    {
        get
        {
            if (!File.Exists(EngineSelection)) return "v0.7.0";
            string tag = File.ReadAllText(EngineSelection).Trim();
            if (!EngineInstaller.IsReleaseTag(tag)) throw new InvalidDataException("当前引擎版本记录无效。");
            return tag;
        }
    }
    internal static string EngineDir => Path.Combine("engine", $"basalt-{EngineTag}-windows-x64");
    internal const string ConfigName = "basalt_config.json";
    internal static readonly string ConfigPath = Path.Combine(Root, ConfigName);
    internal static readonly string BootLog = Path.Combine(Root, "logs", "basalt-desktop-start.log");
    internal static readonly Field[] Fields = [
        new("max-context", "上下文窗口", "tokens", 1, 1048576),
        new("reasoning-budget-tokens", "默认思考预算", "tokens", 0, int.MaxValue),
        new("max-running", "并发请求上限", "个", 1, 64),
        new("resident-budget-gib", "专家驻留内存", "GiB", 0, int.MaxValue, true),
        new("ram-reserve-mib", "系统内存预留", "MiB", 0, int.MaxValue),
        new("vram-reserve-mib", "显存预留", "MiB", 256, int.MaxValue),
        new("idle-unload", "空闲卸载时间", "秒", 0, int.MaxValue)
    ];

    private byte[] source;
    private readonly string path;
    private JsonObject document;
    private JsonObject Entry => FindEntry(document);
    internal Uri Endpoint { get; }
    internal string Value(string key) => Entry[key]?.ToString() ?? "";
    internal bool Fit => Entry["fit-max-tokens"]?.GetValue<bool>() ?? false;
    internal string ModelPath => Path.GetFullPath(Value("model"), Root);

    private ModelConfig(string path, byte[] source, JsonObject document)
    {
        this.path = path;
        this.source = source;
        this.document = document;
        var server = document["server"];
        var host = server?["host"]?.GetValue<string>() ?? "127.0.0.1";
        host = host switch { "0.0.0.0" or "localhost" => "127.0.0.1", "::" => "::1", _ => host };
        if (!IPAddress.TryParse(host, out var ip) || !IPAddress.IsLoopback(ip))
            throw new InvalidDataException("此控制台只连接本机监听地址，请检查 server.host。");
        Endpoint = new UriBuilder("http", host, server?["port"]?.GetValue<int>() ?? 8080).Uri;
        if (string.IsNullOrWhiteSpace(Value("model"))) throw new InvalidDataException("配置缺少模型文件路径。");
    }

    private static JsonObject FindEntry(JsonObject doc) => (doc["models"] as JsonArray)?.OfType<JsonObject>()
        .FirstOrDefault(m => m["alias"]?.GetValue<string>() == Alias)
        ?? throw new InvalidDataException($"配置中找不到模型 {Alias}。");

    internal static ModelConfig Read(string? path = null)
    {
        path ??= ConfigPath;
        var bytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(bytes);
        var document = JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException("配置文件为空。");
        return new ModelConfig(path, bytes, document);
    }

    internal string CreateAdaptiveProfile()
    {
        // Keep relative paths in their original directory. An omitted budget lets Basalt plan from live RAM.
        var copy = document.DeepClone().AsObject();
        FindEntry(copy).Remove("resident-budget-gib");
        if (copy["engine"] is JsonObject shared && shared.ContainsKey("resident-budget-gib"))
        {
            foreach (var other in copy["models"]!.AsArray().OfType<JsonObject>().Where(m => m["alias"]?.ToString() != Alias))
                if (!other.ContainsKey("resident-budget-gib")) other["resident-budget-gib"] = shared["resident-budget-gib"]?.DeepClone();
            shared.Remove("resident-budget-gib");
        }
        if (copy["server"] == null) copy["server"] = new JsonObject();
        copy["server"]!["totals-file"] ??= Path.ChangeExtension(path, ".totals.json");
        string profile = Path.Combine(Path.GetDirectoryName(path)!, ".basalt-desktop-" + Guid.NewGuid().ToString("N") + ".json");
        using var stream = new FileStream(profile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(stream);
        copy.WriteTo(writer);
        return profile;
    }

    internal bool Save(IReadOnlyDictionary<string, string> values, bool fit)
    {
        var next = document.DeepClone().AsObject();
        var entry = FindEntry(next);
        foreach (var field in Fields)
        {
            string input = values[field.Key].Trim();
            if (input == Value(field.Key)) continue;
            if (input.Length == 0) { entry.Remove(field.Key); continue; }
            if (!decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                || n < field.Min || n > field.Max || (!field.Fraction && decimal.Truncate(n) != n))
                throw new ArgumentException($"{field.Label}需要填入 {field.Min:N0} 至 {field.Max:N0} 之间的{(field.Fraction ? "数值" : "整数")}。");
            if (field.Key == "resident-budget-gib" && n <= 0)
                throw new ArgumentException("专家驻留内存需要大于 0 GiB，留空可按可用内存自动分配。");
            entry[field.Key] = field.Fraction ? JsonValue.Create(n) : JsonValue.Create((int)n);
        }
        if (fit != Fit) entry["fit-max-tokens"] = fit;
        using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var current = new MemoryStream();
        guard.CopyTo(current);
        if (!source.AsSpan().SequenceEqual(current.ToArray()))
            throw new IOException("配置文件已被其他程序修改。请重新读取，然后再编辑。");
        if (JsonNode.DeepEquals(document, next)) return false;
        string json = next.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        string oldText = Encoding.UTF8.GetString(source);
        if (oldText.Contains("\r\n")) json = json.ReplaceLineEndings("\r\n");
        if (oldText.EndsWith('\n')) json += oldText.EndsWith("\r\n") ? "\r\n" : "\n";
        byte[] nextBytes = new UTF8Encoding(source.AsSpan().StartsWith(Encoding.UTF8.Preamble)).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        string draft = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(draft, nextBytes);
            File.Replace(draft, path, null);
        }
        finally { if (File.Exists(draft)) File.Delete(draft); }
        document = next;
        source = nextBytes;
        return true;
    }
}
