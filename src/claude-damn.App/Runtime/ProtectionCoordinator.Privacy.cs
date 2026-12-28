using System.IO;
using System.IO.Pipes;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

internal sealed partial class ProtectionCoordinator
{
    private readonly CancellationTokenSource _privacyStop = new();
    private readonly Queue<string> _privacyEvents = new();
    private long _nextPrivacyTip;

    // Receive only fixed codes, never command text or a response body. Enforcement does not depend on the UI.
    private async Task ListenForPrivacyAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(PrivacyHook.PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(1000);
                byte[] codes = new byte[2];
                await server.ReadExactlyAsync(codes, timeout.Token).ConfigureAwait(false);
                if (PrivacyHook.Notice(codes[0], codes[1]) is { } notice)
                    await _dispatcher.InvokeAsync(() => AddPrivacyEvent(notice, codes[0]), System.Windows.Threading.DispatcherPriority.Background, stop);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!stop.IsCancellationRequested) await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }

    private void AddPrivacyEvent(string notice, int action)
    {
        if (_exiting || _privacyStop.IsCancellationRequested) return;
        if (_privacyEvents.Count >= 32) _privacyEvents.Dequeue();
        _privacyEvents.Enqueue($"{DateTime.Now:HH:mm:ss} · {notice}");
        if (action == 0 && notice.EndsWith("用户目录", StringComparison.Ordinal)) return;
        if (Environment.TickCount64 < _nextPrivacyTip && action is 0 or 3) return;
        _nextPrivacyTip = Environment.TickCount64 + 5000;
        Notifier?.Notify("实时隐私监控", notice, warning: action is 2 or 4 or 5, timeoutMs: 4000);
    }

    public async Task PrivacyGuardAsync(string mode)
    {
        var result = await Task.Run(() => PrivacyGuard.Configure(mode));
        var text = result.Ok ? result.Text : "[失败] " + result.Text;
        if (mode == "status")
        {
            text += Environment.NewLine + Environment.NewLine + "本次运行收到的提醒（最多 32 条）";
            text += Environment.NewLine + (_privacyEvents.Count == 0 ? "暂无提醒" :
                string.Join(Environment.NewLine, _privacyEvents.Reverse()));
        }
        EmitTool(text, append: false);
    }
}
