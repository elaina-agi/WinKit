using WinKit.Core.BluetoothAudio;

namespace WinKit.Desktop.Testing;

// UI fixtures never read or write the Windows registry, even when running as an administrator.
internal sealed class TestAbsoluteVolumeStore(AbsoluteVolumeSetting initialSetting) : IAbsoluteVolumeStore
{
    private AbsoluteVolumeSetting _setting = initialSetting;
    private AbsoluteVolumeBackup _backup = AbsoluteVolumeBackup.None;

    public AbsoluteVolumeState Read() => new(_setting, _backup);
    public IDisposable AcquireWriteLock() => new TestWriteLock();
    public void SaveBackup(AbsoluteVolumeBackup backup) => _backup = backup;

    public void WriteSetting(AbsoluteVolumeSetting expected, AbsoluteVolumeSetting setting)
    {
        if (_setting != expected) throw new InvalidOperationException("The simulated setting changed.");
        _setting = setting;
    }

    public void DeleteBackup(AbsoluteVolumeBackup expected)
    {
        if (_backup != expected) throw new InvalidOperationException("The simulated backup changed.");
        _backup = AbsoluteVolumeBackup.None;
    }

    private sealed class TestWriteLock : IDisposable
    {
        public void Dispose() { }
    }
}
