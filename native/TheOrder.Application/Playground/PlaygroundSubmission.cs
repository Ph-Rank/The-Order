namespace TheOrder.Application.Playground;

// One receipt per send or retry. Admission is independent of response success and of UI navigation.
public sealed class PlaygroundSubmission
{
    private volatile bool accepted;

    public bool Accepted => accepted;

    internal void Accept() => accepted = true;
}
