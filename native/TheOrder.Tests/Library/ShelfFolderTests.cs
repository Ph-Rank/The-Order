using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using Xunit;

namespace TheOrder.Tests;

public sealed class ShelfFolderTests
{
    private const string Stamp = SessionTestRig.Date;

    private static LibraryEntry Game(string id) => SessionTestRig.Entry(id) with
    {
        Name = id, Categories = ["周末"], Favorite = true, PersonalRating = 0, Notes = "keep",
        Installations = [new("i", @"C:\fixture\" + id, null, [])], LastPlayedAt = Stamp
    };

    private static SessionMemoryDisk Shelf() =>
        new() { Main = SessionTestRig.Codec.Encode([Game("Alpha"), Game("Beta")], Stamp) };

    [Fact]
    public async Task HomeHidesFiledGamesAndTheirBannerButGlobalSearchAndCategoriesStillReachThem()
    {
        var disk = Shelf();
        using var profile = new TransactionProfile();
        await using var client = disk.CreateClient();
        await using var vm = new WorkspaceViewModel(client, new IsolatedUiPreferencesStore(new(profile.Root)));
        await vm.InitializeAsync();
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal(2, vm.Rows.Count);
        Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, new ShelfFolderEdit.Create("周末", []))).IsCommitted);
        var weekend = Assert.Single(vm.VisibleFolders);
        Assert.Empty(weekend.GameIds);
        await vm.BrowseFolderAsync(weekend.Id);
        Assert.True(vm.IsEmpty);
        Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, new ShelfFolderEdit.Rename(weekend.Id, "B"))).IsCommitted);
        Assert.Equal("B", vm.FolderName);
        Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, new ShelfFolderEdit.Rename(weekend.Id, "周末"))).IsCommitted);
        await vm.BrowseFolderAsync(null);
        Assert.Equal(2, vm.Rows.Count);
        Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, new ShelfFolderEdit.Move(["Alpha"], weekend.Id))).IsCommitted);
        Assert.Equal("Beta", Assert.Single(vm.Rows).Id);
        Assert.Equal("Beta", vm.ContinuePlaying?.Id);
        Assert.Equal(2, vm.StatusCounts["planned"]);
        await vm.SetQueryAsync(new(Status: "planned"));
        Assert.Equal(2, vm.Rows.Count);
        await vm.SetQueryAsync(new(Text: "Alpha"));
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.SetQueryAsync(new(Category: "周末"));
        Assert.Equal(2, vm.Rows.Count);
        await vm.BrowseFolderAsync(weekend.Id);
        Assert.Equal("周末", vm.FolderName);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.SetQueryAsync(new(Text: "Beta"));
        Assert.True(vm.IsEmpty);
        await vm.BrowseFolderAsync(null);
        Assert.Equal("Beta", Assert.Single(vm.Rows).Id);
        Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, new ShelfFolderEdit.Move(["Beta"], weekend.Id))).IsCommitted);
        Assert.Empty(vm.Rows);
        Assert.False(vm.IsEmpty);
        Assert.Null(vm.ContinuePlaying);
        Assert.Equal(2, Assert.Single(vm.VisibleFolders).GameIds.Length);
    }

    [Fact]
    public async Task RestartRenameRefileReturnAndDisbandPreserveTheOriginalGames()
    {
        var disk = Shelf();
        var original = disk.Main;
        await using (var first = disk.CreateClient())
        {
            await first.LoadAsync(default);
            await first.EditFoldersAsync(first.CurrentSnapshot!, new ShelfFolderEdit.Create("A", ["Alpha", "Beta"]), default);
            await first.EditFoldersAsync(first.CurrentSnapshot!, new ShelfFolderEdit.Create("B", []), default);
        }
        await using var client = disk.CreateClient();
        await client.LoadAsync(default);
        Assert.Equal(2, client.CurrentSnapshot!.Folders.Length);
        Assert.Empty(client.CurrentSnapshot.Folders[1].GameIds);
        async Task Edit(ShelfFolderEdit change) =>
            Assert.True((await client.EditFoldersAsync(client.CurrentSnapshot!, change, default)).IsCommitted);
        var firstId = client.CurrentSnapshot.Folders[0].Id;
        var secondId = client.CurrentSnapshot.Folders[1].Id;
        await Edit(new ShelfFolderEdit.Rename(firstId, "Weekend"));
        await Edit(new ShelfFolderEdit.Move(["Beta"], secondId));
        Assert.Equal("Alpha", Assert.Single(client.CurrentSnapshot!.Folders[0].GameIds));
        Assert.Equal("Beta", Assert.Single(client.CurrentSnapshot!.Folders[1].GameIds));
        await Edit(new ShelfFolderEdit.Move(["Beta"], Guid.Empty));
        await Edit(new ShelfFolderEdit.Delete(firstId));
        Assert.Empty(Assert.Single(client.CurrentSnapshot!.Folders).GameIds);
        await Edit(new ShelfFolderEdit.Delete(secondId));
        Assert.Equal(original, SessionTestRig.Codec.EncodeContents(SessionTestRig.Codec.DecodeContents(disk.Main), Stamp));
    }

    [Fact]
    public async Task StaleOrInvalidMovesAndFailedWritesLeavePlacementUntouched()
    {
        var disk = Shelf();
        await using var client = disk.CreateClient();
        await client.LoadAsync(default);
        var stale = client.CurrentSnapshot!;
        await client.EditFoldersAsync(stale, new ShelfFolderEdit.Create("Folder", ["Alpha"]), default);
        var baseline = client.CurrentSnapshot!;
        var target = Assert.Single(baseline.Folders).Id;
        var move = new ShelfFolderEdit.Move(["Beta"], target);
        var bytes = disk.Main;
        Assert.Equal(ClientOutcome.Conflict, (await client.EditFoldersAsync(stale, move, default)).Outcome);
        foreach (var edit in new ShelfFolderEdit[] { new ShelfFolderEdit.Create(" folder ", []),
            new ShelfFolderEdit.Create(" ", []), new ShelfFolderEdit.Move(["Beta", "absent"], target),
            new ShelfFolderEdit.Move(["Beta"], Guid.NewGuid()), new ShelfFolderEdit.Move(["Alpha", "Alpha"], Guid.Empty) })
            Assert.False((await client.EditFoldersAsync(baseline, edit, default)).IsCommitted);
        disk.Fail = true;
        Assert.Equal(ClientOutcome.IoFailure, (await client.EditFoldersAsync(baseline, move, default)).Outcome);
        Assert.Same(bytes, disk.Main);
        Assert.Same(baseline, client.CurrentSnapshot);
    }

    [Fact]
    public async Task BrowsingShowsDirectChildrenButSearchAndStatusIncludeOnlyThisBranch()
    {
        var disk = Shelf();
        using var profile = new TransactionProfile();
        await using var client = disk.CreateClient();
        await using var vm = new WorkspaceViewModel(client, new IsolatedUiPreferencesStore(new(profile.Root)));
        await vm.InitializeAsync();
        async Task Edit(ShelfFolderEdit edit) => Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, edit)).IsCommitted);

        await Edit(new ShelfFolderEdit.Create("A", []));
        var a = Assert.Single(vm.VisibleFolders).Id;
        await Edit(new ShelfFolderEdit.Create("B", []));
        var b = vm.VisibleFolders.Single(f => f.Name == "B").Id;
        await vm.BrowseFolderAsync(a);
        await Edit(new ShelfFolderEdit.Create("共同名", [], a));
        var child = Assert.Single(vm.VisibleFolders).Id;
        await Edit(new ShelfFolderEdit.Create("第三层", ["Alpha"], child));
        await Edit(new ShelfFolderEdit.Create("共同名", ["Beta"], b));
        Assert.Empty(vm.Rows);
        Assert.False(vm.IsEmpty);
        Assert.Equal(child, Assert.Single(vm.VisibleFolders).Id);
        Assert.Equal(1, vm.StatusCounts["planned"]);
        await vm.SetQueryAsync(new(Text: "Alpha"));
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.SetQueryAsync(new(Text: "Beta"));
        Assert.True(vm.IsEmpty);
        await vm.SetQueryAsync(new(Status: "planned"));
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);

        await vm.BrowseFolderAsync(child);
        var leaf = Assert.Single(vm.VisibleFolders);
        await Edit(new ShelfFolderEdit.Rename(a, "父目录"));
        Assert.Equal(child, vm.CurrentFolder!.Id);
        await Edit(new ShelfFolderEdit.MoveFolder(child, Guid.Empty));
        Assert.Equal(Guid.Empty, vm.CurrentFolder!.ParentId);
        await Edit(new ShelfFolderEdit.MoveFolder(child, a));
        await Edit(new ShelfFolderEdit.Move(["Beta"], child));
        await Edit(new ShelfFolderEdit.Delete(child));
        Assert.Equal(a, vm.CurrentFolder!.Id);
        Assert.Equal("父目录", vm.FolderName);
        Assert.Equal("Beta", Assert.Single(vm.Rows).Id);
        Assert.Equal(a, Assert.Single(vm.VisibleFolders).ParentId);
        await vm.BrowseFolderAsync(leaf.Id);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.BrowseFolderAsync(Guid.Empty);
        Assert.Empty(vm.Rows);
        await vm.SetQueryAsync(new(Category: "周末"));
        Assert.Equal(2, vm.Rows.Count);
    }

    [Fact]
    public async Task AllGamesExpandsTheCurrentBranchOnceWithoutChangingAnyFolder()
    {
        var disk = Shelf();
        using var profile = new TransactionProfile();
        await using var client = disk.CreateClient();
        await using var vm = new WorkspaceViewModel(client, new IsolatedUiPreferencesStore(new(profile.Root)));
        await vm.InitializeAsync();
        Assert.False(vm.HasSubfolders);
        async Task Edit(ShelfFolderEdit edit) => Assert.True((await vm.EditFoldersAsync(vm.DisplayedShelf!, edit)).IsCommitted);
        await Edit(new ShelfFolderEdit.Create("A", []));
        var a = Assert.Single(vm.VisibleFolders).Id;
        await Edit(new ShelfFolderEdit.Create("B", ["Beta"], a));
        await Edit(new ShelfFolderEdit.Create("Empty", [], a));
        var saved = disk.Main;
        Assert.True(vm.HasSubfolders);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.BrowseGamesAsync();
        Assert.True(vm.HasSubfolders);
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal(2, vm.TotalCount);
        await vm.SetQueryAsync(new(Text: "Beta", Sort: "name"));
        Assert.Equal("Beta", Assert.Single(vm.Rows).Id);
        await vm.SetQueryAsync(vm.Query with { Text = "" });
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal(["Alpha", "Beta"], vm.Rows.Select(row => row.Id));
        await vm.BrowseFolderAsync(Guid.Empty);
        Assert.Equal(a, Assert.Single(vm.VisibleFolders).Id);
        Assert.Equal("Alpha", Assert.Single(vm.Rows).Id);
        await vm.BrowseFolderAsync(a);
        Assert.Equal(2, vm.VisibleFolders.Length);
        Assert.Empty(vm.Rows);
        await vm.BrowseGamesAsync();
        Assert.Equal(a, vm.CurrentFolder!.Id);
        Assert.Empty(vm.VisibleFolders);
        Assert.Equal(1, vm.TotalCount);
        Assert.Equal("Beta", Assert.Single(vm.Rows).Id);
        await vm.BrowseFolderAsync(a);
        Assert.Equal(2, vm.VisibleFolders.Length);
        Assert.Empty(vm.Rows);
        Assert.Same(saved, disk.Main);
    }

    [Fact]
    public async Task BadParentsCyclesAndSiblingConflictsNeverCommitEvenWhenDisbanding()
    {
        var disk = Shelf();
        await using var client = disk.CreateClient();
        await client.LoadAsync(default);
        async Task<Guid> Add(string name, Guid parent = default)
        {
            var change = new ShelfFolderEdit.Create(name, [], parent);
            Assert.True((await client.EditFoldersAsync(client.CurrentSnapshot!, change, default)).IsCommitted);
            return client.CurrentSnapshot!.Folders.Last().Id;
        }
        var a = await Add("A");
        var b = await Add("B", a);
        var c = await Add("C", b);
        _ = await Add("b");
        var snapshot = client.CurrentSnapshot!;
        var bytes = disk.Main;
        foreach (var edit in new ShelfFolderEdit[] {
            new ShelfFolderEdit.Create(" b ", [], a), new ShelfFolderEdit.Create("X", [], Guid.NewGuid()),
            new ShelfFolderEdit.MoveFolder(a, a), new ShelfFolderEdit.MoveFolder(a, c),
            new ShelfFolderEdit.MoveFolder(b, Guid.Empty), new ShelfFolderEdit.MoveFolder(c, Guid.NewGuid()),
            new ShelfFolderEdit.Delete(a) })
        {
            Assert.False((await client.EditFoldersAsync(snapshot, edit, default)).IsCommitted);
            Assert.Same(bytes, disk.Main);
            Assert.Same(snapshot, client.CurrentSnapshot);
        }
        foreach (var badParent in new[] { c, Guid.NewGuid() })
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            json["nativeFolders"]!["items"]![0]!["parentId"] = badParent;
            Assert.Equal(LibraryAccess.InvalidInput, SessionTestRig.Codec.Inspect(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json), Stamp).Access);
        }
    }

    [Fact]
    public async Task PortableFoldersMatchByParentAndNameAndRetainLocalGamePositions()
    {
        var codec = SessionTestRig.Codec;
        var disk = Shelf();
        await using var store = TransactionalLibrary.Open(codec, new SessionMemoryPersistence(disk), () => Stamp);
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("A", ["Alpha"]));
        var parent = Assert.Single(store.Snapshot.Folders).Id;
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("B", ["Beta"], parent));
        var child = store.Snapshot.Folders[1].Id;
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("Empty", [], child));
        var portable = await store.ExportPortableAsync();
        var saved = codec.DecodeContents(portable.Document).Folders;
        Assert.Equal(parent, saved[1].ParentId);
        Assert.Equal(child, saved[2].ParentId);

        var targetDisk = new SessionMemoryDisk { Main = codec.Encode([Game("Alpha")], Stamp) };
        await using var target = TransactionalLibrary.Open(codec, new SessionMemoryPersistence(targetDisk), () => Stamp);
        await target.EditFoldersAsync(target.Snapshot, new ShelfFolderEdit.Create("a", []));
        await target.EditFoldersAsync(target.Snapshot, new ShelfFolderEdit.Create("B", ["Alpha"]));
        var local = target.Snapshot.Folders[0].Id;
        await target.ImportAsync(portable.Document);
        var imported = codec.DecodeContents(targetDisk.Main).Folders;
        Assert.Equal(4, imported.Length);
        Assert.Empty(imported[0].GameIds);
        Assert.Equal("Alpha", Assert.Single(imported[1].GameIds));
        Assert.Equal(local, imported[2].ParentId);
        Assert.Equal("Beta", Assert.Single(imported[2].GameIds));
        Assert.Equal(imported[2].Id, imported[3].ParentId);
        Assert.Empty(imported[3].GameIds);
        var preview = await target.PreviewRestoreAsync(portable.Document, LibraryRestoreMode.ReplaceLibrary);
        await target.RestoreAsync(preview, (_, _, _) => Task.CompletedTask);
        Assert.Equal(child, target.Snapshot.Folders[2].ParentId);
        Assert.Equal("Alpha", Assert.Single(target.Snapshot.Folders[0].GameIds));
    }

    [Fact]
    public void UnknownVersionsAndBrokenMembershipAreNotSilentlyOverwritten()
    {
        var codec = SessionTestRig.Codec;
        var bytes = codec.EncodeContents(new([Game("Alpha")], [new("A", ["Alpha"])]), Stamp);
        var document = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
        var folders = document["nativeFolders"]!;
        Assert.Equal(1, folders["version"]!.GetValue<int>());
        Assert.Null(folders["items"]![0]!["id"]);
        folders["version"] = 3;
        Assert.Equal(LibraryAccess.ValidReadOnly, codec.Inspect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document),
            Stamp).Access);
        folders["version"] = 2;
        Assert.Equal(LibraryAccess.ValidReadOnly, codec.Inspect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document),
            Stamp).Access);
        folders["version"] = 1;
        folders["items"]![0]!["gameIds"]!.AsArray().Add("Alpha");
        Assert.Equal(LibraryAccess.InvalidInput, codec.Inspect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document),
            Stamp).Access);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkingPreservesOneLocationAndAnEmptySourceFolder(bool filed)
    {
        var codec = SessionTestRig.Codec;
        var work = RecognitionBoundaryTests.Work();
        var disk = new SessionMemoryDisk
        {
            Main = codec.Encode([Game("Alpha"), new LibraryEntry("other", work.Title, Stamp) { Metadata = work }], Stamp)
        };
        await using var store = TransactionalLibrary.Open(codec, new SessionMemoryPersistence(disk), () => Stamp);
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("A", ["other"]));
        if (filed) await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("B", ["Alpha"]));
        await store.LinkAsync("Alpha", work);
        var contents = codec.DecodeContents(disk.Main);
        Assert.Equal("Alpha", Assert.Single(contents.Entries).Id);
        Assert.Equal("Alpha", Assert.Single(contents.Folders.SelectMany(f => f.GameIds)));
        Assert.Equal(filed ? "B" : "A", Assert.Single(contents.Folders.Where(f => !f.GameIds.IsEmpty)).Name);
        if (filed) Assert.Empty(contents.Folders[0].GameIds);
    }

    [Fact]
    public async Task SnapshotsIncludeEmptyFoldersAndAddMissingDoesNotMoveExistingGames()
    {
        var codec = SessionTestRig.Codec;
        var disk = Shelf();
        await using var store = TransactionalLibrary.Open(codec, new SessionMemoryPersistence(disk), () => Stamp);
        var initial = await store.ExportPortableAsync();
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("Move", ["Beta", "Alpha"]));
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Create("Empty", []));
        var layout = await store.ExportPortableAsync();
        Assert.NotEqual(LibraryBackupService.ContentDigest(codec, initial.Document),
            LibraryBackupService.ContentDigest(codec, layout.Document));
        await store.DeleteAsync("Beta");
        await store.EditFoldersAsync(store.Snapshot, new ShelfFolderEdit.Move(["Alpha"], Guid.Empty));
        await store.ImportAsync(layout.Document);
        Assert.Equal("Beta", Assert.Single(store.Snapshot.Folders[0].GameIds));
        Assert.Empty(store.Snapshot.Folders[1].GameIds);
        var preview = await store.PreviewRestoreAsync(layout.Document, LibraryRestoreMode.ReplaceLibrary);
        await store.RestoreAsync(preview, (bytes, _, _) =>
        {
            Assert.Equal("Beta", Assert.Single(codec.DecodeContents(bytes).Folders[0].GameIds));
            return Task.CompletedTask;
        });
        Assert.Equal(2, store.Snapshot.Folders[0].GameIds.Length);
        await store.DeleteBatchAsync(["Alpha", "Beta"]);
        Assert.All(store.Snapshot.Folders, folder => Assert.Empty(folder.GameIds));
        Assert.NotNull(await store.AutomaticSnapshotAsync(null, default));
    }
}
