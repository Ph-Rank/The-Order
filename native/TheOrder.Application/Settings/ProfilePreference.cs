namespace TheOrder.Application;

// Optional profile components keep their own file, defaults and repair policy.
public sealed record PreferenceRead<T>(T Preference, string? Warning = null, bool ReadOnly = false);

public interface IPreferenceStore<T>
{
    Task<PreferenceRead<T>> LoadAsync(CancellationToken cancellation = default);

    Task SaveAsync(T preference, CancellationToken cancellation = default);
}
