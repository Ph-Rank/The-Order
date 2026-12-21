using System.Diagnostics;
using TheOrder.Application;
using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Performance;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using Xunit;

namespace TheOrder.Tests;

[Collection("Native profile resource")]
public sealed class PerformanceHardeningTests
{
    [Fact]
    public async Task DuplicateDecodeIsSharedEvenWhenResultCannotFitMemoryCache()
    {
        var codec = new GateCodec();
        await using var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new(MemoryBytes: 0));
        var work = Enumerable.Range(0, 40).Select(_ => pipe.LoadAsync(new("same"), 64, default)).ToArray();
        await codec.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        codec.Release.TrySetResult();
        Assert.All(await Task.WhenAll(work), r => Assert.NotNull(r.Pixels));
        Assert.Equal(1, codec.Calls);
        Assert.Equal(39, pipe.Metrics.Coalesced);
    }

    [Fact]
    public async Task OneCancelledWaiterCannotCancelAnotherConsumer()
    {
        var codec = new GateCodec();
        await using var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new());
        using var cancelled = new CancellationTokenSource();
        var first = pipe.LoadAsync(new("same"), 64, cancelled.Token);
        var second = pipe.LoadAsync(new("same"), 64, default);
        await codec.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelled.Cancel();
        Assert.Equal("cancelled", (await first).Status);
        codec.Release.TrySetResult();
        Assert.NotNull((await second).Pixels);
        Assert.Equal(1, codec.Calls);
    }

    [Fact]
    public async Task CancelledLastWaiterDrainsDecoderAndDisposalIsAwaitableByEveryCaller()
    {
        var codec = new GateCodec();
        var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new());
        using var cancel = new CancellationTokenSource();
        var first = pipe.LoadAsync(new("cancel"), 64, cancel.Token);
        await codec.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        Assert.Equal("cancelled", (await first).Status);
        await Task.WhenAll(pipe.DisposeAsync().AsTask(), pipe.DisposeAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, pipe.Metrics.ActiveDecodes);
        Assert.Equal(0, pipe.Metrics.Outstanding);
        Assert.Equal(0, pipe.Metrics.CachedBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    public async Task NewConsumersRenewAbandonedWorkWithoutReceivingTheOldCancellation(int rounds)
    {
        for (int i = 0; i < rounds; i++) await RenewAbandonedWorkOnceAsync();
    }

    private static async Task RenewAbandonedWorkOnceAsync()
    {
        var codec = new RenewalCodec();
        await using var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new(MemoryBytes: 0));
        using var firstCancellation = new CancellationTokenSource();
        var first = pipe.LoadAsync(new("renew"), 64, firstCancellation.Token);
        try
        {
            await codec.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            firstCancellation.Cancel();
            Assert.Equal("cancelled", (await first).Status);
            // The abandoned decoder has not drained yet, as can happen during view recycling.
            var fresh = Enumerable.Range(0, 20).Select(_ => pipe.LoadAsync(new("renew"), 64, default)).ToArray();
            Assert.InRange(pipe.Metrics.PendingWaiters, 1, 256);
            codec.FirstRelease.TrySetResult();
            await codec.SecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Keep the renewed decoder gated until all twenty overlapping consumers joined it.
            var joined = Stopwatch.StartNew();
            while (pipe.Metrics.Coalesced < 39 && joined.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(1);
            Assert.Equal(39, pipe.Metrics.Coalesced);
            codec.SecondRelease.TrySetResult();
            Assert.All(await Task.WhenAll(fresh).WaitAsync(TimeSpan.FromSeconds(5)), r => Assert.NotNull(r.Pixels));
            Assert.Equal(2, codec.Calls);
            Assert.Equal(21, pipe.Metrics.Requests);
            Assert.Equal(0, pipe.Metrics.PendingWaiters);
            Assert.Equal(0, pipe.Metrics.Outstanding);
        }
        finally
        {
            codec.FirstRelease.TrySetResult();
            codec.SecondRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task RenewingConsumerCanCancelWhileAbandonedDecoderDrains()
    {
        var codec = new RenewalCodec();
        var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new());
        using var firstCancellation = new CancellationTokenSource();
        using var freshCancellation = new CancellationTokenSource();
        try
        {
            var first = pipe.LoadAsync(new("renew-cancel"), 64, firstCancellation.Token);
            await codec.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            firstCancellation.Cancel();
            await first;
            var fresh = pipe.LoadAsync(new("renew-cancel"), 64, freshCancellation.Token);
            freshCancellation.Cancel();
            Assert.Equal("cancelled", (await fresh.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            Assert.Equal(0, pipe.Metrics.PendingWaiters);
            codec.FirstRelease.TrySetResult();
            await pipe.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, codec.Calls);
            Assert.Equal(0, pipe.Metrics.Outstanding);
            Assert.Equal(0, pipe.Metrics.ActiveDecodes);
        }
        finally
        {
            codec.FirstRelease.TrySetResult();
            codec.SecondRelease.TrySetResult();
            await pipe.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FloodHasBoundedPendingOperationsAndNoUnobservedDecoderBacklog(bool duplicate)
    {
        var codec = new GateCodec();
        await using var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new(PendingRequests: 8));
        var work = Enumerable.Range(0, 600)
            .Select(i => pipe.LoadAsync(new("flood-" + (duplicate ? 0 : i)), 64, default))
            .ToArray();
        Assert.InRange(pipe.Metrics.PendingOperations, 1, 8);
        Assert.True(pipe.Metrics.Rejected >= 592);
        Assert.InRange(pipe.Metrics.PendingWaiters, 1, 8);
        codec.Release.TrySetResult();
        await Task.WhenAll(work);
        Assert.Equal(0, pipe.Metrics.Outstanding);
        Assert.InRange(codec.Calls, 1, 8);
        Assert.Equal(0, pipe.Metrics.PendingWaiters);
    }

    [Fact]
    public async Task TinyImagesRespectItemBudgetAndHotHitsDoNotDecodeAgain()
    {
        var codec = new GateCodec();
        codec.Release.TrySetResult();
        await using var pipe = new ImagePipeline(new Source(), codec, new NoDisk(), new(MemoryItems: 3));
        for (int i = 0; i < 20; i++) await pipe.LoadAsync(new("tiny-" + i), 16, default);
        Assert.Equal(3, pipe.Metrics.CachedItems);
        int calls = codec.Calls;
        for (int i = 0; i < 100; i++)
            Assert.Equal("memory", (await pipe.LoadAsync(new("tiny-19"), 16, default)).Status);
        Assert.Equal(calls, codec.Calls);
    }

    [Fact]
    public async Task OnlyOneGeneratorCanClaimAProfileAndItsReceiptCannotBeReplaced()
    {
        using var fixture = new ProfileFixture();
        File.WriteAllText(Path.Combine(fixture.Parent, "dataset.json"), "{}");
        using var start = new ManualResetEventSlim();
        var writers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return Record.Exception(() => { Program.Generate(fixture.Root, 3, 0, fixture.Parent); });
        })).ToArray();
        start.Set();
        var errors = await Task.WhenAll(writers);
        Assert.Single(errors, error => error is null);
        Assert.IsAssignableFrom<IOException>(Assert.Single(errors, error => error is not null));
        var before = fixture.Hashes();
        // The same entry count with a different session history used to replace the provenance receipt.
        Assert.Throws<IOException>(() => Program.Generate(fixture.Root, 3, 9, fixture.Parent));
        Assert.Equal(before, fixture.Hashes());
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(5000)]
    [InlineData(10000)]
    public void DatasetsAreDiverseDeterministicAndRetainInstallationsAndAccounting(int count)
    {
        var entries = Program.Dataset(count);
        Assert.Equal(count, entries.Select(e => e.Id).Distinct().Count());
        Assert.Equal(count, entries.Select(ImageAddress.For).Distinct().Count());
        Assert.True(entries.Select(e => e.Sessions.Length).Distinct().Count() > 1);
        Assert.Contains(entries, e => e.Installations.Length == 0);
        var codec = new NativeLibraryCodec();
        var bytes = codec.Encode(entries, Program.Date);
        var actual = codec.Decode(bytes);
        Assert.Equal(bytes, codec.Encode(Program.Dataset(count), Program.Date));
        Assert.All(actual, e =>
        {
            Assert.Equal(e.Sessions.Sum(s => s.Seconds), e.TotalPlaySeconds);
            foreach (var install in e.Installations)
                Assert.Equal(install.Folder, install.WorkingDirectory);
        });
    }

    [Fact]
    public void PercentileRetainsOutliersAndUsesNearestRank()
    {
        Assert.Equal(100, Program.Percentile([1, 2, 3, 4, 100], .95));
        Assert.Equal(3, Program.Percentile([1, 2, 3, 4, 100], .5));
    }

    [Theory]
    [InlineData(1d, 256)]
    [InlineData(1.5d, 384)]
    [InlineData(2d, 512)]
    public async Task DpiThumbnailDensityUsesBoundedActualDecoder(double scale, int expected)
    {
        int edge = ThumbnailSizing.Edge(160, 240, scale);
        Assert.Equal(expected, edge);
        var raster = await new WindowsRasterCodec().DecodeAsync(await ImagePipelineTests.Png(600, 900), edge, default);
        Assert.Equal(expected, Math.Max(raster.Width, raster.Height));
        Assert.Equal(raster.Width * raster.Height * 4, raster.Bgra.Length);
    }

    [Fact]
    public void SizeBucketsRemainStableAndBoundPathologicalLayoutDimensions()
    {
        Assert.Equal(ThumbnailSizing.Edge(160, 240, 1), ThumbnailSizing.Edge(161, 241, 1));
        Assert.Equal(1600, ThumbnailSizing.Edge(10000, 10000, 2));
        Assert.Equal(64, ThumbnailSizing.Edge(double.NaN, 10, 1));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    [InlineData("isolation")]
    public async Task UnavailableDerivedCacheDoesNotRetryOrPreventValidImage(string kind)
    {
        var disk = new FailingDisk(kind);
        var codec = new GateCodec();
        codec.Release.TrySetResult();
        await using var pipe = new ImagePipeline(new Source(), codec, disk, new(MemoryBytes: 0));
        for (int i = 0; i < 30; i++)
            Assert.NotNull((await pipe.LoadAsync(new("cache-error-" + i), 64, default)).Pixels);
        Assert.Equal(30, disk.Reads);
        Assert.Equal(30, disk.Writes);
        Assert.Equal(30, codec.Calls);
        Assert.Equal(0, pipe.Metrics.Outstanding);
        Assert.Equal(0, pipe.Metrics.PendingWaiters);
    }

    [Fact]
    public async Task ActualCachePathBlockedByOrdinaryFileRemainsBoundedAndDoesNotLoseImage()
    {
        using var profile = new TransactionProfile();
        var path = Path.Combine(profile.Root, "native-thumbnails-v1");
        File.WriteAllText(path, "synthetic cache obstruction");
        var codec = new GateCodec();
        codec.Release.TrySetResult();
        await using var pipe = new ImagePipeline(new Source(), codec, new IsolatedThumbnailCache(new(profile.Root)),
            new(MemoryBytes: 0));
        for (int i = 0; i < 30; i++)
            Assert.NotNull((await pipe.LoadAsync(new(new string('A', 64)), 64, default)).Pixels);
        Assert.Equal("synthetic cache obstruction", File.ReadAllText(path));
        Assert.Equal(30, codec.Calls);
        Assert.Equal(0, pipe.Metrics.Outstanding);
        Assert.Equal(0, pipe.Metrics.PendingWaiters);
    }

    private sealed class FailingDisk(string kind) : IThumbnailDiskCache
    {
        public int Reads, Writes;

        private Exception Failure() => kind switch
        {
            "access" => new UnauthorizedAccessException(),
            "isolation" => new DataIsolationException("synthetic"),
            _ => new IOException()
        };

        public Task<RasterPixels?> ReadAsync(string key, CancellationToken cancellation)
        {
            Reads++;
            return Task.FromException<RasterPixels?>(Failure());
        }

        public Task WriteAsync(string key, RasterPixels pixels, long maximumBytes, CancellationToken cancellation)
        {
            Writes++;
            return Task.FromException(Failure());
        }
    }

    [Fact]
    public async Task WicToleratedHeaderOnlyPngIsRejectedBeforeItCanBecomeAPersonalCover()
    {
        // First 64 bytes of our original Pillow fixture: WIC accepts this incomplete IDAT.
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAWAAAAH4CAIAAAD7NqA1AAATFUlEQVR4nO3de5CdZX3A8feEk6BACNdQDdGiRA==");
        await Assert.ThrowsAsync<InvalidDataException>(() => new WindowsRasterCodec().DecodeAsync(bytes, 256, default));
        using var profile = new TransactionProfile();
        string file = Path.Combine(profile.Root, "truncated.png");
        await File.WriteAllBytesAsync(file, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new WindowsRasterCodec().NormalizePhotoAsync(file, default));
    }

    private sealed class Source : IImageSourceProvider
    {
        public Task<byte[]?> ReadAsync(ImageAddress key, CancellationToken cancellation) =>
            Task.FromResult<byte[]?>([1]);
    }

    private sealed class NoDisk : IThumbnailDiskCache
    {
        public Task<RasterPixels?> ReadAsync(string key, CancellationToken cancellation) =>
            Task.FromResult<RasterPixels?>(null);

        public Task WriteAsync(string key, RasterPixels pixels, long maximumBytes, CancellationToken cancellation) =>
            Task.CompletedTask;
    }

    private sealed class GateCodec : IRasterCodec
    {
        public int Calls;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RasterPixels> DecodeAsync(ReadOnlyMemory<byte> encoded, int edge,
            CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellation);
            return new(16, 16, new byte[1024]);
        }

        public Task<LocalCover> NormalizePhotoAsync(string path, CancellationToken cancellation) =>
            throw new NotSupportedException();
    }

    private sealed class RenewalCodec : IRasterCodec
    {
        public int Calls;
        public readonly TaskCompletionSource FirstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            FirstRelease = new(TaskCreationOptions.RunContinuationsAsynchronously),
            SecondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
                SecondRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RasterPixels> DecodeAsync(ReadOnlyMemory<byte> encoded, int edge,
            CancellationToken cancellation)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                FirstEntered.TrySetResult();
                await FirstRelease.Task;
            }
            else
            {
                SecondEntered.TrySetResult();
                await SecondRelease.Task.WaitAsync(cancellation);
            }
            return new(16, 16, new byte[1024]);
        }

        public Task<LocalCover> NormalizePhotoAsync(string path, CancellationToken cancellation) =>
            throw new NotSupportedException();
    }
}
