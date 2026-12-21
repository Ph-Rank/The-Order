using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed record StatisticsGameOption(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class StatisticsViewModel : ObservableState, IDisposable
{
    private readonly Func<StatisticsRequest, CancellationToken, Task<StatisticsDashboard>>? build;
    private readonly Func<DateOnly> today;
    private readonly TimeZoneInfo zone;
    private readonly PageRequest pending = new();
    private StatisticsDashboardBuilder? history;
    private LibrarySnapshot? source;
    private DateOnly? sourceDay;

    public StatisticsViewModel(Func<StatisticsRequest, CancellationToken, Task<StatisticsDashboard>>? build = null,
        Func<DateOnly>? today = null, TimeZoneInfo? zone = null)
    {
        this.build = build;
        this.today = today ?? (() => DateOnly.FromDateTime(DateTime.Today));
        this.zone = zone ?? TimeZoneInfo.Local;
    }

    public StatisticsPeriod Period { get; private set; } = StatisticsPeriod.Last30Days;
    public string? GameId { get; private set; }
    public ImmutableArray<StatisticsGameOption> GameOptions { get; private set; } = [new(null, UiText.Get("全部作品"))];
    public StatisticsDashboard? Data { get; private set; }
    public bool Busy => pending.Pending;
    public string? Error { get; private set; }

    public Task RefreshAsync(LibrarySnapshot? snapshot, bool force = false)
    {
        if (pending.Closed) return Task.CompletedTask;
        var day = today();
        if (!force && ReferenceEquals(source, snapshot) && sourceDay == day && (Busy || Data is not null) &&
            Error is null)
            return Task.CompletedTask;
        StatisticsDashboard? result = null;
        var ledger = ReferenceEquals(source, snapshot) ? history : null;
        return pending.RunAsync(async token =>
        {
            // Bind the request before a selection change can synchronously open a newer snapshot.
            Error = snapshot is null ? "书架尚未读取完成。" : null;
            sourceDay = day;
            if (!ReferenceEquals(source, snapshot))
            {
                history = null;
                source = snapshot;
                bool reset = GameId is not null && snapshot?.Find(GameId) is null;
                if (reset) GameId = null;
                GameOptions = [new(null, UiText.Get("全部作品")),
                    .. (snapshot?.Entries ?? []).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => new StatisticsGameOption(x.Id, x.Name))];
                Changed(nameof(GameOptions));
                if (reset) Changed(nameof(GameId));
            }
            if (snapshot is null) return;
            Changed(nameof(Busy));
            Changed(nameof(Error));
            token.ThrowIfCancellationRequested();
            var request = new StatisticsRequest(snapshot.Entries, Period, day, zone, GameId);
            result = build is not null ? await build(request, token) : await Task.Run(() =>
            {
                ledger ??= new(snapshot.Entries, zone, token);
                return ledger.Project(request.Period, day, request.GameId, token);
            }, token);
        }, failure =>
        {
            if (failure is null)
            {
                Data = result;
                history = ledger;
            }
            else if (failure is not OperationCanceledException) Error = "统计暂时无法读取，已有结果已保留。请重试。";
            Notify();
        });
    }

    public Task SelectPeriodAsync(StatisticsPeriod period)
    {
        if (!Enum.IsDefined(period)) throw new ArgumentOutOfRangeException(nameof(period));
        if (pending.Closed || Period == period) return Task.CompletedTask;
        Period = period;
        var update = RefreshAsync(source, true);
        Changed(nameof(Period));
        return update;
    }

    public Task SelectGameAsync(string? id)
    {
        if (id is not null && source?.Find(id) is null) return Task.CompletedTask;
        if (pending.Closed || GameId == id) return Task.CompletedTask;
        GameId = id;
        var update = RefreshAsync(source, true);
        Changed(nameof(GameId));
        return update;
    }

    public void Leave()
    {
        if (pending.Closed) return;
        history = null;
        if (Busy) sourceDay = null;
        pending.Cancel();
        Changed(nameof(Busy));
    }

    private void Notify()
    {
        Changed(nameof(Data));
        Changed(nameof(Busy));
        Changed(nameof(Error));
    }

    public void Dispose()
    {
        pending.Cancel(close: true);
        history = null;
    }
}
