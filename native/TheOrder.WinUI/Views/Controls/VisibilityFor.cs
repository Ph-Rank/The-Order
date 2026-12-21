namespace TheOrder.WinUI.Views;

public static class VisibilityFor
{
    public static Visibility When(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Image(ImageAddress? image) => When(image is not null);
    public static Visibility Text(string? text) => When(!string.IsNullOrWhiteSpace(text));
}
