using Microsoft.UI.Xaml.Markup;
using TheOrder.Application;

namespace TheOrder.WinUI.Localization;

// The application chooses the language before constructing any page.
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class LocalizedExtension : MarkupExtension
{
    public string Key { get; set; } = "";
    protected override object ProvideValue() => UiText.Get(Key);
}
