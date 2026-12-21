namespace TheOrder.Platform.Windows;

// Byte offsets for the fields the desktop process owns or reads. The renderers
// also publish layout diagnostics, so unused offsets here are NOT free space.

// GuideProtocol.hpp — guide::Header
internal static class GuideHeader
{
    public const int Magic = 0, Version = 4;
    public const int Sequence = 8, Length = 12;
    public const int Visible = 16, RendererPulse = 24, HostPulse = 32;
    public const int Pid = 40, Status = 44, Created = 48;
    public const int Command = 56, Argument = 60, Graph = 72, Hotkey = 76;
    public const int Selected = 84, Opacity = 88, FontSize = 92, FlowZoom = 108;
    public const int OwnerPid = 112, ReaderAck = 116;
    public const int GuideChannel = 144, SourceFlags = 148, Channel = 176, EverOpened = 180;
    public const int ScrollY = 200, LightTheme = 212, Dpi = 216;
    public const int VisibleStage = 240, ReadingFirst = 244, LayoutMode = 248;
}

// GuideChat.hpp — guide::chat::Header
internal static class ChatHeader
{
    public const int Magic = 0, Version = 4;
    public const int Sequence = 8, Length = 12;
    public const int Request = 16, Ack = 20, Command = 24, Argument = 28, InputLength = 32;
    public const int Focus = 40, Capture = 44, CaptureRequest = 48, CaptureAck = 52;
    public const int CaptureStatus = 56, Width = 60, Height = 64, PixelLength = 68;
    public const int DraftSequence = 80, DraftLength = 84, CapturedAt = 88;
    public const int Pid = 96, Created = 104, Owner = 112, CaptureWriter = 128;
}

internal enum GuideRequest { None = 0, SelectGuide = 1, ChangeChannel = 2, SelectFile = 3, OpenPage = 4, TurnPage = 5 }

internal enum ChatRequest { None = 0, Send = 1, Stop = 2, Model = 3, Effort = 4, Search = 5, Spoiler = 6 }
