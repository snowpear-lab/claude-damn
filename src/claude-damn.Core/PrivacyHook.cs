using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace ClaudeDamn.Core;

/// <summary>Claude Code invokes a fresh process for each event. Only fixed labels reach notifications.</summary>
public static class PrivacyHook
{
    internal const string Command = "privacy-hook";
    internal static readonly string[] Events = ["PreToolUse", "PostToolUse", "PostToolUseFailure"];
    internal static readonly string[] Modes = ["monitor", "ask", "block"];
    private const int MaxChars = 4 * 1024 * 1024;
    private static readonly string[] Categories = [.. PrivacyEvidence.Categories, "无法检查"];
    private static readonly string[] Actions = ["调用提醒", "请求确认", "请求拒绝", "返回提醒", "请求遮盖凭据", "错误返回提醒"];
    public static string PipeName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return $"{InstallationIdentity.Id}-privacy-{identity.User?.Value}";
        }
    }

    // The pipe is one-way and carries exactly two indexes. It is never used for an allow/deny decision.
    public static string? Notice(byte action, byte category) =>
        action < Actions.Length && category < Categories.Length ? $"{Actions[action]} · {Categories[category]}" : null;

    internal static int Run(string[] args, TextReader input, TextWriter output, bool notify = true, string? testPipe = null)
    {
        if (args.Length != 3 || !Modes.Contains(args[1]) || !Events.Contains(args[2])) return 2;
        var mode = args[1];
        var stage = args[2];
        var before = stage == "PreToolUse";
        var enforcing = mode != "monitor";
        void Send(int action, string category, object? verdict = null)
        {
            int index = Array.IndexOf(Categories, category);
            string message = "claude-damn · " + Notice((byte)action, (byte)index);
            if (category == "疑似凭据" && action is 3 or 5) message += "（未遮盖）";
            output.WriteLine(verdict == null
                ? JsonSerializer.Serialize(new { systemMessage = message })
                : JsonSerializer.Serialize(new { systemMessage = message, hookSpecificOutput = verdict }));
            output.Flush();
            if (notify) TryNotify((byte)action, (byte)index, testPipe);
        }
        void Gate(string category, bool deny) => Send(deny ? 2 : 1, category, new
        {
            hookEventName = "PreToolUse",
            permissionDecision = deny ? "deny" : "ask",
            permissionDecisionReason = $"claude-damn · {category}"
        });

        try
        {
            var buffer = new char[8192];
            var text = new System.Text.StringBuilder();
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (text.Length + count > MaxChars) throw new InvalidDataException();
                text.Append(buffer, 0, count);
            }
            using var doc = JsonDocument.Parse(text.ToString().TrimStart('\uFEFF'));
            var root = doc.RootElement;
            if (root.GetProperty("hook_event_name").GetString() != stage ||
                root.GetProperty("tool_name").GetString() is not { Length: > 0 } name) throw new InvalidDataException();
            if (before)
            {
                var data = root.GetProperty("tool_input");
                if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                string? argument = PrivacyEvidence.Arguments(name, data);
                if (name is "Bash" or "PowerShell" or "Read" && argument is null) throw new InvalidDataException();
                // A home directory in a path is too common to gate. No verdict means normal Claude permissions.
                var match = PrivacyEvidence.Matches(argument, false).FirstOrDefault();
                if (match == null) return 0;
                if (enforcing && match != "用户目录") Gate(match, mode == "block");
                else Send(0, match);
                return 0;
            }

            var failure = stage == "PostToolUseFailure";
            var result = root.GetProperty(failure ? "error" : "tool_response");
            var category = PrivacyEvidence.Matches(string.Join('\n', TextFields(result)), true).FirstOrDefault();
            if (category == null) return 0;
            if (!failure && enforcing && category == "疑似凭据" && Replacement(name, result) is { } replacement)
                Send(4, category, new { hookEventName = stage, updatedToolOutput = replacement });
            else Send(failure ? 5 : 3, category);
        }
        catch (Exception)
        {
            // Never echo a parser error, input fragment or original output to the user, model or a log.
            if (before && enforcing) Gate("无法检查", true);
            else Send(before ? 0 : 3, "无法检查");
        }
        return 0;
    }

    // Even OS-level pipe security checks can stall. A notification must never hold up a verdict.
    private static void TryNotify(byte action, byte category, string? testPipe)
    {
        Task.Run(() =>
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", testPipe ?? PipeName, PipeDirection.Out,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                pipe.Connect(35);
                pipe.Write([action, category]);
            }
            catch (Exception) { /* The tray is optional, including during sign-out. */ }
        }).Wait(150);
    }

    private static IEnumerable<string> TextFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var text in TextFields(item)) yield return text;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name is "base64" or "imageData") continue;
                if (field.Value.ValueKind == JsonValueKind.String)
                    yield return field.Name + "=" + field.Value.GetString();
                else foreach (var text in TextFields(field.Value)) yield return text;
            }
        }
    }

    // Never forward the original result, including unknown extra metadata, as part of a replacement.
    private static object? Replacement(string name, JsonElement result)
    {
        const string hidden = "[claude-damn: possible credential removed]";
        if (name.StartsWith("mcp__", StringComparison.Ordinal)) return hidden;
        if (name is "Bash" or "PowerShell" && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("stdout", out _) && result.TryGetProperty("stderr", out _))
            return new { stdout = hidden, stderr = "", interrupted = false, isImage = false };
        return null;
    }
}
