using TheOrder.Application;
using System.Text.Json;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI;

// Explicit Test fixture data; never evaluated by the ordinary application path.
internal sealed record PerformancePlateauEntry(string Id, int SourceIndex, int QueryIndex, int Ordinal, string Language, int LengthBand, string Title);
internal sealed record PerformancePlateauPlan(int Version, string Profile, int Size, string LibrarySha256, PerformancePlateauEntry[] Entries)
{
    private static PerformancePlateauPlan? loaded;
    internal static PerformancePlateauPlan Load()
    {
        if (Program.Profile?.Manifest.ProfileKind != NativeProfileKind.Test
            || Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PLATEAU") != "1")
            throw new InvalidOperationException("Explicit Test plateau fixture required");
        if (loaded is not null) return loaded;
        string path = Path.GetFullPath(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PLATEAU_PLAN") ?? throw new InvalidOperationException("Frozen plan required"));
        if (!path.Contains(Path.DirectorySeparatorChar + ".artifacts" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || new FileInfo(path).Length > 2 * 1024 * 1024) throw new InvalidOperationException("Bounded artifact plan required");
        var plan = JsonSerializer.Deserialize<PerformancePlateauPlan>(File.ReadAllBytes(path)) ?? throw new InvalidOperationException("Invalid plan");
        if (plan.Version != 1 || plan.Size != 384 || plan.Entries.Length != plan.Size
            || plan.Entries.Select(x => x.Id).Distinct().Count() != plan.Size
            || !string.Equals(Path.GetFullPath(plan.Profile), Path.GetFullPath(Program.Profile.Root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Plan/profile/working-set mismatch");
        loaded = plan; return plan;
    }
}


