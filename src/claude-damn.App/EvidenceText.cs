using ClaudeDamn.Core;

namespace ClaudeDamn.App;

/// <summary>Plain-text evidence shown in the detail panes of the old and the new UI.</summary>
internal static class EvidenceText
{
    public static IEnumerable<string> WebRtcLines(ClaudeDamnReport report)
    {
        if (report.Network.BrowserWebRtc is { } browser)
        {
            yield return
                $"浏览器 ICE  {browser.Status}  完成={browser.Complete}  {browser.Detail}";
            if (!string.IsNullOrWhiteSpace(browser.Error))
            {
                yield return $"浏览器错误  {browser.Error}";
            }

            if (browser.Errors is { Count: > 0 })
            {
                foreach (var error in browser.Errors)
                {
                    yield return
                        $"ICE 错误  {error.Url}  code={error.Code}  {error.Text}".TrimEnd();
                }
            }
            else
            {
                yield return "ICE 错误  未报告";
            }

            foreach (var candidate in browser.Candidates)
            {
                yield return
                    $"候选地址  {candidate.Address}  {candidate.Kind}/{candidate.AddressFamily}";
            }
        }
        else
        {
            yield return "浏览器 ICE  未执行";
        }

        yield return "原生 STUN";
        foreach (var result in report.Network.StunResults)
        {
            yield return
                $"{result.Server}:{result.Port}  {result.Status}  {result.Address}  {result.Detail}";
        }
    }
}
