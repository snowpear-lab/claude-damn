using System.Text;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Only derived switches leave the reader. Neither proxy addresses nor env values belong in a report.</summary>
internal sealed record CodePrivacyStatus(bool Traffic, bool Telemetry, bool Errors, bool Surveys, bool Feedback, bool OtherProxy)
{
    internal static CodePrivacyStatus From(JsonElement env)
    {
        string Read(string name) => env.ValueKind == JsonValueKind.Object && env.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        bool On(string name) => Read(name).ToLowerInvariant() is "1" or "true" or "yes" or "on";
        // These three opt-outs use presence of a nonempty string, even "0". DO_NOT_TRACK uses boolean semantics.
        var traffic = Read(CodePrivacy.Traffic).Length > 0;
        var telemetry = traffic || Read("DISABLE_TELEMETRY").Length > 0 || On("DO_NOT_TRACK");
        var errors = traffic || Read("DISABLE_ERROR_REPORTING").Length > 0;
        var surveys = On(CodePrivacy.Survey) || (telemetry && !On("CLAUDE_CODE_ENABLE_FEEDBACK_SURVEY_FOR_OTEL"));
        var feedback = traffic || On(CodePrivacy.Feedback) || On("DISABLE_BUG_COMMAND");
        var proxy = env.ValueKind == JsonValueKind.Object && env.EnumerateObject().Any(p =>
            p.Name.ToUpperInvariant() is "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "WS_PROXY" or "WSS_PROXY" &&
            p.Value.ValueKind == JsonValueKind.String && CodePrivacy.DifferentProxy(p.Value.GetString()!));
        return new(traffic, telemetry, errors, surveys, feedback, proxy);
    }

    internal string Describe()
    {
        static string State(bool blocked) => blocked ? "已关闭" : "未设为关闭";
        var text = new StringBuilder("Claude Code 用户配置（不含项目、进程和托管设置）\n")
            .AppendLine($"用量统计 · {State(Telemetry)}")
            .AppendLine($"错误上报 · {State(Errors)}")
            .AppendLine($"满意度调查 · {State(Surveys)}")
            .AppendLine($"反馈命令 · {State(Feedback)}")
            .Append($"非必要联网 · {State(Traffic)}");
        if (Traffic) text.AppendLine().Append("非必要联网总开关同时停用自动更新和远程控制。");
        return text.ToString();
    }
}

public sealed record CodePrivacyAction(string Key, string Label, bool Remove, string Confirmation);

/// <summary>Opt-in controls independent of the app's combined telemetry setting.</summary>
public sealed class CodePrivacy
{
    internal const string Traffic = "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC";
    internal const string Survey = "CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY";
    internal const string Feedback = "DISABLE_FEEDBACK_COMMAND";
    private static readonly string[] Keys = [Survey, Feedback, Traffic];
    private const string RecordName = "claude-code-privacy-options.json";
    private readonly string _settings;
    private readonly string _record;

    public CodePrivacy() : this(ClaudeCodeTelemetry.SettingsFolder(), Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallationIdentity.Id)) { }

    internal CodePrivacy(string folder, string data)
    {
        _settings = Path.GetFullPath(Path.Combine(folder, "settings.json"));
        _record = Path.Combine(data, RecordName);
    }

    public static void Withdraw(string data) => ClaudeCodeTelemetry.Withdraw(Path.Combine(data, RecordName), Keys);

    internal static bool DifferentProxy(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            !uri.IsLoopback || uri.Port != ClaudeDamnConfig.IndependentPort;
    }

    internal static JsonDocument ReadObject(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new JsonException();
        using var reader = new StreamReader(file);
        var doc = JsonDocument.Parse(reader.ReadToEnd());
        if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
        doc.Dispose();
        throw new JsonException();
    }

    private static JsonElement EnvironmentOf(JsonElement root)
    {
        if (!root.TryGetProperty("env", out var env)) return default;
        if (env.ValueKind != JsonValueKind.Object) throw new JsonException();
        return env;
    }

    internal static CodePrivacyStatus? Inspect(string path)
    {
        try
        {
            using var doc = ReadObject(path);
            return CodePrivacyStatus.From(EnvironmentOf(doc.RootElement));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public (string Text, IReadOnlyList<CodePrivacyAction> Actions) Check()
    {
        try
        {
            if (!Directory.Exists(Path.GetDirectoryName(_settings)))
                return ("未找到 Claude Code 用户目录，请先启动 Claude Code。", []);
            using var doc = File.Exists(_settings) ? ReadObject(_settings) : JsonDocument.Parse("{}");
            var env = EnvironmentOf(doc.RootElement);
            var status = CodePrivacyStatus.From(env);
            var managed = ClaudeCodeTelemetry.ReadRecord(_record).GetValueOrDefault(_settings, []);
            var actions = new List<CodePrivacyAction>();
            var text = new StringBuilder(status.Describe()).AppendLine().AppendLine()
                .AppendLine("用量统计和错误上报由「设置」里的遥测开关管理。")
                .AppendLine("仅可撤回本程序添加的选项。已有设置和其他开关覆盖的选项会保留。");
            void Option(string key, bool covered, string add, string undo, string impact)
            {
                if (env.ValueKind == JsonValueKind.Object && env.TryGetProperty(key, out var v))
                {
                    if (managed.Contains(key) && v.ValueKind == JsonValueKind.String && v.GetString() == "1")
                        actions.Add(new(key, undo, true, "仅移除本程序添加的这一项。其他开关仍可能生效。继续吗？"));
                    else text.AppendLine($"{key} · 已有设置，保留原值");
                }
                else if (!covered) actions.Add(new(key, add, false, impact));
            }
            Option(Survey, status.Surveys, "关闭调查", "撤回调查设置", "将在当前用户配置中关闭满意度调查。继续吗？");
            Option(Feedback, status.Feedback, "关闭反馈", "撤回反馈设置", "将在当前用户配置中停用 /feedback、/bug 和 /share。继续吗？");
            Option(Traffic, status.Traffic, "关闭非必要联网", "撤回联网设置",
                "将关闭非必要联网，包括用量统计、错误上报和反馈。自动更新和远程控制也会停用。继续吗？");
            return (text.ToString().TrimEnd(), actions);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return ("无法读取隐私设置，请检查文件格式、大小和权限。", []);
        }
    }

    public bool Change(CodePrivacyAction action)
    {
        if (!Keys.Contains(action.Key) || !Check().Actions.Contains(action)) return false;
        var records = ClaudeCodeTelemetry.ReadRecord(_record);
        var previous = records.GetValueOrDefault(_settings, []);
        void Save(string[] keys)
        {
            if (keys.Length == 0) records.Remove(_settings);
            else records[_settings] = keys;
            ClaudeCodeTelemetry.SaveRecord(_record, records);
        }
        // Reserve ownership before adding a setting. If the file changes under us, undo the reservation.
        var changed = false;
        var reserved = false;
        try
        {
            ClaudeCodeTelemetry.Edit(_settings, env =>
            {
                if (action.Remove)
                {
                    if (!previous.Contains(action.Key) || env[action.Key]?.ToJsonString() != "\"1\"") return false;
                    env.Remove(action.Key);
                }
                else
                {
                    if (env.ContainsKey(action.Key)) return false;
                    Save(previous.Union([action.Key]).ToArray());
                    reserved = true;
                    env[action.Key] = "1";
                }
                return changed = true;
            });
        }
        catch
        {
            if (reserved) Save(previous);
            throw;
        }
        if (changed && action.Remove) Save(previous.Where(key => key != action.Key).ToArray());
        return changed;
    }
}
