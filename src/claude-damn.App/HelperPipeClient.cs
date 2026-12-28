using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClaudeDamn.Core;

namespace ClaudeDamn.App;

internal sealed record HelperCallResult(
    bool Success,
    string Detail,
    string? WfpState,
    string? WfpDetail = null,
    bool? FirewallApiOk = null,
    int? FirewallActiveRuleCount = null,
    string? FirewallDetail = null,
    string? HelperDetail = null,
    bool? FirewallPolicyEffective = null,
    string? TcpOnlyState = null,
    string? TcpOnlyDetail = null,
    bool GatewayReady = false,
    GatewayFlow? Flow = null,
    bool SupportsGatewayMonitoring = false,
    bool TransportFailure = false,
    bool SupportsGatewayCli = false,
    bool SupportsCliBlock = false,
    bool CliRelayBlocked = false,
    bool SupportsT3Only = false,
    bool T3OnlyBound = false,
    bool DesktopRelayBlocked = false,
    bool SupportsGatewayTools = false)
{
    public string? CliIssue => GatewayHealth.CliIssue(SupportsGatewayCli, SupportsCliBlock);
}

/// <summary>
/// Isolated named-pipe client for claude-damn.Helper with explicit connect/read/write
/// timeouts, automatic stale-token cache refresh retry, and shared-runtime + legacy path discovery.
/// </summary>
internal static class HelperPipeClient
{
    private const string PipeName = "claude-damn";
    private const int DefaultIoTimeoutMs = 12_000;
    private const int ConnectTimeoutMs = 3_000;

    public static async Task<HelperCallResult> SendAsync(
        string command,
        ClaudeDamnReport? report,
        string? timezoneId = null,
        string? adapterGuid = null,
        bool allowLoopback = false,
        IReadOnlyList<string>? adapterNames = null,
        int timeoutMs = DefaultIoTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        var tokenStore = new PipeTokenStore();
        var result = await SendOnceAsync(
            tokenStore.GetOrCreate(),
            command,
            report,
            timezoneId,
            adapterGuid,
            allowLoopback,
            adapterNames,
            timeoutMs,
            cancellationToken);

        // If Helper rotated/recreated pipe.token on startup, invalidate in-memory cache and retry once
        if (!result.Success &&
            result.Detail.Contains("认证失败", StringComparison.Ordinal))
        {
            tokenStore.InvalidateCache();
            result = await SendOnceAsync(
                tokenStore.GetOrCreate(),
                command,
                report,
                timezoneId,
                adapterGuid,
                allowLoopback,
                adapterNames,
                timeoutMs,
                cancellationToken);
        }

        return result;
    }

    public static string? FindHelperPath()
    {
        var candidates = new[]
        {
            // Preferred shared-runtime single-directory layout
            Path.Combine(AppContext.BaseDirectory, InstallationIdentity.HelperFile),
            // Legacy subfolder layout
            Path.Combine(AppContext.BaseDirectory, "helper", InstallationIdentity.HelperFile),
            // Local build output layout
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "helper-win-x64",
                InstallationIdentity.HelperFile))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    // Before elevation Windows lists the administrators group as deny-only, which IsInRole does not report.
    internal static bool IsAdministratorAccount(IEnumerable<Claim> claims) =>
        claims.Any(claim => claim.Value == "S-1-5-32-544");

    public static async Task<HelperCallResult> EnsureStartedAsync(
        CancellationToken cancellationToken = default)
    {
        var status = await SendAsync("status", null, timeoutMs: 5_000, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (status.Success || HelperInstance.IsRunning())
        {
            // A slow or failed status request must not spawn a second gateway owner.
            return status;
        }

        var helperPath = FindHelperPath();
        if (string.IsNullOrWhiteSpace(helperPath))
        {
            return new(false, $"找不到管理员助手程序 {InstallationIdentity.HelperFile}", null);
        }

        using (var identity = WindowsIdentity.GetCurrent())
        {
            // Another account's helper has its own pipe, token and data, so this app could never reach it.
            if (!IsAdministratorAccount(identity.Claims))
                return new(false, "当前 Windows 账号不是管理员，借用其他账号授权后仍连不上管理员助手。请把当前账号设为管理员，或登录管理员账号使用", null);
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = helperPath,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(helperPath)
            });
        }
        catch (Exception exception)
        {
            return new(false, $"管理员助手启动失败：{exception.Message}", null);
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(300, cancellationToken);
            status = await SendAsync("status", null, timeoutMs: 5_000, cancellationToken: cancellationToken);
            if (status.Success)
            {
                return status;
            }
        }

        return new(false, $"管理员助手未响应：{status.Detail}", null);
    }

    private static async Task<HelperCallResult> SendOnceAsync(
        string token,
        string command,
        ClaudeDamnReport? report,
        string? timezoneId,
        string? adapterGuid,
        bool allowLoopback,
        IReadOnlyList<string>? adapterNames,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var ioTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ioTimeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(2_000, timeoutMs)));

            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ioTimeout.Token))
            {
                // Do not spend the firewall recheck budget waiting for an
                // unreachable helper that cannot pause its relay.
                connectTimeout.CancelAfter(command == "gateway-status-retry" ? 300 : ConnectTimeoutMs);
                await pipe.ConnectAsync(connectTimeout.Token);
            }

            using var writer = new StreamWriter(
                pipe,
                new UTF8Encoding(false),
                4096,
                leaveOpen: true)
            {
                AutoFlush = true
            };
            using var reader = new StreamReader(
                pipe,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);

            var request = new
            {
                token,
                command,
                paths = report?.ProtectedProcesses
                    .Select(process => process.Path)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray() ?? Array.Empty<string>(),
                processIds = report?.ProtectedProcesses
                    .Select(process => process.ProcessId)
                    .ToArray() ?? Array.Empty<int>(),
                timezoneId,
                adapterGuid,
                allowLoopback,
                adapterNames,
                // The helper ends Claude when this process is gone, even after a crash.
                appProcessId = Environment.ProcessId
            };

            var payload = JsonSerializer.Serialize(request);
            await writer.WriteLineAsync(payload.AsMemory(), ioTimeout.Token);
            var response = await reader.ReadLineAsync(ioTimeout.Token);
            if (string.IsNullOrWhiteSpace(response))
            {
                return new HelperCallResult(false, "管理员助手没有返回结果", null, TransportFailure: true);
            }

            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            var success = root.TryGetProperty("ok", out var ok) && ok.GetBoolean();
            var wfpState = root.TryGetProperty("wfpState", out var wfpProp) ? wfpProp.GetString() : null;
            var wfpDetail = root.TryGetProperty("wfpDetail", out var wfpDetProp) ? wfpDetProp.GetString() : null;
            bool? fwApiOk = root.TryGetProperty("firewallApiOk", out var fwOkProp) && fwOkProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? fwOkProp.GetBoolean()
                : null;
            int? fwCount = root.TryGetProperty("firewallActiveRuleCount", out var fwCntProp) && fwCntProp.TryGetInt32(out var cnt)
                ? cnt
                : null;
            var fwDetail = root.TryGetProperty("firewallDetail", out var fwDetProp) ? fwDetProp.GetString() : null;
            var helperDetail = root.TryGetProperty("helperDetail", out var hDetProp) ? hDetProp.GetString() : null;
            bool? effective = root.TryGetProperty("firewallPolicyEffective", out var effectiveProp) &&
                effectiveProp.ValueKind is JsonValueKind.True or JsonValueKind.False ? effectiveProp.GetBoolean() : null;
            var tcpState = root.TryGetProperty("tcpOnlyState", out var tcpProp) ? tcpProp.GetString() : null;
            var tcpDetail = root.TryGetProperty("tcpOnlyDetail", out var tcpDetailProp) ? tcpDetailProp.GetString() : null;
            var detail = success
                ? root.TryGetProperty("detail", out var detProp) && !string.IsNullOrWhiteSpace(detProp.GetString())
                    ? detProp.GetString()!
                    : root.TryGetProperty("timezoneId", out var timezone)
                        ? timezone.GetString() ?? "管理员助手已确认"
                        : "管理员助手已确认"
                : root.TryGetProperty("error", out var error)
                    ? error.GetString() ?? "管理员助手拒绝命令"
                    : "管理员助手拒绝命令";

            var guarded = GatewayHealth.SupportsRouteGuard(root);
            var sample = command == "gateway-flow" && success && root.TryGetProperty("flow", out var flow)
                ? flow.Deserialize<GatewayFlow>() : null;
            if (!guarded && sample != null) sample = sample with { Health = null };
            return new HelperCallResult(success, detail, wfpState, wfpDetail, fwApiOk, fwCount, fwDetail, helperDetail,
                effective, tcpState, tcpDetail,
                root.TryGetProperty("gatewayReady", out var ready) && ready.ValueKind == JsonValueKind.True,
                sample, guarded, SupportsGatewayCli: GatewayHealth.SupportsCli(root),
                SupportsCliBlock: GatewayHealth.SupportsCliBlock(root),
                CliRelayBlocked: root.TryGetProperty("cliBlocked", out var blocked) && blocked.ValueKind == JsonValueKind.True,
                SupportsT3Only: GatewayHealth.SupportsT3Only(root), T3OnlyBound: GatewayHealth.T3OnlyBound(root),
                DesktopRelayBlocked: root.TryGetProperty("desktopBlocked", out var desktop) && desktop.ValueKind == JsonValueKind.True,
                SupportsGatewayTools: GatewayTools.Supported(root));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HelperCallResult(false, "管理员助手管道连接或读取超时", null, TransportFailure: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException)
        {
            return new HelperCallResult(false, "管理员助手管道通信中断", null, TransportFailure: true);
        }
        catch (Exception exception)
        {
            return new HelperCallResult(false, exception.Message, null);
        }
    }
}
