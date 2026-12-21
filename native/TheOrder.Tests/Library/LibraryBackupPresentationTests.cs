using System.Collections.Immutable;
using TheOrder.Application;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Presentation;
using Xunit;
using static TheOrder.Tests.RecognitionBoundaryTests;

namespace TheOrder.Tests;

public sealed class LibraryBackupPresentationTests
{
    [Fact]
    public async Task UnreadableAutomaticHistoryDoesNotPreventExportingHealthyLibrary()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var store = new Store
        {
            Read = _ => Task.FromException<LibraryBackupState>(new InvalidDataException("future backup"))
        };
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        Assert.True(vm.CanOperate);
        Assert.False(vm.CanChangeAutomatic);
        Assert.Contains("future backup", vm.Message);
        await vm.ExportAsync("synthetic-export.json");
        Assert.Equal(1, store.Exports);
        Assert.Contains("已保存", vm.Message);
        await vm.AutomaticAsync();
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task EmptyLibraryWhileReadingPreferencesCannotRotateOutASnapshot()
    {
        await using var client = Client();
        await client.LoadAsync(default);
        var release = new TaskCompletionSource<LibraryBackupState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { Read = _ => release.Task };
        var service = new LibraryBackupService(client, store);
        var pending = service.AutomaticAsync(true, default);
        try
        {
            Assert.Equal(1, store.Reads);
            await client.Required().DeleteAsync(Assert.Single(client.CurrentSnapshot!.Entries).Id);
        }
        finally
        {
            release.SetResult(new(new(true), []));
        }
        Assert.Null(await pending);
        Assert.Equal(0, store.Snapshots);
    }

    [Fact]
    public async Task BusyNotificationKeepsBackupQueueAndDrainInOrder()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var release = new TaskCompletionSource<LibraryBackupState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { Read = _ => release.Task };
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        Task? queued = null, drain = null;
        var once = false;
        vm.PropertyChanged += (_, _) =>
        {
            if (once || !vm.IsBusy) return;
            once = true;
            queued = vm.ExportAsync("synthetic-export.json");
            drain = vm.DrainAsync();
        };
        var first = vm.InitializeAsync();
        try
        {
            Assert.NotNull(queued);
            Assert.NotNull(drain);
            Assert.False(drain.IsCompleted);
            Assert.Equal(0, store.Exports);
        }
        finally
        {
            release.SetResult(new(new(false), []));
        }
        await Task.WhenAll(first, drain, queued);
        Assert.Equal(1, store.Exports);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ManualPreviewQueuedBehindAutomaticBackupIsNotSilentlyDropped()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var store = new Store();
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        var pause = new TaskCompletionSource<LibraryBackupState>();
        store.Read = _ => pause.Task;
        var automatic = vm.AutomaticAsync();
        Assert.True(vm.IsBusy);
        var preview = vm.PreviewAsync("synthetic-input.json", false, LibraryRestoreMode.AddMissing);
        Assert.False(preview.IsCompleted);
        pause.SetResult(new(new(false), []));
        await automatic;
        var result = await preview;
        Assert.NotNull(result);
        Assert.Equal(1, result.BackupCount);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task EmptyBookshelfAllowsManualRecoveryWithoutAutomaticEmptySnapshots()
    {
        await using var client = Client(empty: true);
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var store = new Store();
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        Assert.True(vm.CanOperate);
        await vm.AutomaticAsync();
        Assert.Equal(0, store.Snapshots);
        var preview = await vm.PreviewAsync("synthetic-input.json", false, LibraryRestoreMode.ReplaceLibrary);
        Assert.NotNull(preview);
        Assert.Equal(0, preview.CurrentCount);
        Assert.Equal(1, preview.ResultCount);
        Assert.True((await vm.RestoreAsync(preview, default)).IsCommitted);
        Assert.Equal(1, store.Snapshots);
    }

    [Fact]
    public async Task TrayShutdownDrainsBackupThenContainerReleaseStillCloses()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var store = new Store();
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        var original = client.CurrentSnapshot!;
        var closed = false;
        Assert.True(await AppUpdateShutdown.RunAsync(() => Task.FromResult(true), () =>
            Task.FromResult<IAppUpdateHandoff?>(null),
            () => Task.FromResult(true), async () =>
            {
                await vm.DrainAsync();
                await vm.AutomaticAsync(onExit: true);
                await vm.DisposeAsync(); // MainWindow.StopAsync drains the presentation owner.
                await vm.DisposeAsync(); // NativeHost then releases the same singleton through its container.
            }, () => closed = true));
        Assert.True(closed);
        Assert.Equal(1, store.Snapshots);
        Assert.Same(original, client.CurrentSnapshot);
    }

    [Fact]
    public async Task RepeatedBackupDisposalWaitsForAcceptedWriteAndRejectsLateCommands()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store
        {
            WriteExternal = async _ =>
            {
                entered.TrySetResult();
                await finish.Task;
                return null;
            }
        };
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        var export = vm.ExportAsync("synthetic-export.json");
        await entered.Task;
        var first = vm.DisposeAsync().AsTask();
        var repeated = vm.DisposeAsync().AsTask();
        try
        {
            Assert.False(first.IsCompleted);
            Assert.False(repeated.IsCompleted);
            Assert.False(vm.CanOperate);
        }
        finally
        {
            finish.TrySetResult();
        }
        await Task.WhenAll(export, first, repeated);
        await vm.DisposeAsync();
        var reads = store.Reads;
        await vm.InitializeAsync();
        await vm.ExportAsync("late.json");
        var late = await vm.PreviewAsync("late.json", false, LibraryRestoreMode.AddMissing);
        Assert.Equal(1, store.Exports);
        Assert.Equal(reads, store.Reads);
        Assert.Null(late);
        Assert.False(vm.CanOperate);
    }

    [Fact]
    public async Task OptionalBackupFailureDoesNotBlockCleanExitOrChangeMainLibrary()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var store = new Store { FailSnapshot = true };
        await using var vm = new LibraryBackupViewModel(new(client, store), workspace);
        await vm.InitializeAsync();
        var original = client.CurrentSnapshot!;
        var closed = false;
        Assert.True(await AppUpdateShutdown.RunAsync(() => Task.FromResult(true), () =>
            Task.FromResult<IAppUpdateHandoff?>(null),
            () => Task.FromResult(true), async () =>
            {
                await vm.AutomaticAsync(onExit: true);
                await vm.DisposeAsync();
                await vm.DisposeAsync();
            }, () => closed = true));
        Assert.True(closed);
        Assert.Contains("备份操作未完成", vm.Message);
        Assert.Same(original, client.CurrentSnapshot);
    }

    [Fact]
    public async Task ValidCheckpointOfAnotherGenerationCannotAuthorizeReplacement()
    {
        await using var client = Client();
        await using var workspace = new WorkspaceViewModel(client, new Preferences());
        await workspace.InitializeAsync();
        var original = client.CurrentSnapshot;
        var store = new Store { ReturnOtherSnapshot = true };
        var service = new LibraryBackupService(client, store);
        var preview = await service.PreviewAsync("synthetic", false, LibraryRestoreMode.ReplaceLibrary, default);
        var result = await service.RestoreAsync(preview, default);
        Assert.Equal(ClientOutcome.ValidationFailure, result.Outcome);
        Assert.Equal(1, store.Snapshots);
        Assert.Same(original, client.CurrentSnapshot);
    }

    private static OfflineLibraryClient Client(bool empty = false) =>
        new SessionMemoryDisk { Main = SessionTestRig.Codec.Encode(empty ? [] : [Entry()], Clock) }.CreateClient();

    private sealed class Preferences : IUiPreferencesStore
    {
        public Task<ClientPreferences> LoadAsync(CancellationToken cancellation) =>
            Task.FromResult(new ClientPreferences());

        public Task SaveAsync(ClientPreferences preferences, CancellationToken cancellation) => Task.CompletedTask;
    }

    private sealed class Store : ILibraryBackupStore
    {
        public Func<CancellationToken, Task<LibraryBackupState>> Read = _ =>
            Task.FromResult(new LibraryBackupState(new(), []));
        public int Reads, Exports, Snapshots;
        public bool FailSnapshot, ReturnOtherSnapshot;
        public Func<CancellationToken, Task<string?>> WriteExternal = _ => Task.FromResult<string?>(null);
        private byte[] saved = [];

        public Task<LibraryBackupState> ReadStateAsync(CancellationToken cancellation)
        {
            Reads++;
            return Read(cancellation);
        }

        public Task SaveSettingsAsync(LibraryBackupSettings settings, CancellationToken cancellation) =>
            Task.CompletedTask;

        public Task<LibraryBackupWrite> SaveSnapshotAsync(ReadOnlyMemory<byte> document, int entries,
            string reason, CancellationToken cancellation)
        {
            if (FailSnapshot) throw new IOException("synthetic backup failure");
            saved = document.ToArray();
            Snapshots++;
            return Task.FromResult(new LibraryBackupWrite(new(Guid.NewGuid().ToString("N"),
                DateTimeOffset.UtcNow, reason, entries, "digest")));
        }

        public Task<byte[]> ReadSnapshotAsync(string id, CancellationToken cancellation) =>
            Task.FromResult(ReturnOtherSnapshot
            ? SessionTestRig.Codec.Encode([Entry("Other")], Clock)
            : saved);

        public Task<byte[]> ReadExternalAsync(string path, CancellationToken cancellation) =>
            Task.FromResult(SessionTestRig.Codec.Encode([Entry("Backup")], Clock));

        public Task<string?> WriteExternalAsync(string path, ReadOnlyMemory<byte> document,
            CancellationToken cancellation)
        {
            Exports++;
            return WriteExternal(cancellation);
        }
    }
}
