using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;

namespace TheOrder.WinUI.Views;

internal static class Keyboard
{
    public static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
