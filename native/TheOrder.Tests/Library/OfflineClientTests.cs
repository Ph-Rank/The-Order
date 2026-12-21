using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using Xunit;

namespace TheOrder.Tests;

public sealed class OfflineClientTests
{
    private static readonly LegacyLibraryCodec Codec = new();
    private static readonly LegacyClientTextRules TextRules = new();
    private const string Clock = TransactionDifferentialTests.Clock;

    private static JsonDocument Oracle() => JsonDocument
        .Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "offline-ui-oracle.json")));

    private static byte[] Input(JsonDocument oracle) =>
        Encoding.UTF8.GetBytes("{\"format\":\"kun-gal-manager\",\"version\":1,\"games\":" + oracle.RootElement
            .GetProperty("games").GetRawText() + "}");

    [Fact]
    public async Task DeveloperSortUsesFirstStudioThenTitleAndPutsMissingMetadataLast()
    {
        using var oracle = Oracle();
        var template = Codec.Decode(Input(oracle)).First(e => e.Metadata is not null);
        LibraryEntry Work(string name, params string[] studios) => template with
        {
            Name = name,
            Id = name,
            Installations = [],
            PreferredInstallationId = null,
            Metadata = studios.Length == 0 ? null : template.Metadata! with
            {
                Id = "work-" + name,
                Developers = [.. studios]
            }
        };
        using var profile = new TransactionProfile(Codec.Encode([Work("A"), Work("B", "Zulu", "Alpha"),
            Work("Z", "Beta"), Work("Y", "Beta")], Clock));
        var store = new IsolatedUiPreferencesStore(new(profile.Root));
        await using (var client = Client(profile))
        {
            await using var vm = new WorkspaceViewModel(client, store);
            await vm.InitializeAsync();
            await vm.SetQueryAsync(new(Sort: "developer"));
            Assert.Equal(new[] { "Y", "Z", "B", "A" }, vm.Items.Select(i => i.Name));
            await vm.SetQueryAsync(new(Text: "Beta", Sort: "developer"));
            Assert.Equal(new[] { "Y", "Z" }, vm.Items.Select(i => i.Name));
            await vm.SaveFilterAsync("studio");
        }
        var saved = await store.LoadAsync(default);
        Assert.Equal("developer", saved.Sort);
        Assert.Equal("developer", Assert.Single(saved.Filters).Query.Sort);
    }

    [Fact]
    public async Task FolderMembershipSurvivesRestartAndRemovalPreservesPersonalDataAndInstallations()
    {
        using var oracle = Oracle();
        var initial = Codec.Decode(Input(oracle));
        var ids = initial.Take(2).Select(e => e.Id).ToImmutableArray();
        using var profile = new TransactionProfile(Input(oracle));
        const string folder = "周末 / Weekend";
        await using (var client = Client(profile))
        {
            await client.LoadAsync(default);
            Assert.True((await client.BatchAsync(ids, new() { AddCategories = [folder] }, default)).IsCommitted);
        }
        await using var reopened = Client(profile);
        await reopened.LoadAsync(default);
        var query = new LibraryQuery(Category: folder, Sort: "developer");
        var result = await reopened.QueryAsync(query, default);
        Assert.Equal(ids.Order(), result.Items.Select(i => i.Id).Order());
        Assert.Contains(folder, result.Categories);
        Assert.True((await reopened.BatchAsync([ids[0]], new() { RemoveCategories = [folder] }, default)).IsCommitted);
        Assert.Equal(ids[1], Assert.Single((await reopened.QueryAsync(query, default)).Items).Id);
        Assert.True((await reopened.BatchAsync([ids[1]], new() { RemoveCategories = [folder] }, default)).IsCommitted);
        Assert.DoesNotContain(folder, (await reopened.QueryAsync(query, default)).Categories);
        Assert.Equal(Codec.Encode(initial, Clock), Codec.Encode(Codec.Decode(File.ReadAllBytes(profile.Main)), Clock));
    }

    public static IEnumerable<object[]> Queries()
    {
        using var d = Oracle();
        return d.RootElement.GetProperty("queries").EnumerateArray().Select(c => new object[]
        {
            c.GetProperty("name").GetString()!
        }).ToArray();
    }

    public static IEnumerable<object[]> Batches()
    {
        using var d = Oracle();
        return d.RootElement.GetProperty("batches").EnumerateArray().Select(c => new object[]
        {
            c.GetProperty("name").GetString()!
        }).ToArray();
    }

    public static IEnumerable<object[]> Labels()
    {
        using var d = Oracle();
        return d.RootElement.GetProperty("labels").EnumerateArray().Select(c => new object[]
        {
            c.GetProperty("input").GetString()!
        }).ToArray();
    }

    [Theory, MemberData(nameof(Queries)), Trait("Category", "UiDifferential")]
    public async Task QueryOrderMatchesRealElectron(string name)
    {
        using var oracle = Oracle();
        using var p = new TransactionProfile(Input(oracle));
        await using var client = Client(p);
        await client.LoadAsync(default);
        var c = oracle.RootElement.GetProperty("queries").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == name);
        var f = c.GetProperty("filters");
        var query = new LibraryQuery(f.GetProperty("query").GetString()!, f.GetProperty("view").GetString()!,
            f.GetProperty("status").GetString()!, f.GetProperty("favorites").GetBoolean(),
            f.GetProperty("category").GetString()!, f.GetProperty("tag").GetString()!,
            f.GetProperty("minRating").GetString()!, c.GetProperty("sort").GetString()!);
        var actual = await client.QueryAsync(query, default);
        Assert.Equal(c.GetProperty("ids").EnumerateArray().Select(v => v.GetString()), actual.Items.Select(i => i.Id));
        Assert.Equal(Input(oracle), File.ReadAllBytes(p.Main));
    }

    [Theory, MemberData(nameof(Labels)), Trait("Category", "UiDifferential")]
    public void LabelInputMatchesElectronWithoutChangingCase(string input)
    {
        using var d = Oracle();
        var c = d.RootElement.GetProperty("labels").EnumerateArray()
            .Single(c => c.GetProperty("input").GetString() == input);
        Assert.Equal(c.GetProperty("result").EnumerateArray().Select(v => v.GetString()),
            LibraryText.SplitLabels(input));
    }

    [Fact]
    public void SearchNormalizationPreservesAstralLettersAndContextAcrossDiscardedScalars()
    {
        // A lone surrogate or explicit replacement character was removed before NFKC and
        // Unicode full lowercasing in the legacy search path, including contextual Greek sigma.
        Assert.Equal("aς𐐨42", TextRules.NormalizeSearch("Ａ\ud800Σ\ufffd 𐐀-４２"));
        Assert.Equal("é", TextRules.NormalizeSearch("e\udc00\u0301"));
    }

    [Fact]
    public async Task AcceptedNoncharacterInTitleAndQueryDoesNotHideLibraryOrJoinCombiningMarks()
    {
        using var oracle = Oracle();
        var entry = Codec.Decode(Input(oracle))[0] with { Name = "Novel\ufffe" };
        using var profile = new TransactionProfile(Codec.Encode([entry], Clock));
        await using var client = Client(profile);
        Assert.Equal(ClientOutcome.Success, (await client.LoadAsync(default)).Outcome);
        Assert.Equal(entry.Id, Assert.Single((await client.QueryAsync(new(), default)).Items).Id);
        Assert.Equal(entry.Id, Assert.Single((await client.QueryAsync(new(Text: "Ｎo\ufffevel"), default)).Items).Id);
        Assert.Equal("e", TextRules.NormalizeSearch("e\ufffe\u0301"));
        Assert.Equal("aςb", TextRules.NormalizeSearch("AΣ\ufffeB"));
    }

    [Fact]
    public async Task BatchLabelsCheckRawLimitsBeforeTrimmingAndConflictAfterCanonicalization()
    {
        using var data = Oracle();
        using var profile = new TransactionProfile(Input(data));
        await using var library = profile.Open();
        var initial = library.Snapshot;
        var id = initial.Entries[0].Id;
        foreach (var patch in new BulkPersonalPatch[]
        {
            new() { AddTags = [new string(' ', 200) + "a"] },
            new() { RemoveTags = [.. Enumerable.Repeat("a", 201)] },
            new() { AddCategories = ["\ufeff"] },
            new() { RemoveCategories = ["a\0b"] },
            new() { AddTags = ["\u3000z"], RemoveTags = ["z\ufeff"] }
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => library.UpdateBatchAsync([id], patch));
            Assert.Same(initial, library.Snapshot);
        }
        await library.UpdateBatchAsync([id], new() { AddTags = ["\u3000canon\ufeff", "canon"], Favorite = false });
        var row = library.Snapshot.Entries[0];
        Assert.Equal(initial.Entries[0].CustomTags.Append("canon").Distinct(), row.CustomTags);
        Assert.False(row.Favorite);
        Assert.Equal(initial.Entries[0].Status, row.Status);
    }

    [Theory, MemberData(nameof(Batches)), Trait("Category", "UiDifferential")]
    public async Task BatchUsesOneTransactionAndMatchesElectron(string name)
    {
        using var d = Oracle();
        var c = d.RootElement.GetProperty("batches").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == name);
        using var p = new TransactionProfile(Input(d));
        var writes = 0;
        await using var library = p.Open(new Probe((target, stage) =>
        {
            if (target == PersistenceTarget.Main && stage == PersistenceStage.AfterReplace) writes++;
            return Task.CompletedTask;
        }));
        var raw = c.GetProperty("patch");
        ImmutableArray<string> Strings(string property) => raw.TryGetProperty(property, out var v)
            ? [.. v.EnumerateArray().Select(i => i.GetString()!)]
            : [];
        var patch = new BulkPersonalPatch
        {
            Status = raw.TryGetProperty("status", out var status) ? new(true, status.GetString()!) : default,
            Favorite = raw.TryGetProperty("favorite", out var favorite) ? new(true, favorite.GetBoolean()) : default,
            AddCategories = Strings("addCategories"),
            RemoveCategories = Strings("removeCategories"),
            AddTags = Strings("addTags"),
            RemoveTags = Strings("removeTags")
        };
        var error = await Record.ExceptionAsync(() =>
            library.UpdateBatchAsync([.. c.GetProperty("ids").EnumerateArray().Select(v => v.GetString()!)], patch));
        var accepted = c.GetProperty("accepted").GetBoolean();
        Assert.Equal(accepted, error is null);
        Assert.Equal(accepted ? 1 : 0, writes);
        TransactionDifferentialTests.EqualEntries(c.GetProperty("after"), library.Snapshot.Entries);
    }

    [Fact]
    public void UiOracleUsesCurrentSourcesAndLockedElectron()
    {
        using var d = Oracle();
        Assert.Equal(38, d.RootElement.GetProperty("queries").GetArrayLength());
        Assert.Equal(8, d.RootElement.GetProperty("batches").GetArrayLength());
        foreach (var hash in d.RootElement.GetProperty("hashes").EnumerateObject())
        {
            var source = File.ReadAllText(Path.Combine(ReferenceSources.Repository(), hash.Name)).Replace("\r\n", "\n");
            Assert.Equal(hash.Value.GetString(),
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))));
        }
        using var package = JsonDocument
            .Parse(File.ReadAllBytes(Path.Combine(ReferenceSources.Repository(), "package.json")));
        Assert.Equal(package.RootElement.GetProperty("devDependencies").GetProperty("electron").GetString(),
            d.RootElement.GetProperty("electron").GetString());
    }

    private static OfflineLibraryClient Client(TransactionProfile p, IPersistenceProbe? probe = null) =>
        new(ct => Task.Run(() => p.Open(probe), ct), TextRules);

    private static PersonalInput Form(GameDetails d) =>
        new(d.Entry.Name, d.Entry.Status,
            d.Entry.PersonalRating?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? "", d.Entry.Favorite,
            d.Entry.Notes, string.Join(", ", d.Entry.Categories), string.Join(", ", d.Entry.CustomTags));

    private static Task<UnsavedChoice> Stay() => Task.FromResult(UnsavedChoice.Stay);

    [Fact]
    public async Task ConfirmedSingleAndBatchEditsPublishOnlyDurablyChangedFields()
    {
        using var oracle = Oracle();
        using var profile = new TransactionProfile(Input(oracle));
        await using var client = Client(profile);
        await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
        await vm.InitializeAsync();
        var notifications = new List<ImmutableArray<CollectionEdit>>();
        vm.CollectionEdited += notifications.Add;

        await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
        vm.Draft!.Notes = "note only";
        Assert.True((await vm.SaveAsync()).IsCommitted);
        Assert.Empty(notifications);
        vm.Draft!.Rating = "8";
        Assert.True((await vm.SaveAsync()).IsCommitted);
        var single = Assert.Single(Assert.Single(notifications));
        Assert.Equal(CollectionFields.Rating, single.Fields);
        Assert.Equal(8, single.Entry.PersonalRating);

        await vm.NavigateAsync(WorkspacePage.Library, null, Stay);
        var ids = ImmutableArray.Create("entry-0", "entry-1");
        var rejected = await vm.ApplyBatchAsync(ids, default, default, "", "", false, "11");
        Assert.Equal(ClientOutcome.ValidationFailure, rejected.Outcome);
        Assert.Single(notifications);
        var accepted = await vm.ApplyBatchAsync(ids, default, default, "", "", false, "9");
        Assert.True(accepted.IsCommitted);
        Assert.Equal(2, notifications[1].Length);
        Assert.All(notifications[1], edit =>
        {
            Assert.Equal(CollectionFields.Rating, edit.Fields);
            Assert.Equal(9, edit.Entry.PersonalRating);
        });
        Assert.All(client.CurrentSnapshot!.Entries.Where(entry => ids.Contains(entry.Id)),
            entry => Assert.Equal(9, entry.PersonalRating));
        var count = notifications.Count;
        Assert.True((await vm.ApplyBatchAsync(ids, default, default, "", "", false, "9")).IsCommitted);
        Assert.Equal(count, notifications.Count);
    }

    [Fact]
    public async Task EightDimensionalRatingsSaveAtomicallyInDetailsAndBatch()
    {
        using var oracle = Oracle();
        using var profile = new TransactionProfile(Input(oracle));
        var codec = new NativeLibraryCodec();
        await using var client = new OfflineLibraryClient(ct => Task.Run(() =>
            TransactionalLibrary.Open(codec, new IsolatedLibraryPersistence(profile.Root), () => Clock), ct),
            TextRules);
        await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
        var before = File.ReadAllBytes(profile.Main);
        var updates = new List<ImmutableArray<CollectionEdit>>();
        vm.CollectionEdited += updates.Add;
        vm.Draft!.AspectScores.SetScore(0, "8");
        Assert.Equal(ClientOutcome.ValidationFailure, (await vm.SaveAsync()).Outcome);
        Assert.Equal(before, File.ReadAllBytes(profile.Main));
        Assert.Empty(updates);

        var scores = new RatingAspects(8, 9, 7, 8, 10, 8, 9, 9);
        ImmutableArray<string> inputs = ["8", "9", "7", "8", "10", "8", "9", "9"];
        for (int i = 0; i < inputs.Length; i++) vm.Draft!.AspectScores.SetScore(i, inputs[i]);
        Assert.True((await vm.SaveAsync()).IsCommitted);
        var first = Assert.Single(Assert.Single(updates));
        Assert.Equal(CollectionFields.Rating, first.Fields);
        Assert.Equal(8.5, first.Entry.PersonalRating);
        Assert.Equal(scores, first.Entry.RatingAspects);
        Assert.Equal(scores, codec.Decode(File.ReadAllBytes(profile.Main))
            .Single(e => e.Id == "entry-0").RatingAspects);
        Assert.Equal("9", vm.Draft!.AspectScores.GetScore(1));

        var stale = vm.Draft.Source;
        vm.Draft.AspectScores.SetScore(0, "9");
        vm.Draft.AspectScores.SetScore(1, "8");
        Assert.True((await vm.SaveAsync()).IsCommitted);
        var changed = Assert.Single(updates[1]);
        Assert.Equal(CollectionFields.Rating, changed.Fields);
        Assert.Equal(8.5, changed.Entry.PersonalRating);
        Assert.Equal(scores with { Art = 9, Story = 8 }, changed.Entry.RatingAspects);
        Assert.Equal(ClientOutcome.Conflict,
            (await client.SaveAsync(stale, Form(stale) with { Notes = "stale" }, default)).Outcome);

        await vm.NavigateAsync(WorkspacePage.Library, null, Stay);
        Assert.True((await vm.ApplyBatchAsync(["entry-0", "entry-1"], default, default, "", "", false,
            aspectScores: new(true, inputs))).IsCommitted);
        Assert.All(codec.Decode(File.ReadAllBytes(profile.Main)).Where(e => e.Id is "entry-0" or "entry-1"), e =>
        {
            Assert.Equal(scores, e.RatingAspects);
            Assert.Equal(8.5, e.PersonalRating);
        });
        await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
        vm.Draft!.AspectScores.Clear();
        Assert.True((await vm.SaveAsync()).IsCommitted);
        var cleared = codec.Decode(File.ReadAllBytes(profile.Main)).Single(e => e.Id == "entry-0");
        Assert.Null(cleared.RatingAspects);
        Assert.Null(cleared.PersonalRating);
    }

    [Fact]
    public void BlankBatchRatingRemainsUnspecifiedAfterEditingOrPastingWhitespace()
    {
        var draft = new AspectRatingDraft();
        draft.SetScore(3, "7");
        draft.SetScore(3, "  ");
        Assert.False(draft.HasInput);
        Assert.False(draft.Change.IsSpecified);
        var legacy = new AspectRatingDraft(0);
        legacy.SetScore(0, " ");
        Assert.False(legacy.Change.IsSpecified);
        legacy.Clear();
        Assert.True(PersonalInput.ParseAspectChange(legacy.Change).IsSpecified);
        Assert.Null(PersonalInput.ParseAspectChange(legacy.Change).Value);
    }

    [Fact]
    public async Task RatingQueryUsesExactEighthsAndKeepsZeroDistinctFromUnrated()
    {
        var codec = new NativeLibraryCodec();
        var low = new RatingAspects(9, 8, 8, 8, 8, 8, 8, 8);
        var high = low with { Art = 10 };
        var entry = RecognitionBoundaryTests.Entry();
        var disk = new SessionMemoryDisk
        {
            Main = codec.Encode([
            entry with { Id = "none" }, entry with { Id = "zero", PersonalRating = 0 },
            entry with { Id = "low", PersonalRating = low.Average, RatingAspects = low },
            entry with { Id = "high", PersonalRating = high.Average, RatingAspects = high }], Clock)
        };
        await using var client = new OfflineLibraryClient(ct => Task.Run(() =>
            TransactionalLibrary.Open(codec, new SessionMemoryPersistence(disk)), ct), TextRules);
        await client.LoadAsync(default);
        var all = await client.QueryAsync(new(Sort: "rating"), default);
        Assert.Equal(["high", "low", "zero", "none"], all.Items.Select(item => item.Id));
        var filtered = await client.QueryAsync(new(MinRating: "8.2", Sort: "rating"), default);
        Assert.Equal(8.25, Assert.Single(filtered.Items).Rating);
        Assert.Equal(0, disk.Writes);
    }

    [Fact]
    public async Task DraftSaveCancelAndRestartPreserveAuthoritativeState()
    {
        using var d = Oracle();
        using var p = new TransactionProfile(Input(d));
        await using (var client = Client(p))
        {
            await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
            await vm.InitializeAsync();
            await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
            var original = File.ReadAllBytes(p.Main);
            vm.Draft!.Name = "personal";
            vm.Draft.Notes = "not saved";
            Assert.True(vm.IsDirty);
            Assert.Equal(original, File.ReadAllBytes(p.Main));
            vm.CancelDraft();
            Assert.False(vm.IsDirty);
            Assert.NotEqual("personal", vm.Draft!.Name);
            vm.Draft.Name = "  personal title  ";
            vm.Draft.Notes = "saved";
            vm.Draft.Tags = "Case,case, Case";
            vm.Draft.Categories = "周末，new";
            vm.Draft.Rating = "0";
            vm.Draft.Favorite = false;
            Assert.True((await vm.SaveAsync()).IsCommitted);
            Assert.False(vm.IsDirty);
            Assert.Equal("personal title", vm.Draft!.Name);
            Assert.Equal("Case, case", vm.Draft.Tags);
        }
        await using var reopened = Client(p);
        await reopened.LoadAsync(default);
        var after = await reopened.DetailsAsync("entry-0", default);
        Assert.Equal("personal title", after.Entry.Name);
        Assert.Equal(0, after.Entry.PersonalRating);
        Assert.False(after.Entry.Favorite);
        Assert.Equal("saved", after.Entry.Notes);
    }

    [Theory]
    [InlineData(UnsavedChoice.Stay)]
    [InlineData(UnsavedChoice.Discard)]
    [InlineData(UnsavedChoice.Save)]
    public async Task NavigationAndCloseRespectDirtyChoice(UnsavedChoice choice)
    {
        using var d = Oracle();
        using var p = new TransactionProfile(Input(d));
        await using var client = Client(p);
        await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
        vm.Draft!.Notes = "draft";
        Assert.False(await vm.ReloadAsync());
        Assert.Equal(choice != UnsavedChoice.Stay,
            await vm.NavigateAsync(WorkspacePage.Settings, null, () => Task.FromResult(choice)));
        Assert.Equal(choice == UnsavedChoice.Stay ? WorkspacePage.Details : WorkspacePage.Settings, vm.Page);
        Assert.Equal(choice == UnsavedChoice.Save,
            (await client.DetailsAsync("entry-0", default)).Entry.Notes == "draft");
        if (choice == UnsavedChoice.Stay) Assert.False(await vm.ResolveUnsavedAsync(Stay));
    }

    [Fact]
    public async Task ConflictingEditRetainsDraftAndUnrelatedEditDoesNotInvalidateIt()
    {
        using var d = Oracle();
        using var p = new TransactionProfile(Input(d));
        await using var client = Client(p);
        await client.LoadAsync(default);
        var a = await client.DetailsAsync("entry-0", default);
        var b = await client.DetailsAsync("entry-1", default);
        Assert.True((await client.SaveAsync(b, Form(b) with { Notes = "other entry" }, default)).IsCommitted);
        Assert.True((await client.SaveAsync(a, Form(a) with { Notes = "mine" }, default)).IsCommitted);
        Assert.Equal(ClientOutcome.Conflict,
            (await client.SaveAsync(a, Form(a) with { Notes = "late" }, default)).Outcome);
        Assert.Equal("mine", (await client.DetailsAsync("entry-0", default)).Entry.Notes);
    }

    [Fact]
    public async Task UnchangedTitleDoesNotBecomeCustomWhenOnlyNotesChange()
    {
        var e = new LibraryEntry("a", "Catalog", false, null, [], null, "planned", null, false, [],
            [], "", 0, 0, [], Clock, null, null, null, new(false, null));
        using var p = new TransactionProfile(Codec.Encode([e], Clock));
        await using var client = Client(p);
        await client.LoadAsync(default);
        var details = await client.DetailsAsync("a", default);
        await client.SaveAsync(details, Form(details) with { Notes = "changed" }, default);
        Assert.False(Codec.Decode(File.ReadAllBytes(p.Main))[0].NameIsCustom);
    }

    [Fact]
    public async Task PersonalDraftTokenCannotWriteDeletedOrRestoredIdentity()
    {
        using var d = Oracle();
        var bytes = Input(d);
        using var p = new TransactionProfile(bytes);
        await using var library = p.Open();
        var details = await library.DetailsAsync("entry-0");
        await library.DeleteAsync("entry-0");
        await Assert.ThrowsAsync<StaleLibraryRequestException>(() =>
            library.SavePersonalAsync(details, new() { Notes = "late" }));
        await library.ImportAsync(bytes);
        var before = File.ReadAllBytes(p.Main);
        await Assert.ThrowsAsync<StaleLibraryRequestException>(() => library.SavePersonalAsync(details, new()
        {
            Notes = "late after restoration"
        }));
        Assert.Equal(before, File.ReadAllBytes(p.Main));
    }

    [Theory]
    [InlineData("warning", ClientOutcome.CommittedWithWarning)]
    [InlineData("io", ClientOutcome.IoFailure)]
    [InlineData("validation", ClientOutcome.ValidationFailure)]
    [InlineData("cancel", ClientOutcome.Cancelled)]
    public async Task ActualTransactionOutcomeIsPresentedWithoutFalseFailure(string mode, ClientOutcome expected)
    {
        using var d = Oracle();
        using var p = new TransactionProfile(Input(d));
        var writes = 0;
        var probe = new Probe((target, stage) =>
        {
            if (target == PersistenceTarget.Main && stage == PersistenceStage.AfterReplace)
            {
                writes++;
                if (mode == "warning") throw new IOException("after replace");
            }
            if (target == PersistenceTarget.Main && stage == PersistenceStage.BeforeReplace && mode == "io")
                throw new IOException("before replace");
            return Task.CompletedTask;
        });
        await using var client = Client(p, probe);
        await client.LoadAsync(default);
        var details = await client.DetailsAsync("entry-0", default);
        var result = await client.SaveAsync(details, Form(details) with
        {
            Notes = "modified",
            Rating = mode == "validation" ? "11" : "0"
        }, new(mode == "cancel"));
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(mode == "warning" ? 1 : 0, writes);
        Assert.Equal(mode == "warning", (await client.DetailsAsync("entry-0", default)).Entry.Notes == "modified");
        if (mode == "warning")
        {
            Assert.Contains("已经保存", result.Message);
            Assert.DoesNotContain("保存失败", result.Message);
        }
    }

    [Fact]
    public async Task ReadOnlyAndCorruptionCannotMasqueradeAsEditableEmptyLibrary()
    {
        var fake = new ControlledClient { CapabilityValue = new(true, false, "可查看但不能安全修改") };
        await using var vm = new WorkspaceViewModel(fake, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "a", Stay);
        vm.Draft!.Notes = "draft";
        Assert.True(vm.IsReadOnly);
        Assert.False(vm.CanSave);
        Assert.Equal(ClientOutcome.ReadOnly, (await vm.SaveAsync()).Outcome);
        Assert.Equal(0, fake.SaveCalls);
        using var p = new TransactionProfile("{corrupt"u8.ToArray());
        await using var client = Client(p);
        Assert.Equal(ClientOutcome.LoadFailure, (await client.LoadAsync(default)).Outcome);
        Assert.False(client.Capability.Loaded);
        Assert.False(client.Capability.CanEdit);
    }

    [Fact]
    public async Task LateSearchAndDetailsCannotReplaceNewSelection()
    {
        var oldSearch = new TaskCompletionSource<LibraryQueryResult>();
        var newSearch = new TaskCompletionSource<LibraryQueryResult>();
        var started = new TaskCompletionSource();
        var fake = new ControlledClient();
        await using var vm = new WorkspaceViewModel(fake, new MemoryPreferences());
        await vm.InitializeAsync();
        fake.Search = (q, _) =>
        {
            if (q.Text == "old")
            {
                started.TrySetResult();
                return oldSearch.Task;
            }
            return newSearch.Task;
        };
        var old = vm.SetQueryAsync(new("old"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var latest = vm.SetQueryAsync(new("latest"));
        newSearch.SetResult(Result("latest"));
        await latest;
        oldSearch.SetResult(Result("old"));
        await old;
        Assert.Equal("latest", vm.Items.Single().Id);
        var oldDetails = new TaskCompletionSource<GameDetails>();
        var entered = new TaskCompletionSource();
        fake.Detail = (id, _) =>
        {
            if (id == "old")
            {
                entered.TrySetResult();
                return oldDetails.Task;
            }
            return Task.FromResult(Detail(id));
        };
        var first = vm.NavigateAsync(WorkspacePage.Details, "old", Stay);
        await entered.Task;
        await vm.NavigateAsync(WorkspacePage.Details, "latest", Stay);
        oldDetails.SetResult(Detail("old"));
        await first;
        Assert.Equal("latest", vm.SelectedId);
        Assert.Equal("latest", vm.Draft!.Source.Id);
    }

    [Fact]
    public async Task WarningRemainsVisibleAfterProjectionRefreshAndIsNeverRetried()
    {
        var fake = new ControlledClient { SaveResult = new(ClientOutcome.CommittedWithWarning, "修改已经保存，但存在附加警告") };
        await using var vm = new WorkspaceViewModel(fake, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "a", Stay);
        vm.Draft!.Notes = "changed";
        await vm.SaveAsync();
        Assert.Equal(1, fake.SaveCalls);
        Assert.Equal(ClientOutcome.CommittedWithWarning, vm.Notice.Outcome);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task UiPreferencesPersistSeparatelyAndTemporaryQueryIsNotSavedFilter()
    {
        using var d = Oracle();
        using var p = new TransactionProfile(Input(d));
        var original = File.ReadAllBytes(p.Main);
        var store = new IsolatedUiPreferencesStore(new(p.Root));
        await using (var client = Client(p))
        {
            await using var vm = new WorkspaceViewModel(client, store);
            await vm.InitializeAsync();
            await vm.SetQueryAsync(new("temporary", Sort: "rating"));
            Assert.Empty(vm.SavedFilters);
            await vm.ChangeAppearanceAsync(NativeTheme.Dark, "list");
            await vm.SaveFilterAsync("周末");
            await vm.SetQueryAsync(new("different", Sort: "name"));
            Assert.Equal("temporary", vm.SavedFilters.Single().Query.Text);
        }
        var preferences = await store.LoadAsync(default);
        using (var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(p.Root, "native-ui.json"))))
            Assert.False(saved.RootElement.GetProperty("Preferences").TryGetProperty("Filters", out _));
        Assert.Equal(NativeTheme.Dark, preferences.Theme);
        Assert.Equal("list", preferences.Layout);
        Assert.Equal("name", preferences.Sort);
        Assert.Single(preferences.Filters);
        Assert.Equal(original, File.ReadAllBytes(p.Main));
        File.WriteAllText(Path.Combine(p.Root, "native-ui.json"), "{broken");
        await using var again = Client(p);
        await using var reopened = new WorkspaceViewModel(again, store);
        await reopened.InitializeAsync();
        await reopened.ChangeAppearanceAsync(NativeTheme.Light, "grid");
        Assert.Equal("{broken", File.ReadAllText(Path.Combine(p.Root, "native-ui.json")));
        Assert.True(reopened.IsLoaded);
    }

    [Fact]
    public async Task RefreshAfterCommandOnlyOwnsTheOpenDetail()
    {
        var client = new ControlledClient();
        int reads = 0;
        client.Detail = (id, _) =>
        {
            reads++;
            return Task.FromResult(Detail(id));
        };
        await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
        await vm.InitializeAsync();
        Task<ClientResult> Edit(string id) =>
            vm.ApplyLibraryChangeAsync(_ => Task.FromResult(new ClientResult(ClientOutcome.Committed, "")), id);

        await Edit("b");
        Assert.Null(vm.Draft);
        Assert.Equal(0, reads);
        await vm.NavigateAsync(WorkspacePage.Details, "a", Stay);
        var original = vm.Draft;
        await Edit("b");
        Assert.Same(original, vm.Draft);
        Assert.Equal("a", vm.SelectedId);
        Assert.Equal(1, reads);
        await Edit("a");
        Assert.Equal("a", vm.Draft!.Source.Id);
        Assert.NotSame(original, vm.Draft);
        Assert.Equal(2, reads);
        client.Detail = (_, _) => throw new IOException();
        Assert.True((await Edit("a")).IsCommitted);
        Assert.Equal(RefreshOutcome.Failed, vm.LastRefresh);
        Assert.Null(vm.Draft);
        Assert.Equal("a", vm.SelectedId);
        client.Detail = (id, _) => Task.FromResult(Detail(id));
        await vm.CancelAndReloadDetailsAsync();
        Assert.Equal("a", vm.Draft!.Source.Id);
    }

    [Fact]
    public async Task BusyObserverWaitsForTheAcceptedWriteAndOtherOperationsCannotBorrowItsReceipt()
    {
        var gate = new TaskCompletionSource<ClientResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var vm = new WorkspaceViewModel(new ControlledClient(), new MemoryPreferences());
        await vm.InitializeAsync();
        Task<bool>? leaving = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsSaving) && vm.IsSaving)
                leaving = vm.ResolveUnsavedAsync(Stay);
        };
        var accepted = vm.ApplyLibraryChangeAsync(_ => gate.Task);
        var pendingAtAdmission = leaving is { IsCompleted: false };
        var ran = false;
        var unrelated = vm.ApplyLibraryChangeAsync(_ =>
        {
            ran = true;
            return Task.FromResult(new ClientResult(ClientOutcome.Committed, "second"));
        });
        gate.SetResult(new(ClientOutcome.Committed, "first"));
        Assert.True((await accepted).IsCommitted);
        Assert.False(ran);
        Assert.False((await unrelated).IsCommitted);
        Assert.True(pendingAtAdmission);
        Assert.True(await leaving!);
    }

    [Fact]
    public async Task SaveDuringCloseAwaitsCommitAndKeepsWarning()
    {
        var release = new TaskCompletionSource<ClientResult>();
        var fake = new ControlledClient { SaveHandler = (_, _, _) => release.Task };
        await using var vm = new WorkspaceViewModel(fake, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "a", Stay);
        vm.Draft!.Notes = "save";
        var save = vm.SaveAsync();
        var close = vm.ResolveUnsavedAsync(Stay);
        Assert.False(close.IsCompleted);
        Assert.False(vm.CanEdit);
        release.SetResult(new(ClientOutcome.CommittedWithWarning, "已经保存，附加警告"));
        await save;
        Assert.True(await close);
        Assert.Equal(1, fake.SaveCalls);
    }

    [Fact]
    public async Task ThousandSelectedEntriesUseOneDurableReplacement()
    {
        using var d = Oracle();
        var template = Codec.Decode(Input(d))[0];
        var entries = Enumerable.Range(0, 1000).Select(i => template with
        {
            Id = "batch-" + i,
            Metadata = null,
            Installations = [],
            PreferredInstallationId = null
        }).ToImmutableArray();
        using var p = new TransactionProfile(Codec.Encode(entries, Clock));
        var writes = 0;
        await using var client = Client(p, new Probe((target, stage) =>
        {
            if (target == PersistenceTarget.Main && stage == PersistenceStage.AfterReplace) writes++;
            return Task.CompletedTask;
        }));
        await client.LoadAsync(default);
        Assert.True((await client.BatchAsync([.. entries.Select(e => e.Id)], new()
        {
            Status = new(true, "completed"),
            Favorite = new(true, true),
            AddTags = ["batch"]
        }, default)).IsCommitted);
        Assert.Equal(1, writes);
        Assert.All(Codec.Decode(File.ReadAllBytes(p.Main)), e =>
        {
            Assert.Equal("completed", e.Status);
            Assert.True(e.Favorite);
            Assert.Contains("batch", e.CustomTags);
        });
    }

    [Theory]
    [InlineData(ClientOutcome.Conflict)]
    [InlineData(ClientOutcome.ValidationFailure)]
    [InlineData(ClientOutcome.IoFailure)]
    [InlineData(ClientOutcome.Cancelled)]
    public async Task FailedSaveRetainsEditableDraft(ClientOutcome outcome)
    {
        var fake = new ControlledClient { SaveResult = new(outcome, "未提交") };
        await using var vm = new WorkspaceViewModel(fake, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "a", Stay);
        vm.Draft!.Notes = "keep draft";
        Assert.Equal(outcome, (await vm.SaveAsync()).Outcome);
        Assert.True(vm.IsDirty);
        Assert.Equal("keep draft", vm.Draft.Notes);
        Assert.True(vm.CanSave);
        Assert.False(await vm.ResolveUnsavedAsync(Stay));
        Assert.Equal(1, fake.SaveCalls);
    }

    [Fact]
    public async Task ClosingWaitsForBatchAndPreferenceQueueWithoutCancellingAcceptedWork()
    {
        var release = new TaskCompletionSource<ClientResult>();
        var fake = new ControlledClient { BatchHandler = (_, _, _) => release.Task };
        var store = new GatedPreferences();
        var vm = new WorkspaceViewModel(fake, store);
        await vm.InitializeAsync();
        var batch = vm.BatchAsync(["a"], new() { Favorite = new(true, true) });
        var close = vm.ResolveUnsavedAsync(Stay);
        Assert.False(close.IsCompleted);
        release.SetResult(new(ClientOutcome.Committed, "已保存"));
        await batch;
        Assert.True(await close);
        var first = vm.ChangeAppearanceAsync(NativeTheme.Dark, "list");
        await store.Entered.Task;
        var second = vm.ChangeAppearanceAsync(NativeTheme.Light, "grid");
        var dispose = vm.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        Assert.Equal(1, store.Calls);
        store.Release.SetResult();
        await Task.WhenAll(first, second, dispose);
        Assert.Equal(2, store.Calls);
        Assert.Equal(NativeTheme.Light, store.Value.Theme);
        Assert.False(store.SawCancellation);
    }

    private sealed class GatedPreferences : IUiPreferencesStore
    {
        public readonly TaskCompletionSource Entered = new(), Release = new();
        public int Calls;
        public bool SawCancellation;
        public ClientPreferences Value = new();

        public Task<ClientPreferences> LoadAsync(CancellationToken cancellation) => Task.FromResult(Value);

        public async Task SaveAsync(ClientPreferences preferences, CancellationToken cancellation)
        {
            Calls++;
            Entered.TrySetResult();
            await Release.Task;
            SawCancellation |= cancellation.IsCancellationRequested;
            Value = preferences;
        }
    }

    private sealed class Probe(Func<PersistenceTarget, PersistenceStage, Task> callback) : IPersistenceProbe
    {
        public Task ReachAsync(PersistenceTarget target, PersistenceStage stage) => callback(target, stage);
    }

    private sealed class MemoryPreferences : IUiPreferencesStore
    {
        public ClientPreferences Value = new();

        public Task<ClientPreferences> LoadAsync(CancellationToken cancellation) => Task.FromResult(Value);

        public Task SaveAsync(ClientPreferences preferences, CancellationToken cancellation)
        {
            Value = preferences;
            return Task.CompletedTask;
        }
    }

    private static GameDetails Detail(string id) => new(SessionTestRig.Entry(id, 0, 0) with
    {
        Name = id,
        Installations = [],
        PreferredInstallationId = null
    }, default);

    private static LibraryQueryResult Result(string id) =>
        new([new(id, id, "planned", null, false, "", 0, 0)], 1, [], []);

    private sealed class ControlledClient : IOfflineLibraryClient
    {
        public LibraryCapability CapabilityValue = new(true, true, "isolated");

        public LibraryCapability Capability => CapabilityValue;
        public Func<LibraryQuery, CancellationToken, Task<LibraryQueryResult>> Search = (_, _) =>
            Task.FromResult(Result("a"));
        public Func<string, CancellationToken, Task<GameDetails>> Detail = (id, _) =>
            Task.FromResult(OfflineClientTests.Detail(id));
        public ClientResult SaveResult = new(ClientOutcome.Committed, "已经保存");
        public Func<GameDetails, PersonalInput, CancellationToken, Task<ClientResult>>? SaveHandler;
        public Func<ImmutableArray<string>, BulkPersonalPatch, CancellationToken, Task<ClientResult>>? BatchHandler;
        public int SaveCalls;

        public Task<ClientResult> LoadAsync(CancellationToken cancellation) =>
            Task.FromResult(new ClientResult(ClientOutcome.Success, Capability.Message));

        public Task<LibraryQueryResult> QueryAsync(LibraryQuery query, CancellationToken cancellation) =>
            Search(query, cancellation);

        public Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation) => Detail(id, cancellation);

        public Task<ClientResult> SaveAsync(GameDetails details, PersonalInput input, CancellationToken cancellation)
        {
            SaveCalls++;
            return SaveHandler?.Invoke(details, input, cancellation) ?? Task.FromResult(SaveResult);
        }

        public Task<ClientResult> BatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch,
            CancellationToken cancellation) => BatchHandler?.Invoke(ids, patch, cancellation) ??
                Task.FromResult(SaveResult);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CancelledSyncNotificationCannotUndoAnAlreadySavedRating()
    {
        using var oracle = Oracle();
        using var profile = new TransactionProfile(Input(oracle));
        await using var client = Client(profile);
        await using var vm = new WorkspaceViewModel(client, new MemoryPreferences());
        await vm.InitializeAsync();
        await vm.NavigateAsync(WorkspacePage.Details, "entry-0", Stay);
        vm.Draft!.Rating = "8";
        vm.CollectionEdited += _ => throw new OperationCanceledException();

        var receipt = await vm.SaveAsync();

        Assert.Equal(8, (await client.DetailsAsync("entry-0", default)).Entry.PersonalRating);
        Assert.True(receipt.IsCommitted);
        Assert.Same(receipt, vm.PersistenceResult);
        Assert.False(vm.IsDirty);
        Assert.Equal(8, vm.Draft!.Source.Entry.PersonalRating);
        Assert.Equal(ClientOutcome.CommittedWithWarning, vm.Notice.Outcome);
        Assert.Contains("已经保存", vm.Notice.Message);
        Assert.DoesNotContain("未写入", vm.Notice.Message);
    }
}
