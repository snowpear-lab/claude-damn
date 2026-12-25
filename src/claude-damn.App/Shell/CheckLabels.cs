using ClaudeDamn.Core;

namespace ClaudeDamn.App.Shell;

internal static class CheckLabels
{
    /// <summary>Short status words for chips; the core labels carry symbols that do not suit the new UI.</summary>
    public static string Status(CheckStatus status) => status switch
    {
        CheckStatus.Ok => "通过",
        CheckStatus.Warn => "警告",
        CheckStatus.Fail => "失败",
        CheckStatus.Skip => "跳过",
        _ => "未验证"
    };

    public static string Status(CheckResult check) => check.NotQueried ? "未检测" : Status(check.Status);

    public static Tone Tone(CheckStatus status) => status switch
    {
        CheckStatus.Ok => Shell.Tone.Ok,
        CheckStatus.Warn => Shell.Tone.Warn,
        CheckStatus.Fail => Shell.Tone.Error,
        _ => Shell.Tone.Neutral
    };
}
