using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell.Pages;

internal sealed record ChoiceOption(string Key, string Label);

internal sealed record PresetOption(string Key, string Title, string Description, bool IsSelected);

internal sealed partial class OptionalCheckOption(string id, string title) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    [ObservableProperty] private bool _isEnabled = true;
}

/// <summary>
/// The editable settings form, without windows or services: load a config, edit fields, read the config back,
/// list what differs from the saved one.
/// </summary>
internal sealed partial class SettingsForm : ObservableObject
{
    public const string Standard = "standard";
    public const string Strict = "strict";
    public const string Custom = "custom";

    public static readonly IReadOnlyList<ChoiceOption> ProxyModes =
        ProxyClientModes.All.Select(key => new ChoiceOption(key, ProxyClientModes.DisplayName(key))).ToArray();

    public static readonly IReadOnlyList<ChoiceOption> WebRtcModes =
    [
        new(WebRtcPolicies.Proxy, WebRtcPolicies.DisplayName(WebRtcPolicies.Proxy)),
        new(WebRtcPolicies.Reject, WebRtcPolicies.DisplayName(WebRtcPolicies.Reject))
    ];

    [ObservableProperty] private string _proxyClientMode = ProxyClientModes.Auto;
    [ObservableProperty] private string _webRtcPolicy = WebRtcPolicies.Proxy;
    [ObservableProperty] private string _expectedCountry = string.Empty;
    [ObservableProperty] private string _expectedIp = string.Empty;
    [ObservableProperty] private bool _exitIpAllowlistEnabled;
    [ObservableProperty] private string _exitIpAllowlist = string.Empty;
    [ObservableProperty] private string _gatewayToolPaths = string.Empty;
    [ObservableProperty] private string _expectedLocale = string.Empty;
    [ObservableProperty] private bool _gatewayTimezoneSyncEnabled;
    [ObservableProperty] private string _vpnPattern = string.Empty;
    [ObservableProperty] private string _flClashController = string.Empty;
    [ObservableProperty] private string _clashFolder = string.Empty;
    [ObservableProperty] private string _clashProxyGroup = string.Empty;
    [ObservableProperty] private string _lightInterval = string.Empty;
    [ObservableProperty] private string _fullInterval = string.Empty;
    [ObservableProperty] private string _claudeDomains = string.Empty;
    [ObservableProperty] private bool _wfpStrict;
    [ObservableProperty] private bool _wfpLoopback;
    [ObservableProperty] private bool _tcpOnly;
    [ObservableProperty] private bool _blockTelemetry;
    [ObservableProperty] private bool _routing;
    [ObservableProperty] private string _routingKey = string.Empty;
    [ObservableProperty] private bool _allowOptionalFailures;
    [ObservableProperty] private bool _loggingEnabled;
    [ObservableProperty] private string _ipRepUrl = string.Empty;
    [ObservableProperty] private string _ipRepKey = string.Empty;
    [ObservableProperty] private string _ipRepThreshold = string.Empty;
    [ObservableProperty] private bool _ipRepCrossValidate;
    [ObservableProperty] private bool _ipRepQueryIsc;
    [ObservableProperty] private string _ipRepKeyStatus = string.Empty;

    public SettingsForm()
    {
        OptionalChecks = ClaudeDamnCheckIds.OptionalIds
            .Select(id => new OptionalCheckOption(id, ClaudeDamnCheckIds.OptionalTitles.GetValueOrDefault(id, id)))
            .ToArray();
        foreach (var option in OptionalChecks)
            option.PropertyChanged += (_, _) => OnPropertyChanged(nameof(OptionalChecks));
        Load(ClaudeDamnConfig.CreateDefault(), asBaseline: true);
    }

    public IReadOnlyList<OptionalCheckOption> OptionalChecks { get; }

    /// <summary>What the form was loaded from and what saving compares against.</summary>
    public ClaudeDamnConfig Baseline { get; private set; } = ClaudeDamnConfig.CreateDefault();

    /// <summary>Set when the form was filled from a preset source (previous / default): saving then replaces the file.</summary>
    public ClaudeDamnConfig? DraftBase { get; private set; }

    public void Load(ClaudeDamnConfig config, bool asBaseline)
    {
        ProxyClientMode = ProxyClientModes.Normalize(config.ProxyClientMode);
        WebRtcPolicy = WebRtcPolicies.Normalize(config.WebRtcPolicy);
        ExpectedCountry = config.ExpectedExitCountry ?? string.Empty;
        ExpectedIp = config.ExpectedExitIp ?? string.Empty;
        ExitIpAllowlistEnabled = config.ExitIpAllowlistEnabled;
        ExitIpAllowlist = string.Join(Environment.NewLine, config.ExitIpAllowlist ?? []);
        GatewayToolPaths = string.Join(Environment.NewLine, config.GatewayToolPaths ?? []);
        ExpectedLocale = config.ExpectedLocale ?? string.Empty;
        GatewayTimezoneSyncEnabled = config.GatewayTimezoneSyncEnabled;
        VpnPattern = config.VpnAdapterPattern ?? string.Empty;
        FlClashController = config.FlClashController ?? string.Empty;
        ClashFolder = config.ClashFolder ?? string.Empty;
        ClashProxyGroup = config.ClashProxyGroup;
        LightInterval = config.LightIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        FullInterval = config.FullIntervalMinutes.ToString(CultureInfo.InvariantCulture);
        ClaudeDomains = string.Join(Environment.NewLine, config.ClaudeDomains ?? Array.Empty<string>());
        WfpStrict = config.WfpStrictEnabled;
        WfpLoopback = config.WfpAllowLoopback;
        TcpOnly = config.TcpOnlyEnabled;
        BlockTelemetry = BlocksAllTelemetry(config);
        Routing = config.ClaudeRoutingEnabled;
        RoutingKey = config.RoutingGatewayPublicKey ?? string.Empty;
        AllowOptionalFailures = config.AllowOptionalFailures;
        LoggingEnabled = config.LoggingEnabled;
        foreach (var option in OptionalChecks) option.IsEnabled = !config.IsCheckDisabled(option.Id);
        IpRepUrl = config.IpReputation?.Url ?? string.Empty;
        IpRepKey = string.Empty;
        IpRepKeyStatus = !string.IsNullOrEmpty(config.IpReputation?.Key)
            ? "已配置 API Key（留空且 URL 未变时保持原密钥）"
            : "未配置 API Key";
        IpRepThreshold = (config.IpReputation?.Threshold ?? 25).ToString("0.#", CultureInfo.InvariantCulture);
        IpRepCrossValidate = config.IpReputation?.CrossValidate ?? true;
        IpRepQueryIsc = config.IpReputation?.QueryIsc ?? false;

        if (asBaseline)
        {
            Baseline = config;
            DraftBase = null;
        }
        else DraftBase = config;
    }

    /// <summary>The routing part of the form over the draft or saved config: what 预检 reads. Never throws.</summary>
    public ClaudeDamnConfig RoutingDraft() => WithTelemetry(DraftBase ?? Baseline) with
    {
        ProxyClientMode = ProxyClientMode,
        ExpectedExitIp = ExpectedIp.Trim(),
        ExitIpAllowlistEnabled = ExitIpAllowlistEnabled,
        ExitIpAllowlist = SettingsService.ParseExitIps(ExitIpAllowlist),
        GatewayToolPaths = GatewayTools.Parse(GatewayToolPaths),
        VpnAdapterPattern = VpnPattern.Trim(),
        FlClashController = FlClashController.Trim(),
        ClashFolder = ClashFolder.Trim(),
        ClashProxyGroup = ClashProxyGroup.Trim(),
        ClaudeDomains = SettingsService.ParseClaudeDomainsInput(ClaudeDomains),
        WfpStrictEnabled = WfpStrict,
        WfpAllowLoopback = WfpLoopback,
        TcpOnlyEnabled = TcpOnly,
        ClaudeRoutingEnabled = Routing,
        RoutingGatewayPublicKey = RoutingKey.Trim()
    };

    private static bool BlocksAllTelemetry(ClaudeDamnConfig config) =>
        config is { BlockDesktopTelemetry: true, BlockGatewayAnalytics: true, DisableCliTelemetry: true };

    /// <summary>The CLI can set the three telemetry flags one by one. Only moving the switch changes such a mix.</summary>
    private ClaudeDamnConfig WithTelemetry(ClaudeDamnConfig config) => BlockTelemetry == BlocksAllTelemetry(config) ? config : config with
    {
        BlockDesktopTelemetry = BlockTelemetry,
        BlockGatewayAnalytics = BlockTelemetry,
        DisableCliTelemetry = BlockTelemetry
    };

    private bool TelemetryChanged(ClaudeDamnConfig saved)
    {
        var draft = WithTelemetry(DraftBase ?? Baseline);
        return draft.BlockDesktopTelemetry != saved.BlockDesktopTelemetry ||
            draft.BlockGatewayAnalytics != saved.BlockGatewayAnalytics || draft.DisableCliTelemetry != saved.DisableCliTelemetry;
    }

    /// <summary>Every field as a config. Throws <see cref="ArgumentException"/> on unparsable numbers.</summary>
    public ClaudeDamnConfig Read()
    {
        if (!int.TryParse(LightInterval.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lightSec))
            throw new ArgumentException("轻量检查间隔必须是整数秒");
        if (!int.TryParse(FullInterval.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fullMin))
            throw new ArgumentException("完整检查间隔必须是整数分钟");

        IpReputationConfig? ipRep = null;
        var repUrl = IpRepUrl.Trim();
        if (!string.IsNullOrEmpty(repUrl))
        {
            if (!double.TryParse(IpRepThreshold.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
                throw new ArgumentException("IP 信誉风险分阈值必须是数字（0-100）");
            // The form does not show how long a result is kept. The config file and the CLI still set it.
            ipRep = new IpReputationConfig(repUrl, IpRepKey, threshold, CrossValidate: IpRepCrossValidate, QueryIsc: IpRepQueryIsc)
                .WithCacheHours((DraftBase ?? Baseline).IpReputation?.EffectiveCacheHours ?? 1);
        }

        return RoutingDraft() with
        {
            WebRtcPolicy = WebRtcPolicy,
            ExpectedExitCountry = ExpectedCountry.Trim(),
            ExpectedLocale = ExpectedLocale.Trim(),
            GatewayTimezoneSyncEnabled = GatewayTimezoneSyncEnabled,
            LightIntervalSeconds = lightSec,
            FullIntervalMinutes = fullMin,
            AllowOptionalFailures = AllowOptionalFailures,
            LoggingEnabled = LoggingEnabled,
            DisabledOptionalChecks = OptionalChecks.Where(option => !option.IsEnabled).Select(option => option.Id).ToArray(),
            IpReputation = ipRep
        };
    }

    /// <summary>Names of the fields that differ from <see cref="Baseline"/>.</summary>
    public IReadOnlyList<string> Changes()
    {
        var b = Baseline;
        var changes = new List<string>();
        void Text(string name, string value, string? saved) { if (!string.Equals(value, saved ?? string.Empty, StringComparison.Ordinal)) changes.Add(name); }
        void Flag(string name, bool value, bool saved) { if (value != saved) changes.Add(name); }

        if (!string.Equals(ProxyClientMode, ProxyClientModes.Normalize(b.ProxyClientMode), StringComparison.OrdinalIgnoreCase)) changes.Add("代理客户端模式");
        if (!string.Equals(WebRtcPolicy, WebRtcPolicies.Normalize(b.WebRtcPolicy), StringComparison.OrdinalIgnoreCase)) changes.Add("WebRTC 规则策略");
        Text("期望出口国家", ExpectedCountry, b.ExpectedExitCountry);
        Text("期望出口 IP", ExpectedIp, b.ExpectedExitIp);
        Flag("启用出口 IP 白名单", ExitIpAllowlistEnabled, b.ExitIpAllowlistEnabled);
        if (!SettingsService.ParseExitIps(ExitIpAllowlist).SequenceEqual(b.ExitIpAllowlist ?? []))
            changes.Add("出口 IP 白名单");
        if (!GatewayTools.Parse(GatewayToolPaths).SequenceEqual(b.GatewayToolPaths ?? [], StringComparer.OrdinalIgnoreCase))
            changes.Add("工具严格模式");
        Text("期望地区", ExpectedLocale, b.ExpectedLocale);
        Flag("独立网关自动同步时区", GatewayTimezoneSyncEnabled, b.GatewayTimezoneSyncEnabled);
        Text("VPN 网卡关键词", VpnPattern, b.VpnAdapterPattern);
        Text("FlClash 控制端口", FlClashController, b.FlClashController);
        Text("Clash 配置文件夹", ClashFolder, b.ClashFolder);
        Text("Clash 置顶代理组", ClashProxyGroup, b.ClashProxyGroup);
        Text("轻量检查间隔", LightInterval, b.LightIntervalSeconds.ToString(CultureInfo.InvariantCulture));
        Text("完整检查间隔", FullInterval, b.FullIntervalMinutes.ToString(CultureInfo.InvariantCulture));
        Text("Claude 自定义域名", ClaudeDomains, string.Join(Environment.NewLine, b.ClaudeDomains ?? Array.Empty<string>()));
        Flag("WFP 出站锁", WfpStrict, b.WfpStrictEnabled);
        Flag("WFP 本机回环", WfpLoopback, b.WfpAllowLoopback);
        if (TelemetryChanged(b)) changes.Add("遥测拦截");
        Flag("TCP-only", TcpOnly, b.TcpOnlyEnabled);
        Flag("指定出口验证", Routing, b.ClaudeRoutingEnabled);
        Text("网关公钥", RoutingKey, b.RoutingGatewayPublicKey);
        Flag("非关键检查降级", AllowOptionalFailures, b.AllowOptionalFailures);
        Flag("运行日志", LoggingEnabled, b.LoggingEnabled);
        Text("IP 信誉数据源", IpRepUrl, b.IpReputation?.Url);
        if (!string.IsNullOrEmpty(IpRepKey)) changes.Add("IP 信誉 API Key");
        Text("IP 信誉阈值", IpRepThreshold, (b.IpReputation?.Threshold ?? 25).ToString("0.#", CultureInfo.InvariantCulture));
        Flag("IP 信誉交叉验证", IpRepCrossValidate, b.IpReputation?.CrossValidate ?? true);
        Flag("SANS ISC 历史报告", IpRepQueryIsc, b.IpReputation?.QueryIsc ?? false);
        if (OptionalChecks.Any(option => option.IsEnabled == b.IsCheckDisabled(option.Id))) changes.Add("可选检查项");
        return changes;
    }

    public bool IsDirty => DraftBase is not null || Changes().Count > 0;

    /// <summary>Which preset the protection switches match.</summary>
    public string Preset => (WfpStrict, WfpLoopback, TcpOnly, Routing) switch
    {
        (true, false, false, false) => Standard,
        (true, false, true, true) => Strict,
        _ => Custom
    };

    /// <summary>Fills the protection switches of a preset. Returns the hint to show.</summary>
    public string ApplyPreset(string preset)
    {
        var strict = preset == Strict;
        Routing = strict;
        WfpStrict = true;
        WfpLoopback = false;
        TcpOnly = strict;
        return strict
            ? "严格设置将开启 WFP、TCP-only 和指定出口验证，关闭回环。请核对公钥和目标 IPv4 后保存。"
            : "标准设置将开启 WFP，关闭回环、TCP-only 和指定出口验证。保存后生效。";
    }

    /// <summary>The merged Claude domain list, or the reason the input is invalid.</summary>
    public string DomainList()
    {
        try
        {
            var input = new ClaudeDamnConfig(ClaudeDomains: SettingsService.ParseClaudeDomainsInput(ClaudeDomains));
            var normalized = ClaudeDamnConfigStore.SanitizeAndValidate(input, true);
            return ClaudeDomainCatalog.Describe(normalized with { ClaudeRoutingEnabled = Routing });
        }
        catch (ArgumentException error)
        {
            return error.Message;
        }
    }

    /// <summary>The telemetry line under the switch: pending change, or the last audit for the saved setting.</summary>
    public (string Text, Tone Tone) TelemetryState(ClaudeDamnConfig saved, LiveRouteAudit? audit)
    {
        var enabled = WithTelemetry(DraftBase ?? Baseline).BlockDesktopTelemetry;
        var pending = TelemetryChanged(saved);
        var current = audit?.MatchesTelemetryMode(saved) == true ? audit : null;
        var text = pending
            ? enabled && !saved.BlockDesktopTelemetry && !saved.IndependentGatewayEnabled && audit?.ControllerMode == "global"
                ? "待开启。保存后将通过 Clash Verge 的 DNS 和 hosts 阻断上报域名，保留全局模式。"
                : "遥测设置待保存。保存后应用更改，CLI 设置适用于新会话。"
            : current?.ControllerMode == "gateway" ? current.Summary
            : current?.TelemetryState ?? (enabled ? "已开启，规则待核验。" : "已关闭，规则待核验。");
        if (!pending && !BlockTelemetry)
        {
            var on = new List<string>();
            if (saved.BlockDesktopTelemetry) on.Add("桌面上报");
            if (saved.BlockGatewayAnalytics) on.Add("分析服务");
            if (saved.DisableCliTelemetry) on.Add("CLI 上报");
            if (on.Count > 0) text = $"目前只开启了{string.Join("和", on)}拦截，打开开关可全部拦截。{text}";
        }
        var tone = pending || current is not { Collected: true } ? Tone.Neutral
            : current.BlockingEnabled && current.MatchesTelemetrySetting(enabled) ? Tone.Ok
            : current.BlockingEnabled || current.RejectPresent || current.GlobalDnsScriptPresent ? Tone.Warn : Tone.Neutral;
        return (text, tone);
    }
}

/// <summary>The settings page: the form, presets, draft preview and the save bar.</summary>
internal sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ProtectionCoordinator _coordinator;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<string> _detectProxyGroup;
    private long _draftRevision;
    private bool _loading;

    [ObservableProperty] private IReadOnlyList<PresetOption> _presets = Array.Empty<PresetOption>();
    [ObservableProperty] private string _presetHint = string.Empty;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private string _dirtyText = string.Empty;
    [ObservableProperty] private string _message = string.Empty;
    [ObservableProperty] private Tone _messageTone = Tone.Default;
    [ObservableProperty] private string _telemetryText = string.Empty;
    [ObservableProperty] private Tone _telemetryTone = Tone.Neutral;
    [ObservableProperty] private string _domainList = string.Empty;
    [ObservableProperty] private string? _draftResult;
    [ObservableProperty] private string _localeHint = string.Empty;
    private (string Current, string Target)? _localeChange;

    /// <param name="confirm">Asks a yes/no question (title, message).</param>
    /// <param name="detectProxyGroup">Reads the first select group from the Clash config; replaced in tests.</param>
    public SettingsViewModel(ProtectionCoordinator coordinator, Func<string, string, bool> confirm, Func<string>? detectProxyGroup = null)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _detectProxyGroup = detectProxyGroup ?? (() => ClashInspector.DetectDefaultProxyGroup(ClashSource.For(Form.RoutingDraft()).Folder));
        Form.PropertyChanged += Form_PropertyChanged;
        LoadConfig(coordinator.State.Config, asBaseline: true);
        coordinator.ConfigLoaded += Coordinator_ConfigLoaded;
        coordinator.NetworkInvalidated += Coordinator_NetworkInvalidated;
        coordinator.State.PropertyChanged += State_PropertyChanged;
    }

    public SettingsForm Form { get; } = new();

    public IReadOnlyList<ChoiceOption> ProxyModes => SettingsForm.ProxyModes;

    public IReadOnlyList<ChoiceOption> WebRtcModes => SettingsForm.WebRtcModes;

    public bool Idle => !_coordinator.State.IsBusy && !_coordinator.State.Exiting;

    public bool HasDraftResult => DraftResult is not null;

    partial void OnDraftResultChanged(string? value) => OnPropertyChanged(nameof(HasDraftResult));

    private void LoadConfig(ClaudeDamnConfig config, bool asBaseline)
    {
        _loading = true;
        try { Form.Load(config, asBaseline); }
        finally { _loading = false; }
        InvalidateDraft();
        Refresh();
    }

    private void Coordinator_ConfigLoaded(ClaudeDamnConfig config, bool force)
    {
        if (force || !Form.IsDirty) LoadConfig(config, asBaseline: true);
    }

    private void Coordinator_NetworkInvalidated() => DraftResult = null;

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.IsBusy) or nameof(AppState.Exiting):
                OnPropertyChanged(nameof(Idle));
                ToggleProtectionCommand.NotifyCanExecuteChanged();
                NotifyCommands();
                break;
            case nameof(AppState.RenderRevision) or nameof(AppState.Config):
                if (e.PropertyName == nameof(AppState.Config))
                {
                    QuickError = string.Empty;
                    OnPropertyChanged(nameof(GatewayMode));
                }
                OnPropertyChanged(nameof(Quick));
                ToggleProtectionCommand.NotifyCanExecuteChanged();
                RefreshTelemetry();
                RefreshLocale();
                break;
        }
    }

    private void Form_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_loading) return;
        if (e.PropertyName != nameof(SettingsForm.IpRepKeyStatus)) InvalidateDraft();
        Refresh();
    }

    private void InvalidateDraft()
    {
        _draftRevision++;
        DraftResult = null;
    }

    private void Refresh()
    {
        var preset = Form.Preset;
        Presets =
        [
            new(SettingsForm.Standard, "标准", "开启 WFP 出站锁，关闭回环、TCP-only 和指定出口验证。适合大多数情况。", preset == SettingsForm.Standard),
            new(SettingsForm.Strict, "严格", "在标准之上开启 TCP-only 和指定出口验证。需要期望出口 IPv4 和网关公钥。", preset == SettingsForm.Strict),
            new(SettingsForm.Custom, "自定义", "防护开关与两种预设都不同。", preset == SettingsForm.Custom)
        ];
        var changes = Form.Changes();
        IsDirty = Form.DraftBase is not null || changes.Count > 0;
        DirtyText = changes.Count switch
        {
            0 when IsDirty => "已载入的设置尚未保存",
            0 => string.Empty,
            <= 3 => $"改了 {changes.Count} 项：{string.Join("、", changes)}",
            _ => $"改了 {changes.Count} 项：{string.Join("、", changes.Take(3))} 等"
        };
        DomainList = Form.DomainList();
        RefreshTelemetry();
        RefreshLocale();
        NotifyCommands();
    }

    /// <summary>Compares the region format of Windows with the saved target.</summary>
    private void RefreshLocale()
    {
        var current = _coordinator.State.Presented?.Network.CurrentLocale;
        var target = _coordinator.TargetLocale;
        _localeChange = null;
        if (!string.Equals(Form.ExpectedLocale.Trim(), _coordinator.State.Config.ExpectedLocale ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            LocaleHint = "期望地区有改动，保存后再同步。";
        else if (target == null) LocaleHint = "期望地区的写法不正确，请改成 en-US 这样的格式。";
        else if (string.IsNullOrEmpty(current)) LocaleHint = "还没有读到 Windows 的区域格式，检查完成后再同步。";
        else if (current.Equals(target, StringComparison.OrdinalIgnoreCase)) LocaleHint = $"现在是 {current}，与目标一致。";
        else
        {
            LocaleHint = $"现在是 {current}，目标是 {target}。同步后，所有应用的日期、时间和数字格式都会改变。";
            _localeChange = (current, target);
        }
        SyncLocaleCommand.NotifyCanExecuteChanged();
    }

    private bool CanSyncLocale() => Idle && _localeChange != null;

    [RelayCommand(CanExecute = nameof(CanSyncLocale))]
    private async Task SyncLocaleAsync()
    {
        if (_localeChange is not { } change || !_confirm("同步 Windows 区域格式",
            $"将把当前 Windows 用户的区域格式从 {change.Current} 改为 {change.Target}。\n\n" +
            "所有应用的日期、时间和数字格式都会改变，部分应用重启后生效。显示语言和输入法不变。\n\n" +
            "要改回来，请在 Windows 设置的「时间和语言 → 语言和区域」中选择。现在同步吗？")) return;
        await _coordinator.SyncLocaleAsync(change.Target, ShowSettingsMessage);
    }

    private void RefreshTelemetry()
    {
        (TelemetryText, TelemetryTone) = Form.TelemetryState(_coordinator.State.Config, SettingsService.CurrentTelemetryAudit(_coordinator.LastReport));
    }

    private void NotifyCommands()
    {
        SaveCommand.NotifyCanExecuteChanged();
        SyncLocaleCommand.NotifyCanExecuteChanged();
        PreviewDraftCommand.NotifyCanExecuteChanged();
        LoadPreviousCommand.NotifyCanExecuteChanged();
        ResetDefaultsCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
    }

    private void Show(string text, Tone tone)
    {
        Message = text;
        MessageTone = tone;
    }

    private void ShowSettingsMessage(SettingsMessage message)
    {
        var tone = message.ToneKey is null ? MessageTone : Tones.FromKey(message.ToneKey);
        if (message.Target is SettingsMessageTarget.Settings or SettingsMessageTarget.Both) Show(message.Text, tone);
        if (message.Target is SettingsMessageTarget.Telemetry or SettingsMessageTarget.Both)
        {
            TelemetryText = message.Text;
            if (message.ToneKey is not null) TelemetryTone = tone;
        }
    }

    [RelayCommand]
    private void SelectPreset(PresetOption? option)
    {
        if (option is null || option.Key == SettingsForm.Custom) { Refresh(); return; }
        PresetHint = Form.ApplyPreset(option.Key);
    }

    [RelayCommand]
    private void DetectProxyGroup()
    {
        var detected = _detectProxyGroup();
        Form.ClashProxyGroup = detected;
        Show($"已识别 Clash 代理组：{detected}（保存后生效）", Tone.Default);
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task PreviewDraftAsync()
    {
        var revision = _draftRevision;
        var text = await _coordinator.PreviewRoutingAsync(Form.RoutingDraft);
        if (text is null || revision != _draftRevision) return;
        DraftResult = text;
    }

    private bool CanSave() => Idle && IsDirty;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        ClaudeDamnConfig candidate;
        try
        {
            candidate = Form.Read();
        }
        catch (Exception error)
        {
            Show($"✕ 保存失败：{error.Message}", Tone.Error);
            return;
        }

        await _coordinator.SaveSettingsAsync(candidate, Form.Baseline, fromDraft: Form.DraftBase is not null, ShowSettingsMessage);
        Refresh();
    }

    private bool CanDiscard() => Idle && IsDirty;

    [RelayCommand(CanExecute = nameof(CanDiscard))]
    private void Discard()
    {
        LoadConfig(_coordinator.State.Config, asBaseline: true);
        PresetHint = string.Empty;
        Show("已放弃未保存的更改。", Tone.Default);
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private void LoadPrevious()
    {
        ClaudeDamnConfig previous;
        try
        {
            previous = _coordinator.ConfigStore.LoadPrevious();
        }
        catch (Exception)
        {
            Show("暂无可用的上次配置，当前设置未改变。", Tone.Warn);
            return;
        }

        if (Form.IsDirty && !_confirm("载入旧设置", "要用上次保存的配置替换当前草稿吗？")) return;
        LoadConfig(previous, asBaseline: false);
        Show("已载入上次设置，保存后生效。旧快照不含 API 密钥，数据源变更时请重新填写。", Tone.Default);
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private void ResetDefaults()
    {
        LoadConfig(ClaudeDamnConfig.CreateDefault(), asBaseline: false);
        Show("已加载默认参数，保存后生效。", Tone.Default);
    }

    public void Dispose()
    {
        Form.PropertyChanged -= Form_PropertyChanged;
        _coordinator.ConfigLoaded -= Coordinator_ConfigLoaded;
        _coordinator.NetworkInvalidated -= Coordinator_NetworkInvalidated;
        _coordinator.State.PropertyChanged -= State_PropertyChanged;
    }
}
