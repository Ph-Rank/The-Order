using System.Globalization;
using System.Text.Json;
using static TheOrder.Application.Playground.PlaygroundToolJson;
using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundWork;

namespace TheOrder.Application.Playground;

internal static class PlaygroundLibraryTools
{
    internal static string RecordSourceId(string workKey) => "record_" + Hash(workKey)[7..23];

    internal static string SearchLibrary(PlaygroundTurn turn, JsonElement args, out bool readLibrary)
    {
        readLibrary = false;
        string title = Argument(args, "query", 200, false).Trim();
        string tag = Argument(args, "tag", 160, false).Trim();
        string category = Argument(args, "category", 160, false).Trim();
        bool? favorite = null;
        if (args.TryGetProperty("favorite", out var value))
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Result("invalid_arguments");
            favorite = value.GetBoolean();
        }
        int limit = Count(args, "limit", 6, 10);
        if (title.Length == 0 && tag.Length == 0 && category.Length == 0 && favorite is null)
            return Result("invalid_arguments");
        turn.Activity("查找作品记录");
        if (turn.ReadLibrary() is not { } library) return Result("unknown");
        readLibrary = true;
        var entries = library.Entries.Where(e => (favorite is null || e.Favorite == favorite)
            && (tag.Length == 0 || e.CustomTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            && (category.Length == 0 || e.Categories.Contains(category, StringComparer.OrdinalIgnoreCase)));
        if (title.Length > 0)
        {
            var score = ScoreFor([title]);
            entries = entries.Select(e => (Entry: e, Score: Aliases(e).Select(score).DefaultIfEmpty(0).Max()))
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Select(x => x.Entry);
        }
        var found = entries.Take(limit).Select(e => Record(turn, e)).ToArray();
        return Result(found.Length == 0 ? "empty" : "ok", found);
    }

    internal static object Record(PlaygroundTurn turn, LibraryEntry e, bool register = true)
    {
        string workKey = WorkKeyFor(e);
        string source = RecordSourceId(workKey);
        if (register)
            turn.LocalSource(new(source, PlaygroundSourceKind.LocalRecord, "作品记录 · " + Redacted(e.Name, 160))
            { TargetId = e.Id, WorkKey = workKey, At = turn.Now, Quote = "当前书架状态与个人记录；未从时长推断剧情进度。" });
        return new
        {
            sourceId = source,
            workKey,
            entryId = e.Id,
            title = Redacted(e.Name, 160),
            catalogId = e.Metadata?.Id,
            status = e.Status,
            statusLabel = GameProgress.Label(e.Status),
            statusNotice = e.Status switch
            {
                "planned" => "planned 是兼容保留值，界面为“未设置”，不表示用户计划游玩。",
                "completed" => "“玩过”不证明已通关、全路线或 CG 回收完成；没有用户明确进度时，剧情进度仍未知。",
                _ => "书架状态不代表剧情进度；以用户明确填写的进度为准。"
            },
            personalRating = e.PersonalRating,
            recordedPlaySeconds = e.TotalPlaySeconds == 0 && !e.HasRecordedSessions() && e.ManualPlaytime.IsEmpty
                ? (long?)null
                : e.EffectivePlaySeconds,
            playtimeNotice = "累计记录时长，包含人工调整；不代表剧情进度。",
            e.LastPlayedAt,
            storyProgress = turn.Options.Spoiler is PlaygroundSpoilerMode.Progress or
                PlaygroundSpoilerMode.Full
                ? turn.Options.WorkProgress.GetValueOrDefault(workKey) : null,
            progressSource = (turn.Options.Spoiler is PlaygroundSpoilerMode.Progress or
                PlaygroundSpoilerMode.Full)
                && turn.Options.WorkProgress.ContainsKey(workKey) ? "用户在本会话明确填写" : "未知",
            observedAt = turn.Now
        };
    }

    internal static DateTimeOffset? Date(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
        ? value
        : null;

    internal static string History(PlaygroundTurn turn, JsonElement args, out bool containsPlayData)
    {
        containsPlayData = false;
        turn.Activity("读取游玩历史");
        var from = Date(Argument(args, "from", 100));
        var to = Date(Argument(args, "to", 100));
        if (from is null || to is null || to <= from || to - from > TimeSpan.FromDays(3660))
            return Result("invalid_arguments", notice: "请提供有效 UTC 范围，最长十年。");
        int offset = args.TryGetProperty("offset", out var o) && o.TryGetInt32(out int number) ? number : 0;
        if (offset is < 0 or > 5000) return Result("invalid_arguments");
        var snapshot = turn.ReadLibrary();
        if (snapshot is null) return Result("unknown");
        int limit = Count(args, "limit", 8, 10);
        var sessions = snapshot.Entries.SelectMany(e =>
            e.RecordedSessions.Select(s => (Entry: e, Session: s, Start: Date(s.StartedAt), End: Date(s.EndedAt))))
            .Where(x => x.Start is not null && x.End is not null && x.Start < to && x.End > from)
            .OrderByDescending(x => x.Start).Skip(offset).Take(limit + 1).ToArray();
        var data = sessions.Take(limit).Select(x => new
        {
            work = Record(turn, x.Entry),
            sessionId = x.Session.Id,
            startedAt = x.Start,
            endedAt = x.End,
            totalSessionSeconds = x.Session.Seconds,
            secondsWithinRange = x.Start >= from && x.End <= to ? (long?)x.Session.Seconds : null,
            partialRange = x.Start < from || x.End > to
        }).ToArray();
        var adjustments = snapshot.Entries
            .SelectMany(e => e.ManualPlaytime.Where(m => !m.Undone).Select(m => (Entry: e, Time: m)))
            .Where(x => Date(x.Time.Date) >= from && Date(x.Time.Date) < to).Take(20).Select(x => new
            {
                entryId = x.Entry.Id,
                date = x.Time.Date,
                seconds = x.Time.Seconds,
                kind = "manual_correction",
                notice = "按日期记录的人工修正，不是精确起止的游戏会话。"
            }).ToArray();
        containsPlayData = true;
        return Result(data.Length == 0 && adjustments.Length == 0 ? "empty" : "ok", new
        {
            sessions = data,
            manualAdjustments = adjustments,
            nextOffset = sessions.Length > limit ? (int?)(offset + limit) : null,
            from,
            to,
            timeZone = "UTC"
        });
    }

    internal static string RecentPlay(PlaygroundTurn turn, JsonElement args, out bool containsPlayData)
    {
        containsPlayData = false;
        turn.Activity("读取最近游玩");
        var recent = turn.ReadLibrary();
        if (recent is null) return Result("unknown", notice: "书架尚未就绪。");
        containsPlayData = true;
        var current = turn.ActiveSession;
        turn.EnsureCurrent();
        var rows = recent.Entries.Where(e => e.LastPlayedAt is not null ||
            e.HasRecordedSessions() || e.Id == current?.GameId)
            .OrderByDescending(e => e.Id == current?.GameId).ThenByDescending(e => Date(e.LastPlayedAt))
            .Take(Count(args, "limit", 6, 10)).Select(e => Record(turn, e)).ToArray();
        return Result(rows.Length == 0 ? "empty" : "ok", new
        {
            scope = "recent_play_sample",
            libraryEntryCount = recent.Entries.Length,
            returnedCount = rows.Length,
            observedAt = turn.Now,
            current = current is null ? null : new
            {
                current.GameId,
                status = Bounded(current.Status, 100),
                confirmedSeconds = Math.Max(0, current.ConfirmedSeconds),
                current.ObservedAt,
                storyProgress = (string?)null
            },
            works = rows
        });
    }

    internal static string GetWork(PlaygroundTurn turn, JsonElement args, out bool containsPlayData)
    {
        turn.Activity("读取作品记录");
        string key = Argument(args, "work_key", 1024);
        var work = FindWork(turn.ReadLibrary(), key);
        containsPlayData = turn.LibrarySnapshot is not null;
        return work is null ? Result("unknown_work") : Result("ok", new
        {
            record = Record(turn, work),
            personal = new
            {
                work.Favorite,
                ratingAspects = work.RatingAspects is { IsValid: true } aspects ? aspects : null,
                categories = work.Categories.Take(20).Select(x => Redacted(x, 160)),
                customTags = work.CustomTags.Take(20).Select(x => Redacted(x, 160)),
                categoryCount = work.Categories.Length,
                customTagCount = work.CustomTags.Length
            },
            notes = Redacted(work.Notes),
            notesNotice = "仅为当前笔记；没有常规编辑历史，原始表达时间未知。",
            notesReadAt = turn.Now,
            metadata = work.Metadata is not { } m ? null : new
            {
                m.Id,
                title = Bounded(m.Title, 240),
                originalTitle = Bounded(m.OriginalTitle, 240),
                aliases = m.Aliases.Take(20).Select(x => Bounded(x, 160)),
                developers = m.Developers.Take(10),
                m.ReleaseDate,
                m.FetchedAt,
                references = m.References.Take(20).Select(x => new { x.Source, x.Id }),
                description = Redacted(m.Description, 2000)
            }
        });
    }
}
