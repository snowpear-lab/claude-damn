using System.ComponentModel;
using ClaudeDamn.App.Runtime;
using ClaudeDamn.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClaudeDamn.App.Shell.Pages;

/// <summary>One account slot as a card.</summary>
internal sealed partial class SlotCard : ObservableObject
{
    public SlotCard(string slot) => Slot = slot;

    public string Slot { get; }

    /// <summary>The state the card shows. Clearing is refused when the slot no longer matches it.</summary>
    internal AccountSlotInfo? Info { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasName), nameof(Label), nameof(NameText))]
    private string _name = string.Empty;

    public bool HasName => Name.Length > 0;

    public string Label => AccountSlotInfo.LabelOf(Slot, Name);

    public string NameText => HasName ? Name : "未命名";

    /// <summary>What is typed while the name is being edited.</summary>
    [ObservableProperty]
    private string _draftName = string.Empty;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _hasArchive;

    [ObservableProperty]
    private string _statusText = "加载中…";

    [ObservableProperty]
    private string _timeText = "—";

    /// <summary>Why this card cannot be switched to, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch))]
    private string? _switchBlocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch))]
    private bool _idle = true;

    [ObservableProperty]
    private bool _isSwitching;

    /// <summary>Selected in the snapshot section.</summary>
    [ObservableProperty]
    private bool _isSnapshotTarget;

    public bool CanSwitch => Idle && SwitchBlocked is null;

    public string SwitchText => IsCurrent ? "使用中" : $"切换到 {Slot}";

    public Tone StatusTone => IsCurrent ? Tone.Ok : HasArchive ? Tone.Default : Tone.Neutral;

    public bool CanClear => HasArchive && !IsCurrent;

    internal void Apply(AccountSlotInfo info)
    {
        Info = info;
        Name = info.Name;
        IsCurrent = info.IsCurrent;
        HasArchive = info.HasArchive;
        StatusText = info.StatusText;
        TimeText = info.TimestampText;
        OnPropertyChanged(nameof(SwitchText));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(CanClear));
    }
}

/// <summary>The accounts page: A–D slots, encrypted snapshots and the kept-paths list.</summary>
internal sealed partial class AccountsViewModel : ObservableObject, IDisposable
{
    internal const int MinimumPasswordLength = 8;

    private readonly ProtectionCoordinator _coordinator;
    private readonly Func<string, string, string, bool> _confirm;
    private readonly Func<string?, string?> _pickExportFile;
    private readonly Func<string, string?> _pickImportFile;
    private string _savedKeepPaths = string.Empty;
    private bool _working;

    /// <param name="confirm">Asks with a title, a text and the label of the button that agrees.</param>
    /// <param name="pickExportFile">Chooses the file for a slot, or for the account in use when the slot is null.</param>
    public AccountsViewModel(ProtectionCoordinator coordinator, Func<string, string, string, bool> confirm,
        Func<string?, string?> pickExportFile, Func<string, string?> pickImportFile)
    {
        _coordinator = coordinator;
        _confirm = confirm;
        _pickExportFile = pickExportFile;
        _pickImportFile = pickImportFile;
        Slots = AccountSlotManager.Slots.Select(slot => new SlotCard(slot) { IsSnapshotTarget = slot == "A" }).ToArray();
        coordinator.State.PropertyChanged += State_PropertyChanged;
        LoadKeepPaths();
        Refresh();
        // Either one offers the backup of the account in use.
        if ((Slots.FirstOrDefault(card => card.IsCurrent) ?? Slots.FirstOrDefault(card => !card.HasArchive)) is { } backup) SnapshotSlot = backup.Slot;
    }

    public IReadOnlyList<SlotCard> Slots { get; }

    [ObservableProperty]
    private string _currentText = string.Empty;

    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty]
    private Tone _messageTone = Tone.Neutral;

    public bool HasMessage => Message.Length > 0;

    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(HasMessage));

    // ------------------------------------------------------------ snapshots

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SnapshotCard), nameof(SnapshotHint), nameof(ExportText), nameof(CanExport), nameof(CanImport))]
    [NotifyCanExecuteChangedFor(nameof(ExportSnapshotCommand), nameof(ImportSnapshotCommand))]
    private string _snapshotSlot = "A";

    /// <summary>The snapshot password; the page copies it from a PasswordBox and it is cleared after each use.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SnapshotHint), nameof(CanExport), nameof(CanImport))]
    [NotifyCanExecuteChangedFor(nameof(ExportSnapshotCommand), nameof(ImportSnapshotCommand))]
    private string _password = string.Empty;

    partial void OnSnapshotSlotChanged(string value)
    {
        foreach (var card in Slots) card.IsSnapshotTarget = card.Slot == value;
    }

    public SlotCard SnapshotCard => Slots.First(card => card.Slot == SnapshotSlot);

    /// <summary>The account in use has no slot before the first switch. Until then an empty slot offers its backup.</summary>
    private bool ExportsCurrent => SnapshotCard.IsCurrent || !SnapshotCard.HasArchive && Slots.All(card => !card.IsCurrent);

    public string ExportText => ExportsCurrent ? "备份当前账号…" : "导出快照…";

    /// <summary>Any slot with data can be exported; import needs an empty slot.</summary>
    public string SnapshotHint
    {
        get
        {
            var card = SnapshotCard;
            var ready = Password.Length >= MinimumPasswordLength;
            if (card.IsCurrent)
                return ready
                    ? $"槽位 {card.Label} 正在使用中，可以备份。备份时会短暂关闭 Claude。"
                    : $"槽位 {card.Label} 正在使用中。输入至少 {MinimumPasswordLength} 位密码后可以备份。";
            if (card.HasArchive)
                return ready
                    ? $"槽位 {card.Label} 已归档，可以导出。"
                    : $"槽位 {card.Label} 已归档。输入至少 {MinimumPasswordLength} 位密码后可以导出。";
            var import = Password.Length > 0
                ? $"槽位 {card.Label} 为空，可以从 .csnap 导入。"
                : $"槽位 {card.Label} 为空。输入快照的密码后可以导入。";
            if (!ExportsCurrent) return import;
            return import + (ready
                ? "正在使用的账号还没有槽位，可以直接备份。备份时会短暂关闭 Claude。"
                : $"正在使用的账号还没有槽位，设置至少 {MinimumPasswordLength} 位密码后可以直接备份。");
        }
    }

    public bool CanExport => Idle && (ExportsCurrent || SnapshotCard.HasArchive) && Password.Length >= MinimumPasswordLength;

    public bool CanImport => Idle && SnapshotCard is { IsCurrent: false, HasArchive: false } && Password.Length > 0;

    // ------------------------------------------------------------ kept paths

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepPathsDirty))]
    [NotifyCanExecuteChangedFor(nameof(SaveKeepPathsCommand))]
    private string _keepPaths = string.Empty;

    public bool KeepPathsDirty => !string.Equals(KeepPaths, _savedKeepPaths, StringComparison.Ordinal);

    public string KeepFilePath => _coordinator.Accounts.KeepFilePath;

    private bool Idle => !_coordinator.State.IsBusy && !_coordinator.State.Exiting && !_working;

    [RelayCommand]
    private void Refresh()
    {
        var slots = _coordinator.Accounts.ListSlots();
        foreach (var info in slots)
            Slots.First(card => card.Slot == info.Slot).Apply(info);
        var current = slots.FirstOrDefault(info => info.IsCurrent)?.Label;
        CurrentText = !string.IsNullOrEmpty(current)
            ? $"当前使用槽位 {current}。切换前会先复检环境，未通过就不切换；切换失败会自动回滚。"
            : "还没有绑定槽位。第一次切换时，现在的 Claude 数据会归档到" +
                (_coordinator.Accounts.FreeSlot() is { } free ? $"槽位 {free}。" : "单独的文件夹，不覆盖已有存档。");
        RefreshAvailability();
    }

    private void RefreshAvailability()
    {
        var idle = Idle;
        var blocked = _coordinator.AccountSwitchBlockReason is not null;
        foreach (var card in Slots)
        {
            card.Idle = idle;
            card.SwitchBlocked = card.IsCurrent ? "正在使用" : blocked ? "已阻断，先解除阻断" : null;
        }

        OnPropertyChanged(nameof(SnapshotHint));
        OnPropertyChanged(nameof(ExportText));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanImport));
        ExportSnapshotCommand.NotifyCanExecuteChanged();
        ImportSnapshotCommand.NotifyCanExecuteChanged();
        SaveKeepPathsCommand.NotifyCanExecuteChanged();
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.IsBusy) or nameof(AppState.Exiting) or nameof(AppState.Trip))
            RefreshAvailability();
    }

    private void Show(AccountOperationResult result) =>
        Show(result.Success ? $"✓ {result.Message}" : $"✕ {result.Message}", result.Success ? Tone.Ok : Tone.Error);

    private void Show(string text, Tone tone)
    {
        Message = text;
        MessageTone = tone;
    }

    private async Task WorkAsync(Func<Task> work)
    {
        _working = true;
        RefreshAvailability();
        try
        {
            await work();
        }
        finally
        {
            _working = false;
            Refresh();
        }
    }

    [RelayCommand]
    private async Task SwitchAsync(SlotCard? card)
    {
        if (card is null || !Idle) return;
        if (_coordinator.AccountSwitchBlockReason is { } reason)
        {
            Show($"✕ {reason}", Tone.Error);
            return;
        }

        if (card.IsCurrent) return;
        if (!_confirm($"切换到槽位 {card.Label}",
                $"会先复检环境，通过后关闭正在运行的 Claude，把当前账号归档，再用槽位 {card.Slot} 的数据重新启动 Claude。\n" +
                "请先保存 Claude 里正在进行的工作。环境未通过时不会切换。", "切换账号"))
            return;

        Show($"正在执行切换前环境安全复检（目标槽位 {card.Slot}）…", Tone.Neutral);
        card.IsSwitching = true;
        try
        {
            AccountOperationResult? result = null;
            await WorkAsync(async () => result = await _coordinator.SwitchAccountAsync(card.Slot));
            if (result is null) Show(string.Empty, Tone.Neutral);
            else Show(result);
        }
        finally
        {
            card.IsSwitching = false;
        }
    }

    [RelayCommand]
    private void EditName(SlotCard? card)
    {
        if (card is null || !Idle) return;
        card.DraftName = card.Name;
        card.IsEditing = true;
    }

    [RelayCommand]
    private void CancelName(SlotCard? card)
    {
        if (card is not null) card.IsEditing = false;
    }

    [RelayCommand]
    private async Task SaveNameAsync(SlotCard? card)
    {
        if (card is not { IsEditing: true }) return;
        card.IsEditing = false;
        if (card.DraftName.Trim() == card.Name) return;
        AccountOperationResult? result = null;
        await WorkAsync(async () => result = await _coordinator.RenameSlotAsync(card.Slot, card.DraftName));
        Show(result ?? new(false, "正在进行其他操作，名称没有保存，请稍后重试"));
    }

    [RelayCommand]
    private async Task ClearAsync(SlotCard? card)
    {
        if (card is not { CanClear: true, Info: { } info } || !Idle) return;
        if (!_confirm($"清空槽位 {info.Label}",
                $"将永久删除这个槽位的存档（{AccountSlotInfo.FormatBytes(info.ArchiveBytes)}，{info.TimestampText}）和名称。其中的登录和本机数据无法恢复。\n" +
                "如果以后还要用这个账号，请先导出加密快照。正在使用的账号和其他槽位不受影响。", "清空"))
            return;

        Show($"正在清空槽位 {info.Slot}…", Tone.Neutral);
        AccountOperationResult? result = null;
        await WorkAsync(async () => result = await _coordinator.ClearSlotAsync(info));
        Show(result ?? new(false, "正在进行其他操作，没有清空，请稍后重试"));
    }

    [RelayCommand]
    private void SelectSnapshotSlot(string? slot)
    {
        if (AccountSlotManager.IsValidSlot(slot)) SnapshotSlot = slot!;
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportSnapshotAsync()
    {
        var slot = SnapshotSlot;
        var password = Password;
        if (password.Length < MinimumPasswordLength)
        {
            Show($"✕ 导出密码至少需要 {MinimumPasswordLength} 位。", Tone.Error);
            return;
        }

        var backup = ExportsCurrent;
        var file = _pickExportFile(backup ? null : slot);
        if (file is null || !Idle) return;
        if (backup && !_confirm("备份当前账号",
                "会短暂关闭 Claude，复制好数据并通过检查后重新打开，然后继续加密。请先保存 Claude 里正在进行的工作。\n" +
                "备份包含登录和本机数据。请记住密码，忘记后无法恢复。", "关闭并备份"))
            return;

        Show(backup ? "正在备份当前账号…" : $"正在加密导出槽位 {slot}…", Tone.Neutral);
        try
        {
            AccountOperationResult? result = null;
            await WorkAsync(async () => result = backup
                ? await _coordinator.BackupCurrentAsync(file, password)
                : await _coordinator.ExportSnapshotAsync(slot, file, password));
            Show(result ?? new(false, "正在进行其他操作，没有导出，请稍后重试"));
        }
        finally
        {
            Password = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportSnapshotAsync()
    {
        var slot = SnapshotSlot;
        var password = Password;
        if (password.Length == 0)
        {
            Show("✕ 请先输入快照解密密码。", Tone.Error);
            return;
        }

        var file = _pickImportFile(slot);
        if (file is null || !Idle) return;
        Show($"正在校验并解密导入到槽位 {slot}…", Tone.Neutral);
        try
        {
            AccountOperationResult? result = null;
            await WorkAsync(async () => result = await _coordinator.ImportSnapshotAsync(slot, file, password));
            Show(result ?? new(false, "正在进行其他操作，没有导入，请稍后重试"));
        }
        finally
        {
            Password = string.Empty;
        }
    }

    private void LoadKeepPaths()
    {
        _savedKeepPaths = _coordinator.Accounts.ReadKeepPathsText();
        KeepPaths = _savedKeepPaths;
        OnPropertyChanged(nameof(KeepPathsDirty));
    }

    private bool CanSaveKeepPaths() => KeepPathsDirty;

    [RelayCommand(CanExecute = nameof(CanSaveKeepPaths))]
    private void SaveKeepPaths()
    {
        try
        {
            _coordinator.Accounts.SaveKeepPathsText(KeepPaths);
            LoadKeepPaths();
            SaveKeepPathsCommand.NotifyCanExecuteChanged();
            Show($"✓ 已保存跨账号保留路径清单（{KeepFilePath}）", Tone.Ok);
        }
        catch (Exception ex)
        {
            Show($"✕ 保存保留路径失败：{ex.Message}", Tone.Error);
        }
    }

    [RelayCommand]
    private void RevertKeepPaths()
    {
        KeepPaths = _savedKeepPaths;
    }

    public void Dispose() => _coordinator.State.PropertyChanged -= State_PropertyChanged;
}
