using System.Security;

namespace WinKit.Core.BluetoothAudio;

/// <summary>
/// Changes one machine-wide Windows setting after checking the state the caller confirmed.
/// The Windows store serializes WinKit writers only; external edits are not transactional.
/// </summary>
public sealed class AbsoluteVolumeService(IAbsoluteVolumeStore store)
{
    internal const string SettingSubKey = @"SYSTEM\CurrentControlSet\Control\Bluetooth\Audio\AVRCP\CT";
    internal const string BackupSubKey = @"SOFTWARE\WinKit\BluetoothAudio";
    public const string SettingPath = @"HKEY_LOCAL_MACHINE\" + SettingSubKey;
    public const string SettingName = "DisableAbsoluteVolume";
    public const string BackupPath = @"HKEY_LOCAL_MACHINE\" + BackupSubKey;

    private readonly IAbsoluteVolumeStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public static AbsoluteVolumeService CreateForWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("蓝牙绝对音量工具仅支持 Windows。");
        return new AbsoluteVolumeService(new WindowsAbsoluteVolumeStore());
    }

    /// <summary>Reads without writing or obtaining a writer lock. Read errors are not reported as default settings.</summary>
    public AbsoluteVolumeState Read() => _store.Read();

    public AbsoluteVolumeChangeResult Disable(AbsoluteVolumeState expected) => Change(expected, disable: true);

    public AbsoluteVolumeChangeResult Restore(AbsoluteVolumeState expected) => Change(expected, disable: false);

    private AbsoluteVolumeChangeResult Change(AbsoluteVolumeState expected, bool disable)
    {
        try
        {
            using var writeLock = _store.AcquireWriteLock();
            var current = _store.Read();
            if (current != expected)
                return new(AbsoluteVolumeChangeStatus.StateChanged, "系统设置或备份已变化，请刷新状态并重新确认。");
            if (disable ? !current.CanDisable : !current.CanRestore)
                return NotAllowed(current, disable);
            return disable ? DisableChecked(current) : RestoreChecked(current);
        }
        catch (Exception error) when (IsStoreFailure(error))
        {
            return new(AbsoluteVolumeChangeStatus.Failed, $"未能完成蓝牙绝对音量操作：{Explain(error)}");
        }
    }

    private AbsoluteVolumeChangeResult DisableChecked(AbsoluteVolumeState current)
    {
        var original = current.Setting == AbsoluteVolumeSetting.NotConfigured
            ? AbsoluteVolumeBackup.WasNotConfigured : AbsoluteVolumeBackup.WasEnabled;
        _store.SaveBackup(original);
        var backedUp = _store.Read();
        if (backedUp.Setting != current.Setting)
            return new(AbsoluteVolumeChangeStatus.StateChanged, "保存备份期间系统设置已变化，未写入系统设置。请刷新状态并重新确认。");
        if (backedUp.Backup != original)
            return new(AbsoluteVolumeChangeStatus.Failed, "无法核验原始设置备份，未写入系统设置。");

        _store.WriteSetting(current.Setting, AbsoluteVolumeSetting.Disabled);
        if (_store.Read() != new AbsoluteVolumeState(AbsoluteVolumeSetting.Disabled, original))
            return new(AbsoluteVolumeChangeStatus.Failed, "写入后无法核验系统设置和原始备份，请刷新状态后检查。");
        return new(AbsoluteVolumeChangeStatus.Succeeded);
    }

    private AbsoluteVolumeChangeResult RestoreChecked(AbsoluteVolumeState current)
    {
        var original = current.Backup == AbsoluteVolumeBackup.WasNotConfigured
            ? AbsoluteVolumeSetting.NotConfigured : AbsoluteVolumeSetting.Enabled;
        _store.WriteSetting(current.Setting, original);
        var restored = _store.Read();
        if (restored.Setting != original)
            return new(AbsoluteVolumeChangeStatus.Failed, "写入后无法核验原始系统设置是否恢复，未清理备份。");
        if (restored.Backup != current.Backup)
            return new(AbsoluteVolumeChangeStatus.SucceededWithWarning, "系统设置已恢复，但备份已变化，未清理备份。");

        string? warning = null;
        try { _store.DeleteBackup(current.Backup); }
        catch (Exception error) when (IsStoreFailure(error))
        {
            warning = $"系统设置已恢复，但未能清理备份：{Explain(error)}";
        }
        try
        {
            var cleaned = _store.Read();
            if (cleaned.Setting != original)
                return new(AbsoluteVolumeChangeStatus.Failed, "系统设置恢复后再次变化，请刷新状态后检查。");
            if (cleaned.Backup != AbsoluteVolumeBackup.None)
                warning ??= "系统设置已恢复，但未能核验备份已清理。";
        }
        catch (Exception error) when (IsStoreFailure(error))
        {
            warning ??= $"系统设置已恢复，但未能核验备份清理：{Explain(error)}";
        }
        return warning is null ? new(AbsoluteVolumeChangeStatus.Succeeded)
            : new(AbsoluteVolumeChangeStatus.SucceededWithWarning, warning);
    }

    private static AbsoluteVolumeChangeResult NotAllowed(AbsoluteVolumeState state, bool disable)
    {
        var reason = state switch
        {
            { Setting: AbsoluteVolumeSetting.KeyMissing } => "系统没有蓝牙绝对音量注册表项，不会创建该系统项。",
            _ when state.Setting is not (AbsoluteVolumeSetting.NotConfigured or AbsoluteVolumeSetting.Enabled or AbsoluteVolumeSetting.Disabled)
                => "无法识别当前蓝牙音量设置的类型或内容，未修改设置。",
            _ when state.Backup is not (AbsoluteVolumeBackup.None or AbsoluteVolumeBackup.WasNotConfigured or AbsoluteVolumeBackup.WasEnabled)
                => "无法识别 WinKit 的原始设置备份，未修改设置或覆盖备份。",
            _ when disable => "蓝牙绝对音量已禁用，无需修改。",
            { Setting: AbsoluteVolumeSetting.Disabled } => "没有 WinKit 保存的原始设置，不能恢复。",
            _ => "蓝牙绝对音量当前未禁用，无需恢复。"
        };
        return new(AbsoluteVolumeChangeStatus.NotAllowed, reason);
    }

    private static bool IsStoreFailure(Exception error) => error is not (OutOfMemoryException or StackOverflowException);

    private static string Explain(Exception error) => error is UnauthorizedAccessException or SecurityException
        ? $"没有所需权限，修改系统设置通常需要管理员权限。{error.Message}"
        : error.Message;
}
