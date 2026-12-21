namespace WinKit.Core.BluetoothAudio;

public enum AbsoluteVolumeSetting { KeyMissing, NotConfigured, Enabled, Disabled, Unexpected }

public enum AbsoluteVolumeBackup { None, WasNotConfigured, WasEnabled, Unexpected }

public readonly record struct AbsoluteVolumeState(AbsoluteVolumeSetting Setting, AbsoluteVolumeBackup Backup)
{
    public bool CanDisable => Setting is (AbsoluteVolumeSetting.NotConfigured or AbsoluteVolumeSetting.Enabled)
        && Backup is (AbsoluteVolumeBackup.None or AbsoluteVolumeBackup.WasNotConfigured or AbsoluteVolumeBackup.WasEnabled);

    public bool CanRestore => Setting == AbsoluteVolumeSetting.Disabled
        && Backup is (AbsoluteVolumeBackup.WasNotConfigured or AbsoluteVolumeBackup.WasEnabled);
}

public enum AbsoluteVolumeChangeStatus { Succeeded, SucceededWithWarning, StateChanged, NotAllowed, Failed }

public sealed record AbsoluteVolumeChangeResult(AbsoluteVolumeChangeStatus Status, string? Detail = null);

public interface IAbsoluteVolumeStore
{
    AbsoluteVolumeState Read();
    IDisposable AcquireWriteLock();
    void SaveBackup(AbsoluteVolumeBackup backup);
    void WriteSetting(AbsoluteVolumeSetting expected, AbsoluteVolumeSetting setting);
    void DeleteBackup(AbsoluteVolumeBackup expected);
}
