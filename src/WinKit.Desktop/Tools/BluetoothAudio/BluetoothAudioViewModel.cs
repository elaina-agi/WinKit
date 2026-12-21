using System.ComponentModel;
using System.IO;
using System.Security;
using WinKit.Core.BluetoothAudio;
using WinKit.Desktop.Infrastructure;
using WinKit.Desktop.Services;

namespace WinKit.Desktop.Tools.BluetoothAudio;

public sealed class BluetoothAudioViewModel : ObservableObject, IBackgroundWork
{
    private readonly AbsoluteVolumeService _service;
    private readonly IDesktopDialogs _dialogs;
    private readonly OperationJournal _journal;
    private AbsoluteVolumeState? _state;
    private string? _readError;
    private bool _isBusy;
    private string _operationMessage = string.Empty;

    public BluetoothAudioViewModel(AbsoluteVolumeService service, IDesktopDialogs dialogs, OperationJournal journal, bool isAdministrator)
    {
        _service = service;
        _dialogs = dialogs;
        _journal = journal;
        IsAdministrator = isAdministrator;
        RefreshCommand = new AsyncCommand(RefreshAsync, () => !IsBusy, ReportUnexpectedError);
        DisableCommand = new AsyncCommand(() => ChangeAsync(false), () => CanChange(false), ReportUnexpectedError);
        RestoreCommand = new AsyncCommand(() => ChangeAsync(true), () => CanChange(true), ReportUnexpectedError);
    }

    public string RegistryPath => AbsoluteVolumeService.SettingPath;
    public string SettingName => AbsoluteVolumeService.SettingName;
    public bool IsAdministrator { get; }
    public bool IsBusy => _isBusy;
    public Task ActiveWork { get; private set; } = Task.CompletedTask;
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand DisableCommand { get; }
    public AsyncCommand RestoreCommand { get; }
    // A confirmed registry change must finish (or fail) together with its verification and backup.
    public void RequestCancellation() { }

    public string StatusTitle => _readError is not null ? "无法读取设置" : _state?.Setting switch
    {
        AbsoluteVolumeSetting.KeyMissing => "未找到蓝牙音频配置",
        AbsoluteVolumeSetting.NotConfigured => "使用 Windows 默认设置",
        AbsoluteVolumeSetting.Enabled => "蓝牙绝对音量已启用",
        AbsoluteVolumeSetting.Disabled => "蓝牙绝对音量已禁用",
        AbsoluteVolumeSetting.Unexpected => "发现非预期的设置值",
        _ => "正在检测设置…"
    };

    public string StatusDetail => _readError ?? (_state switch
    {
        { Setting: AbsoluteVolumeSetting.KeyMissing } => "找不到预期的系统注册表项。WinKit 不会新建该项。",
        { Setting: AbsoluteVolumeSetting.Unexpected } => "该值不是预期的 DWORD 0 或 1，WinKit 不会覆盖它。",
        { Backup: AbsoluteVolumeBackup.Unexpected } => "WinKit 的原设置备份无法识别。为避免丢失原设置，不会继续修改。",
        { Setting: AbsoluteVolumeSetting.Disabled, CanRestore: true } => "无需再次应用修复。可以恢复 WinKit 修改前的设置。",
        { Setting: AbsoluteVolumeSetting.Disabled } => "无需再次应用修复。WinKit 没有保存原设置，无法代为恢复。",
        { CanDisable: true } => "如果耳机在最低几档无声，可以尝试禁用音量同步。",
        _ => "仅检查系统设置，不测试耳机是否出声。"
    });

    public string CurrentValue => _state?.Setting switch
    {
        AbsoluteVolumeSetting.KeyMissing => "系统项不存在",
        AbsoluteVolumeSetting.NotConfigured => "未设置",
        AbsoluteVolumeSetting.Enabled => "DWORD 0",
        AbsoluteVolumeSetting.Disabled => "DWORD 1",
        AbsoluteVolumeSetting.Unexpected => "非预期类型或数值",
        _ => "—"
    };

    public string BackupValue => _state?.Backup switch
    {
        AbsoluteVolumeBackup.WasNotConfigured => "原值未设置",
        AbsoluteVolumeBackup.WasEnabled => "原值为 DWORD 0",
        AbsoluteVolumeBackup.Unexpected => "备份异常",
        AbsoluteVolumeBackup.None => "无备份",
        _ => "—"
    };

    public string PermissionHint => IsAdministrator
        ? "应用或恢复前会要求确认；WinKit 不会自动重启。"
        : _state is { CanDisable: true } or { CanRestore: true }
            ? "如需修改，请关闭 WinKit，再右键选择「以管理员身份运行」。"
            : "当前为普通权限，只能检测。";

    public string OperationMessage
    {
        get => _operationMessage;
        private set
        {
            if (SetProperty(ref _operationMessage, value)) OnPropertyChanged(nameof(HasOperationMessage));
        }
    }

    public bool HasOperationMessage => OperationMessage.Length > 0;

    public Task RefreshAsync() => IsBusy ? ActiveWork : RunWorkAsync(ReadStateAsync);

    private bool CanChange(bool restore) => !IsBusy && IsAdministrator && _state is { } current &&
        (restore ? current.CanRestore : current.CanDisable);

    private Task ChangeAsync(bool restore)
    {
        if (!CanChange(restore) || _state is not { } expected) return Task.CompletedTask;

        var title = restore ? "确认恢复蓝牙设置" : "确认禁用蓝牙绝对音量";
        var operation = restore ? "恢复蓝牙设置" : "禁用蓝牙绝对音量";
        var target = restore
            ? (expected.Backup == AbsoluteVolumeBackup.WasNotConfigured ? "删除该值（恢复为未设置）" : "DWORD 0")
            : "DWORD 1";
        var backupHint = restore ? string.Empty : "WinKit 会先保存当前值，以便恢复。\n";
        if (!_dialogs.ConfirmRegistryChange(title,
            $"{RegistryPath}\n{SettingName}：{CurrentValue} → {target}\n\n" + backupHint +
            "此设置作用于整台电脑上使用该功能的蓝牙音频设备，不只影响当前耳机。修改后请手动重启 Windows。\n\n确定继续吗？"))
        {
            OperationMessage = "已取消，未修改设置。";
            return Task.CompletedTask;
        }

        return RunWorkAsync(async () =>
        {
            var result = await Task.Run(() => restore ? _service.Restore(expected) : _service.Disable(expected));
            var succeeded = result.Status is AbsoluteVolumeChangeStatus.Succeeded or AbsoluteVolumeChangeStatus.SucceededWithWarning;
            var message = result.Status switch
            {
                AbsoluteVolumeChangeStatus.Succeeded or AbsoluteVolumeChangeStatus.SucceededWithWarning =>
                    restore ? "已恢复原设置。请重启 Windows 后试音。" : "已禁用蓝牙绝对音量。请重启 Windows 后试音。",
                AbsoluteVolumeChangeStatus.StateChanged => "检测到设置已变化，WinKit 未继续修改。请核对后重试。",
                AbsoluteVolumeChangeStatus.NotAllowed => "当前状态不允许执行此操作。",
                _ => "未能确认修改成功。请检查当前设置。"
            };
            if (!string.IsNullOrWhiteSpace(result.Detail)) message += " " + result.Detail;
            OperationMessage = message;
            await ReadStateAsync();
            await _journal.WriteAsync(operation, message, $@"{RegistryPath}\{SettingName}",
                result.Status == AbsoluteVolumeChangeStatus.Succeeded ? "信息" : succeeded ? "警告" : "失败");
        });
    }

    private async Task ReadStateAsync()
    {
        try
        {
            _state = await Task.Run(_service.Read);
            _readError = null;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or SecurityException or PlatformNotSupportedException)
        {
            _state = null;
            _readError = $"读取注册表失败：{error.Message}";
        }
    }

    private Task RunWorkAsync(Func<Task> action)
    {
        _isBusy = true;
        NotifyState();
        return ActiveWork = FinishWorkAsync(action);
    }

    private async Task FinishWorkAsync(Func<Task> action)
    {
        try { await action(); }
        finally
        {
            _isBusy = false;
            NotifyState();
        }
    }

    private void ReportUnexpectedError(Exception error)
    {
        _state = null;
        _readError = $"请刷新检测：{error.Message}";
        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(StatusTitle));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(CurrentValue));
        OnPropertyChanged(nameof(BackupValue));
        OnPropertyChanged(nameof(PermissionHint));
        RefreshCommand.RaiseCanExecuteChanged();
        DisableCommand.RaiseCanExecuteChanged();
        RestoreCommand.RaiseCanExecuteChanged();
    }
}
