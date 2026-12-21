namespace TheOrder.Application;

public enum MaterialMode { Auto, Advanced, Standard, Opaque }

// Keep the exact strings on disk, including legacy Opaque. Windows policy can still
// suppress a requested effect; neither profile kind nor diagnostic flags select a mode.
public sealed record MaterialPreference(string Mode = nameof(MaterialMode.Standard))
{
    public MaterialMode? Selection() => Mode switch
    {
        nameof(MaterialMode.Auto) => MaterialMode.Auto,
        nameof(MaterialMode.Advanced) => MaterialMode.Advanced,
        nameof(MaterialMode.Standard) or nameof(MaterialMode.Opaque) => MaterialMode.Standard,
        _ => null
    };
}
