using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace WinKit.Core.BluetoothAudio;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsAbsoluteVolumeStore : IAbsoluteVolumeStore
{
    private const string MutexName = @"Global\WinKit.BluetoothAudio.AbsoluteVolume";
    private const string BackupName = "OriginalState";
    // Missing value means no backup. These codes are independent of enum ordinals.
    private const uint OriginalValueAbsent = 1, OriginalValueZero = 2;
    private const uint KeyQueryValue = 0x0001, KeySetValue = 0x0002, KeyWow64_64Key = 0x0100;
    private const uint RegDword = 4;
    private const int Success = 0, ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorMoreData = 234;
    private static readonly nint LocalMachine = unchecked((nint)(int)0x80000002);

    public AbsoluteVolumeState Read()
    {
        using var settingKey = OpenKey(AbsoluteVolumeService.SettingSubKey, KeyQueryValue);
        var setting = settingKey is null ? AbsoluteVolumeSetting.KeyMissing : ReadSetting(settingKey);
        using var backupKey = OpenKey(AbsoluteVolumeService.BackupSubKey, KeyQueryValue);
        var backup = backupKey is null ? AbsoluteVolumeBackup.None : ReadBackup(backupKey);
        return new(setting, backup);
    }

    public IDisposable AcquireWriteLock()
    {
        var mutex = new Mutex(false, MutexName);
        try
        {
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("等待其他 WinKit 实例完成蓝牙音量设置超时，请稍后重试。");
            }
            catch (AbandonedMutexException)
            {
                // The caller now owns the mutex and must re-read before doing anything.
            }
            return new MutexLease(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void SaveBackup(AbsoluteVolumeBackup backup)
    {
        var value = backup switch
        {
            AbsoluteVolumeBackup.WasNotConfigured => OriginalValueAbsent,
            AbsoluteVolumeBackup.WasEnabled => OriginalValueZero,
            _ => throw new ArgumentOutOfRangeException(nameof(backup), "只允许备份原值缺失或为 0 的状态。")
        };
        // Only the WinKit-owned backup path may be created; the system setting key is never created.
        var result = CreateKey(LocalMachine, AbsoluteVolumeService.BackupSubKey, 0, 0, 0,
            KeyQueryValue | KeySetValue | KeyWow64_64Key, 0, out var key, out _);
        using (key)
        {
            Check(result, "打开或创建 WinKit 蓝牙音量备份项");
            if (ReadBackup(key) == AbsoluteVolumeBackup.Unexpected)
                throw new IOException("发现无法识别的蓝牙音量备份，拒绝覆盖。");
            Check(SetValue(key, BackupName, 0, RegDword, in value, sizeof(uint)), "保存蓝牙音量原始设置备份");
            // The backup and the system setting live in different hives. Persist the backup first.
            Check(FlushKey(key), "将蓝牙音量备份保存至磁盘");
        }
    }

    public void WriteSetting(AbsoluteVolumeSetting expected, AbsoluteVolumeSetting setting)
    {
        if ((expected, setting) is not ((AbsoluteVolumeSetting.NotConfigured or AbsoluteVolumeSetting.Enabled, AbsoluteVolumeSetting.Disabled)
            or (AbsoluteVolumeSetting.Disabled, AbsoluteVolumeSetting.NotConfigured or AbsoluteVolumeSetting.Enabled)))
            throw new ArgumentException("不支持此蓝牙音量设置变更。", nameof(setting));
        using var key = OpenKey(AbsoluteVolumeService.SettingSubKey, KeyQueryValue | KeySetValue)
            ?? throw new IOException("系统没有蓝牙绝对音量注册表项，不会创建该系统项。");
        if (ReadSetting(key) != expected)
            throw new IOException("蓝牙音量设置已变化或无法识别，已拒绝写入。请刷新状态。");

        if (setting == AbsoluteVolumeSetting.NotConfigured)
            Check(DeleteValue(key, AbsoluteVolumeService.SettingName), "恢复蓝牙音量设置（移除原本不存在的值）");
        else
        {
            uint value = setting == AbsoluteVolumeSetting.Disabled ? 1u : 0u;
            Check(SetValue(key, AbsoluteVolumeService.SettingName, 0, RegDword, in value, sizeof(uint)), "写入蓝牙音量设置");
        }
        // Keep the backup until the restored setting is durable and has been read back by the service.
        Check(FlushKey(key), "将蓝牙音量设置保存至磁盘");
    }

    public void DeleteBackup(AbsoluteVolumeBackup expected)
    {
        if (expected is not (AbsoluteVolumeBackup.WasNotConfigured or AbsoluteVolumeBackup.WasEnabled))
            throw new ArgumentOutOfRangeException(nameof(expected), "只允许清理已核验的原始设置备份。");
        using var key = OpenKey(AbsoluteVolumeService.BackupSubKey, KeyQueryValue | KeySetValue);
        if (key is null || ReadBackup(key) != expected)
            throw new IOException("蓝牙音量备份已变化或无法识别，拒绝清理。");
        Check(DeleteValue(key, BackupName), "清理蓝牙音量原始设置备份");
    }

    private static AbsoluteVolumeSetting ReadSetting(SafeRegistryHandle key) => ReadDword(key, AbsoluteVolumeService.SettingName) switch
    {
        { Missing: true } => AbsoluteVolumeSetting.NotConfigured,
        { Value: 0 } => AbsoluteVolumeSetting.Enabled,
        { Value: 1 } => AbsoluteVolumeSetting.Disabled,
        _ => AbsoluteVolumeSetting.Unexpected
    };

    private static AbsoluteVolumeBackup ReadBackup(SafeRegistryHandle key) => ReadDword(key, BackupName) switch
    {
        { Missing: true } => AbsoluteVolumeBackup.None,
        { Value: OriginalValueAbsent } => AbsoluteVolumeBackup.WasNotConfigured,
        { Value: OriginalValueZero } => AbsoluteVolumeBackup.WasEnabled,
        _ => AbsoluteVolumeBackup.Unexpected
    };

    private static RegistryDword ReadDword(SafeRegistryHandle key, string name)
    {
        // A single native call observes both the raw type and data; no type/data race between queries.
        uint size = sizeof(uint);
        var result = QueryValue(key, name, 0, out var type, out var data, ref size);
        if (result == ErrorFileNotFound) return new(true, null);
        if (result == ErrorMoreData) return new(false, null);
        Check(result, $"读取注册表值 {name}");
        return new(false, type == RegDword && size == sizeof(uint) ? data : null);
    }

    private static SafeRegistryHandle? OpenKey(string subKey, uint access)
    {
        var result = OpenKeyEx(LocalMachine, subKey, 0, access | KeyWow64_64Key, out var key);
        if (result == Success) return key;
        key?.Dispose();
        if (result is ErrorFileNotFound or ErrorPathNotFound) return null;
        Check(result, $"打开注册表项 {subKey}");
        return null;
    }

    private static void Check(int result, string operation)
    {
        if (result == Success) return;
        if (result == ErrorAccessDenied) throw new UnauthorizedAccessException($"{operation}时访问被拒绝（Windows 错误 {result}）。");
        throw new IOException($"{operation}失败（Windows 错误 {result}）。");
    }

    private readonly record struct RegistryDword(bool Missing, uint? Value);

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private Mutex? _mutex = mutex;
        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _mutex, null);
            if (owned is null) return;
            try { owned.ReleaseMutex(); }
            finally { owned.Dispose(); }
        }
    }

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int OpenKeyEx(nint root, string subKey, uint options, uint access, out SafeRegistryHandle key);

    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateKey(nint root, string subKey, uint reserved, nint className, uint options, uint access,
        nint securityAttributes, out SafeRegistryHandle key, out uint disposition);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryValue(SafeRegistryHandle key, string name, nint reserved, out uint type, out uint data, ref uint size);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetValue(SafeRegistryHandle key, string name, uint reserved, uint type, in uint data, uint size);

    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteValue(SafeRegistryHandle key, string name);

    [LibraryImport("advapi32.dll", EntryPoint = "RegFlushKey")]
    private static partial int FlushKey(SafeRegistryHandle key);
}
