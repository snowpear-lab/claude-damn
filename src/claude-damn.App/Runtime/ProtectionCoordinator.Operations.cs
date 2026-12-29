using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using ClaudeDamn.Core;

namespace ClaudeDamn.App.Runtime;

internal enum SettingsMessageTarget { Settings, Telemetry, Both }

/// <summary>A settings status line. <c>ToneKey</c> null keeps the current colour.</summary>
internal sealed record SettingsMessage(string Text, string? ToneKey, SettingsMessageTarget Target);

/// <summary>Maintenance, settings, account and update operations. UI supplies input and shows the outcome.</summary>
internal sealed partial class ProtectionCoordinator
{
    // ---------------------------------------------------------------- tools

    public Task<bool> ReconnectHelperAsync() => RunExclusiveAsync("正在启动 / 重连管理员助手…", async () =>
    {
        try
        {
            var ready = (await EnsureHelperAvailableAsync()).Success;
            if (ready)
            {
                var (restoreStaleTimezone, runFullCheck) =
                    ProtectionPolicyEvaluator.PlanHelperReconnect(_timezoneRecoveryReady, _lastReport);
                if (restoreStaleTimezone)
                {
                    _timezoneRecoveryReady = await RestoreStaleTimezoneAsync();
                }

                await ApplySavedTcpOnlyAsync();
                AppendToolOutput("[通过] 管理员助手受限命名管道已连接就绪。");
                // The gateway lived in the old assistant, and the new one does not start it by itself.
                if (_config.IndependentGatewayEnabled &&
                    await _helper.SendAsync("gateway-flow", null, timeoutMs: 5000) is { TransportFailure: false, Flow: null })
                    AppendToolOutput("[提示] 独立网关没有随助手恢复，Claude 现在不能联网。请回首页点击「重启独立网关」。");
                _logger.LogAction("reconnect-helper", "ok", 0, enabled: _config.LoggingEnabled);
                var report = await RunCheckAsync(runFullCheck);
                if (!runFullCheck && !_fullCheckPending &&
                    ProtectionPolicyEvaluator.ShouldSyncTimezoneAfterReconnect(_timezoneRecoveryReady, _config, report))
                {
                    await EnsureExitTimezoneAsync(report!);
                }
            }
            else
            {
                var detail = string.IsNullOrWhiteSpace(_timezoneOperationError)
                    ? "未能连接到管理员助手（请确认已批准 UAC 提权）"
                    : _timezoneOperationError;
                AppendToolOutput($"[失败] {detail}");
                _logger.LogAction("reconnect-helper", "fail", 0, enabled: _config.LoggingEnabled);
            }
        }
        catch (Exception ex)
        {
            AppendToolOutput($"[失败] 重连管理员助手异常：{ex.Message}");
        }
    });

    public async Task<GatewayFlow?> ReadFlowAsync(CancellationToken token)
    {
        if (!_config.IndependentGatewayEnabled || _exiting) return null;
        var result = await _helper.SendAsync("gateway-flow", null, timeoutMs: 1500, cancellationToken: token);
        return result.Flow;
    }

    public IGatewaySetup Gateway => _services.Gateway;

    public async Task<int?> SetVergePortAsync(string input)
    {
        int? saved = null;
        await RunExclusiveAsync("", async () =>
        {
            try
            {
                SyncExternalConfigIfChanged();
                var before = _configFingerprint;
                var source = ClashSource.For(_config);
                if (!source.IsVerge || ProxyClientModes.Normalize(_config.ProxyClientMode) is not
                    (ProxyClientModes.Auto or ProxyClientModes.ClashVerge))
                    throw new InvalidOperationException("请先在设置中选择 Clash Verge。");
                void CheckStopped()
                {
                    if (ClashSource.IsVergeRunning())
                        throw new InvalidOperationException("请从托盘完全退出 Clash Verge 后再写入。");
                }
                CheckStopped();
                var change = await Task.Run(() => new ClashVergePort(source.Folder, input));
                if (!_prompt.Confirm("更改 Clash Verge 混合端口",
                    $"{change.Previous} → {change.Port}\n{change.Folder}\n\n" +
                    "将在原目录备份并更新 Clash Verge 配置。下次启动时生效，所有使用此代理的程序都会受影响。\n" +
                    "请同步修改手动指定端口的程序（如 Git）。独立网关需要重新识别并保存上游。",
                    action: "备份并写入")) return;
                if (_exiting || _allowExit || before != _configFingerprint || !_configStore.IsCurrent(before)) return;
                await Task.Run(() => { CheckStopped(); change.Save(); });
                saved = change.Port;
            }
            catch (Exception ex)
            {
                _prompt.Alert("未能更改混合端口", ex.Message);
            }
        });
        return saved;
    }

    public void ShowCliModeNotice() => _prompt.Alert("Claude CLI 未接入",
        "当前使用系统 TUN。要单独保护 Claude CLI，请先停用系统 TUN 托管模式，再启用独立网关。");

    public async Task<bool> ChangeIndependentAsync(bool enable, GatewayUpstream? local = null)
    {
        var changed = false;
        await RunExclusiveAsync("正在检查独立网关配置…", async () =>
            changed = await ChangeIndependentCoreAsync(enable, local));
        if (changed && enable) await OfferGatewaySshAsync();
        return changed;
    }

    private async Task<bool> ChangeIndependentCoreAsync(bool enable, GatewayUpstream? local)
    {
        try
        {
            SyncExternalConfigIfChanged();
            if (_config.ManagedGatewayEnabled)
                throw new InvalidOperationException("请先使用 gateway-disable 停用系统 TUN。");
            var before = _configFingerprint;
            if ((await Task.Run(_services.FindClaudeProcesses)).Count != 0)
                throw new InvalidOperationException("请完全退出 Claude 后再切换。");
            var candidate = _config with { IndependentGatewayEnabled = enable, WfpStrictEnabled = true, WfpAllowLoopback = false };
            GatewayUpstream? saved = null;
            GatewayUpstream? profile = null;
            var notice = "";
            if (enable)
            {
                ClaudeDamnConfigStore.SanitizeAndValidate(candidate, true);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_checkCancellation.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(9));
                saved = Gateway.Read();
                profile = local ?? saved;
                if (profile == null)
                    profile = await Gateway.DetectAsync(_config, timeout.Token)
                        ?? throw new InvalidOperationException("未识别可用的 SOCKS5 上游。请启动 Clash Verge 或 FlClash，或点击「配置上游」填写本机端口。使用 v2rayN、sing-box 等代理时，也在那里选择。");
                else
                {
                    if (saved?.Server == profile.Server && saved.Port == profile.Port && saved.ExitOnly == profile.ExitOnly) profile = saved;
                    if (profile.ExitIssue(_config) is { } issue) throw new InvalidOperationException(issue);
                    await profile.CheckUpstreamAsync(timeout.Token);
                }
                notice = $"SOCKS5 上游 {profile.Server}:{profile.Port} · 握手通过。\n" +
                    (profile.ExitOnly
                        ? "只核验出口：网关读不到这个代理的分流规则，保护弱于 Clash 模式。\n" +
                            "· 代理程序重启，或出口不符合预期时，会断开连接并暂停转发。出口约每 15 秒核验一次，两次核验之间切到直连可能来不及发现。\n" +
                            "· 请在代理中关闭对 Claude 域名的直连规则。\n" +
                            (string.IsNullOrWhiteSpace(_config.ExpectedExitIp) && !_config.ExitIpAllowlistEnabled
                                ? $"· 目前只核对国家（{_config.ExpectedExitCountry}）。如果你就在这个国家，直连不会被发现，请改填出口 IP。\n" : "")
                        : profile.Server == "127.0.0.1"
                        ? "网关会持续核验本机 Clash。切到直连、无法确认代理路径或控制器失联时会断开连接并暂停转发。\n"
                        : "私网 SOCKS5 上游无法通过本机 Clash 核验，请确认它不会回退到直连。\n") +
                    (profile == saved ? "" : "将请求管理员授权，写入独立网关与系统 TUN 共用的上游配置。\n") +
                    (saved != null && profile != saved ? $"将替换 {saved.Server}:{saved.Port}，新配置不转发显式 IPv6 目标。\n" : "");
            }
            if (enable && candidate.SyncExitTimezone)
                notice += "Windows 时区将跟随网关出口，影响整台电脑。退出时恢复，可在「设置 → 出口与地区」关闭。\n";
            if (enable && _config.GatewayToolPaths is { Count: > 0 } selected)
                notice += GatewayTools.Warning + "\n" + string.Join("\n", selected) + "\n\n";
            if (!_prompt.Confirm(enable ? "启用 Claude 独立网关" : "停用 Claude 独立网关",
                enable ? notice + "只允许 Claude 访问本机专用 TCP 端口。UDP、QUIC、其他回环和直连将被阻断。独立模式采用专用检查，不执行原 TUN 体检。是否继续？"
                    : "停用会移除 Claude 的 WFP 出站锁。请在恢复原 VPN 后重新绑定 WFP，再启动 Claude。" +
                        (_config.GatewayBrowserEnabled ? "浏览器会改回原来的代理设置。" : "") +
                        (_config.GatewaySshEnabled == true ? "ssh 配置中由 claude-damn 添加的几行会被删除。" : "") + "是否继续？",
                action: enable ? "启用网关" : "停用网关")) return false;
            void CheckConfig()
            {
                if (_exiting || _allowExit || before != _configFingerprint || !_configStore.IsCurrent(before))
                    throw new InvalidOperationException("配置已改变或程序正在退出，已取消切换。");
            }
            CheckConfig();
            var helper = await _helper.EnsureStartedAsync();
            if (!helper.Success) throw new InvalidOperationException(helper.Detail);
            CheckConfig();
            if (profile != null)
            {
                if (!helper.SupportsGatewayMonitoring) throw new InvalidOperationException(GatewayHealth.UpdateHelper);
                if (candidate.ProtectCli && helper.CliIssue is { } issue)
                    throw new InvalidOperationException(issue);
                if (candidate.GatewayToolPaths is { Count: > 0 } &&
                    (!helper.SupportsGatewayTools || !GatewayTools.FilesValid(candidate.GatewayToolPaths)))
                    throw new InvalidOperationException(GatewayTools.NotBound);
                if (candidate.GatewayT3Only && !helper.SupportsT3Only)
                    throw new InvalidOperationException(GatewayHealth.UpdateHelperForT3Only);
                if (profile != saved)
                {
                    await Gateway.InstallAsync(profile, saved);
                    CheckConfig();
                }
                if (Gateway.Read() != profile) throw new InvalidOperationException("上游已变化，请重新确认地址。");
                _configStore.Save(candidate, true);
                SyncExternalConfigIfChanged();
            }
            if (!await EnterCheckAsync()) return false;
            HelperCallResult result;
            try
            {
                if (!enable) CheckConfig();
                result = await _helper.SendAsync(enable ? "gateway-start-claude" : "gateway-disable", null, timeoutMs: 20000);
                if (result.Success && !enable)
                {
                    CheckConfig();
                    await RemoveCliBlockForDisableAsync();
                    CheckConfig();
                    _configStore.Save(candidate, true);
                    SyncExternalConfigIfChanged();
                }
            }
            finally { _checkGate.Release(); }
            await SyncBrowserAsync(waitForEntrance: enable && result.Success);
            if (result.Success) await SyncSshAsync();
            await RunCheckAsync(true);
            if (!result.Success) throw new InvalidOperationException(result.Detail);
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { _prompt.Alert("已取消管理员授权", "未切换独立网关。"); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException)
        { _prompt.Alert("独立网关未完成切换", "请检查代理是否运行、端口是否支持免认证 SOCKS5，或点击「配置上游」重新识别。"); }
        catch (Exception ex) { _prompt.Alert("独立网关未完成切换", ex.Message); }
        return false;
    }

    public Task<bool> ChangeGatewayCliAsync(bool enable, bool t3Only = false) => RunExclusiveAsync("正在检查 Claude CLI…", async () =>
    {
        try
        {
            SyncExternalConfigIfChanged();
            var before = _configFingerprint;
            var scope = !enable ? GatewayCliScope.Off : t3Only ? GatewayCliScope.T3Only : GatewayCliScope.All;
            if (enable && !t3Only && _services.FindClaudeCli().Count == 0)
                throw new InvalidOperationException(ClaudeCliLauncher.NotFound);
            if (!_prompt.Confirm(enable ? "让 Claude CLI 走独立网关" : "取消 Claude CLI 走独立网关",
                enable && t3Only ? T3CodeLauncher.DedicatedNotice + "\n\n" + T3CodeLauncher.DedicatedExecutable
                    : enable ? ClaudeCliLauncher.EnableNotice(_services.UsesLocalApi(), _config.DisableCliTelemetry)
                    : _config.GatewayT3Only ? "关闭后，T3 Code 专用 Claude 将失去出站限制，网关不再为它转发。是否继续？"
                    : "关闭后，独立网关不再限制独立安装的 Claude CLI，也不再为它转发。CLI 将按自己的代理设置联网，请同时移除 T3 Code 等工具里的代理变量。是否继续？",
                action: enable ? "启用" : "关闭")) return;
            if (enable) await CheckCliSupportAsync(t3Only);
            if (enable && t3Only) await EnsureT3CopyAsync();
            if (!await SaveCliScopeAsync(scope, before)) return;
            if (_config.IndependentGatewayEnabled) await RunCheckAsync(true);
            else State.StatusLine = enable ? "已选择 Claude CLI，启用独立网关后开始防护" : "已取消 Claude CLI 接入";
        }
        catch (Exception ex) { _prompt.Alert("Claude CLI 设置未更改", ex.Message); }
    });

    public Task<bool> ChangeGatewayBrowserAsync(bool enable) => RunExclusiveAsync("正在检查浏览器接入…", async () =>
    {
        try
        {
            SyncExternalConfigIfChanged();
            var before = _configFingerprint;
            if (enable && _config.IndependentGatewayEnabled)
            {
                var helper = await _helper.EnsureStartedAsync();
                if (!helper.Success) throw new InvalidOperationException(helper.Detail);
                if (await ReadFlowAsync(_checkCancellation.Token) is { Browser: null })
                    throw new InvalidOperationException(BrowserRoute.UpdateHelper);
            }
            if (!_prompt.Confirm(enable ? "让浏览器访问 Claude 时走独立网关" : "取消浏览器走独立网关",
                enable ? "将在 Windows 代理设置中写入一个脚本，让浏览器把 Claude 相关域名交给独立网关，其他网站照常访问。\n\n" +
                    "网关未运行或暂停转发时，浏览器打不开 Claude 网页，不会改走直连。暂停转发期间，Stripe、Cloudflare 验证、Google 登录等共用域名也打不开。\n\n" +
                    "Clash 的系统代理开启时，浏览器仍走系统代理。Firefox 需要在网络设置中选择「使用系统代理设置」。是否继续？"
                    : "关闭后，浏览器按原来的代理设置访问 Claude。如果没有开启 TUN 或系统代理，Claude 网站会看到你的真实 IP。是否继续？",
                action: enable ? "启用" : "关闭")) return;
            if (!await EnterCheckAsync()) return;
            try
            {
                if (_exiting || _allowExit || before != _configFingerprint || !_configStore.IsCurrent(before))
                    throw new InvalidOperationException("配置已改变或程序正在退出，已取消切换。");
                _configStore.Save(_config with { GatewayBrowserEnabled = enable }, true);
                SyncExternalConfigIfChanged();
            }
            finally { _checkGate.Release(); }
            await SyncBrowserAsync(waitForEntrance: enable);
            if (_config.IndependentGatewayEnabled) await RunCheckAsync(true);
            else State.StatusLine = enable ? "已选择浏览器接入，启用独立网关后生效" : "已取消浏览器接入";
        }
        catch (Exception ex) { _prompt.Alert("浏览器接入设置未更改", ex.Message); }
    });

    /// <summary>Asks once whether ssh started by Claude should use the gateway. After that only the switch changes it.</summary>
    public async Task OfferGatewaySshAsync()
    {
        var waited = false;
        // Claude is often started right after an update. The question then has to wait, not to be dropped.
        while (!_exiting && !_allowExit && _config is { IndependentGatewayEnabled: true, GatewaySshEnabled: null } && !_blocked)
        {
            if (await RunExclusiveAsync("", () => AskGatewaySshAsync(waited))) return;
            waited = true;
            await WaitUntilIdleAsync();
        }
    }

    private async Task AskGatewaySshAsync(bool waited)
    {
        try
        {
            // Lines pasted by hand are an answer as well.
            var set = await Task.Run(_services.Ssh.IsSet);
            if (!set && !await Task.Run(_services.Ssh.CanOffer)) return;
            // By now Claude may cover the window, and an unseen question would hold up everything else.
            if (!set && waited) _prompt.ShowMainWindow();
            var enable = set || _prompt.Choose("让 Claude 里的 ssh 也走独立网关",
                SshNotice() + "\n\n只询问这一次，之后可在首页的「配置上游」中更改。", "立即设置", "暂不设置");
            await SaveSshAsync(enable);
        }
        catch (Exception ex) { _prompt.Alert("ssh 设置未更改", ex.Message); }
    }

    private async Task WaitUntilIdleAsync()
    {
        // Continues later, so that an operation started by the one that just ended goes first.
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (!OperationInProgress) idle.TrySetResult();
        }
        State.PropertyChanged += Changed;
        try
        {
            if (OperationInProgress) await idle.Task;
        }
        finally { State.PropertyChanged -= Changed; }
    }

    public Task<bool> ChangeGatewaySshAsync(bool enable) => RunExclusiveAsync("正在检查 ssh 配置…", async () =>
    {
        try
        {
            if (!_prompt.Confirm(enable ? "让 Claude 里的 ssh 也走独立网关" : "取消 Claude 里的 ssh 走独立网关",
                enable ? SshNotice() : "将从 ssh 配置中删除 claude-damn 添加的几行。之后 Claude 里的 ssh 会尝试直连，claude-damn 发现后会断开 Claude。是否继续？",
                warning: !enable, action: enable ? "立即设置" : "关闭")) return;
            await SaveSshAsync(enable);
            State.StatusLine = !enable ? "已取消 Claude 里的 ssh 接入"
                : _config.IndependentGatewayEnabled ? "Claude 里的 ssh 已改走独立网关" : "已选择 ssh 接入，启用独立网关后生效";
        }
        catch (Exception ex) { _prompt.Alert("ssh 设置未更改", ex.Message); }
    });

    private string SshNotice() => SshNotice(_services.Ssh.Lines, _services.Ssh.OtherProxies());

    internal static string SshNotice(string lines, int others) =>
        "Claude 启动的 ssh（包括 git 的 ssh 推送）默认直连，会让 claude-damn 断开 Claude。设置后改走独立网关。\n\n" +
        "· 普通终端里的 ssh 启动约慢半秒。若该路径已加入工具严格模式，普通终端也无法直连。\n" +
        "· 代理节点不放行 ssh 端口时会连不上，不会改为直连。\n" +
        (others > 0 ? "· " + ClaudeSshConfig.OtherProxyNote(others) + "\n" : "") +
        "· 停用独立网关或卸载 claude-damn 时会自动删除。\n\n" +
        "将在 ssh 配置文件末尾加入下面几行。原有设置不变，修改前会先备份。\n\n" + lines.ReplaceLineEndings("\n");

    // The file first: lines without the setting do no harm, the reverse would claim a protection that is not there.
    private async Task SaveSshAsync(bool enable)
    {
        if (!await EnterCheckAsync()) return;
        try
        {
            // A check may have saved other settings while the question was open. They have no part in it.
            SyncExternalConfigIfChanged();
            if (!_configStore.IsCurrent(_configFingerprint)) throw new InvalidOperationException("配置不可读或已变更，请重试");
            var on = enable && _config.IndependentGatewayEnabled;
            // Without lines of ours there is nothing to remove, whatever state the file is in.
            if (on || _config.GatewaySshEnabled == true) await Task.Run(() => _services.Ssh.Sync(on));
            _configStore.Save(_config with { GatewaySshEnabled = enable }, true);
            SyncExternalConfigIfChanged();
            State.SshIssue = null;
        }
        finally { _checkGate.Release(); }
    }

    /// <summary>Follows a new installation folder and the gateway switch. Only after the user agreed to the lines.</summary>
    private async Task SyncSshAsync()
    {
        if (_config.GatewaySshEnabled != true) return;
        var on = _config.IndependentGatewayEnabled;
        try
        {
            await Task.Run(() => _services.Ssh.Sync(on));
            State.SshIssue = null;
        }
        catch (Exception ex)
        {
            State.SshIssue = ex.Message;
            AppendToolOutput($"[警告] ssh 配置未更新：{ex.Message}");
            // Otherwise the next ssh connects directly and ends Claude without any hint at the cause.
            Notifier?.Notify("ssh 配置未更新", ex.Message, warning: true, timeoutMs: 8000);
        }
    }

    /// <summary>Opens Claude's own window, and only while the gateway can carry it.</summary>
    public Task<bool> OpenClaudeWindowAsync() => RunExclusiveAsync("正在检查专用窗口的线路…", async () =>
    {
        var status = "专用窗口未打开";
        try
        {
            SyncExternalConfigIfChanged();
            var flow = await ReadFlowAsync(_checkCancellation.Token);
            if (flow is { DesktopBlocked: false } && ProtectionPolicyEvaluator.PendingExit(_config, flow.Health) is { } exit)
            {
                if (!await AcceptExitAsync(exit)) return;
                await RunCheckAsync(true);
                flow = await ReadFlowAsync(_checkCancellation.Token);
            }
            if (ClaudeWindow.Issue(_config, flow) is { } issue) throw new InvalidOperationException(issue);
            if (await ClaudeWindow.RouteNoticeAsync(_services.GuardWindow(flow!), _checkCancellation.Token) is { } notice)
            {
                _prompt.ShowMainWindow();
                if (!_prompt.Confirm("部分登录域名会被拒绝", notice + "\n\n仍要打开专用窗口吗？", action: "仍然打开")) return;
            }
            _services.OpenWindow(ClaudeWindow.Home, _config, _lastReport?.Network.ExpectedLocale);
            status = "已打开 Claude 专用窗口";
        }
        catch (Exception ex)
        {
            _prompt.ShowMainWindow();
            _prompt.Alert(status, ex.Message);
        }
        finally { State.StatusLine = status; }
    });

    /// <summary>Brings the Windows proxy script in line with the setting and the gateway.</summary>
    internal async Task SyncBrowserAsync(bool waitForEntrance = false)
    {
        await _browserGate.WaitAsync();
        try
        {
            // The helper opens its entrance within a second of the change.
            for (var tries = waitForEntrance ? 6 : 0; ; tries--)
            {
                GatewayFlow? flow = null;
                if (_config.GatewayBrowserEnabled)
                {
                    try { flow = await ReadFlowAsync(CancellationToken.None); }
                    catch (Exception) { /* Without an answer the setting stays as it is. */ }
                }
                var config = _config;
                State.BrowserRoute = await Task.Run(() => _browser.Sync(config, flow));
                if (tries <= 0 || flow == null || State.BrowserRoute != BrowserRouteState.Waiting) return;
                await Task.Delay(500);
            }
        }
        finally { _browserGate.Release(); }
    }

    private async Task CheckCliSupportAsync(bool t3Only)
    {
        if (!_config.IndependentGatewayEnabled) return;
        var helper = await _helper.EnsureStartedAsync();
        if (!helper.Success) throw new InvalidOperationException(helper.Detail);
        if (helper.CliIssue is { } issue) throw new InvalidOperationException(issue);
        if (t3Only && !helper.SupportsT3Only) throw new InvalidOperationException(GatewayHealth.UpdateHelperForT3Only);
    }

    private bool HasT3Copy() =>
        _services.FindClaudeCli().Contains(T3CodeLauncher.DedicatedExecutable, StringComparer.OrdinalIgnoreCase);

    private async Task EnsureT3CopyAsync()
    {
        if (HasT3Copy()) return;
        State.StatusLine = "正在准备 T3 Code 专用 Claude…";
        await _services.PrepareT3Copy();
    }

    private async Task<bool> SaveCliScopeAsync(GatewayCliScope scope, string? before)
    {
        if (!await EnterCheckAsync()) return false;
        try
        {
            void EnsureCurrent()
            {
                if (_exiting || _allowExit || before != _configFingerprint || !_configStore.IsCurrent(before))
                    throw new InvalidOperationException("配置已改变或程序正在退出，已取消切换。");
            }
            EnsureCurrent();
            if (scope == GatewayCliScope.Off) await RemoveCliBlockForDisableAsync();
            EnsureCurrent();
            // The helper reads this setting itself and rebuilds the WFP rules on its next verification.
            _configStore.Save(_config.WithCliScope(scope), true);
            SyncExternalConfigIfChanged();
            return true;
        }
        finally { _checkGate.Release(); }
    }

    private async Task RemoveCliBlockForDisableAsync()
    {
        if (!State.CliBlocked && !_stateStore.Load().CliBlocked) return;
        var cleared = await SendHelperAsync("cli-clear-block", null);
        if (!cleared.Success)
            throw new InvalidOperationException($"未能解除 Claude CLI 阻断，请重连管理员助手后重试。{cleared.Detail}");
        ClearCliTrip();
        RecordNetworkEvent(NetworkEventKind.CliRecovered);
    }

    public Task<bool> LaunchT3CodeAsync() => RunExclusiveAsync("正在检查 T3 Code 的 Claude CLI…", async () =>
    {
        try
        {
            SyncExternalConfigIfChanged();
            if (!_config.IndependentGatewayEnabled)
                throw new InvalidOperationException("请先启用独立网关，再启动 T3 Code。");
            // The block follows the selected scope, so it must be cleared before the setup can change that.
            if (State.CliBlocked || _stateStore.Load().CliBlocked)
                throw CliBlocked("Claude CLI 已阻断，请在首页点击「检查并恢复 CLI」。");
            var executable = _services.FindT3Code() ?? throw new InvalidOperationException(T3CodeLauncher.NotFound);
            var configured = await ConfigureT3CodeAsync();
            if (configured == null) return;

            var cli = await VerifyT3LaunchAsync(configured == true);
            if (cli is null) return;
            // Sign-in goes through the gateway too, so it waits for the check above.
            if (_config.GatewayT3Only && await SignInT3Async(configured == true))
                cli = await VerifyT3LaunchAsync(false);
            if (cli is null) return;
            _services.StartT3Code(executable);
            State.StatusLine = _config.GatewayT3Only && State.T3SignedOut == true
                ? "已打开 T3 Code，Claude 账号尚未登录。可在首页点击「登录并启动」"
                : "已打开 T3 Code，在项目中选择 Claude 即可开始会话";
            _logger.LogAction("launch-t3", "ok", 0, cli.Checks, _config.LoggingEnabled);
        }
        catch (Exception ex)
        {
            State.StatusLine = $"未启动 T3 Code：{ex.Message}";
            _logger.LogAction("launch-t3", "blocked", 0, enabled: _config.LoggingEnabled);
            _prompt.ShowMainWindow();
            _prompt.Alert("未启动 T3 Code", ex.Message);
        }
    });

    private InvalidOperationException CliBlocked(string reason) => new(State.CliTrip is { } trip
        ? $"Claude CLI 已阻断。{trip.Summary}\n请在首页点击「检查并恢复 CLI」。" : reason);

    // A prompt or a sign-in can outlive the gateway proof. Always take the sample after it.
    // Null when the user did not confirm a new exit.
    private async Task<ClaudeDamnReport?> VerifyT3LaunchAsync(bool full)
    {
        var version = _networkChanges.Version;
        var report = await RunCheckAsync(full || _lastReport?.Cli is null || _fullCheckPending);
        if (report is not null && !State.CliBlocked && (report = await ConfirmExitAsync(report)) is null) return null;
        var cli = report?.Cli;
        var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(cli, State.CliBlocked, false);
        if (!gate.Allowed) throw CliBlocked(gate.Reason);
        if (!_config.ProtectCli || _fullCheckPending || !NetworkCurrent(version) ||
            !ReferenceEquals(report, _lastReport) || !_configStore.IsCurrent(_configFingerprint) ||
            _stateStore.Load().CliBlocked || cli?.Network.CliRelayBlocked == true ||
            !ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, cli, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("网关、配置或检查结果发生变化，请重新检查后启动。");
        if (_services.MissingT3Proxies(_config.DisableCliTelemetry, _config.GatewayT3Only).Count > 0 ||
            _config.GatewayT3Only && cli?.Network.T3SettingsVerified != true)
            throw new InvalidOperationException("T3 Code 的 Claude 提供方设置未通过复核，请重新检查。");
        return cli!;
    }

    /// <summary>
    /// Opens the official sign-in for each signed-out account. True when it ran. An account that stays signed out
    /// does not stop the launch: T3 Code has other providers.
    /// </summary>
    private async Task<bool> SignInT3Async(bool confirmed)
    {
        var accounts = await ReadT3SignInAsync();
        if (accounts.Count == 0) return false;
        var inWindow = await CanSignInInWindowAsync();
        if (!confirmed && !_prompt.Choose("登录 Claude 账号",
            $"T3 Code 的 Claude 提供方还没有登录：{string.Join("、", accounts.Select(a => a.Name))}。\n\n" +
            "点击「登录」会打开 Claude 官方登录窗口和浏览器。在网页中授权后会自动完成，随后打开 T3 Code。\n\n" +
            (inWindow ? "网页会优先在 Claude 专用窗口打开。如果打开的是默认浏览器，可把网址复制到专用窗口继续。\n\n" : "") +
            "如果网页要求粘贴授权码，请把完整内容粘贴到登录窗口。不使用的提供方可在 T3 Code 中停用。",
            "登录", "暂不登录")) return false;
        var sw = Stopwatch.StartNew();
        foreach (var account in accounts)
        {
            State.CurrentOperation = State.StatusLine = $"请在浏览器中完成 {account.Name} 的 Claude 授权，关闭登录窗口可取消…";
            await _services.SignInT3(account, _config.DisableCliTelemetry, inWindow, _checkCancellation.Token);
        }
        await ReadT3SignInAsync();
        _logger.LogAction("sign-in-t3", State.T3SignedOut == true ? "incomplete" : "ok", sw.ElapsedMilliseconds,
            enabled: _config.LoggingEnabled);
        return true;
    }

    // Without it the sign-in opens in the default browser, as it does for the CLI itself.
    private async Task<bool> CanSignInInWindowAsync()
    {
        try
        {
            return await ClaudeWindow.CanSignInAsync(_config, await ReadFlowAsync(_checkCancellation.Token),
                _services.GuardWindow, _checkCancellation.Token);
        }
        catch (Exception) { return false; }
    }

    private async Task<IReadOnlyList<T3Account>> ReadT3SignInAsync()
    {
        var accounts = await _services.FindSignedOutT3(_config.DisableCliTelemetry, _checkCancellation.Token);
        State.T3SignedOut = accounts.Count > 0;
        return accounts;
    }

    // Asking starts the CLI. An account known to be signed in is asked again only before a launch.
    private Task RefreshT3SignInAsync() =>
        !_exiting && _config.GatewayT3Only && !State.CliBlocked && State.T3SignedOut != false &&
        _lastReport?.Cli?.Network.T3SettingsVerified == true ? ReadT3SignInAsync() : Task.CompletedTask;

    /// <summary>True when something was set up, false when nothing was missing, null when the user declined.</summary>
    private async Task<bool?> ConfigureT3CodeAsync()
    {
        var before = _configFingerprint;
        var scope = _config.CliScope;
        var missing = _services.MissingT3Proxies(_config.DisableCliTelemetry, scope != GatewayCliScope.All);
        // WFP blocks a relay on this machine. A separate program and profile let the terminal keep it.
        var relay = scope == GatewayCliScope.All && missing.Count > 0 && _services.UsesLocalApi();
        var dedicated = scope != GatewayCliScope.All || relay;
        if (relay) missing = _services.MissingT3Proxies(_config.DisableCliTelemetry, true);
        if (!dedicated && _services.FindClaudeCli().Count == 0) throw new InvalidOperationException(ClaudeCliLauncher.NotFound);
        var copy = dedicated && !HasT3Copy();
        var change = dedicated && scope != GatewayCliScope.T3Only;
        if (!copy && !change && missing.Count == 0) return false;

        var steps = new List<string>();
        if (relay)
            steps.Add("Claude 用户设置中的接口地址指向本机中转，走网关后无法连接。防护范围将改为仅 T3 Code，终端的 claude 恢复原有连接，不再受网关保护。");
        else if (change) steps.Add("将开启 Claude CLI 防护，范围为仅 T3 Code。终端的 claude 不受影响。");
        if (copy) steps.Add("从本机已安装的 Claude Code 复制一份专用程序，并核验 Anthropic 签名。");
        if (missing.Count > 0)
            steps.Add($"修改 T3 Code 的 Claude 提供方：{string.Join("、", missing)}。" + (dedicated
                ? "写入专用程序、独立配置目录和网关代理，关闭用量访问，移除会改变账号或接口地址的变量。首次使用独立目录时，旧会话可能无法继续。"
                : "只写入网关代理变量，登录和其他设置不变。"));
        if (dedicated) steps.Add("账号未登录时，打开 Claude 官方登录窗口和浏览器，在网页中授权后自动完成。");
        if (!_prompt.Confirm("自动配置 T3 Code", string.Join("\n\n", steps) +
            "\n\nT3 Code 原设置会备份在同一目录，其他提供方不变。", warning: relay, action: "配置并启动")) return null;

        await CheckCliSupportAsync(dedicated);
        if (dedicated) await EnsureT3CopyAsync();
        // Providers first: until the scope is saved the gateway refuses them, so nothing runs unprotected.
        if (missing.Count > 0) _services.ConfigureT3Code(_config.DisableCliTelemetry, dedicated);
        if (change && !await SaveCliScopeAsync(GatewayCliScope.T3Only, before)) return null;
        _logger.LogAction("configure-t3", "ok", 0, enabled: _config.LoggingEnabled);
        return true;
    }

    public Task<bool> EnableWfpAsync() => RunExclusiveAsync("正在启用/刷新 WFP 内核出站锁…", async () =>
    {
        State.WfpError = "";
        void ReportWfpError(string message)
        {
            State.WfpError = message;
            AppendToolOutput($"[失败] {message}");
        }

        try
        {
            var currentReport = await RunCheckAsync(false) ?? _lastReport;
            var adapterGuid = currentReport?.Network.AdapterGuid ?? string.Empty;
            if (string.IsNullOrWhiteSpace(adapterGuid))
            {
                ReportWfpError("未检测到在线 VPN/TUN 网卡，无法启用 WFP。");
                return;
            }

            var sw = Stopwatch.StartNew();
            var result = await SendHelperAsync(
                "wfp-enable",
                currentReport,
                adapterGuid: adapterGuid,
                allowLoopback: _config.WfpAllowLoopback);
            sw.Stop();
            if (result.Success)
                AppendToolOutput($"[通过] {result.Detail}");
            else
                ReportWfpError($"启用或刷新 WFP 失败：{result.Detail}");
            _logger.LogAction("wfp-enable", result.Success ? "ok" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            await RunCheckAsync(true);
        }
        catch (Exception ex)
        {
            ReportWfpError($"启用或刷新 WFP 异常：{ex.Message}");
        }
    });

    public Task<bool> DisableWfpAsync() => RunExclusiveAsync("正在移除 WFP 内核出站锁…", async () =>
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var result = await SendHelperAsync("wfp-disable", null);
            sw.Stop();
            AppendToolOutput(result.Success
                ? $"[通过] {result.Detail}"
                : $"[失败] 移除 WFP 出站锁失败：{result.Detail}");
            _logger.LogAction("wfp-disable", result.Success ? "ok" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            await RunCheckAsync(true);
        }
        catch (Exception ex)
        {
            AppendToolOutput($"[失败] 移除 WFP 异常：{ex.Message}");
        }
    });

    public Task<bool> AdaptRegionAsync() => RunExclusiveAsync("正在按当前出口重新适配国家、时区与 Locale…", async () =>
    {
        var sw = Stopwatch.StartNew();
        var log = new StringBuilder();
        log.AppendLine($"# 重新适配出口地区 (set-region) {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            SyncExternalConfigIfChanged();
            var probeRes = await _checks.ProbeRegionForAdaptAsync(_config, CancellationToken.None);
            if (!probeRes.Success)
            {
                log.AppendLine($"[失败] {probeRes.Error}");
                EmitTool(log.ToString(), append: false);
                _logger.LogAction("set-region", "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
                return;
            }

            _config = _configStore.Save(
                _config with
                {
                    ExpectedExitCountry = probeRes.Country,
                    ExpectedLocale = probeRes.Locale
                },
                preserveExistingApiKeyIfEmpty: true);
            _configFingerprint = _configStore.CaptureFingerprint();
            ConfigLoaded?.Invoke(_config, true);
            log.AppendLine($"[通过] 已锁定出口目标：国家={probeRes.Country}，IANA 时区={probeRes.IanaTimezone}（Windows={probeRes.WindowsTimezone}），Locale={probeRes.Locale}（源={probeRes.Source}）");

            var state = _stateStore.Load();
            TimeZoneInfo.ClearCachedData();
            var currentTz = TimeZoneInfo.Local.Id;
            if (!string.Equals(currentTz, probeRes.WindowsTimezone, StringComparison.OrdinalIgnoreCase))
            {
                var originalTz = state.TimezoneOverrideActive && !string.IsNullOrWhiteSpace(state.OriginalWindowsTimezone)
                    ? state.OriginalWindowsTimezone
                    : currentTz;
                _stateStore.Save(state with
                {
                    TimezoneOverrideActive = true,
                    OriginalWindowsTimezone = originalTz,
                    AppliedWindowsTimezone = probeRes.WindowsTimezone,
                    TimezoneOverrideAt = DateTimeOffset.UtcNow
                });
                var tzRes = await SendHelperAsync("apply-timezone", _lastReport, timezoneId: probeRes.WindowsTimezone);
                if (tzRes.Success)
                {
                    _timezoneOperationError = string.Empty;
                    log.AppendLine($"[通过] 系统时区已切换至 {probeRes.WindowsTimezone}（退出时恢复 {originalTz}）");
                }
                else
                {
                    _timezoneOperationError = $"系统时区切换失败：{tzRes.Detail}";
                    if (!state.TimezoneOverrideActive)
                    {
                        _stateStore.Save(state);
                    }
                    log.AppendLine($"[警告] {_timezoneOperationError}");
                }
            }
            else
            {
                log.AppendLine($"[通过] 系统时区已是 {probeRes.WindowsTimezone}");
            }

            var localeError = await Task.Run(() => _services.SetUserLocale(probeRes.Locale));
            log.AppendLine(localeError == null ? $"[通过] 当前用户区域格式已设为 {probeRes.Locale}" : $"[警告] 区域格式同步失败：{localeError}");

            EmitTool(log.ToString(), append: false);
            await RunCheckAsync(true);
            sw.Stop();
            log.AppendLine($"地区适配完成（耗时 {sw.ElapsedMilliseconds} ms）。");
            EmitTool(log.ToString(), append: false);
            _logger.LogAction("set-region", "ok", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
        }
        catch (Exception ex)
        {
            sw.Stop();
            log.AppendLine($"[失败] 地区适配异常：{ex.Message}");
            EmitTool(log.ToString(), append: false);
            _logger.LogAction("set-region", "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
        }
    });

    public Task<bool> OneClickFixAsync() => RunExclusiveAsync("正在执行一键修复环境…", async () =>
    {
        var sw = Stopwatch.StartNew();
        var log = new StringBuilder();
        log.AppendLine($"# 一键修复执行 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            SyncExternalConfigIfChanged();
            var report = _lastReport ?? await RunCheckAsync(true);

            var dnsRes = await SendHelperAsync("flush-dns", null);
            log.AppendLine(dnsRes.Success
                ? $"[通过] DNS 缓存刷新：{dnsRes.Detail}"
                : $"[警告] DNS 缓存刷新失败：{dnsRes.Detail}");

            if (report is not null && !string.IsNullOrWhiteSpace(report.Network.ExitWindowsTimezone))
            {
                if (!string.Equals(report.Network.CurrentWindowsTimezone, report.Network.ExitWindowsTimezone, StringComparison.OrdinalIgnoreCase))
                {
                    await EnsureExitTimezoneAsync(report);
                    log.AppendLine(string.IsNullOrEmpty(_timezoneOperationError)
                        ? $"[通过] 时区同步：已切换至 {report.Network.ExitWindowsTimezone}"
                        : $"[警告] 时区同步：{_timezoneOperationError}");
                }
                else
                {
                    log.AppendLine($"[通过] 时区已匹配：{report.Network.CurrentWindowsTimezone}");
                }
            }

            var leakingAdapters = report?.Network.PublicIpv6Routes ?? Array.Empty<string>();
            if (leakingAdapters.Count > 0)
            {
                var ipv6Res = await SendHelperAsync("disable-ipv6-adapters", null, adapterNames: leakingAdapters);
                log.AppendLine(ipv6Res.Success
                    ? $"[通过] IPv6 旁路治理：{ipv6Res.Detail}"
                    : $"[警告] IPv6 旁路治理失败：{ipv6Res.Detail}");
            }
            else if (report?.Network.Observations?.GetValueOrDefault(ClaudeDamnCheckIds.Ipv6)?.Succeeded == true)
            {
                log.AppendLine("[通过] 非 VPN 网卡未发现公网/NAT64 IPv6 路由，无需修改网卡绑定");
            }
            else
            {
                log.AppendLine("[未验证] IPv6 路由采集失败，未修改网卡绑定，等待重新采集");
            }

            if (ClashSource.For(_config) is { IsVerge: true } clash && Directory.Exists(clash.Folder))
            {
                var ruleFix = await _clashInspector.RepairClashVergeRulesAsync(_config, CancellationToken.None);
                log.AppendLine(ruleFix.Success
                    ? $"[通过] Clash 置顶规则：{ruleFix.Message}"
                    : $"[警告] Clash 置顶规则：{ruleFix.Message}");
            }

            if (_config.WfpStrictEnabled && !string.IsNullOrWhiteSpace(report?.Network.AdapterGuid))
            {
                var wfpRes = await SendHelperAsync(
                    "wfp-enable",
                    report,
                    adapterGuid: report!.Network.AdapterGuid,
                    allowLoopback: _config.WfpAllowLoopback);
                log.AppendLine(wfpRes.Success
                    ? $"[通过] WFP 规则刷新：{wfpRes.Detail}"
                    : $"[警告] WFP 规则刷新失败：{wfpRes.Detail}");
            }

            if (_config.TcpOnlyEnabled)
            {
                var tcpOnly = await SendHelperAsync("tcp-only-enable", null);
                log.AppendLine(tcpOnly.Success ? "[通过] TCP-only 托管规则已刷新并验证旧会话退出"
                    : "[警告] TCP-only 刷新未确认：" + tcpOnly.Detail);
            }
            log.AppendLine("正在执行修复后完整复检…");
            EmitTool(log.ToString(), append: false);
            var fresh = await RunCheckAsync(true);
            sw.Stop();
            _logger.LogAction("one-click-fix", fresh?.CanRecover == true ? "ok" : "warn", sw.ElapsedMilliseconds, fresh?.Checks, _config.LoggingEnabled);
            log.AppendLine($"修复流程完成（耗时 {sw.ElapsedMilliseconds} ms）。");
            EmitTool(log.ToString(), append: false);
        }
        catch (Exception ex)
        {
            sw.Stop();
            log.AppendLine($"[失败] 一键修复异常：{ex.Message}");
            EmitTool(log.ToString(), append: false);
            _logger.LogAction("one-click-fix", "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
        }
    });

    /// <summary>The region format Windows should use: the saved one, or the one that fits the exit. Null when unknown.</summary>
    public string? TargetLocale
    {
        get
        {
            var target = !string.IsNullOrWhiteSpace(_config.ExpectedLocale) ? _config.ExpectedLocale
                : !string.IsNullOrWhiteSpace(_lastReport?.Network.ExpectedLocale) ? _lastReport.Network.ExpectedLocale
                : CountryDefaults.GetExpectedLocale(_config.ExpectedExitCountry ?? _lastReport?.Network.ExitCountry);
            return Regex.IsMatch(target, "^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$") ? target : null;
        }
    }

    /// <summary>Sets the region format of the current Windows user. The outcome goes to <paramref name="report"/>.</summary>
    public Task<bool> SyncLocaleAsync(string target, Action<SettingsMessage> report) => RunExclusiveAsync("正在同步当前用户区域格式…", async () =>
    {
        var error = await Task.Run(() => _services.SetUserLocale(target));
        report(error == null
            ? new($"✓ Windows 区域格式已改为 {target}，部分应用重启后生效。", "StatusOkBrush", SettingsMessageTarget.Settings)
            : new($"✕ 区域格式未更改：{error}", "StatusErrorBrush", SettingsMessageTarget.Settings));
        _logger.LogAction("sync-locale", error == null ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
        await RunCheckAsync(true);
    });

    /// <summary>Read-only: the line Clash uses for one site, and whether the gateway accepts it; not exclusive.</summary>
    public async Task QueryRouteAsync(string input)
    {
        try
        {
            SyncExternalConfigIfChanged();
            EmitTool("正在读取 Clash 的规则和当前节点…", append: false);
            GatewayFlow? flow = null;
            try { flow = await ReadFlowAsync(_checkCancellation.Token); }
            catch (Exception) when (!_checkCancellation.IsCancellationRequested) { /* Reported as not running. */ }
            var (success, text) = await _services.QueryRoute(input, _config, flow, _services.GuardWindow, _checkCancellation.Token);
            EmitTool(text, append: false);
            _logger.LogAction("route-query", success ? "ok" : "warn", 0, enabled: _config.LoggingEnabled);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmitTool($"[失败] 线路查询失败：{ex.Message}", append: false);
        }
    }

    /// <summary>Read-only: what Claude tried to reach without the gateway; not exclusive.</summary>
    public async Task ShowDirectAttemptsAsync()
    {
        try
        {
            SyncExternalConfigIfChanged();
            var flow = await ReadFlowAsync(_checkCancellation.Token);
            EmitTool(await Task.Run(() => DirectWatch.RunReport(flow)), append: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmitTool($"[失败] 读取直连拦截记录失败：{ex.Message}", append: false);
        }
    }

    public Task<bool> WriteClashRulesAsync() => RunExclusiveAsync("正在按运行模式修复 Clash Verge 置顶规则…", async () =>
    {
        try
        {
            SyncExternalConfigIfChanged();
            EmitTool("正在识别 Clash 运行模式，核验全局遥测 DNS 或置顶规则…", append: false);
            var result = await _clashInspector.RepairClashVergeRulesAsync(_config, CancellationToken.None);

            var sb = new StringBuilder();
            sb.AppendLine($"# 修复 Clash Verge 置顶规则 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine(result.Success
                ? $"[通过] {result.Message}"
                : $"[失败] {result.Message}");
            EmitTool(sb.ToString(), append: false);
            _logger.LogAction("write-clash-rules", result.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
            await RunCheckAsync(true);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] 写入 Clash 置顶规则异常：{ex.Message}", append: false);
        }
    });

    /// <summary>Read-only: where Claude Code is installed and which processes run; not exclusive.</summary>
    public async Task CliInfoAsync()
    {
        try
        {
            SyncExternalConfigIfChanged();
            EmitTool("正在检查本机的 Claude Code…", append: false);
            var config = _config;
            EmitTool(await Task.Run(() => CliInspector.RunReport(config)), append: false);
            _logger.LogAction("cli-info", "ok", 0, enabled: _config.LoggingEnabled);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] CLI 体检失败：{ex.Message}", append: false);
        }
    }

    /// <summary>Read-only: what the Claude providers of T3 Code still need; not exclusive.</summary>
    public async Task CheckT3Async()
    {
        try
        {
            SyncExternalConfigIfChanged();
            EmitTool("正在检查 T3 Code 的设置和登录状态…", append: false);
            var gate = ProtectionPolicyEvaluator.EvaluateLaunchGate(_lastReport?.Cli, false, false);
            var issue = State.CliTrip is { } trip ? $"Claude CLI 已阻断，请在首页检查并恢复。{trip.Summary}"
                : _lastReport?.Cli is null ? "还没有检查结果，请先运行完整检查"
                : gate.Allowed ? null : (gate.BlockingFailures.FirstOrDefault()?.Detail ?? gate.Reason).Split('\n')[0];
            var (healthy, text) = await _services.CheckT3(_config, issue, State.CliBlocked, _checkCancellation.Token);
            EmitTool(text, append: false);
            _logger.LogAction("t3-check", healthy ? "ok" : "warn", 0, enabled: _config.LoggingEnabled);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmitTool($"[失败] T3 Code 体检失败：{ex.Message}", append: false);
        }
    }

    /// <summary>Copies the installed Claude Code over the dedicated program. Nothing else updates that copy.</summary>
    public Task<bool> UpdateT3CopyAsync() => RunExclusiveAsync("正在更新 T3 Code 专用 Claude…", async () =>
    {
        try
        {
            var before = _services.ReadT3Versions().Dedicated;
            if ((await Task.Run(_services.FindCliProcesses)).Any(process =>
                    process.Path.Equals(T3CodeLauncher.DedicatedExecutable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("专用程序正在运行。请先退出 T3 Code，再运行一次。");
            EmitTool("正在复制并核验 Anthropic 签名…", append: false);
            await _services.PrepareT3Copy();
            var after = _services.ReadT3Versions().Dedicated;
            EmitTool(before == after ? $"[通过] 专用程序已和本机的 Claude Code 一致，版本 {after}"
                : $"[通过] 专用程序已更新到 {after}{(before == null ? "" : $"，原版本 {before}")}", append: false);
            _logger.LogAction("update-t3", "ok", 0, enabled: _config.LoggingEnabled);
            await RunCheckAsync(true);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] 未更新专用程序：{ex.Message}", append: false);
            _logger.LogAction("update-t3", "fail", 0, enabled: _config.LoggingEnabled);
        }
    });

    public async Task ExportDiagnosticsAsync(string fileName)
    {
        try
        {
            SyncExternalConfigIfChanged();
            await _networkHistory.FlushAsync();
            DiagnosticsExporter.ExportZip(
                fileName,
                _config,
                _stateStore.Load(),
                _lastReport,
                _logger);
            EmitTool($"[通过] 脱敏诊断包已导出至 {fileName}\r\n包含 environment.json、recent-status.json、config-redacted.json、claude-damn.log 和 network-events.log。", append: false);
            _logger.LogAction("export-diagnostics", "ok", 0, enabled: _config.LoggingEnabled);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] 导出诊断包失败：{ex.Message}", append: false);
        }
    }

    public async Task OpenSafeBrowserAsync(string url)
    {
        SyncExternalConfigIfChanged();
        GatewayFlow? flow = null;
        string? refusal = null;
        try
        {
            flow = await ReadFlowAsync(_checkCancellation.Token);
            if (flow != null) refusal = await ClaudeWindow.RefusalAsync(_services.GuardWindow(flow), url, _checkCancellation.Token);
        }
        catch (Exception) { flow = null; /* Without an answer the browser stays closed. */ }
        var result = refusal != null ? new(false, refusal)
            : _services.OpenSafeBrowser(url.Trim(), _config, _lastReport?.Network.ExpectedLocale, flow);
        AppendToolOutput(result.Success ? $"[通过] {result.Message}" : $"[拦截] {result.Message}");
        _logger.LogAction("safe-browser", result.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
    }

    public async Task DiagnoseProxyAsync(string input)
    {
        input = input.Trim();
        EmitTool("正在通过指定代理探测 api.anthropic.com 与 claude.ai（不写入客户端日志或账号状态）…", append: false);
        try
        {
            var isConfigFile = input.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(input);
            var report = isConfigFile
                ? await ProxyDiagnosticsRunner.RunFromSourcesAsync(null, input, null, CancellationToken.None)
                : await ProxyDiagnosticsRunner.RunAsync(input, CancellationToken.None);
            EmitTool(ProxyDiagnosticsRunner.Describe(report), append: false);
        }
        catch (Exception ex)
        {
            EmitTool($"[失败] 代理诊断异常：{ex.Message}", append: false);
        }
    }

    /// <summary>
    /// Reads the routing rules for the unsaved settings from <paramref name="input"/>.
    /// Returns null when the operation did not start or the app is exiting.
    /// </summary>
    public async Task<string?> PreviewRoutingAsync(Func<ClaudeDamnConfig> input)
    {
        string? output = null;
        await RunExclusiveAsync("正在读取分流规则…", async () =>
        {
            try
            {
                var source = input();
                var config = ClaudeDamnConfigStore.SanitizeAndValidate(source with { ClaudeRoutingEnabled = false }, true)
                    with { ClaudeRoutingEnabled = source.ClaudeRoutingEnabled };
                var version = _networkChanges.Version;
                using var cycle = CancellationTokenSource.CreateLinkedTokenSource(_networkCycle.Token, _checkCancellation.Token);
                var preview = await Task.Run(() => RoutingPresentation.PreviewAsync(config, cycle.Token, true));
                output = NetworkCurrent(version) ? preview : "网络已变化，请重新预检。";
            }
            catch (ArgumentException error)
            {
                output = error.Message;
            }
            catch (OperationCanceledException)
            {
                if (!_exiting) output = "预检中断，请重新预检。";
            }
            catch (Exception error)
            {
                if (!_exiting) output = $"分流预检失败，请检查本地控制接口（{error.GetType().Name}）";
            }
        });
        return output;
    }

    /// <summary>Changes the date and number formats of the current Windows user. Returns what went wrong, or null.</summary>
    internal static string? SetUserLocale(string locale)
    {
        var script = $"$ErrorActionPreference='Stop'; Set-Culture '{locale.Replace("'", "''")}'";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            using var proc = Process.Start(psi);
            if (proc is null) return "无法启动 PowerShell";

            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(true); } catch { }
                return "PowerShell 执行超时";
            }
            return proc.ExitCode == 0 ? null : string.IsNullOrWhiteSpace(stderr) ? $"退出码 {proc.ExitCode}" : stderr.Trim();
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ---------------------------------------------------------------- settings

    /// <summary>
    /// Saves settings edited in a form. <paramref name="uiCandidate"/> is the form's full config,
    /// <paramref name="uiBaseline"/> what the form was loaded from, <paramref name="fromDraft"/> true when the form
    /// was filled from a preset / previous / default config (then the candidate replaces the file instead of merging).
    /// Progress and the outcome go to <paramref name="report"/>. Returns false when another operation is running.
    /// </summary>
    public Task<bool> SaveSettingsAsync(
        ClaudeDamnConfig uiCandidate,
        ClaudeDamnConfig uiBaseline,
        bool fromDraft,
        Action<SettingsMessage> report,
        bool quickProtection = false) => RunExclusiveAsync("正在保存设置并重新检查…", async () =>
    {
        void TelemetryNotice(string message, bool success = false) =>
            report(new SettingsMessage(message, success ? "StatusOkBrush" : "StatusWarnBrush", SettingsMessageTarget.Both));

        var removedLock = false;
        try
        {
            var latestDisk = _configStore.Load(out var diskFingerprint);
            if (quickProtection && (diskFingerprint != _configFingerprint || uiBaseline != _config))
            {
                SyncExternalConfigIfChanged();
                throw new InvalidOperationException("配置已变化，请核对当前开关后重试。");
            }
            var previousWfpStrict = latestDisk.WfpStrictEnabled;
            var previousWfpLoopback = latestDisk.WfpAllowLoopback;

            // Restoring a settings snapshot must not enter or leave a running gateway.
            var candidate = fromDraft
                ? ClaudeDamnConfigStore.SanitizeAndValidate(uiCandidate with
                {
                    IndependentGatewayEnabled = latestDisk.IndependentGatewayEnabled,
                    ManagedGatewayEnabled = latestDisk.ManagedGatewayEnabled,
                    GatewayCliEnabled = latestDisk.GatewayCliEnabled,
                    GatewayT3Only = latestDisk.GatewayT3Only,
                    GatewayBrowserEnabled = latestDisk.GatewayBrowserEnabled,
                    GatewaySshEnabled = latestDisk.GatewaySshEnabled
                }, throwOnError: true)
                : SettingsService.MergeUiEditsOverLatestConfig(uiBaseline, latestDisk, uiCandidate);

            var toolsChanged = !(candidate.GatewayToolPaths ?? []).SequenceEqual(latestDisk.GatewayToolPaths ?? [], StringComparer.OrdinalIgnoreCase);
            if (toolsChanged)
            {
                if (!GatewayTools.FilesValid(candidate.GatewayToolPaths)) throw new ArgumentException(GatewayTools.Invalid);
                if (candidate.IndependentGatewayEnabled && await Task.Run(() => _services.FindClaudeProcesses().Count > 0 ||
                    candidate.ProtectCli && _services.FindCliProcesses().Count > 0))
                    throw new InvalidOperationException("请先退出 Claude 和受保护的 CLI，再更改工具严格模式。");
                if (candidate.GatewayToolPaths is { Count: > 0 } paths &&
                    !_prompt.Confirm("工具严格模式", GatewayTools.Warning + "\n\n" + string.Join("\n", paths), action: "确认限制"))
                    return;
                if (candidate.IndependentGatewayEnabled && candidate.GatewayToolPaths is { Count: > 0 } &&
                    !(await _helper.EnsureStartedAsync()).SupportsGatewayTools)
                    throw new InvalidOperationException(GatewayTools.NotBound);
                if (!_configStore.IsCurrent(diskFingerprint)) throw new InvalidOperationException("配置已变化，请核对当前开关后重试。");
            }
            TelemetryChangePlan? telemetry = null;
            if (candidate.BlockDesktopTelemetry != latestDisk.BlockDesktopTelemetry ||
                candidate.IndependentGatewayEnabled && candidate.BlockGatewayAnalytics != latestDisk.BlockGatewayAnalytics)
            {
                report(new SettingsMessage(candidate.IndependentGatewayEnabled ? "正在核对独立网关遥测设置…" : "正在核对代理客户端和当前运行模式…", null, SettingsMessageTarget.Telemetry));
                telemetry = await Task.Run(() => ClashInspector.PlanTelemetryChangeAsync(candidate, _checkCancellation.Token));
                if (!telemetry.CanSave)
                {
                    TelemetryNotice("未保存。" + telemetry.Message);
                    return;
                }
                if (telemetry.RepairVerge && !_prompt.Confirm("应用桌面遥测设置",
                    $"将{(candidate.BlockDesktopTelemetry ? "添加" : "移除")}桌面上报域名的托管拒绝规则。" +
                    (telemetry.Global ? "保留全局模式，同步更新该域名的 DNS 和 hosts 配置。\n\n" : "同步更新 Claude 域名和 STUN 置顶规则。\n\n") +
                    "这会修改 Clash Verge 扩展脚本，可能重启代理并中断网络。规则影响所有访问该域名的应用。请先退出 Claude。\n\n保存设置并应用规则吗？",
                    action: "保存并应用"))
                {
                    TelemetryNotice("已取消，设置和规则均未更改。");
                    return;
                }
                if (!_configStore.IsCurrent(diskFingerprint))
                {
                    TelemetryNotice("设置文件已变化，本次未保存。请核对设置后重试。");
                    return;
                }
            }
            // Only the overview explicitly confirms removal of the live lock. The settings
            // form can still change strict verification independently of installed rules.
            if (quickProtection && previousWfpStrict && !candidate.WfpStrictEnabled)
            {
                var removed = await SendHelperAsync("wfp-disable", null);
                if (!removed.Success)
                    throw new InvalidOperationException($"未确认移除 WFP 出站锁，已保留严格检查。{removed.Detail}");
                removedLock = true;
                if (!_configStore.IsCurrent(diskFingerprint))
                    throw new InvalidOperationException("配置已变化，请立即核对防护状态。");
            }
            var (savedConfig, tcpOnlyNotice) = await SettingsService.SaveConfigWithTcpOnlyTransitionAsync(
                latestDisk,
                candidate,
                _configStore,
                cmd => SendHelperAsync(cmd, null));
            _config = savedConfig;
            RecordNetworkEvent(NetworkEventKind.SettingsChanged);
            _configFingerprint = _configStore.CaptureFingerprint();
            _timer.Interval = SettingsService.MonitorInterval(_config);
            ConfigLoaded?.Invoke(_config, !quickProtection);
            if (!string.IsNullOrEmpty(tcpOnlyNotice) && tcpOnlyNotice.Contains("未确认", StringComparison.Ordinal))
            {
                AppendToolOutput("[警告] " + tcpOnlyNotice.TrimStart('；'));
            }

            var codeNotice = latestDisk.DisableCliTelemetry || savedConfig.DisableCliTelemetry ? SyncClaudeCode() : string.Empty;

            ClashRuleFixResult? repair = null;
            if (telemetry?.RepairVerge == true)
            {
                report(new SettingsMessage(telemetry.Global ? "设置已保存，正在更新全局遥测 DNS 并核验…" : "设置已保存，正在更新 Clash Verge 置顶规则…",
                    null, SettingsMessageTarget.Telemetry));
                try
                {
                    repair = await Task.Run(() => _clashInspector.RepairClashVergeRulesAsync(savedConfig, _checkCancellation.Token,
                        telemetry.Global ? "global" : "rule"));
                }
                catch (Exception ex)
                {
                    repair = new(false, false, $"规则更新失败（{ex.GetType().Name}）");
                }
                AppendToolOutput("[桌面遥测] " + repair.Message);
            }
            var wfpNotice = string.Empty;
            string? protectionWarning = null;
            if (_config.WfpStrictEnabled &&
                (!previousWfpStrict || previousWfpLoopback != _config.WfpAllowLoopback))
            {
                var currentReport = await RunCheckAsync(false) ?? _lastReport;
                if (!string.IsNullOrWhiteSpace(currentReport?.Network.AdapterGuid))
                {
                    var wfpRes = await SendHelperAsync(
                        "wfp-enable",
                        currentReport,
                        adapterGuid: currentReport!.Network.AdapterGuid,
                        allowLoopback: _config.WfpAllowLoopback);
                    wfpNotice = wfpRes.Success ? "；WFP 出站锁已自动应用" : $"；WFP 应用失败（{wfpRes.Detail}）";
                    if (!wfpRes.Success) protectionWarning = $"WFP 应用失败：{wfpRes.Detail}";
                }
                else protectionWarning = "未检测到在线 VPN/TUN 网卡，请连接后在诊断工具中刷新 WFP。";
            }

            wfpNotice += codeNotice;
            report(new SettingsMessage($"✓ 设置已保存至 config.json{tcpOnlyNotice}{wfpNotice}，正在重新执行完整检查…",
                codeNotice.Length == 0 ? "StatusOkBrush" : "StatusWarnBrush", SettingsMessageTarget.Settings));
            _logger.LogAction("save-config", "ok", 0, enabled: _config.LoggingEnabled);
            var fresh = await RunCheckAsync(true);
            if (quickProtection)
            {
                if (tcpOnlyNotice.Contains("未确认", StringComparison.Ordinal))
                    protectionWarning = tcpOnlyNotice.TrimStart('；');
                if (protectionWarning is not null)
                    report(new SettingsMessage($"设置已保存。{protectionWarning}", "StatusWarnBrush", SettingsMessageTarget.Settings));
            }
            if (telemetry is not null)
            {
                var (result, verified) = SettingsService.DescribeTelemetryResult(telemetry, repair, savedConfig, fresh);
                var text = "设置已保存。" + result;
                var tone = verified && codeNotice.Length == 0 ? "StatusOkBrush" : "StatusWarnBrush";
                report(new SettingsMessage(text, tone, SettingsMessageTarget.Telemetry));
                report(new SettingsMessage(text + tcpOnlyNotice + wfpNotice, tone, SettingsMessageTarget.Settings));
            }
            if (toolsChanged && savedConfig.IndependentGatewayEnabled &&
                (fresh?.Network.WfpPolicyState != "active" || fresh.Network.IndependentGateway is not { } health ||
                    !GatewayTools.Ready(health, savedConfig)))
                report(new SettingsMessage(GatewayTools.NotBound, "StatusWarnBrush", SettingsMessageTarget.Settings));
        }
        catch (Exception ex)
        {
            var prefix = removedLock ? "WFP 锁已移除，请立即核对防护状态。" : string.Empty;
            report(new SettingsMessage($"{prefix}保存失败：{ex.Message}", "StatusErrorBrush", SettingsMessageTarget.Settings));
            if (removedLock) await RunCheckAsync(true);
        }
    });

    /// <summary>Brings the settings of Claude Code in line with the saved switch. Returns a notice when that failed.</summary>
    private string SyncClaudeCode()
    {
        try
        {
            _services.SyncClaudeCode(_config.DisableCliTelemetry);
            return string.Empty;
        }
        catch (Exception ex)
        {
            AppendToolOutput($"[警告] {ex.Message}");
            return $"；Claude Code 遥测开关未更新（{ex.Message}）";
        }
    }

    // ---------------------------------------------------------------- accounts

    /// <summary>Why switching accounts is refused right now, or null when it may be attempted.</summary>
    public string? AccountSwitchBlockReason => _blocked
        ? "当前处于防火墙阻断状态，请先点击「检查并解除阻断」确认恢复后再切换账号。"
        : null;

    /// <summary>Puts back the data of an account switch that was cut short, before Claude starts without it.</summary>
    private async Task RecoverAccountSwitchAsync()
    {
        AccountOperationResult result;
        try { result = await Task.Run(_accountManager.RecoverInterrupted); }
        catch (Exception ex) { result = new(false, $"检查上次的账号切换时出错：{ex.Message}"); }
        if (result.Message.Length == 0) return;
        AppendToolOutput($"[{(result.Success ? "通过" : "失败")}] {result.Message}");
        Notifier?.Notify("账号切换", result.Message, warning: !result.Success, timeoutMs: 8000);
        _logger.LogAction("recover-account", result.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
    }

    /// <summary>Re-checks the environment, then switches slot and launches Claude. Null when not started.</summary>
    public async Task<AccountOperationResult?> SwitchAccountAsync(string targetSlot)
    {
        if (_blocked)
        {
            return new AccountOperationResult(false, AccountSwitchBlockReason!);
        }

        AccountOperationResult? outcome = null;
        await RunExclusiveAsync($"正在执行切换前安全复检（目标槽位 {targetSlot}）…", async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var version = _networkChanges.Version;
                var report = await RunCheckAsync(true);
                var checkedConfig = _config;
                var failures = report is null ? Array.Empty<CheckResult>() : GetEffectiveBlockingFailures(report);
                var healthy = !_blocked && report is not null && !report.Network.ProxyPathSkipped && failures.Count == 0;
                var reason = _blocked
                    ? "当前仍处于阻断状态"
                    : report is null
                        ? "未能获取环境报告"
                        : report.Network.ProxyPathSkipped
                            ? "代理或 TUN 路径不可用"
                            : ProtectionPolicyEvaluator.FormatTripReason(failures);

                var result = await Task.Run(() => _accountManager.SwitchToSlot(targetSlot, healthy, reason, launchAfterSwitch: true,
                    canLaunch: () => NetworkCurrent(version) && !_blocked &&
                        ReferenceEquals(checkedConfig, _config) && _configStore.IsCurrent(_configFingerprint) &&
                        ProtectionPolicyEvaluator.RoutingEvidenceCurrent(checkedConfig, report, DateTimeOffset.UtcNow)));
                sw.Stop();
                outcome = result;
                _logger.LogAction("switch-account", result.Success ? "ok" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
            }
            catch (Exception ex)
            {
                outcome = new AccountOperationResult(false, $"切换异常：{ex.Message}");
            }
        });
        return outcome;
    }

    /// <summary>
    /// Exports the account in use. An open Claude is closed while its data is copied, then started again. Null when not started.
    /// </summary>
    public async Task<AccountOperationResult?> BackupCurrentAsync(string fileName, string password)
    {
        AccountOperationResult? outcome = null;
        await RunExclusiveAsync("正在备份当前账号…", async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                outcome = await Task.Run(() => _accountManager.BackupCurrent(fileName, password, MayReopenClaude));
            }
            catch (Exception ex)
            {
                outcome = new AccountOperationResult(false, $"备份异常：{ex.Message}");
            }
            _logger.LogAction("backup-account", outcome.Success ? "ok" : "fail", sw.ElapsedMilliseconds, enabled: _config.LoggingEnabled);
        });
        return outcome;
    }

    // Copying the data can outlast what a check from before proves, so there is a new one, with the rules of a safe launch.
    // Called from the thread of the backup.
    private bool MayReopenClaude() => _dispatcher.Invoke(async () =>
    {
        var version = _networkChanges.Version;
        var report = await RunCheckAsync(_lastReport is null || _fullCheckPending);
        return ProtectionPolicyEvaluator.EvaluateLaunchGate(report, _blocked, _ignoreWebRtc).Allowed &&
            NetworkCurrent(version) && _configStore.IsCurrent(_configFingerprint) &&
            ProtectionPolicyEvaluator.RoutingEvidenceCurrent(_config, report, DateTimeOffset.UtcNow);
    }).GetAwaiter().GetResult();

    public async Task<AccountOperationResult?> ExportSnapshotAsync(string slot, string fileName, string password)
    {
        AccountOperationResult? outcome = null;
        await RunExclusiveAsync($"正在加密导出槽位 {slot}…", async () =>
        {
            outcome = await Task.Run(() => _accountManager.ExportEncryptedSnapshot(slot, fileName, password));
            _logger.LogAction("export-snapshot", outcome.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
        });
        return outcome;
    }

    public async Task<AccountOperationResult?> ImportSnapshotAsync(string slot, string fileName, string password)
    {
        AccountOperationResult? outcome = null;
        await RunExclusiveAsync($"正在校验并解密导入到槽位 {slot}…", async () =>
        {
            outcome = await Task.Run(() => _accountManager.ImportEncryptedSnapshot(fileName, slot, password));
            _logger.LogAction("import-snapshot", outcome.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
        });
        return outcome;
    }

    /// <summary>Names a slot. An empty name removes the old one. Null when not started.</summary>
    public async Task<AccountOperationResult?> RenameSlotAsync(string slot, string name)
    {
        AccountOperationResult? outcome = null;
        await RunExclusiveAsync($"正在保存槽位 {slot} 的名称…", async () =>
        {
            try
            {
                var saved = await Task.Run(() => _accountManager.RenameSlot(slot, name));
                outcome = new(true, saved.Length > 0 ? $"槽位 {slot} 已命名为「{saved}」" : $"已移除槽位 {slot} 的名称");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                outcome = new(false, $"槽位 {slot} 的名称没有保存：{ex.Message}");
            }
            // The compact window shows the name and follows this line.
            State.StatusLine = $"槽位 {slot} 的名称{(outcome.Success ? "已保存" : "没有保存")}";
        });
        return outcome;
    }

    /// <summary>Deletes the archive of a slot as the user saw it when confirming. Null when not started.</summary>
    public async Task<AccountOperationResult?> ClearSlotAsync(AccountSlotInfo confirmed)
    {
        AccountOperationResult? outcome = null;
        await RunExclusiveAsync($"正在清空槽位 {confirmed.Slot}…", async () =>
        {
            outcome = await Task.Run(() => _accountManager.ClearSlot(confirmed.Slot, confirmed));
            State.StatusLine = outcome.Message;
            _logger.LogAction("clear-slot", outcome.Success ? "ok" : "fail", 0, enabled: _config.LoggingEnabled);
        });
        return outcome;
    }

    // ---------------------------------------------------------------- updates

    /// <summary>The update button: check, or offer to install a found update.</summary>
    public async Task UpdateActionAsync()
    {
        if (State.UpdateChecking || State.UpdateInstalling)
        {
            return;
        }

        if (OperationInProgress)
        {
            _prompt.Alert("暂不可更新", "当前正在执行其他操作，请完成后再检查或安装更新。", warning: false);
            return;
        }

        if (State.AvailableUpdate is not { } update)
        {
            await CheckForUpdatesAsync(true);
            return;
        }

        if (_prompt.ConfirmUpdate(update, UpdateConfirmation))
        {
            await InstallUpdateAsync(update);
        }
    }

    /// <summary>Returns false when GitHub gave no answer. An update found earlier then stays on offer.</summary>
    public async Task<bool> CheckForUpdatesAsync(bool showErrors)
    {
        if (State.UpdateChecking || State.UpdateInstalling || _exiting || _allowExit)
        {
            return false;
        }

        State.UpdateChecking = true;
        State.UpdateStatus = "正在检查 GitHub 更新…";
        try
        {
            var version = GetInstalledVersion();
            State.AvailableUpdate = await _updateService.CheckAsync(version);
            State.UpdateStatus = State.AvailableUpdate is null
                ? $"当前已是最新版本 v{version}"
                : $"发现新版本 v{State.AvailableUpdate.Version}";
            return true;
        }
        catch (Exception ex)
        {
            State.UpdateStatus = State.AvailableUpdate is { } known ? $"发现新版本 v{known.Version}" : "更新检查失败，可稍后重试";
            if (showErrors)
            {
                _prompt.Alert("无法检查更新", UpdateNetworkMessage(ex) ?? "无法读取 GitHub 发布信息，请稍后重新检查。");
            }
            return false;
        }
        finally
        {
            State.UpdateChecking = false;
        }
    }

    internal const string UpdateConfirmation =
        "更新包校验通过后，Windows 会请求管理员授权。\n应用和后台助手会重启，防护将短暂中断。\n更新时会关闭所有 Claude，请先保存工作。";

    internal static string? UpdateNetworkMessage(Exception error) => error switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            or HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } =>
            "无法与 GitHub 建立安全连接（TLS）。\n请检查系统时间、网络或代理设置后重试。",
        HttpRequestException { StatusCode: { } status } =>
            $"GitHub 返回 HTTP {(int)status}，请稍后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.Unknown, InnerException: null } => null,
        HttpRequestException or HttpIOException =>
            "与 GitHub 的连接中断，请检查网络或代理设置后重试。",
        OperationCanceledException or TimeoutException => "连接 GitHub 超时，请检查网络后重试。",
        _ => null
    };

    public void CancelDownload() => _downloadCancellation?.Cancel();

    private async Task<string?> DownloadUpdateAsync(ClaudeDamnUpdate update, string packagePath)
    {
        using var cancellation = new CancellationTokenSource();
        _downloadCancellation = cancellation;
        State.DownloadLabel = "正在连接";
        State.UpdateStatus = $"正在获取 v{update.Version} 校验清单和更新包…";
        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (_downloadCancellation != cancellation || cancellation.IsCancellationRequested) return;
            var received = p.Received / 1048576d;
            var percent = p.Total is > 0 ? $"{100 * p.Received / p.Total}%" : $"{received:0.0} MB";
            var amount = p.Total is > 0 ? $"{received:0.0} / {p.Total / 1048576d:0.0} MB" : percent;
            var stage = p.Reconnecting > 0 ? $"重连 {p.Reconnecting}" : "下载";
            State.DownloadLabel = $"{stage} {percent}";
            State.UpdateStatus = $"{stage} v{update.Version} · {amount}";
        });
        try
        {
            var hash = await _updateService.DownloadAndVerifyAsync(update, packagePath, cancellation.Token, progress);
            cancellation.Token.ThrowIfCancellationRequested();
            return hash;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            State.UpdateStatus = "已取消下载，当前版本保持不变";
            return null;
        }
        finally
        {
            _downloadCancellation = null;
            State.DownloadLabel = null;
        }
    }

    private async Task InstallUpdateAsync(ClaudeDamnUpdate update)
    {
        State.UpdateInstalling = true;
        var packageDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            InstallationIdentity.Id,
            "updates",
            Guid.NewGuid().ToString("N"));
        var packagePath = Path.Combine(packageDirectory, update.PackageName);
        var readyPath = Path.Combine(packageDirectory, "updater-ready.txt");
        Process? updater = null;
        var verified = false;

        try
        {
            Directory.CreateDirectory(packageDirectory);
            string hash;
            while (true)
            {
                if (_exiting || _allowExit) return;
                try
                {
                    var result = await DownloadUpdateAsync(update, packagePath);
                    if (result is null || _exiting || _allowExit) return;
                    hash = result;
                    verified = true;
                    break;
                }
                catch (Exception ex) when (UpdateNetworkMessage(ex) is { } message)
                {
                    State.UpdateStatus = "下载未完成，当前版本保持不变";
                    if (_exiting || _allowExit || !_prompt.Confirm("更新下载失败", message + "\n当前版本未更改。",
                        action: "重新下载")) return;
                }
            }

            var updaterPath = Path.Combine(AppContext.BaseDirectory, "apply-update.ps1");
            if (!File.Exists(updaterPath))
            {
                throw new FileNotFoundException("安装目录缺少 OTA 更新器，请重新安装当前版本。", updaterPath);
            }

            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(updaterPath);
            startInfo.ArgumentList.Add("-PackagePath");
            startInfo.ArgumentList.Add(packagePath);
            startInfo.ArgumentList.Add("-ExpectedSha256");
            startInfo.ArgumentList.Add(hash);
            startInfo.ArgumentList.Add("-ReadyPath");
            startInfo.ArgumentList.Add(readyPath);
            startInfo.ArgumentList.Add("-ParentProcessId");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

            State.UpdateStatus = "请在系统权限提示中确认更新…";
            updater = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动管理员更新器。");
            await WaitForUpdaterReadyAsync(updater, readyPath);

            State.UpdateStatus = "更新包已验证，正在安全退出并切换版本…";
            _ = ExitAsync(updating: true);
            await _closedSignal.Task.WaitAsync(TimeSpan.FromMinutes(4));
        }
        catch (Exception ex)
        {
            State.UpdateStatus = "更新未完成，当前版本保持不变";
            if (ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 })
                _prompt.Alert("已取消更新", "未获得管理员授权，当前版本未更改。", warning: false);
            else if (!verified && ex is InvalidDataException)
                _prompt.Alert("更新校验失败", $"{ex.Message}\n已停止安装，请重新下载更新包。");
            else
                _prompt.Alert(verified ? "更新安装失败" : "更新下载失败", ex.Message);
        }
        finally
        {
            if (updater is null || updater.HasExited)
            {
                try
                {
                    if (File.Exists(packagePath))
                    {
                        File.Delete(packagePath);
                    }

                    if (Directory.Exists(packageDirectory))
                    {
                        Directory.Delete(packageDirectory, true);
                    }
                }
                catch
                {
                }
            }

            State.UpdateInstalling = false;
        }
    }

    private static async Task WaitForUpdaterReadyAsync(Process updater, string readyPath)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(readyPath))
            {
                return;
            }

            if (updater.HasExited)
            {
                throw new InvalidOperationException(
                    "管理员更新器未能启动，请确认权限提示已获准后重试。");
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("管理员更新器启动超时，更新未开始。");
    }

    internal static string GetInstalledVersion()
    {
        var version = typeof(ProtectionCoordinator).Assembly.GetName().Version ?? new Version(1, 0, 0);
        return $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }
}
