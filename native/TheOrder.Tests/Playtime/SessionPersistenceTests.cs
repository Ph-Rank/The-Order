using System.Text.Json.Nodes;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Platform.Windows;
using Xunit;

namespace TheOrder.Tests;

public sealed class SessionPersistenceTests
{
    [Fact]
    public void LegacyRecordedSecondsStillCannotExceedTheBookkeepingTotal()
    {
        var entry = SessionTestRig.Entry(total: 0, count: 0) with
        { Sessions = [new("already-recorded", SessionTestRig.Date, SessionTestRig.Date, 55)] };
        var bytes = SessionTestRig.Codec.Encode([entry], SessionTestRig.Date);
        Assert.Equal(LibraryAccess.InvalidInput, SessionTestRig.Codec.Inspect(bytes, SessionTestRig.Date).Access);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedMigrationOriginRecoversBackupButFutureSessionStillOpensMainReadOnly(bool futureSession)
    {
        var entry = SessionTestRig.Entry() with
        {
            Status = "wish",
            Sessions = [new("s", SessionTestRig.Date, SessionTestRig.Date, 0)]
        };
        var json = JsonNode.Parse(SessionTestRig.Codec.Encode([entry], SessionTestRig.Date))!;
        var game = json["games"]![0]!;
        game["nativeExtras"]!["migrationOrigins"] = new JsonArray((JsonNode?)null);
        if (futureSession) game["sessions"]![0]!["native"] = new JsonObject { ["version"] = 2 };
        var original = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json);
        var backup = SessionTestRig.Codec.Encode([SessionTestRig.Entry("backup")], SessionTestRig.Date);
        var disk = new SessionMemoryDisk { Main = original, Backup = backup };
        using var library = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        Assert.Equal(futureSession ? LibraryRecovery.Main : LibraryRecovery.Backup, library.Snapshot.Recovery);
        Assert.Equal(futureSession
            ? LibraryAccess.ValidReadOnly
            : LibraryAccess.ValidWritable, library.Snapshot.Access);
        Assert.Equal(futureSession ? "g" : "backup", Assert.Single(library.Snapshot.Entries).Id);
        Assert.Equal(original, disk.Main);
        Assert.Equal(0, disk.Writes);
    }

    [Fact]
    public async Task NativeRoundTripPreservesUnknownStartRealBackwardExitAndFractionalTicks()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var n = f.Native with
        {
            StartedAtUtc = null,
            EndedAtUtc = DateTimeOffset.Parse(SessionTestRig.Date).AddDays(-1),
            Lifecycle = SessionLifecycle.Completed,
            Reason = SessionReason.ExitConfirmed,
            Accumulated100ns = 17_654_321,
            RecoveryToken = null
        };
        var e = f.Library.Snapshot.Entries[0] with { Sessions = [n.Project(f.Stored.Id)] };
        var decoded = SessionTestRig.Codec.Decode(SessionTestRig.Codec.Encode([e], SessionTestRig.Date))[0].Sessions[0];
        Assert.Equal(n, decoded.Native);
        Assert.Equal(1, decoded.Seconds);
        Assert.Equal(decoded.StartedAt, decoded.EndedAt);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("enum")]
    [InlineData("field")]
    [InlineData("recoveryField")]
    public async Task FutureNativeSchemaIsReadOnlyNotBackupCorruption(string kind)
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var json = JsonNode.Parse(f.Disk.Main!)!;
        var n = json["games"]![0]!["sessions"]![0]!["native"]!;
        switch (kind)
        {
            case "version":
                n["version"] = 2;
                break;
            case "enum":
                n["lifecycle"] = "FutureState";
                break;
            case "field":
                n["futurePrecision"] = 3;
                break;
            case "recoveryField":
                n["recovery"]!["future"] = true;
                break;
        }
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json);
        var disk = new SessionMemoryDisk
        {
            Main = bytes,
            Backup = SessionTestRig.Codec.Encode([SessionTestRig.Entry("backup")], SessionTestRig.Date)
        };
        await using var library = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        Assert.Equal(LibraryAccess.ValidReadOnly, library.Snapshot.Access);
        Assert.Equal(LibraryRecovery.Main, library.Snapshot.Recovery);
        Assert.Equal("g", library.Snapshot.Entries[0].Id);
        await Assert.ThrowsAsync<LibraryReadOnlyException>(() => library.UpdateAsync("g", new()
        {
            Notes = "must not discard future"
        }));
        Assert.Equal(bytes, disk.Main);
        Assert.Equal(0, disk.Writes);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("reason")]
    [InlineData("accumulated100ns")]
    [InlineData("writerOwner")]
    [InlineData("userPaused")]
    public async Task MissingRequiredV1FieldIsNotSilentlyLegacy(string field)
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var json = JsonNode.Parse(f.Disk.Main!)!;
        json["games"]![0]!["sessions"]![0]!["native"]!.AsObject().Remove(field);
        Assert.Equal(LibraryAccess.InvalidInput, SessionTestRig.Codec
            .Inspect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json), SessionTestRig.Date).Access);
    }

    [Fact]
    public void OldFourFieldHistoryIdsCountsAndSurplusRemainUnchanged()
    {
        var entry = SessionTestRig.Entry() with
        {
            Sessions = [new("old-id", SessionTestRig.Date, SessionTestRig.Date, 100)]
        };
        var bytes = SessionTestRig.Codec.Encode([entry], SessionTestRig.Date);
        var disk = new SessionMemoryDisk { Main = bytes };
        using var library = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        var read = library.Snapshot.Entries[0];
        Assert.Null(read.Sessions[0].Native);
        Assert.Equal("old-id", read.Sessions[0].Id);
        Assert.Equal(1000, read.TotalPlaySeconds);
        Assert.Equal(5, read.PlayCount);
        Assert.Equal(0, disk.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingAlternateLaunchOptionsRetiresPreparationButDoesNotStrandCurrentPlay(bool firstWriteFailed)
    {
        var game = SessionTestRig.Entry();
        var alternate = new Installation("alt", @"C:\alternate", null, []);
        game = game with { Installations = [game.Installations[0], alternate] };
        await using var rig = new SessionTestRig(SessionTestRig.Codec.Encode([game], SessionTestRig.Date));
        rig.Disk.Fail = firstWriteFailed;
        await rig.Start();
        rig.Disk.Fail = false;
        var original = rig.Platform.Snapshot!;
        Assert.Equal("i", original.Installation.Id);
        Assert.Equal(firstWriteFailed, rig.Library.Snapshot.Entries[0].Sessions.IsEmpty);
        var current = await rig.Library.DetailsAsync("g");
        var edited = alternate with { Compatibility = new() { HighDpi = true } };
        await rig.Library.SaveInstallationAsync(current,
            new(edited, rig.Files.Inspect(edited.Folder).Observation!, null, null), false, rig.Files);
        var fresh = await rig.Library.CaptureLaunchAsync("g");
        Assert.NotEqual(original.Game, fresh.Identity);
        var stale = await Assert.ThrowsAsync<LaunchValidationException>(() =>
            rig.Library.WithLaunchAdmissionAsync(original, () => true));
        Assert.Equal(LaunchOutcome.StaleInstallation, stale.Outcome);

        await rig.Engine.CheckpointAsync();
        Assert.Null(rig.Engine.Snapshot.Error);
        await rig.Engine.SampleAsync();
        await rig.Advance(3);
        await rig.Engine.ObserveFactAsync(rig.Fact(ProcessEventKind.ProcessExited, exit: rig.Clock.Utc));
        Assert.Null(rig.Engine.Snapshot.Error);
        var saved = Assert.Single(SessionTestRig.Codec.Decode(rig.Disk.Main!));
        Assert.Equal(1003, saved.TotalPlaySeconds);
        Assert.Equal(6, saved.PlayCount);
        Assert.True(Assert.Single(saved.Sessions).Native!.IsTerminal);
        Assert.True(saved.Installations[1].Compatibility!.HighDpi);
        Assert.True(await rig.Library.WithLaunchAdmissionAsync(original with { Game = fresh.Identity }, () => true));
    }

    [Fact]
    public async Task PartialAccountingAndRevisionReplayCannotAddTwice()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var identity = (await f.Library.CaptureLaunchAsync("g")).Identity;
        var a = (f.Native with
        {
            Accumulated100ns = 150_000_000,
            Revision = f.Native.Revision + 1
        }).Project(f.Stored.Id);
        await f.Library.CommitSessionAsync(identity, a);
        var b = (a.Native! with { Accumulated100ns = 300_000_000, Revision = a.Native.Revision + 1 }).Project(a.Id);
        await f.Library.CommitSessionAsync(identity, b);
        await f.Library.CommitSessionAsync(identity, b);
        await f.Library.CommitSessionAsync(identity, a);
        Assert.Equal(1030, f.Library.Snapshot.Entries[0].TotalPlaySeconds);
        Assert.Equal(6, f.Library.Snapshot.Entries[0].PlayCount);
        await Assert.ThrowsAsync<SessionConflictException>(() => f.Library.CommitSessionAsync(identity, (b.Native! with
        {
            Accumulated100ns = 400_000_000
        }).Project(b.Id)));
    }

    [Fact]
    public async Task PortableExportAndImportNeverGrantRecoveryOwnership()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var original = f.Disk.Main!.ToArray();
        var exported = (await f.Library.ExportPortableAsync()).Document;
        var item = SessionTestRig.Codec.Decode(exported)[0];
        Assert.Null(item.Sessions[0].Native!.RecoveryToken);
        Assert.Equal(SessionReason.ImportedSnapshot, item.Sessions[0].Native!.Reason);
        Assert.Equal(original, f.Disk.Main);
        using var empty = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(new()));
        await empty.ImportAsync(original);
        Assert.Null(empty.Snapshot.Entries[0].Sessions[0].Native!.RecoveryToken);
        Assert.Equal(6, empty.Snapshot.Entries[0].PlayCount);
    }

    [Fact]
    public async Task BackupRecoveryNeverAttachesEvenWithValidOlderToken()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        await f.Engine.CheckpointAsync();
        await f.Engine.DisposeAsync();
        await f.Library.DisposeAsync();
        var disk = new SessionMemoryDisk { Main = [1, 2, 3], Backup = f.Disk.Main };
        await using var library = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        int attachments = f.Platform.Attachments;
        await using var engine = new SessionEngine(library, f.Files, f.Platform, f.Positions, f.Clock,
            f.Tokens, autoPoll: false);
        await engine.InitializeAsync();
        Assert.Equal(attachments, f.Platform.Attachments);
        Assert.Equal(SessionReason.BackupRecovery, library.Snapshot.Entries[0].Sessions[0].Native!.Reason);
    }

    [Fact]
    public async Task MultipleRecoveryCandidatesAreInvalidatedTogetherNotChosenArbitrarily()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var s = f.Stored;
        var entry = f.Library.Snapshot.Entries[0] with { Sessions = [s, s with { Id = Guid.NewGuid().ToString() }] };
        var disk = new SessionMemoryDisk { Main = SessionTestRig.Codec.Encode([entry], SessionTestRig.Date) };
        await using var library = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        await using var engine = new SessionEngine(library, f.Files, f.Platform, f.Positions, f.Clock,
            f.Tokens, autoPoll: false);
        await engine.InitializeAsync();
        Assert.Equal(1, disk.Writes);
        Assert.All(library.Snapshot.Entries[0].Sessions,
            x => Assert.Equal(SessionReason.RecoveryInvalid, x.Native!.Reason));
    }

    [Fact]
    public async Task DeletedInstallationRecoveryStillFinalizesHistoryWithoutInventingExit()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var e = f.Library.Snapshot.Entries[0] with { Installations = [], PreferredInstallationId = null };
        f.Disk.Main = SessionTestRig.Codec.Encode([e], SessionTestRig.Date);
        await f.Reopen();
        Assert.Equal(SessionLifecycle.Incomplete, f.Native.Lifecycle);
        Assert.Null(f.Native.EndedAtUtc);
    }

    [Fact]
    public async Task ZeroSecondNativeDuplicateMergeDeductsOneCountAndPreservesSurplus()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        await f.Engine.StopObservingAsync();
        var first = f.Library.Snapshot.Entries[0] with { Installations = [], PreferredInstallationId = null };
        var work = new WorkMetadata("200", "Title", "", [], null, null, null, null, "", null, null,
            [], [], [], [], [], null, null, SessionTestRig.Date);
        var second = first with { Id = "other", Metadata = work };
        // Each source is separately valid; merge input must allow a duplicate terminal invocation across entries.
        var disk = new SessionMemoryDisk { Main = SessionTestRig.Codec.Encode([first, second], SessionTestRig.Date) };
        await using var lib = TransactionalLibrary.Open(SessionTestRig.Codec, new SessionMemoryPersistence(disk));
        await lib.LinkAsync("g", work);
        var merged = Assert.Single(lib.Snapshot.Entries);
        Assert.Single(merged.Sessions);
        Assert.Equal(11, merged.PlayCount);
        Assert.Equal(2000, merged.TotalPlaySeconds);
    }

    [Fact]
    public async Task IncrementalSaveKeepsWholeDocumentConflictsAndNormalization()
    {
        await using var f = new SessionTestRig();
        await f.Start();
        await f.Engine.StopObservingAsync();
        var first = f.Library.Snapshot.Entries[0];
        var second = SessionTestRig.Entry("other") with { Installations = [], PreferredInstallationId = null };
        var codec = SessionTestRig.Codec;
        var entries = codec.Inspect(codec.Encode([first, second], SessionTestRig.Date), SessionTestRig.Date).Entries;
        var changed = entries.SetItem(1, entries[1] with { Notes = "  edit ", CustomTags = [" v ", "v"] });
        var prepared = codec.PrepareWrite(changed, SessionTestRig.Date);
        Assert.Same(entries[0], prepared.Entries[0]);
        Assert.Equal("edit", prepared.Entries[1].Notes);
        Assert.Equal("v", Assert.Single(prepared.Entries[1].CustomTags));
        var fresh = SessionTestRig.Codec;
        var expected = fresh.Decode(fresh.Encode(changed, SessionTestRig.Date));
        Assert.Equal(fresh.Encode(expected, SessionTestRig.Date), prepared.Document);

        var current = codec.Decode(prepared.Document);
        var exact = codec.PrepareWrite(current.SetItem(1, current[1] with { Favorite = true }), SessionTestRig.Date);
        Assert.Equal(exact.Document, codec.Inspect(exact.Document, SessionTestRig.Date).WritableBytes);
        const string later = "2026-10-06T00:00:00.000Z";
        Assert.Equal(fresh.Encode(exact.Entries, later), codec.Inspect(exact.Document, later).WritableBytes);
        var damaged = exact.Document.ToArray();
        damaged[0] = 0;
        Assert.Equal(LibraryAccess.InvalidInput, codec.Inspect(damaged, SessionTestRig.Date).Access);
        current = codec.Decode(exact.Document);
        var conflicting = current[1] with
        {
            Sessions = [f.Stored with { Native = f.Native with { GameId = "other" } }]
        };
        Assert.Single(fresh.Decode(fresh.Encode([conflicting], SessionTestRig.Date)));
        Assert.Throws<InvalidDataException>(() =>
            codec.PrepareWrite(current.SetItem(1, conflicting), SessionTestRig.Date));
        var collision = current[1] with { Installations = first.Installations };
        Assert.Throws<InvalidDataException>(() =>
            codec.PrepareWrite(current.SetItem(1, collision), SessionTestRig.Date));
        Assert.Throws<InvalidDataException>(() => codec.PrepareWrite(current.SetItem(1, first), SessionTestRig.Date));

        // Removing a row cannot let a retained invocation evade whole-document checks.
        var extra = second with { Id = "removed" };
        var larger = codec.Inspect(codec.Encode([extra, first, second], SessionTestRig.Date),
            SessionTestRig.Date).Entries;
        var smaller = larger.RemoveAt(0);
        Assert.Throws<InvalidDataException>(() =>
            codec.PrepareWrite(smaller.SetItem(1, conflicting), SessionTestRig.Date));
        Assert.Throws<InvalidDataException>(() =>
            codec.PrepareWrite(smaller.SetItem(1, collision), SessionTestRig.Date));
        Assert.Throws<InvalidDataException>(() => codec.PrepareWrite([larger[1], larger[1]], SessionTestRig.Date));
        var kept = codec.PrepareWrite(smaller, SessionTestRig.Date);
        Assert.Equal(fresh.Encode(smaller, SessionTestRig.Date), kept.Document);
        Assert.Same(smaller[0], kept.Entries[0]);
        Assert.Same(smaller[1], kept.Entries[1]);
    }

    public static IEnumerable<object[]> Faults() => TransactionSafetyTests.Faults();

    [Theory, MemberData(nameof(Faults)), Trait("Category", "FaultInjection")]
    public async Task SessionFinalDeltaAndCountRemainAtomicAtEveryPersistenceBoundary(PersistenceTarget target,
        PersistenceStage stage)
    {
        await using var f = new SessionTestRig();
        await f.Start();
        var original = f.Disk.Main!;
        using var profile = new TransactionProfile(original);
        var probe = new SessionFaultProbe(target, stage);
        using (var lib = TransactionalLibrary.Open(SessionTestRig.Codec,
            new IsolatedLibraryPersistence(profile.Root, probe)))
        {
            var old = lib.Snapshot.Entries[0].Sessions[0];
            var identity = (await lib.CaptureLaunchAsync("g")).Identity;
            var claimed = old.Native! with
            {
                WriterOwner = lib.SessionWriterOwner,
                Revision = old.Native!.Revision + 1
            };
            await lib.CommitSessionAsync(identity, claimed.Project(old.Id), recover: true,
                expectedRevision: old.Native.Revision);
            probe.Armed = true;
            var n = claimed with
            {
                Revision = claimed.Revision + 1,
                Accumulated100ns = 300_000_000,
                Lifecycle = SessionLifecycle.Completed,
                Reason = SessionReason.ExitConfirmed,
                EndedAtUtc = claimed.CreatedObservedAtUtc.AddSeconds(30),
                RecoveryToken = null
            };
            if (stage == PersistenceStage.AfterReplace)
                Assert.NotNull((await lib.CommitSessionAsync(identity, n.Project(old.Id))).Warning);
            else
                await Assert.ThrowsAsync<IOException>(() => lib.CommitSessionAsync(identity, n.Project(old.Id)));
        }
        using var reopened = TransactionalLibrary.Open(SessionTestRig.Codec,
            new IsolatedLibraryPersistence(profile.Root));
        var read = reopened.Snapshot.Entries[0];
        Assert.Equal(6, read.PlayCount);
        Assert.Equal(stage == PersistenceStage.AfterReplace ? 1030 : 1000, read.TotalPlaySeconds);
        Assert.Equal(stage == PersistenceStage.AfterReplace
            ? SessionLifecycle.Completed
            : SessionLifecycle.Open, read.Sessions[0].Native!.Lifecycle);
    }

    private sealed class SessionFaultProbe(PersistenceTarget target, PersistenceStage stage) : IPersistenceProbe
    {
        public bool Armed;

        public Task ReachAsync(PersistenceTarget t, PersistenceStage s) => Armed && t == target && s == stage
            ? throw new IOException("synthetic session write fault")
            : Task.CompletedTask;
    }
}
