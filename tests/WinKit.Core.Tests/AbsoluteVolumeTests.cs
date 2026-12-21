using WinKit.Core.BluetoothAudio;
using static WinKit.Core.BluetoothAudio.AbsoluteVolumeBackup;
using static WinKit.Core.BluetoothAudio.AbsoluteVolumeChangeStatus;
using static WinKit.Core.BluetoothAudio.AbsoluteVolumeSetting;

namespace WinKit.Core.Tests;

internal static class AbsoluteVolumeTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests() =>
    [
        Test("read-only detection surfaces errors", ReadOnlyDetection),
        Test("only supported setting and backup pairs are writable", SupportedStateMatrix),
        Test("round trip does not turn an absent value into 0", () => RoundTrip(NotConfigured, WasNotConfigured)),
        Test("round trip restores explicit DWORD 0", () => RoundTrip(Enabled, WasEnabled)),
        Test("setting and backup changes invalidate confirmation", StaleConfirmation),
        Test("new confirmation may replace a supported stale backup", ReplaceStaleBackup),
        Test("lock and initial read failures make no change", LockOrReadFailure),
        Test("backup failures and unverified backups prevent writing", BackupFailure),
        Test("setting is rechecked after backup persistence", SettingChangesDuringBackup),
        Test("failed or unverified writes never report success", DisableFailure),
        Test("unverified restore preserves the backup", RestoreFailure),
        Test("successful restore with cleanup-only failure warns", CleanupFailure),
        Test("restore does not clean up a replacement backup", BackupChangesDuringRestore),
        Test("setting changed after restore is not reported as success", SettingChangesDuringCleanup),
        Test("last store checks preserve external changes", LateExternalChanges),
    ];

    private static (string Name, Func<Task> Run) Test(string name, Action test) =>
        ("Bluetooth absolute volume: " + name, () => { test(); return Task.CompletedTask; });

    private static void ReadOnlyDetection()
    {
        var store = new FakeStore(new(Disabled, None));
        var service = new AbsoluteVolumeService(store);
        Assert(service.Read() == new AbsoluteVolumeState(Disabled, None), "Incorrect detected state.");
        ExpectCalls(store, "read");
        store.BeforeCall = _ => throw new IOException("Injected read failure.");
        try { _ = service.Read(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Read failure was presented as a valid/default state.");
    }

    private static void SupportedStateMatrix()
    {
        foreach (var setting in Enum.GetValues<AbsoluteVolumeSetting>().Append((AbsoluteVolumeSetting)100))
        foreach (var backup in Enum.GetValues<AbsoluteVolumeBackup>().Append((AbsoluteVolumeBackup)100))
        {
            var state = new AbsoluteVolumeState(setting, backup);
            var canDisable = (setting, backup) is (NotConfigured or Enabled, None or WasNotConfigured or WasEnabled);
            var canRestore = (setting, backup) is (Disabled, WasNotConfigured or WasEnabled);
            Assert(state.CanDisable == canDisable && state.CanRestore == canRestore, $"Unexpected permissions for {state}.");
            if (!canDisable)
            {
                var store = new FakeStore(state);
                ExpectStatus(new AbsoluteVolumeService(store).Disable(state), NotAllowed);
                ExpectCalls(store, "lock", "read", "unlock");
            }
            if (!canRestore)
            {
                var store = new FakeStore(state);
                ExpectStatus(new AbsoluteVolumeService(store).Restore(state), NotAllowed);
                ExpectCalls(store, "lock", "read", "unlock");
            }
        }
    }

    private static void RoundTrip(AbsoluteVolumeSetting original, AbsoluteVolumeBackup expectedBackup)
    {
        var store = new FakeStore(new(original, None));
        var service = new AbsoluteVolumeService(store);
        ExpectStatus(service.Disable(store.State), Succeeded);
        Assert(store.State == new AbsoluteVolumeState(Disabled, expectedBackup), "Missing/mismatched original state.");
        ExpectCalls(store, "lock", "read", $"save:{expectedBackup}", "read", "write:Disabled", "read", "unlock");
        store.Calls.Clear();

        var freshService = new AbsoluteVolumeService(store);
        ExpectStatus(freshService.Restore(freshService.Read()), Succeeded);
        Assert(store.State == new AbsoluteVolumeState(original, None), "Original state was not restored exactly.");
        ExpectCalls(store, "read", "lock", "read", $"write:{original}", "read", "delete", "read", "unlock");
    }

    private static void StaleConfirmation()
    {
        var store = new FakeStore(new(Enabled, None));
        var service = new AbsoluteVolumeService(store);
        ExpectStatus(service.Disable(new(NotConfigured, None)), StateChanged);
        ExpectCalls(store, "lock", "read", "unlock");
        store.Calls.Clear();
        ExpectStatus(service.Disable(new(Enabled, WasNotConfigured)), StateChanged);
        ExpectCalls(store, "lock", "read", "unlock");
        store.State = new(Disabled, WasEnabled);
        store.Calls.Clear();
        ExpectStatus(service.Restore(new(Disabled, WasNotConfigured)), StateChanged);
        ExpectCalls(store, "lock", "read", "unlock");
    }

    private static void ReplaceStaleBackup()
    {
        foreach (var scenario in new[] { (NotConfigured, WasEnabled, WasNotConfigured), (Enabled, WasNotConfigured, WasEnabled) })
        {
            var (original, stale, refreshed) = scenario;
            var store = new FakeStore(new(original, stale));
            var service = new AbsoluteVolumeService(store);
            ExpectStatus(service.Disable(store.State), Succeeded);
            Assert(store.State == new AbsoluteVolumeState(Disabled, refreshed), "Confirmed state did not replace stale backup.");
            ExpectStatus(service.Restore(store.State), Succeeded);
            Assert(store.State == new AbsoluteVolumeState(original, None), "Restored an unrelated stale value.");
        }
    }

    private static void LockOrReadFailure()
    {
        foreach (var failingCall in new[] { "lock", "read" })
        {
            var store = new FakeStore(new(Enabled, None)) { BeforeCall = FailOn(failingCall) };
            ExpectStatus(new AbsoluteVolumeService(store).Disable(store.State), Failed);
            if (failingCall == "lock") ExpectCalls(store, "lock");
            else ExpectCalls(store, "lock", "read", "unlock");
        }
    }

    private static void BackupFailure()
    {
        var store = new FakeStore(new(Enabled, None)) { BeforeCall = FailOn("save:WasEnabled") };
        var result = new AbsoluteVolumeService(store).Disable(store.State);
        ExpectStatus(result, Failed);
        Assert(result.Detail?.Contains("管理员权限", StringComparison.Ordinal) == true, "Missing permission guidance.");
        ExpectCalls(store, "lock", "read", "save:WasEnabled", "unlock");
        foreach (var invalid in new[] { None, WasNotConfigured, AbsoluteVolumeBackup.Unexpected })
        {
            var unreadable = new FakeStore(new(Enabled, None));
            unreadable.AfterMutation = _ => unreadable.State = new(Enabled, invalid);
            ExpectStatus(new AbsoluteVolumeService(unreadable).Disable(unreadable.State), Failed);
            ExpectCalls(unreadable, "lock", "read", "save:WasEnabled", "read", "unlock");
        }
    }

    private static void SettingChangesDuringBackup()
    {
        var store = new FakeStore(new(NotConfigured, None));
        store.AfterMutation = _ => store.State = store.State with { Setting = Enabled };
        ExpectStatus(new AbsoluteVolumeService(store).Disable(store.State), StateChanged);
        Assert(store.State == new AbsoluteVolumeState(Enabled, WasNotConfigured), "An external edit was overwritten or backup discarded.");
        ExpectCalls(store, "lock", "read", "save:WasNotConfigured", "read", "unlock");
    }

    private static void DisableFailure()
    {
        var writeDenied = new FakeStore(new(Enabled, None)) { BeforeCall = FailOn("write:Disabled") };
        ExpectStatus(new AbsoluteVolumeService(writeDenied).Disable(writeDenied.State), Failed);
        Assert(writeDenied.State == new AbsoluteVolumeState(Enabled, WasEnabled), "Write failure discarded the original backup.");
        ExpectCalls(writeDenied, "lock", "read", "save:WasEnabled", "read", "write:Disabled", "unlock");

        var store = new FakeStore(new(Enabled, None));
        store.AfterMutation = call => { if (call == "write:Disabled") store.State = new(Enabled, WasEnabled); };
        ExpectStatus(new AbsoluteVolumeService(store).Disable(store.State), Failed);
        ExpectCalls(store, "lock", "read", "save:WasEnabled", "read", "write:Disabled", "read", "unlock");

        var readDenied = new FakeStore(new(Enabled, None));
        readDenied.AfterMutation = call => { if (call == "write:Disabled") readDenied.BeforeCall = FailOn("read"); };
        ExpectStatus(new AbsoluteVolumeService(readDenied).Disable(readDenied.State), Failed);
        Assert(readDenied.State == new AbsoluteVolumeState(Disabled, WasEnabled), "Read-back failure discarded backup.");
        ExpectCalls(readDenied, "lock", "read", "save:WasEnabled", "read", "write:Disabled", "read", "unlock");
    }

    private static void RestoreFailure()
    {
        var denied = new FakeStore(new(Disabled, WasEnabled)) { BeforeCall = FailOn("write:Enabled") };
        ExpectStatus(new AbsoluteVolumeService(denied).Restore(denied.State), Failed);
        ExpectCalls(denied, "lock", "read", "write:Enabled", "unlock");

        var store = new FakeStore(new(Disabled, WasNotConfigured));
        store.AfterMutation = _ => store.State = new(Disabled, WasNotConfigured);
        ExpectStatus(new AbsoluteVolumeService(store).Restore(store.State), Failed);
        ExpectCalls(store, "lock", "read", "write:NotConfigured", "read", "unlock");
    }

    private static void CleanupFailure()
    {
        var denied = new FakeStore(new(Disabled, WasEnabled)) { BeforeCall = FailOn("delete") };
        ExpectStatus(new AbsoluteVolumeService(denied).Restore(denied.State), SucceededWithWarning);
        Assert(denied.State == new AbsoluteVolumeState(Enabled, WasEnabled), "Cleanup failure undid the verified restore.");
        ExpectCalls(denied, "lock", "read", "write:Enabled", "read", "delete", "read", "unlock");

        var undone = new FakeStore(new(Disabled, WasEnabled));
        undone.AfterMutation = call => { if (call == "delete") undone.State = new(Enabled, WasEnabled); };
        ExpectStatus(new AbsoluteVolumeService(undone).Restore(undone.State), SucceededWithWarning);
        ExpectCalls(undone, "lock", "read", "write:Enabled", "read", "delete", "read", "unlock");
    }

    private static void BackupChangesDuringRestore()
    {
        var store = new FakeStore(new(Disabled, WasEnabled));
        store.AfterMutation = _ => store.State = new(Enabled, AbsoluteVolumeBackup.Unexpected);
        ExpectStatus(new AbsoluteVolumeService(store).Restore(store.State), SucceededWithWarning);
        ExpectCalls(store, "lock", "read", "write:Enabled", "read", "unlock");
    }

    private static void SettingChangesDuringCleanup()
    {
        var store = new FakeStore(new(Disabled, WasEnabled));
        store.AfterMutation = call => { if (call == "delete") store.State = new(Disabled, None); };
        ExpectStatus(new AbsoluteVolumeService(store).Restore(store.State), Failed);
        ExpectCalls(store, "lock", "read", "write:Enabled", "read", "delete", "read", "unlock");
    }

    private static void LateExternalChanges()
    {
        var apply = new FakeStore(new(NotConfigured, None));
        apply.BeforeCall = call => { if (call == "write:Disabled") apply.State = new(Enabled, WasNotConfigured); };
        ExpectStatus(new AbsoluteVolumeService(apply).Disable(apply.State), Failed);
        Assert(apply.State == new AbsoluteVolumeState(Enabled, WasNotConfigured), "The last setting check overwrote an external edit.");

        var cleanup = new FakeStore(new(Disabled, WasEnabled));
        cleanup.BeforeCall = call => { if (call == "delete") cleanup.State = new(Enabled, WasNotConfigured); };
        ExpectStatus(new AbsoluteVolumeService(cleanup).Restore(cleanup.State), SucceededWithWarning);
        Assert(cleanup.State == new AbsoluteVolumeState(Enabled, WasNotConfigured), "The last backup check removed a replacement backup.");
    }

    private static Action<string> FailOn(string failingCall) => call =>
    {
        if (call == failingCall) throw new UnauthorizedAccessException("Injected store failure.");
    };

    private static void ExpectStatus(AbsoluteVolumeChangeResult result, AbsoluteVolumeChangeStatus status)
    {
        Assert(result.Status == status, $"Expected {status}, got {result}.");
        if (status != Succeeded) Assert(!string.IsNullOrWhiteSpace(result.Detail), $"Missing detail for {status}.");
    }

    private static void ExpectCalls(FakeStore store, params string[] calls) => Assert(store.Calls.SequenceEqual(calls),
        $"Expected [{string.Join(", ", calls)}], got [{string.Join(", ", store.Calls)}].");

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Tests use only this in-memory store: no files, registry keys, handles, or elevation.
    private sealed class FakeStore(AbsoluteVolumeState state) : IAbsoluteVolumeStore
    {
        private bool _locked;
        public AbsoluteVolumeState State { get; set; } = state;
        public List<string> Calls { get; } = [];
        public Action<string>? BeforeCall { get; set; }
        public Action<string>? AfterMutation { get; set; }

        public AbsoluteVolumeState Read() { Record("read"); return State; }

        public IDisposable AcquireWriteLock()
        {
            Assert(!_locked, "Lock already held.");
            Record("lock");
            _locked = true;
            return new Lease(this);
        }

        public void SaveBackup(AbsoluteVolumeBackup backup) => Mutate($"save:{backup}", () => State with { Backup = backup });
        public void WriteSetting(AbsoluteVolumeSetting expected, AbsoluteVolumeSetting setting) => Mutate($"write:{setting}", () =>
        {
            if (State.Setting != expected) throw new IOException("Setting no longer matches the expected value.");
            return State with { Setting = setting };
        });
        public void DeleteBackup(AbsoluteVolumeBackup expected) => Mutate("delete", () =>
        {
            if (State.Backup != expected) throw new IOException("Backup no longer matches the expected value.");
            return State with { Backup = None };
        });

        private void Mutate(string call, Func<AbsoluteVolumeState> next)
        {
            Assert(_locked, "Mutation without holding the write lock.");
            Record(call);
            State = next();
            AfterMutation?.Invoke(call);
        }

        private void Record(string call)
        {
            Calls.Add(call);
            BeforeCall?.Invoke(call);
        }

        private sealed class Lease(FakeStore store) : IDisposable
        {
            public void Dispose()
            {
                Assert(store._locked, "Lock not held.");
                store._locked = false;
                store.Calls.Add("unlock");
            }
        }
    }
}
