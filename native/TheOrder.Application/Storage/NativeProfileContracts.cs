namespace TheOrder.Application;

public enum NativeProfileKind { Development, Test, Production, Beta }

public sealed class NativeProfileException(string code) : InvalidOperationException(code)
{
    public string Code { get; } = code;
}

public sealed class DataIsolationException(string message) : Exception(message);

public enum NativeTheme { System, Light, Dark }
