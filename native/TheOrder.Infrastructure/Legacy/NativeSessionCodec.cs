using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

internal sealed class UnsupportedSessionSchemaException : Exception;

internal static class NativeSessionCodec
{
    internal static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(NativeSession))
            {
                var computed = info.Properties.FirstOrDefault(p => p.Name == "isTerminal");
                if (computed is not null) info.Properties.Remove(computed);
                var minimum = info.Properties.FirstOrDefault(p => p.Name == "awaitingRecordingMinimum");
                if (minimum is not null) minimum.ShouldSerialize = (_, value) => value is true;
            }
            // Keep legacy v1 bytes readable by the old strict reader. Domain records
            // remain serialization-independent; new overrides are emitted only in v2.
            if (info.Type == typeof(LaunchCompatibility))
            {
                var auxiliaries = info.Properties.FirstOrDefault(p => p.Name == "auxiliaries");
                if (auxiliaries is not null) auxiliaries.ShouldSerialize = (_, value) => value is not null;
            }
        });
        return new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = resolver,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false), LegacyJson.Utf16 }
        };
    }

    private static readonly HashSet<string> Fields = ["version", "gameId", "installationId",
        "startedAtUtc", "createdObservedAtUtc", "endedAtUtc",
        "accountingCutoffAtUtc", "accumulated100ns", "lifecycle", "reason", "userPaused", "revision",
            "writerOwner", "recovery", "recoveryToken", "awaitingRecordingMinimum"];

    internal static NativeSession Read(JsonElement value, long seconds)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("native session 必须为对象。");
        if (value.EnumerateObject().Select(p => p.Name).Distinct().Count() != value.EnumerateObject().Count())
            throw new InvalidDataException("重复的 native session 字段。");
        if (!value.TryGetProperty("version", out var v) || !v.TryGetInt32(out var version))
            throw new InvalidDataException("缺少 session version。");
        if (version != 1 || value.EnumerateObject().Any(p => !Fields.Contains(p.Name)))
            throw new UnsupportedSessionSchemaException();
        FutureEnum<SessionLifecycle>(value, "lifecycle");
        FutureEnum<SessionReason>(value, "reason");
        if (value.TryGetProperty("recovery", out var recovery) && recovery.ValueKind == JsonValueKind.Object
            && recovery.EnumerateObject().Any(p => p.Name is not ("count" or "lastAttemptId")))
            throw new UnsupportedSessionSchemaException();
        try
        {
            var native = value.Deserialize<NativeSession>(Options) ?? throw new InvalidDataException("空 session。");
            native.Validate();
            if (native.Accumulated100ns / NativeSession.TicksPerSecond != seconds ||
                native.IsTerminal && native.AwaitingRecordingMinimum)
                throw new InvalidDataException("Session accounted marker 不一致。");
            return native;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Session v1 字段无效或缺失。", e);
        }
    }

    private static void FutureEnum<T>(JsonElement value, string name) where T : struct, Enum
    {
        if (!value.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null) return;
        if (e.ValueKind == JsonValueKind.String
            && (!Enum.TryParse<T>(e.GetString(), false, out var parsed) || !Enum.IsDefined(parsed)))
            throw new UnsupportedSessionSchemaException();
    }

    // Only validated, provisional checkpoints may be excluded from the recorded total.
    // In future documents keep just those markers needed to interpret the fallback totals.
    internal static LibraryEntry Restore(LibraryEntry entry, JsonElement game, bool readOnly)
    {
        ImmutableArray<PlaySession>.Builder? sessions = null;
        var index = -1;
        long recordedSeconds = 0;
        foreach (var session in game.GetProperty("sessions").EnumerateArray())
        {
            var legacySession = entry.Sessions[++index];
            NativeSession? native = null;
            if (session.TryGetProperty("native", out var marker))
            {
                try
                {
                    native = Read(marker, session.GetProperty("seconds").GetInt64());
                }
                catch (UnsupportedSessionSchemaException) when (readOnly) { }
            }
            if (native?.AwaitingRecordingMinimum != true) recordedSeconds += legacySession.Seconds;
            if (native is null || readOnly && !native.AwaitingRecordingMinimum) continue;
            sessions ??= entry.Sessions.ToBuilder();
            sessions[index] = legacySession with { Native = native };
        }
        if (recordedSeconds > entry.TotalPlaySeconds)
            throw new InvalidDataException("已记录的会话时长超过书架累计游玩时长。原文件未修改。");
        return sessions is null ? entry : entry with { Sessions = sessions.MoveToImmutable() };
    }

    internal static void ValidateBindings(ImmutableArray<LibraryEntry>.Builder entries)
    {
        var nativeIds = new Dictionary<string, NativeSession>(StringComparer.Ordinal);
        foreach (var entry in entries)
            foreach (var session in entry.Sessions)
            {
                if (session.Native is not { } value) continue;
                if (!Guid.TryParseExact(session.Id, "D", out _) || !value.IsTerminal && value.GameId != entry.Id)
                    throw new InvalidDataException("原生 session binding 无效。");
                // Historical aliases can contain the same terminal invocation before an explicit merge.
                if (nativeIds.TryGetValue(session.Id, out var previous) && (!value.IsTerminal || previous != value))
                    throw new InvalidDataException("冲突的 native SessionId。");
                nativeIds[session.Id] = value;
            }
    }

    internal static void ValidateForWrite(LibraryEntry e)
    {
        foreach (var session in e.Sessions)
        {
            if (session.Native is not { } marker) continue;
            marker.Validate();
            if (marker.Accumulated100ns / NativeSession.TicksPerSecond != session.Seconds)
                throw new InvalidDataException("Session marker 不一致。");
        }
    }
}
