using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TheOrder.Presentation;

public abstract class ObservableState : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs AllProperties = new(string.Empty);
    private static readonly PropertyChangedEventArgs UnspecifiedProperty = new(null);

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this,
        property is null ? UnspecifiedProperty : property.Length == 0 ? AllProperties : new(property));

    // A binding may collapse the section or switch the source synchronously.
    protected void NotifyReading(CancellationToken token)
    {
        Changed(null);
        token.ThrowIfCancellationRequested();
    }

    protected void NotifyAll() => PropertyChanged?.Invoke(this, AllProperties);

    protected static PropertyChangedEventArgs[] NotificationGroup(params string[] properties) =>
        Array.ConvertAll(properties, name => new PropertyChangedEventArgs(name));

    protected void NotifyGroup(PropertyChangedEventArgs[] changes)
    {
        foreach (var change in changes) PropertyChanged?.Invoke(this, change);
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Changed(property);
        return true;
    }
}
