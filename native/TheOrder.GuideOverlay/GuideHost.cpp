#include "GuideFlowCanvas.hpp"
#include "GuideLocalReader.hpp"
#include "GuidePresentation.hpp"
#include "GuideWindowCapture.hpp"
#include <objidl.h>
#include <gdiplus.h>
#include <detours.h>
#include <shellapi.h>
#include <windowsx.h>
#include <atomic>
#include <memory>
#include <imm.h>
#pragma comment(lib, "imm32.lib")
#pragma comment(lib, "gdiplus.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")

static guide::Connection connection{guide::PixelOrder::Bgra};
static guide::chat::Connection gameChat;
static guide::chat::Canvas chatCanvas;
static std::future<void> captureJob;
static HWND chatInputHost = nullptr, chatEdit = nullptr;
static WNDPROC chatEditOriginal = nullptr;
static HFONT chatFont = nullptr;
static HBRUSH chatEditBrush = nullptr;
static bool syncingEdit = false;

static bool chatVisible() {
    return connection.header && connection.header->channel == 3;
}

static DWORD targetPid = 0;
static HWND gameWindow = nullptr, overlayWindow = nullptr;
static guide::presentation::Surface presentation;
static guide::presentation::ReaderMargins readerMargins;
static guide::presentation::ParkedCursor parkedCursor;
// Only the window thread changes the rendering target. The input thread uses these snapshots.
static std::atomic<HWND> inputGameWindow{}, presentationWindow{}, inputEditorWindow{};
static bool captureExcluded = false;
static constexpr int hotkeyId = 701, readingKeyBase = hotkeyId + 6;
static int key = 0;
static ULONGLONG nextKeyAttempt = 0;
static bool interactive = false;
static HANDLE keyboardThread = nullptr;
static DWORD keyboardThreadId = 0;
static HANDLE keyboardReady = nullptr;
static volatile LONG keyboardState = 0;
static bool consumedKeys[256]{};

static std::wstring wide(const std::string& value) {
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), int(value.size()), nullptr, 0);
    std::wstring result(count, L'\0');
    if (count)
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), int(value.size()), result.data(), count);
    return result;
}

static int inject(DWORD pid, LONG64 stamp, const std::wstring& path) {
    HANDLE process = OpenProcess(
        PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, FALSE, pid);
    if (!process) return 10;
    if (guide::creation(process) != stamp) {
        CloseHandle(process);
        return 11;
    }
    BOOL replaced = FALSE;
    int size = WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, path.c_str(), -1, nullptr, 0, nullptr, &replaced);
    std::string name(size, '\0');
    WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, path.c_str(), -1, name.data(), size, nullptr, &replaced);
    if (replaced || GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) {
        CloseHandle(process);
        return 12;
    }
    const char* dlls[] = {name.c_str()};
    // This helper is invoked only before the owned initial thread is resumed.
    BOOL ok = DetourUpdateProcessWithDll(process, dlls, 1);
    DWORD error = GetLastError();
    CloseHandle(process);
    return ok ? 0 : int(error ? error : 13);
}

static bool gameCandidate(HWND window) {
    DWORD pid = 0;
    GetWindowThreadProcessId(window, &pid);
    return pid == targetPid && guide::presentation::gameRoot(window) && guide::presentation::available(window);
}

static BOOL CALLBACK findWindow(HWND window, LPARAM) {
    if (!gameCandidate(window)) return TRUE;
    gameWindow = window;
    return FALSE;
}

static void bindGameWindow(HWND foreground) {
    const bool current = gameCandidate(gameWindow);
    const HWND root = GetAncestor(foreground, GA_ROOT);
    // A disabled owner still anchors the reader while a modal window is open.
    if ((!current || IsWindowEnabled(gameWindow)) && gameCandidate(root))
        gameWindow = root;
    else if (!current) {
        gameWindow = nullptr;
        EnumWindows(findWindow, 0);
    }
    inputGameWindow.store(gameWindow);
}

static bool front(HWND foreground = GetForegroundWindow()) {
    using guide::presentation::onSurface;
    const HWND source = inputGameWindow.load();
    if (!foreground || !IsWindowEnabled(source)) return false;
    return onSurface(source, foreground) || onSurface(overlayWindow, foreground) ||
           onSurface(inputEditorWindow.load(), foreground) || onSurface(presentationWindow.load(), foreground);
}

static RECT targetBounds() {
    if (presentation.window) return guide::presentation::readingBounds(presentation);
    return guide::presentation::windowBounds(gameWindow);
}

// Only the owned foreground game/reader consumes input. The dedicated hook
// thread posts a message; it never renders, reads documents, or logs key input.
static LRESULT CALLBACK keyboardInput(int code, WPARAM message, LPARAM value) {
    auto* h = connection.header;
    if (code != HC_ACTION || !h) return CallNextHookEx(nullptr, code, message, value);
    const auto* keyData = reinterpret_cast<const KBDLLHOOKSTRUCT*>(value);
    const DWORD keyCode = keyData->vkCode;
    if (keyCode > 255) return CallNextHookEx(nullptr, code, message, value);
    bool up = message == WM_KEYUP || message == WM_SYSKEYUP,
         down = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
    if (up && consumedKeys[keyCode]) {
        consumedKeys[keyCode] = false;
        return 1;
    }
    if (!down) return CallNextHookEx(nullptr, code, message, value);
    if (h->visible && h->channel == 3 && gameChat.h && gameChat.h->focus)
        return CallNextHookEx(nullptr, code, message, value);
    if (consumedKeys[keyCode]) return 1;
    int action = -1;
    const UINT modifiers = guide::activeModifiers();
    if (keyCode == DWORD(guide::shortcutKey(h->hotkey)) && guide::shortcutMatches(h->hotkey, modifiers) &&
        h->status != 2)
        action = hotkeyId;
    if (h->visible && h->channel != 3 && modifiers == 0) {
        for (int i = 0; i < int(guide::reading::keys.size()); ++i)
            if (keyCode == DWORD(guide::reading::keys[i])) action = readingKeyBase + i;
    }
    if (action < 0 || !connection.live() || !front()) return CallNextHookEx(nullptr, code, message, value);
    consumedKeys[keyCode] = true;
    PostMessageW(overlayWindow, WM_HOTKEY, WPARAM(action), 0);
    return 1;
}

static LRESULT CALLBACK wheelInput(int code, WPARAM message, LPARAM value) {
    if (code == HC_ACTION && message == WM_MOUSEWHEEL && connection.header && connection.header->visible &&
        front() && IsWindowVisible(overlayWindow)) {
        const auto* mouse = reinterpret_cast<const MSLLHOOKSTRUCT*>(value);
        if (WindowFromPoint(mouse->pt) == overlayWindow &&
            PostMessageW(overlayWindow, WM_MOUSEWHEEL, MAKEWPARAM(0, HIWORD(mouse->mouseData)),
                         MAKELPARAM(mouse->pt.x, mouse->pt.y)))
            return 1;
    }
    return CallNextHookEx(nullptr, code, message, value);
}

static DWORD WINAPI keyboardLoop(LPVOID) {
    MSG message{};
    PeekMessageW(&message, nullptr, WM_USER, WM_USER, PM_NOREMOVE);
    HHOOK keys = SetWindowsHookExW(WH_KEYBOARD_LL, keyboardInput, GetModuleHandleW(nullptr), 0);
    HHOOK wheel = SetWindowsHookExW(WH_MOUSE_LL, wheelInput, GetModuleHandleW(nullptr), 0);
    InterlockedExchange(&keyboardState, keys ? 1 : -1);
    SetEvent(keyboardReady);
    if (keys || wheel)
        while (GetMessageW(&message, nullptr, 0, 0) > 0) {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    if (keys) UnhookWindowsHookEx(keys);
    if (wheel) UnhookWindowsHookEx(wheel);
    return 0;
}

static void requestPaint() {
    if (gameWindow) RedrawWindow(gameWindow, nullptr, nullptr, RDW_INVALIDATE);
}

static Gdiplus::RectF drawText(Gdiplus::Graphics& graphics, const std::wstring& value, float x, float y,
                               float width, float size, Gdiplus::Color color, bool bold = false,
                               const wchar_t* family = L"Microsoft YaHei UI") {
    Gdiplus::Font font(family, size, bold ? Gdiplus::FontStyleBold : Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::SolidBrush brush(color);
    Gdiplus::RectF box(x, y, width, 10000), measured;
    Gdiplus::StringFormat format;
    format.SetTrimming(Gdiplus::StringTrimmingNone);
    graphics.MeasureString(value.c_str(), -1, &font, box, &format, &measured);
    graphics.DrawString(value.c_str(), -1, &font, box, &format, &brush);
    return measured;
}

static void rounded(Gdiplus::Graphics& graphics, Gdiplus::Brush& brush, float x, float y, float width, float height,
                    float radius) {
    Gdiplus::GraphicsPath path;
    float diameter = radius * 2;
    path.AddArc(x, y, diameter, diameter, 180, 90);
    path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
    path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
    path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
    path.CloseFigure();
    graphics.FillPath(&brush, &path);
}

enum class ReaderAction {
    Close,
    Route,
    Mode,
    ToggleOriginal,
    Step,
    NextSource = 6,
    ChangeRoute,
    Chapter
};

struct Hit {
    RECT box;
    ReaderAction action;
    int argument;
};

static std::vector<Hit> hits;
static float currentScale = 1;

// Scrolling is local to a pane. Hiding its hit area keeps the user's reading position.
struct ScrollPane {
    RECT box{};
    float scroll = 0, maximum = 0;

    void move(float delta) { scroll = std::clamp(scroll + delta, 0.f, maximum); }

    void setMaximum(float pixels) {
        maximum = std::max(0.f, pixels);
        scroll = std::clamp(scroll, 0.f, maximum);
    }

    void hide() {
        box = {};
        maximum = 0;
    }
};

struct RoutePosition {
    ScrollPane body, sidebar, index;
    float savedReading = 0, savedOverview = 0;
    int route = -1, step = -1, preserveFirst = -1;
    LONG revision = -1;
    bool dragging = false;
    bool showOriginal = false;
    guide::reading::Rows rows;

    void bind(int nextRoute, LONG nextRevision) {
        if (route == nextRoute && revision == nextRevision) return;
        body.scroll = savedReading = savedOverview = 0;
        index.scroll = 0;
        step = preserveFirst = -1;
        route = nextRoute;
        revision = nextRevision;
    }

    void hide() {
        sidebar.hide();
        index.hide();
        body.hide();
    }

    void changeMode(guide::Header& h, LONG graph) {
        if (h.graph == graph) return;
        if (h.graph)
            savedOverview = body.scroll;
        else
            savedReading = body.scroll;
        h.graph = graph;
        body.scroll = graph ? savedOverview : savedReading;
    }

    void revealStep(int selected, const std::vector<float>& offsets, float height) {
        if (offsets.size() < 2) return;
        if (step != selected) {
            if (step < 0 || offsets[selected] < body.scroll || offsets[selected + 1] > body.scroll + height)
                body.scroll = offsets[selected];
            step = selected;
        }
        if (preserveFirst >= 0) {
            body.scroll = offsets[std::min(preserveFirst, int(offsets.size()) - 2)];
            preserveFirst = -1;
        }
    }

    ScrollPane& at(POINT point) {
        if (PtInRect(&sidebar.box, point)) return sidebar;
        if (PtInRect(&index.box, point)) return index;
        return body;
    }
};

static RoutePosition reader;

struct PaintStamp {
    LONG revision = -1, route = -1, step = -1, graph = -1, selected = -1, channel = -1, light = -1, dpi = 0;
    RECT target{};
    LONG chat = -1, draft = -1, editor = -1;
    ULONGLONG caret = 0;

    bool changed(const guide::Header& h) const {
        if (revision != connection.document.revision || route != h.route || step != h.step || graph != h.graph ||
            selected != h.selected || channel != h.channel || light != h.lightTheme || dpi != h.dpi)
            return true;
        if (!chatVisible()) return false;
        if (chat != gameChat.revision()) return true;
        const auto* input = gameChat.h;
        return input && (draft != input->draftSequence || editor != input->editorSequence ||
                         (input->focus && caret != GetTickCount64() / 500));
    }
};

static PaintStamp painted;

static float textHeight(Gdiplus::Graphics& g, const std::string& value, float width, float size,
                        const wchar_t* family = L"Microsoft YaHei UI") {
    Gdiplus::Font font(family, size, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::RectF result, box(0, 0, width, 100000);
    auto label = wide(value);
    g.MeasureString(label.c_str(), -1, &font, box, nullptr, &result);
    return result.Height;
}

static void hit(float x, float y, float w, float h, ReaderAction action, int argument, const RECT* clip = nullptr) {
    RECT rect{LONG(x), LONG(y), LONG(x + w), LONG(y + h)};
    if (clip) {
        RECT clipped{};
        if (!IntersectRect(&clipped, &rect, clip)) return;
        rect = clipped;
    }
    hits.push_back({rect, action, argument});
}

static void tab(Gdiplus::Graphics& g, const wchar_t* label, float x, float y, float width, float scale, int page,
                bool active, float height = 0) {
    if (!height) height = 26 * scale;
    const bool light = connection.header && connection.header->lightTheme;
    const auto ink = light ? Gdiplus::Color(255, 43, 46, 51) : Gdiplus::Color(255, 233, 236, 241);
    const auto muted = light ? Gdiplus::Color(255, 102, 108, 118) : Gdiplus::Color(255, 164, 172, 186);
    Gdiplus::Font font(L"Microsoft YaHei UI", 13.f * scale, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::StringFormat format(Gdiplus::StringFormat::GenericTypographic());
    format.SetFormatFlags(format.GetFormatFlags() | Gdiplus::StringFormatFlagsNoWrap);
    Gdiplus::RectF measured;
    g.MeasureString(label, -1, &font, Gdiplus::PointF(0, 0), &format, &measured);
    const float labelX = x + (width - measured.Width) / 2;
    Gdiplus::SolidBrush brush(active ? ink : muted);
    g.DrawString(label, -1, &font, Gdiplus::PointF(labelX, y + (height - measured.Height) / 2), &format, &brush);
    if (active) {
        Gdiplus::SolidBrush accent(light ? Gdiplus::Color(255, 0, 95, 184) : Gdiplus::Color(255, 103, 204, 255));
        rounded(g, accent, x + width / 2 - 9 * scale, y + height - 3 * scale, 18 * scale, 2.5f * scale, scale);
    }
    hit(x, y, width, height, ReaderAction::Mode, page);
}

static guide::flow::State flowState;
static guide::local::State localState;

struct FlowGdiPainter {
    Gdiplus::Graphics& g;
    std::vector<Gdiplus::GraphicsState> clips;

    // Hundreds of labels can share a handful of font sizes within one frame.
    struct FontEntry {
        float size;
        bool bold;
        std::unique_ptr<Gdiplus::Font> font;
    };

    std::vector<FontEntry> fonts;

    const Gdiplus::Font& labelFont(float size, bool bold) {
        for (const auto& item : fonts)
            if (item.size == size && item.bold == bold) return *item.font;
        fonts.push_back({size, bold,
                         std::make_unique<Gdiplus::Font>(L"Microsoft YaHei UI", size,
                                                         bold ? Gdiplus::FontStyleBold : Gdiplus::FontStyleRegular,
                                                         Gdiplus::UnitPixel)});
        return *fonts.back().font;
    }

    static Gdiplus::Color color(guide::flow::Color c) {
        return Gdiplus::Color(BYTE(c.a), BYTE(c.r), BYTE(c.g), BYTE(c.b));
    }

    void box(guide::flow::Rect r, guide::flow::Color fill, guide::flow::Color stroke, float radius,
             float thickness = 1) {
        const float margin = 2 + thickness;
        if (!g.IsVisible(r.x - margin, r.y - margin, r.w + margin * 2, r.h + margin * 2)) return;
        Gdiplus::SolidBrush brush(color(fill));
        rounded(g, brush, r.x, r.y, r.w, r.h, std::min(radius, std::min(r.w, r.h) / 2));
        Gdiplus::Pen pen(color(stroke), thickness);
        Gdiplus::GraphicsPath path;
        float d = std::min(radius, std::min(r.w, r.h) / 2) * 2;
        path.AddArc(r.x, r.y, d, d, 180, 90);
        path.AddArc(r.x + r.w - d, r.y, d, d, 270, 90);
        path.AddArc(r.x + r.w - d, r.y + r.h - d, d, d, 0, 90);
        path.AddArc(r.x, r.y + r.h - d, d, d, 90, 90);
        path.CloseFigure();
        g.DrawPath(&pen, &path);
    }

    void line(guide::Point a, guide::Point b, guide::flow::Color c, float width) {
        Gdiplus::Pen pen(color(c), width);
        g.DrawLine(&pen, a.x, a.y, b.x, b.y);
    }

    void polyline(const std::vector<guide::Point>& points, guide::flow::Color c, float width) {
        if (points.size() < 2) return;
        std::vector<Gdiplus::PointF> vertices;
        vertices.reserve(points.size());
        for (auto p : points)
            vertices.emplace_back(p.x, p.y);
        Gdiplus::Pen pen(color(c), width);
        pen.SetLineJoin(Gdiplus::LineJoinRound);
        pen.SetStartCap(Gdiplus::LineCapRound);
        pen.SetEndCap(Gdiplus::LineCapRound);
        g.DrawLines(&pen, vertices.data(), int(vertices.size()));
    }

    void polygon(const std::vector<guide::Point>& points, guide::flow::Color fill, guide::flow::Color stroke,
                 float thickness = 1) {
        std::vector<Gdiplus::PointF> vertices;
        for (auto p : points)
            vertices.emplace_back(p.x, p.y);
        Gdiplus::SolidBrush brush(color(fill));
        Gdiplus::Pen pen(color(stroke), thickness);
        g.FillPolygon(&brush, vertices.data(), int(vertices.size()));
        g.DrawPolygon(&pen, vertices.data(), int(vertices.size()));
    }

    void text(const std::string& value, guide::flow::Rect r, float size, guide::flow::Color c, bool center,
              bool strong = false) {
        if (r.w < 4 || r.h < 4 || !g.IsVisible(r.x - 2, r.y - 2, r.w + 4, r.h + 4)) return;
        const auto& font = labelFont(size, strong);
        Gdiplus::StringFormat format;
        format.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);
        format.SetTrimming(Gdiplus::StringTrimmingEllipsisCharacter);
        format.SetAlignment(center ? Gdiplus::StringAlignmentCenter : Gdiplus::StringAlignmentNear);
        format.SetLineAlignment(Gdiplus::StringAlignmentCenter);
        Gdiplus::SolidBrush brush(color(c));
        auto label = wide(value);
        g.DrawString(label.c_str(), -1, &font, Gdiplus::RectF(r.x + 4, r.y, r.w - 8, r.h), &format, &brush);
    }

    void clip(guide::flow::Rect r) {
        clips.push_back(g.Save());
        g.SetClip(Gdiplus::RectF(r.x, r.y, r.w, r.h));
    }

    void unclip() {
        g.Restore(clips.back());
        clips.pop_back();
    }

    float paragraph(const std::string& value, float x, float y, float width, float size, guide::flow::Color c,
                    bool strong, bool draw) {
        const auto& font = labelFont(size, strong);
        Gdiplus::StringFormat format;
        format.SetFormatFlags(Gdiplus::StringFormatFlagsMeasureTrailingSpaces);
        auto label = wide(value);
        Gdiplus::RectF measured;
        g.MeasureString(label.c_str(), -1, &font, Gdiplus::RectF(x, y, width, 100000), &format, &measured);
        float height = std::max(size * 1.5f, measured.Height);
        if (draw) {
            Gdiplus::SolidBrush brush(color(c));
            g.DrawString(label.c_str(), -1, &font, Gdiplus::RectF(x, y, width, height + size), &format, &brush);
        }
        return height;
    }

    static int chatFontStyle(int style) {
        return (style & guide::chat::bold ? Gdiplus::FontStyleBold : 0) |
               (style & guide::chat::italic ? Gdiplus::FontStyleItalic : 0);
    }

    static void chatFormat(Gdiplus::StringFormat& format) {
        format.SetFormatFlags(format.GetFormatFlags() | Gdiplus::StringFormatFlagsNoWrap |
                              Gdiplus::StringFormatFlagsMeasureTrailingSpaces);
    }

    float measureChatRun(std::string_view value, float size, int style) {
        const auto label = wide(std::string(value));
        Gdiplus::Font font(style & guide::chat::code ? L"Consolas" : L"Microsoft YaHei UI", size,
                           chatFontStyle(style), Gdiplus::UnitPixel);
        Gdiplus::StringFormat format(Gdiplus::StringFormat::GenericTypographic());
        chatFormat(format);
        Gdiplus::RectF measured;
        g.MeasureString(label.c_str(), int(label.size()), &font, Gdiplus::PointF(0, 0), &format, &measured);
        return measured.Width;
    }

    void drawChatRun(std::string_view value, float x, float y, float size, guide::flow::Color textColor,
                     int style) {
        const auto label = wide(std::string(value));
        Gdiplus::Font font(style & guide::chat::code ? L"Consolas" : L"Microsoft YaHei UI", size,
                           chatFontStyle(style), Gdiplus::UnitPixel);
        Gdiplus::StringFormat format(Gdiplus::StringFormat::GenericTypographic());
        chatFormat(format);
        Gdiplus::SolidBrush brush(color(textColor));
        g.DrawString(label.c_str(), int(label.size()), &font, Gdiplus::PointF(x, y), &format, &brush);
    }

    void draft(const std::string& value, guide::flow::Rect r, float size, guide::flow::Color c,
               const guide::chat::Header& h) {
        // Measure and draw with the same font/width on the output surface. The
        // hidden source editor's line wrapping need not match the scaled UI.
        auto label = wide(value);
        auto index = [&](LONG byte) {
            return int(wide(value.substr(0, size_t(std::clamp(byte, 0L, LONG(value.size()))))).size());
        };
        int caret = std::clamp(index(h.caret), 0, int(label.size())), a = index(h.selectionStart),
            b = index(h.selectionEnd);
        if (a > b) std::swap(a, b);
        const bool active = h.focus != 0;
        std::wstring probe = label + L"\x200a";
        Gdiplus::Font font(L"Microsoft YaHei UI", size, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
        Gdiplus::StringFormat format;
        format.SetFormatFlags(Gdiplus::StringFormatFlagsMeasureTrailingSpaces);
        Gdiplus::RectF layout(r.x, r.y, r.w, 100000), at;
        Gdiplus::Region cursor;
        bool after = caret > 0 && caret < int(label.size()) && label[size_t(caret)] == L'\n';
        int mark = after ? caret - 1 : caret;
        Gdiplus::CharacterRange range(mark, 1);
        format.SetMeasurableCharacterRanges(1, &range);
        if (g.MeasureCharacterRanges(probe.c_str(), int(probe.size()), &font, layout, &format, 1, &cursor) ==
            Gdiplus::Ok)
            cursor.GetBounds(&at, &g);
        if (at.Height <= 0) at = {r.x, r.y, 0, size * 1.5f};
        float dy = std::max(0.f, at.Y + at.Height - r.y - r.h);
        auto saved = g.Save();
        g.SetClip(Gdiplus::RectF(r.x, r.y, r.w, r.h), Gdiplus::CombineModeIntersect);
        g.TranslateTransform(0, -dy);
        if (active && a != b) {
            Gdiplus::Region selection;
            Gdiplus::CharacterRange selected(a, b - a);
            format.SetMeasurableCharacterRanges(1, &selected);
            if (g.MeasureCharacterRanges(probe.c_str(), int(probe.size()), &font, layout, &format, 1, &selection) ==
                Gdiplus::Ok) {
                Gdiplus::SolidBrush highlight(Gdiplus::Color(90, 87, 150, 204));
                g.FillRegion(&highlight, &selection);
            }
        }
        Gdiplus::SolidBrush ink(color(c));
        g.DrawString(label.c_str(), int(label.size()), &font, layout, &format, &ink);
        if (active && GetTickCount64() / 500 % 2 == 0) {
            Gdiplus::Pen pen(color(c), std::max(1.f, size / 15));
            float x = after ? at.GetRight() : at.X;
            g.DrawLine(&pen, x, at.Y, x, at.GetBottom());
        }
        g.Restore(saved);
    }

    void image(guide::flow::Rect r, const guide::Reading& page) {
        // GDI+ borrows the page for this draw. Never hold a Bitmap across GdiplusShutdown.
        Gdiplus::Bitmap bitmap(page.width, page.height, page.width * 4, PixelFormat32bppARGB,
                               const_cast<BYTE*>(page.pixels.data()));
        g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
        g.DrawImage(&bitmap, Gdiplus::RectF(r.x, r.y, r.w, r.h));
    }
};

static bool localVisible() {
    return connection.header && (connection.header->channel == 1 || connection.header->channel == 2);
}

static bool flowVisible() {
    return connection.header && connection.header->channel == 0 && connection.header->graph &&
           !connection.document.flow.nodes.empty();
}

static void readFlow() {
    if (!flowState.openSelection(*connection.header)) return;
    reader.step = -1;
    reader.body.scroll = 0;
}

// Keep one top-down PARGB surface only while the companion is visible.
// A drag or a burst of wheel input must not allocate a full new DIB per event.
struct ReaderSurface {
    HDC dc{};
    HBITMAP bitmap{};
    HGDIOBJ previous{};
    void* pixels{};
    int width{}, height{};

    void reset() {
        if (previous) SelectObject(dc, previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
        dc = nullptr;
        bitmap = nullptr;
        previous = nullptr;
        pixels = nullptr;
        width = height = 0;
    }

    ~ReaderSurface() { reset(); }

    bool prepare(int w, int h) {
        if (w == width && h == height) return true;
        reset();
        BITMAPINFO info{};
        info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = w;
        info.bmiHeader.biHeight = -h;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = BI_RGB;
        dc = CreateCompatibleDC(nullptr);
        if (dc) bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
        if (bitmap && pixels) previous = SelectObject(dc, bitmap);
        if (!previous) {
            reset();
            return false;
        }
        width = w;
        height = h;
        return true;
    }
};

static ReaderSurface readerSurface;
static constexpr UINT repaintReader = WM_APP + 1, presentationInterval = 100;
static bool paintPending = false;
static ULONGLONG lastPresentationCheck = 0;

// A paint only borrows the current document. Navigation survives via RoutePosition.
struct RoutePanel {
    Gdiplus::Graphics& g;
    Gdiplus::Pen& divider;
    guide::Header* h;
    const guide::Document& document;
    const guide::reading::Layout& layout;
    RoutePosition& position;
    const bool graph, light;
    const Gdiplus::Color ink, muted, accent;

    const int routeIndex = document.routeIndex(h->route);
    const bool compact = layout.compact;
    const guide::reading::Style type = guide::reading::style(compact);
    const float x = layout.readerX, w = layout.readerWidth, s = layout.scale;
    const float rowWidth = w - 8 * s;

    void draw() {
        position.bind(routeIndex, document.revision);
        drawSidebar();
        const float top = drawHeading();
        if (routeIndex >= 0) drawBody(document.routes[routeIndex], top);
    }

    void button(const std::string& label, float left, float top, float width, float height, ReaderAction action,
                int argument = 0) {
        const auto colors = guide::flow::readerColors(light);
        const bool selected = action == ReaderAction::ToggleOriginal && position.showOriginal;
        const guide::flow::Rect box{left, top, width, height};
        FlowGdiPainter painter{g};
        painter.box(box, selected ? colors.selected : colors.control, colors.border, 5 * s);
        painter.text(label, box, (compact ? 12.f : 13.f) * s, selected ? colors.accent : colors.ink, true);
        hit(left, top, width, height, action, argument);
    }

    void highlight(float left, float top, float width, float height) {
        Gdiplus::SolidBrush tint(FlowGdiPainter::color(guide::flow::readerColors(light).selected));
        rounded(g, tint, left, top, width, height, 6 * s);
        Gdiplus::SolidBrush mark(accent);
        rounded(g, mark, left, top + height / 2 - 8 * s, 3 * s, 16 * s, 1.5f * s);
    }

    void drawSidebar() {
        if (layout.sidebar <= 0) {
            position.sidebar.hide();
            return;
        }
        const float left = layout.inset, width = layout.sidebar;
        drawText(g, L"路线目录", left, layout.contentTop, width, 13 * s, muted);
        position.sidebar.box = {LONG(left), LONG(layout.contentTop + 30 * s), LONG(left + width),
                                LONG(layout.contentBottom)};
        float y = float(position.sidebar.box.top) - position.sidebar.scroll;
        g.SetClip(Gdiplus::RectF(left, float(position.sidebar.box.top), width,
                                 float(position.sidebar.box.bottom - position.sidebar.box.top)));
        for (int i = 0; i < int(document.routes.size()); ++i) {
            const auto& route = document.routes[i];
            const std::string meta = route.to + " · " + std::to_string(guide::reading::stepCount(route)) + "步";
            const float row = textHeight(g, guide::reading::routeName(route), width - 42 * s, 17 * s, L"SimSun") +
                              textHeight(g, meta, width - 42 * s, 12 * s) + 20 * s;
            if (y + row > position.sidebar.box.top && y < position.sidebar.box.bottom) {
                if (i == routeIndex) highlight(left, y, width, row);
                drawText(g, std::to_wstring(i + 1), left + 9 * s, y + 10 * s, 22 * s, 11 * s, muted, false,
                         L"Consolas");
                float at = y + 8 * s;
                at += drawText(g, wide(guide::reading::routeName(route)), left + 34 * s, at, width - 42 * s, 17 * s,
                               i == routeIndex ? accent : ink, false, L"SimSun")
                          .Height +
                      4 * s;
                drawText(g, wide(meta), left + 34 * s, at, width - 42 * s, 12 * s, muted);
                hit(left, y, width, row, ReaderAction::Route, i, &position.sidebar.box);
            }
            y += row + 4 * s;
        }
        g.ResetClip();
        position.sidebar.setMaximum(y + position.sidebar.scroll - position.sidebar.box.bottom);
    }

    float drawHeading() {
        float y = layout.contentTop;
        if (document.sources.size() > 1) {
            button("切换攻略来源", x, y, w, (compact ? 24.f : 28.f) * s, ReaderAction::NextSource);
            y += (compact ? 28.f : 36.f) * s;
        }
        if (!compact && layout.sidebar == 0 && !graph) {
            button("下一路线", x, y, w, 28 * s, ReaderAction::ChangeRoute, 1);
            y += 36 * s;
        }
        if (compact)
            y = compactHeading(y);
        else if (graph) {
            drawText(g, L"攻略结构", x, y, w, 12 * s, muted);
            y += 22 * s;
            y += drawText(g, L"路线概览", x, y, w, 23 * s, ink, false, L"SimSun").Height + 8 * s;
            y += drawText(g,
                          std::to_wstring(document.routes.size()) + L" 条路线段 · " +
                              std::to_wstring(guide::reading::stepCount(document)) + L" 个步骤",
                          x, y, w, 13 * s, muted)
                     .Height +
                 8 * s;
        } else if (routeIndex >= 0) {
            const auto& route = document.routes[routeIndex];
            drawText(g,
                     L"路线 " + std::to_wstring(routeIndex + 1) + L" / " + std::to_wstring(document.routes.size()),
                     x, y, w, 12 * s, muted);
            y += 22 * s;
            y +=
                drawText(g, wide(guide::reading::routeName(route)), x, y, w, 23 * s, ink, false, L"SimSun").Height +
                8 * s;
            y += drawText(g, wide(route.from + "  →  " + route.to), x, y, w, 13 * s, muted).Height + 8 * s;
            if (auto note = guide::reading::routeNote(route))
                y += drawText(g, wide("说明：" + *note), x, y, w, 13 * s, muted).Height + 8 * s;
        }
        tab(g, document.flow.nodes.empty() ? L"路线概览" : L"流程图", x, y, 80 * s, s, 1, graph);
        tab(g, L"连续阅读", x + 96 * s, y, 96 * s, s, 0, !graph);
        if (!graph)
            button(position.showOriginal ? "✓ 原文对照" : "原文对照", x + w - 116 * s, y, 116 * s, 30 * s,
                   ReaderAction::ToggleOriginal);
        else
            drawText(g, L"原文对照", x + w - 106 * s, y + 5 * s, 96 * s, (compact ? 12.f : 15.f) * s,
                     Gdiplus::Color(100, muted.GetR(), muted.GetG(), muted.GetB()));
        y += (compact ? 30.f : 39.f) * s;
        if (!document.status.empty())
            y += drawText(g, wide(document.status), x, y, w, 18 * s, accent).Height + 8 * s;
        return y;
    }

    float compactHeading(float y) {
        if (graph) {
            drawText(g, L"路线概览", x, y, 90 * s, 17 * s, ink, false, L"SimSun");
            drawText(g,
                     std::to_wstring(document.routes.size()) + L" 条路线 · " +
                         std::to_wstring(guide::reading::stepCount(document)) + L" 步",
                     x + 94 * s, y + 6 * s, w - 94 * s, 11 * s, muted);
            y += 28 * s;
        } else if (routeIndex >= 0) {
            const auto& route = document.routes[routeIndex];
            const float arrows = layout.sidebar == 0 ? 66 * s : 0;
            g.SetClip(Gdiplus::RectF(x, y, w - arrows, 25 * s));
            drawText(g,
                     wide(guide::reading::routeName(route)) + L" · " + std::to_wstring(routeIndex + 1) + L"/" +
                         std::to_wstring(document.routes.size()),
                     x, y, w - arrows, 17 * s, ink, false, L"SimSun");
            g.ResetClip();
            if (arrows) {
                button("‹", x + w - 62 * s, y, 28 * s, 24 * s, ReaderAction::ChangeRoute, -1);
                button("›", x + w - 28 * s, y, 28 * s, 24 * s, ReaderAction::ChangeRoute, 1);
            }
            y += 26 * s;
            y += drawText(g, wide(route.from + " → " + route.to), x, y, w, 11 * s, muted).Height + 3 * s;
            if (auto note = guide::reading::routeNote(route))
                y += drawText(g, wide(*note), x, y, w, 12 * s, muted).Height + 3 * s;
        }
        return y;
    }

    const std::vector<float>& measureRows(std::vector<float>& overview) {
        if (graph) {
            overview.reserve(document.routes.size() + 1);
            overview.push_back(0);
            for (const auto& item : document.routes)
                overview.push_back(
                    overview.back() +
                    textHeight(g, item.title, rowWidth - 24 * s, (compact ? 16.f : 19.f) * s, L"SimSun") +
                    textHeight(g, guide::reading::overviewMeta(item, compact), rowWidth - 24 * s,
                               (compact ? 11.f : 13.f) * s) +
                    (compact ? 12.f : 43.f) * s);
            return overview;
        }
        return position.rows.prepare(document, routeIndex, position.showOriginal, compact, rowWidth, s,
                                     [&](const std::string& value, float wrap, float font, int role) {
                                         return textHeight(g, value, wrap, font * s,
                                                           role == 2 ? L"SimSun" : L"Microsoft YaHei UI");
                                     });
    }

    void drawBody(const guide::Route& route, float y) {
        const float locationY = y;
        if (!graph) y += (compact ? 18.f : 24.f) * s;
        position.body.box = {LONG(x), LONG(y), LONG(x + w), LONG(layout.contentBottom)};
        const float bodyHeight = std::max(32.f, float(position.body.box.bottom - position.body.box.top));
        const float inset = guide::reading::rowInset(guide::reading::stepCount(route), compact);
        std::vector<float> overview;
        const auto& offsets = measureRows(overview);
        int selected = std::clamp(int(h->step), 0, std::max(0, int(route.steps.size()) - 1));
        h->step = selected;
        if (!graph) position.revealStep(selected, offsets, bodyHeight);
        position.body.setMaximum(offsets.back() + 40 * s - bodyHeight);
        h->scrollY = LONG(position.body.scroll);
        const int first =
            guide::reading::Rows::first(offsets, position.body.scroll + 4 * s, int(route.steps.size()));
        const int chapter = route.steps.empty() ? 0 : route.steps[first].chapter;
        h->readingFirst = first;
        h->visibleStage = chapter;
        h->rowPitch = LONG((type.body + type.padding + type.gap) * s);
        if (!graph)
            drawText(g,
                     wide(guide::reading::sectionAt(route, first) + " · 阅读位置 " +
                          guide::reading::position(route, first)),
                     x, locationY, w, (compact ? 11.f : 12.f) * s, muted);
        g.SetClip(Gdiplus::RectF(x, y, w, bodyHeight));
        const int start = guide::reading::Rows::first(offsets, position.body.scroll, int(offsets.size()) - 1);
        // Include a row touching the clip edge after subpixel rounding.
        for (int i = std::max(0, start - 1); i < int(offsets.size()) - 1; ++i) {
            const float at = y + offsets[i] - position.body.scroll, row = offsets[i + 1] - offsets[i];
            if (at > position.body.box.bottom) break;
            if (at + row < y) continue;
            if (graph)
                drawOverviewRow(i, at, row);
            else
                drawStep(route.steps[i], i, selected, at, row, inset);
        }
        g.ResetClip();
        if (position.body.maximum > 0) {
            const float trackX = x + w - 4 * s,
                        thumb = std::max(20 * s, bodyHeight * bodyHeight / (bodyHeight + position.body.maximum));
            Gdiplus::SolidBrush scrollInk(light ? Gdiplus::Color(110, 115, 124, 137)
                                                : Gdiplus::Color(120, 155, 165, 180));
            g.FillRectangle(&scrollInk, trackX,
                            y + (bodyHeight - thumb) * position.body.scroll / position.body.maximum, 3 * s, thumb);
        }
        drawIndex(route, first, chapter);
    }

    void drawOverviewRow(int i, float at, float row) {
        const auto& item = document.routes[i];
        float line = at;
        line += drawText(g, wide(item.title), x, line, rowWidth - 24 * s, (compact ? 16.f : 19.f) * s, ink, false,
                         L"SimSun")
                    .Height +
                (compact ? 3.f : 8.f) * s;
        line += drawText(g, wide(guide::reading::overviewMeta(item, compact)), x, line, rowWidth - 24 * s,
                         (compact ? 11.f : 13.f) * s, muted)
                    .Height +
                (compact ? 3.f : 8.f) * s;
        if (!compact)
            drawText(g, std::to_wstring(guide::reading::stepCount(item)) + L" 个步骤 · 点击阅读", x, line,
                     rowWidth - 24 * s, 12 * s, muted);
        g.DrawLine(&divider, x, at + row - 5 * s, x + rowWidth, at + row - 5 * s);
        hit(x, at, rowWidth, row, ReaderAction::Route, i, &position.body.box);
    }

    void drawStep(const guide::Step& step, int i, int selected, float at, float row, float inset) {
        const float textWidth = rowWidth - (inset + 12) * s;
        ++h->visibleSteps;
        const auto color =
            step.kind == "save"   ? (light ? Gdiplus::Color(255, 148, 87, 25) : Gdiplus::Color(255, 228, 196, 143))
            : step.kind == "load" ? (light ? Gdiplus::Color(255, 110, 79, 166) : Gdiplus::Color(255, 194, 182, 221))
                                  : accent;
        if (!step.heading) {
            if (i == selected) highlight(x, at, rowWidth, row - 3 * s);
            const int number = step.number;
            drawText(g, (number < 10 ? L"0" : L"") + std::to_wstring(number), x + (compact ? 5.f : 8.f) * s,
                     at + 6 * s, (inset - (compact ? 35.f : 44.f)) * s, type.label * s, muted, false, L"Consolas");
            drawText(g, wide(guide::kind(step.kind)), x + (inset - (compact ? 30.f : 35.f)) * s, at + 6 * s,
                     (compact ? 25.f : 30.f) * s, type.label * s, color);
        } else {
            drawText(g, L"阶段", x + 5 * s, at + (compact ? 11.f : 14.f) * s, 46 * s, type.label * s, muted);
            g.DrawLine(&divider, x + inset * s, at + row - 5 * s, x + rowWidth - 12 * s, at + row - 5 * s);
        }
        const float line = guide::reading::drawStep(
            step, at, s, position.showOriginal, compact, ink, accent, muted, color,
            [&](const std::string& value, float top, float font, Gdiplus::Color textColor, int role) {
                return drawText(g, wide(value), x + inset * s, top, textWidth, font * s, textColor, false,
                                role == 2 ? L"SimSun" : L"Microsoft YaHei UI")
                    .Height;
            });
        if (line > at + row) ++h->overflowRows;
        hit(x, at, rowWidth, row, ReaderAction::Step, i, &position.body.box);
    }

    void drawIndex(const guide::Route& route, int first, int chapter) {
        if (layout.tocWidth <= 0 || graph) {
            position.index.box = {};
            if (layout.tocWidth > 0) {
                const float tx = layout.tocX, tw = layout.tocWidth;
                float at = layout.contentTop;
                drawText(g, L"阅读提示", tx, at, tw, 13 * s, muted);
                at += 38 * s;
                at += drawText(g, L"选择路线进入正文。", tx, at, tw, 14 * s, ink).Height + 8 * s;
                drawText(g, L"路线段按原攻略顺序排列，存读档关联保持不变。", tx, at, tw, 13 * s, muted);
            }
            return;
        }
        const float tx = layout.tocX, tw = layout.tocWidth;
        drawText(g, L"本段定位", tx, layout.contentTop, tw, 13 * s, muted);
        position.index.box = {LONG(tx), LONG(layout.contentTop + 30 * s), LONG(tx + tw),
                              LONG(layout.contentBottom - 56 * s)};
        float at = float(position.index.box.top) - position.index.scroll;
        g.SetClip(Gdiplus::RectF(tx, float(position.index.box.top), tw,
                                 float(position.index.box.bottom - position.index.box.top)));
        for (int i = 0; i < int(route.steps.size()); ++i) {
            const auto& step = route.steps[i];
            if (!step.anchor()) continue;
            const float row = textHeight(g, guide::reading::primary(step), tw - 16 * s, 14 * s) + 15 * s;
            if (at + row > position.index.box.top && at < position.index.box.bottom) {
                if (i == chapter) {
                    Gdiplus::Pen mark(accent, 2 * s);
                    g.DrawLine(&mark, tx + s, at + 6 * s, tx + s, at + row - 8 * s);
                }
                drawText(g, wide(guide::reading::primary(step)), tx + 10 * s, at + 5 * s, tw - 16 * s, 14 * s,
                         i == chapter ? ink : muted);
                hit(tx, at, tw, row, ReaderAction::Chapter, i, &position.index.box);
            }
            at += row;
        }
        g.ResetClip();
        position.index.setMaximum(at + position.index.scroll - position.index.box.bottom);
        drawText(g, L"阅读位置", tx, layout.contentBottom - 43 * s, tw, 12 * s, muted);
        drawText(g, wide(guide::reading::position(route, first)), tx, layout.contentBottom - 23 * s, tw, 14 * s,
                 ink, false, L"Consolas");
    }
};

static void paint(HWND window) {
    paintPending = false;
    auto* h = connection.header;
    if (!h) return;
    const bool graph = h->graph != 0;
    auto& document = connection.document;
    RECT target = targetBounds();
    if (!guide::presentation::area(target)) return;
    auto layout = guide::reading::layout(float(target.right - target.left), float(target.bottom - target.top),
                                         float(h->dpi > 0 ? h->dpi : 96));
    const float s = layout.scale;
    const bool compact = layout.compact;
    currentScale = s;
    const int width = int(layout.width), height = int(layout.height);
    if (width < 300 || height < 220) return;
    guide::reading::reportLayout(*h, layout, guide::reading::Backend::Window, reader.showOriginal, 3);
    h->visibleSteps = 0;
    h->overflowRows = 0;
    if (!readerSurface.prepare(width, height)) return;
    void* pixels = readerSurface.pixels;
    memset(pixels, 0, size_t(width) * height * 4);
    hits.clear();
    {
        Gdiplus::Bitmap bitmap(width, height, width * 4, PixelFormat32bppPARGB, static_cast<BYTE*>(pixels));
        Gdiplus::Graphics g(&bitmap);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        g.SetTextRenderingHint(Gdiplus::TextRenderingHintAntiAliasGridFit);
        const bool light = h->lightTheme != 0;
        const auto colors = guide::flow::readerColors(light);
        const auto ink = FlowGdiPainter::color(colors.ink);
        const auto muted = FlowGdiPainter::color(colors.muted);
        const auto accent = FlowGdiPainter::color(colors.accent);
        const auto rule = light ? Gdiplus::Color(32, 95, 100, 111) : Gdiplus::Color(30, 185, 191, 202);
        Gdiplus::SolidBrush background(light ? Gdiplus::Color(247, 244, 246, 250)
                                             : Gdiplus::Color(244, 34, 37, 43));
        rounded(g, background, 0, 0, float(width), float(height), 10 * s);
        const float controlInset = layout.controlInset, controlWidth = width - 2 * controlInset;
        const bool attribution = h->channel == 0 && !document.attribution.empty();
        const bool besideModes = attribution && flowVisible() && guide::reading::attributionBesideFlowModes(layout);
        const int sources = guide::local::sourceCount(document, *h);
        const auto heading = guide::reading::header(layout, sources, attribution && !besideModes);
        layout.contentTop = heading.contentTop;
        const auto caption = colors.muted;
        FlowGdiPainter controls{g};
        controls.text(document.title, {controlInset, heading.top, heading.titleWidth, heading.rowHeight},
                      (compact ? 16.f : 18.f) * s, colors.ink, false, true);
        if (attribution && !besideModes)
            controls.text(document.attribution, {controlInset, heading.attributionY, controlWidth, 14 * s}, 11 * s,
                          caption, false);
        const float closeX = width - controlInset - heading.closeWidth;
        const guide::flow::Rect close{closeX, heading.top, heading.closeWidth, heading.rowHeight};
        controls.box(close, colors.control, colors.border, 5 * s);
        controls.text("收起", close, 13 * s, colors.ink, true);
        hit(closeX, heading.top, heading.closeWidth, heading.rowHeight, ReaderAction::Close, 0);
        Gdiplus::Pen divider(rule, s);
        g.DrawLine(&divider, controlInset, heading.ruleY, width - controlInset, heading.ruleY);
        guide::local::sourceBar(controls, localState, h,
                                {heading.sourceX, heading.sourceY, heading.sourceWidth, heading.rowHeight}, sources,
                                s, light);
        if (chatVisible()) {
            gameChat.refresh();
            const bool nativeEditor = gameChat.h && gameChat.h->focus && !gameChat.injectedInput();
            guide::chat::render(
                controls, chatCanvas, gameChat,
                {controlInset, layout.contentTop, controlWidth, layout.contentBottom - layout.contentTop}, s, light,
                nativeEditor);
            reader.hide();
            h->navigationWidth = h->indexWidth = 0;
            h->layoutMode = 5;
        } else if (localVisible()) {
            guide::local::render(
                controls, localState, document, h,
                {controlInset, layout.contentTop, controlWidth, layout.contentBottom - layout.contentTop}, s,
                light);
            reader.hide();
            localState.report(*h, document, controlWidth);
        } else if (graph && !document.flow.nodes.empty()) {
            const float y = layout.contentTop, modes = guide::reading::flowModeHeight(layout),
                        top = y + modes + 2 * s;
            tab(g, L"流程图", controlInset, y, 64 * s, s, 1, true, modes);
            tab(g, L"连续阅读", controlInset + 68 * s, y, 76 * s, s, 0, false, modes);
            if (besideModes)
                controls.text(document.attribution, {controlInset + 154 * s, y, controlWidth - 154 * s, modes},
                              11 * s, caption, false);
            guide::flow::render(controls, flowState, document,
                                {controlInset, top, controlWidth, layout.contentBottom - top}, s, light);
            flowState.report(*h);
            reader.hide();
        } else {
            guide::flow::readingSheet(controls, layout, {}, light);
            RoutePanel{g, divider, h, document, layout, reader, graph, light, ink, muted, accent}.draw();
        }
    }
    POINT destination{target.left + LONG(layout.x), target.top + LONG(layout.y)}, origin{};
    if (chatVisible() && gameChat.h) {
        gameChat.h->imeX = destination.x + LONG(chatCanvas.input.x + 12 * s);
        gameChat.h->imeY = destination.y + LONG(chatCanvas.input.y + 26 * s);
    }
    SIZE size{width, height};
    BLENDFUNCTION blend{AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
    if (!UpdateLayeredWindow(window, nullptr, &destination, &size, readerSurface.dc, &origin, 0, &blend,
                             ULW_ALPHA)) {
        readerSurface.reset();
        painted.revision = -1;
        return;
    }
    painted = {document.revision,
               h->route,
               h->step,
               graph,
               h->selected,
               h->channel,
               h->lightTheme,
               h->dpi,
               target,
               gameChat.revision(),
               gameChat.h ? gameChat.h->draftSequence : -1,
               gameChat.h ? gameChat.h->editorSequence : -1,
               GetTickCount64() / 500};
    InterlockedIncrement(&h->renderedFrames);
}

static std::string editText() {
    int n = GetWindowTextLengthW(chatEdit);
    std::wstring text(size_t(n) + 1, L'\0');
    GetWindowTextW(chatEdit, text.data(), n + 1);
    text.resize(size_t(n));
    int bytes = WideCharToMultiByte(CP_UTF8, 0, text.data(), n, nullptr, 0, nullptr, nullptr);
    std::string result(size_t(bytes), '\0');
    if (bytes) WideCharToMultiByte(CP_UTF8, 0, text.data(), n, result.data(), bytes, nullptr, nullptr);
    return result;
}

static LRESULT CALLBACK chatEditProc(HWND window, UINT message, WPARAM wp, LPARAM lp) {
    auto* h = gameChat.h;
    if (message == WM_KEYDOWN && h && front()) {
        if (wp == VK_ESCAPE) {
            h->focus = 0;
            ShowWindow(chatInputHost, SW_HIDE);
            SetForegroundWindow(gameWindow);
            return 0;
        }
        if (wp == VK_RETURN && !((GetAsyncKeyState(VK_CONTROL) | GetAsyncKeyState(VK_SHIFT)) & 0x8000)) {
            // Let the IME confirm a candidate before treating Enter as send.
            HIMC ime = ImmGetContext(window);
            LONG composing = ime ? ImmGetCompositionStringW(ime, GCS_COMPSTR, nullptr, 0) : 0;
            if (ime) ImmReleaseContext(window, ime);
            if (composing <= 0 && !gameChat.state.busy) {
                auto text = editText();
                if (!text.empty() && gameChat.request(1, 0, text)) {
                    h->focus = 0;
                    ShowWindow(chatInputHost, SW_HIDE);
                    SetForegroundWindow(gameWindow);
                }
                return 0;
            }
        }
    }
    if (message == WM_CHAR && wp == L'\r' &&
        !((GetAsyncKeyState(VK_CONTROL) | GetAsyncKeyState(VK_SHIFT)) & 0x8000))
        return 0;
    return CallWindowProcW(chatEditOriginal, window, message, wp, lp);
}

static LRESULT CALLBACK chatInputProc(HWND window, UINT message, WPARAM wp, LPARAM lp) {
    if (message == WM_ACTIVATE && LOWORD(wp) == WA_INACTIVE && gameChat.h) gameChat.h->focus = 0;
    if (message == WM_COMMAND && HIWORD(wp) == EN_CHANGE && !syncingEdit && gameChat.h) {
        auto text = editText();
        if (text.size() < guide::chat::inputBytes) gameChat.draft(text);
        return 0;
    }
    if (message == WM_CTLCOLOREDIT) {
        const bool light = connection.header && connection.header->lightTheme;
        auto dc = reinterpret_cast<HDC>(wp);
        SetTextColor(dc, light ? RGB(39, 43, 49) : RGB(230, 234, 241));
        SetBkColor(dc, light ? RGB(255, 255, 255) : RGB(30, 34, 41));
        return reinterpret_cast<LRESULT>(chatEditBrush);
    }
    if (message == WM_SIZE && chatEdit) {
        MoveWindow(chatEdit, 0, 0, LOWORD(lp), HIWORD(lp), TRUE);
        return 0;
    }
    return DefWindowProcW(window, message, wp, lp);
}

static void syncChatEditor() {
    const HWND foreground = GetForegroundWindow();
    const bool active = front(foreground);
    if (active && gameChat.h && gameChat.h->focus && chatVisible() && gameChat.injectedInput() &&
        foreground == overlayWindow)
        SetForegroundWindow(gameWindow);
    auto* h = gameChat.h;
    const bool wanted = active && h && h->focus && connection.header->visible && chatVisible() &&
                        IsWindowVisible(overlayWindow) && !gameChat.injectedInput();
    if (!wanted) {
        if (chatInputHost && IsWindowVisible(chatInputHost)) {
            ShowWindow(chatInputHost, SW_HIDE);
            if (active && foreground == chatInputHost && IsWindowEnabled(gameWindow))
                SetForegroundWindow(gameWindow);
        }
        return;
    }
    bool newEditor = !chatInputHost;
    if (newEditor) {
        WNDCLASSW cls{};
        cls.lpfnWndProc = chatInputProc;
        cls.hInstance = GetModuleHandleW(nullptr);
        cls.lpszClassName = L"TheOrder.GameChatInput";
        cls.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32513));
        RegisterClassW(&cls);
        chatInputHost =
            CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, cls.lpszClassName, L"The Order · 对话输入", WS_POPUP,
                            0, 0, 100, 60, overlayWindow, nullptr, cls.hInstance, nullptr);
        chatEdit =
            CreateWindowExW(0, L"EDIT", L"", WS_CHILD | WS_VISIBLE | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN,
                            0, 0, 100, 60, chatInputHost, nullptr, cls.hInstance, nullptr);
        if (!chatEdit) {
            if (chatInputHost) DestroyWindow(chatInputHost);
            chatInputHost = nullptr;
            h->focus = 0;
            return;
        }
        SendMessageW(chatEdit, EM_SETLIMITTEXT, 4000, 0);
        chatEditOriginal = reinterpret_cast<WNDPROC>(
            SetWindowLongPtrW(chatEdit, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(chatEditProc)));
        inputEditorWindow.store(chatInputHost);
    }
    bool show = !IsWindowVisible(chatInputHost);
    auto text = wide(gameChat.draft());
    if (show || newEditor) {
        syncingEdit = true;
        SetWindowTextW(chatEdit, text.c_str());
        SendMessageW(chatEdit, EM_SETSEL, text.size(), text.size());
        syncingEdit = false;
    }
    const float s = currentScale;
    POINT point{LONG(chatCanvas.input.x + 10 * s), LONG(chatCanvas.input.y + 8 * s)};
    ClientToScreen(overlayWindow, &point);
    static int fontHeight = 0;
    const int nextHeight = int(std::lround(15 * s));
    if (fontHeight != nextHeight) {
        HFONT next =
            CreateFontW(-nextHeight, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                        CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Microsoft YaHei UI");
        if (next) {
            SendMessageW(chatEdit, WM_SETFONT, reinterpret_cast<WPARAM>(next), TRUE);
            if (chatFont) DeleteObject(chatFont);
            chatFont = next;
            fontHeight = nextHeight;
        }
    }
    static LONG theme = -1;
    const LONG nextTheme = connection.header->lightTheme;
    if (theme != nextTheme) {
        if (chatEditBrush) DeleteObject(chatEditBrush);
        chatEditBrush = CreateSolidBrush(nextTheme ? RGB(255, 255, 255) : RGB(30, 34, 41));
        theme = nextTheme;
        InvalidateRect(chatEdit, nullptr, TRUE);
    }
    SetWindowPos(chatInputHost, HWND_TOPMOST, point.x, point.y, std::max(40, int(chatCanvas.input.w - 20 * s)),
                 std::max(28, int(chatCanvas.input.h - 16 * s)), SWP_NOACTIVATE | SWP_SHOWWINDOW);
    if (show) {
        SetForegroundWindow(chatInputHost);
        SetFocus(chatEdit);
    }
}

// Consume every input delta, but present the latest state once for queued events.
static void queuePaint(HWND window) {
    if (paintPending) return;
    paintPending = true;
    if (!PostMessageW(window, repaintReader, 0, 0)) paint(window);
}

static void hideReader(HWND window) {
    paintPending = false;
    readerSurface.reset();
    parkedCursor.valid = false;
    readerMargins.close();
    if (IsWindowVisible(window)) ShowWindow(window, SW_HIDE);
}

static void cancelDrag(HWND window = nullptr) {
    reader.dragging = false;
    flowState.cancel();
    localState.dragging = false;
    if (window && GetCapture() == window) ReleaseCapture();
}

static void yieldOverlay(HWND window) {
    auto* h = connection.header;
    InterlockedExchange(&h->interactive, 0);
    InterlockedExchange64(&h->presentationPulse, 0);
    cancelDrag(window);
    if (gameChat.h) gameChat.h->focus = 0;
    if (chatInputHost && IsWindowVisible(chatInputHost)) ShowWindow(chatInputHost, SW_HIDE);
    hideReader(window);
}

static void CALLBACK gameForegroundChanged(HWINEVENTHOOK, DWORD, HWND, LONG object, LONG child, DWORD, DWORD) {
    if (object == OBJID_WINDOW && child == CHILDID_SELF && connection.header && !front())
        yieldOverlay(overlayWindow);
}

static void registerKeys(HWND window, bool foreground) {
    auto* h = connection.header;
    if (!h) return;
    if (!foreground) {
        key = 0;
        nextKeyAttempt = 0;
        h->status = 0;
        return;
    }
    if (key != h->hotkey || GetTickCount64() >= nextKeyAttempt) {
        key = h->hotkey;
        const bool registered = RegisterHotKey(window, hotkeyId, MOD_NOREPEAT | guide::shortcutModifiers(key),
                                               guide::shortcutKey(key)) != FALSE;
        if (registered) UnregisterHotKey(window, hotkeyId);
        h->status = registered ? keyboardState < 0 ? 3 : 1 : 2;
        nextKeyAttempt = GetTickCount64() + 1000;
    }
}

static void dispatchShortcut(HWND window, guide::Header* h, WPARAM keyId) {
    if (keyId == WPARAM(hotkeyId)) {
        connection.toggle();
        if (!h->visible) {
            cancelDrag(window);
            hideReader(window);
        }
        return;
    }
    if (!h->visible || keyId < readingKeyBase || keyId >= readingKeyBase + guide::reading::keys.size()) return;
    const int input = guide::reading::keys[keyId - readingKeyBase];
    if (localVisible()) {
        localState.navigate(input, connection);
        return;
    }
    if (!connection.navigate()) return;
    switch (input) {
    case VK_RIGHT:
        InterlockedIncrement(&h->step);
        break;
    case VK_LEFT:
        InterlockedDecrement(&h->step);
        break;
    case VK_HOME:
        reader.body.scroll = 0;
        break;
    case VK_END:
        reader.body.scroll = reader.body.maximum;
        break;
    case VK_NEXT:
    case VK_SPACE:
    case VK_PRIOR:
        const int direction = input == VK_PRIOR ? -1 : 1;
        if (flowVisible()) {
            flowState.panY -= direction * flowState.canvas.h * .85f;
            flowState.autoFit = false;
        } else {
            reader.body.move(direction * float(reader.body.box.bottom - reader.body.box.top) * .85f);
        }
    }
}

static void refreshChat(guide::Header* h, ULONGLONG now) {
    if (!gameChat.valid(h)) return;
    gameChat.refresh();
    if (h->channel != 3 || !h->visible) gameChat.h->focus = 0;
    if (gameChat.h->captureRequest == gameChat.h->captureAck || guide::rendererActive(h, now, 700)) return;

    if (captureJob.valid()) {
        if (captureJob.wait_for(std::chrono::milliseconds(0)) != std::future_status::ready) return;
        captureJob.get();
    }
    captureJob = std::async(std::launch::async, guide::chat::captureWindow, gameChat.name, gameWindow, h->pid,
                            h->created, int(gameChat.h->captureRequest));
}

static void presentReader(HWND window, guide::Header* h, const RECT& target, bool surfaceChanged, ULONGLONG now) {
    // IB already supplied the output DPI. Moving a visible reader to
    // the midpoint before the layered update exposes an intermediate frame.
    const bool moved = !EqualRect(&target, &painted.target);
    if (!presentation.illusoryBody && (!IsWindowVisible(window) || moved))
        SetWindowPos(window, nullptr, target.left + (target.right - target.left) / 2,
                     target.top + (target.bottom - target.top) / 2, 0, 0,
                     SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    const UINT dpi = presentation.window ? presentation.dpi : GetDpiForWindow(window);
    h->dpi = LONG(dpi ? dpi : 96);
    if (interactive != bool(h->interactive)) {
        interactive = h->interactive != 0;
        LONG_PTR style = GetWindowLongPtrW(window, GWL_EXSTYLE);
        SetWindowLongPtrW(window, GWL_EXSTYLE,
                          interactive ? style & ~WS_EX_TRANSPARENT : style | WS_EX_TRANSPARENT);
    }

    if (moved || surfaceChanged || !presentation.projectedInput) parkedCursor.valid = false;
    if (interactive && !IsWindowVisible(window)) parkedCursor.sample(presentation, target);
    if (!IsWindowVisible(window) || moved || painted.changed(*h)) paint(window);
    // Painting can span the foreground change that opens a game dialog.
    if (!front()) {
        yieldOverlay(window);
        return;
    }
    if (!EqualRect(&target, &painted.target)) {
        readerMargins.close();
    } else {
        InterlockedExchange64(&h->presentationPulse, presentation.window ? LONG64(now) : -LONG64(now));
        if (presentation.illusoryBody && interactive) {
            readerMargins.sync(window, presentation, target, !IsWindowVisible(window) || surfaceChanged);
        } else {
            readerMargins.close();
            SetWindowPos(window, HWND_TOPMOST, 0, 0, 0, 0,
                         SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
    }
    syncChatEditor();
}

// A tick, a shortcut and a delayed redraw all renew the same presentation lease.
static void refreshPresentation(HWND window, guide::Header* h, bool shortcut) {
    if (!connection.live()) {
        DestroyWindow(window);
        return;
    }
    const HWND foregroundWindow = GetForegroundWindow();
    bindGameWindow(foregroundWindow);
    const auto previous = presentation.window;
    const bool editing = chatInputHost && foregroundWindow == chatInputHost && h->visible && chatVisible() &&
                         gameChat.valid(h) && gameChat.h->focus;
    presentation = guide::presentation::resolve(targetPid, gameWindow, previous, editing);
    presentationWindow.store(presentation.window);
    const ULONGLONG now = GetTickCount64();
    lastPresentationCheck = now;
    const RECT target = targetBounds();
    const bool foreground = front(foregroundWindow);
    if (!foreground) yieldOverlay(window);
    const bool companion =
        foreground && guide::presentation::area(target) &&
        (presentation.window || guide::windowedPresentation(h, now) || !guide::rendererActive(h, now));

    const bool surfaceChanged = previous != presentation.window;
    if (surfaceChanged) {
        readerMargins.close();
        cancelDrag(window);
        painted.revision = -1;
    }
    if ((shortcut || surfaceChanged) && !presentation.window) requestPaint();
    // Desktop Duplication can otherwise capture the reader recursively
    // when the scaled image overlaps the low-resolution source window.
    const bool exclude = presentation.screenCapture;
    if (exclude != captureExcluded && SetWindowDisplayAffinity(window, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE))
        captureExcluded = exclude;
    registerKeys(window, foreground);
    connection.refresh();
    refreshChat(h, now);
    InterlockedExchange(
        &h->mouseSample,
        guide::mouseSample(h->visible && foreground && (GetAsyncKeyState(VK_LBUTTON) & 0x8000), now));
    if (h->visible && foreground) h->interactive = 1;
    if (!companion || !h->visible) {
        hideReader(window);
        InterlockedExchange64(&h->presentationPulse,
                              companion ? (presentation.window ? LONG64(now) : -LONG64(now)) : 0);
        syncChatEditor();
        return;
    }
    presentReader(window, h, target, surfaceChanged, now);
}

static void scrollReader(POINT point, float delta) {
    const guide::Point mouse{float(point.x), float(point.y)};
    if (chatVisible() && chatCanvas.wheel(mouse, delta)) return;
    if (localVisible() && localState.wheel(mouse, delta, &connection)) return;
    if (flowVisible() && flowState.wheel(mouse, delta)) return;
    reader.at(point).move((delta < 0 ? 130.f : -130.f) * currentScale);
}

static bool handleDrag(HWND window, UINT message, WPARAM wp, POINT point) {
    if (message == WM_MOUSEMOVE && !(wp & MK_LBUTTON)) cancelDrag(window);
    guide::Point mouse{float(point.x), float(point.y)};
    if (localVisible()) {
        if (message == WM_LBUTTONDOWN && localState.down(mouse)) {
            SetCapture(window);
            return true;
        }
        if (message == WM_MOUSEMOVE && localState.move(mouse)) {
            queuePaint(window);
            return true;
        }
        if (message == WM_LBUTTONUP && localState.dragging) {
            localState.up(mouse, connection);
            ReleaseCapture();
            paint(window);
            return true;
        }
    }
    if (flowVisible()) {
        if (message == WM_LBUTTONDOWN && flowState.down(mouse)) {
            SetCapture(window);
            return true;
        }
        if (message == WM_MOUSEMOVE && flowState.move(mouse)) {
            queuePaint(window);
            return true;
        }
        if (message == WM_LBUTTONUP && (flowState.dragging || flowState.outer.has(mouse))) {
            flowState.up(mouse, connection.document);
            ReleaseCapture();
            readFlow();
            paint(window);
            return true;
        }
    }
    const float scale = currentScale;
    const bool onTrack = PtInRect(&reader.body.box, point) && point.x >= reader.body.box.right - 8 * scale;
    if (message == WM_LBUTTONDOWN && onTrack && reader.body.maximum > 0) {
        reader.dragging = true;
        SetCapture(window);
    }
    if (reader.dragging) {
        const float track = std::max(1.f, float(reader.body.box.bottom - reader.body.box.top));
        reader.body.scroll = std::clamp((point.y - reader.body.box.top) / track, 0.f, 1.f) * reader.body.maximum;
        if (message == WM_LBUTTONUP) {
            reader.dragging = false;
            ReleaseCapture();
            paint(window);
        } else
            queuePaint(window);
        return true;
    }
    return false;
}

static void activate(HWND window, guide::Header* h, const Hit& item) {
    switch (item.action) {
    case ReaderAction::Close:
        h->visible = h->interactive = 0;
        hideReader(window);
        break;
    case ReaderAction::Route:
        h->openRoute(item.argument);
        reader.body.scroll = 0;
        break;
    case ReaderAction::ChangeRoute:
        if (!connection.document.routes.empty()) {
            const LONG count = LONG(connection.document.routes.size());
            h->openRoute((h->route + item.argument + count) % count);
            reader.body.scroll = 0;
        }
        break;
    case ReaderAction::Mode:
        reader.changeMode(*h, item.argument);
        break;
    case ReaderAction::ToggleOriginal:
        reader.preserveFirst = h->readingFirst;
        reader.showOriginal = !reader.showOriginal;
        break;
    case ReaderAction::Step:
        h->step = item.argument;
        break;
    case ReaderAction::Chapter:
        h->step = item.argument;
        h->graph = 0;
        reader.step = -1;
        break;
    case ReaderAction::NextSource:
        if (!connection.document.sources.empty())
            h->selectSource((h->selected + 1) % LONG(connection.document.sources.size()));
        break;
    }
}

static void clickReader(HWND window, guide::Header* h, POINT point) {
    const guide::Point mouse{float(point.x), float(point.y)};
    if (localState.up(mouse, connection)) {
        if (h->visible) paint(window);
        return;
    }
    if (chatVisible() && chatCanvas.click(mouse, gameChat)) {
        paint(window);
        syncChatEditor();
        return;
    }
    for (const auto& item : hits) {
        if (!PtInRect(&item.box, point)) continue;
        activate(window, h, item);
        break;
    }
    if (h->visible) paint(window);
}

static LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wp, LPARAM lp) {
    auto* h = connection.header;
    // The reader owns this HWND. Let DefWindowProc apply its system class
    // cursor; forwarding this request to a different input queue left stale
    // wait cursors behind when the game did not replace them.
    if (message == WM_MOUSEACTIVATE) return MA_NOACTIVATE;
    if (message == repaintReader) {
        if (!paintPending) return 0;
        paintPending = false;
        if (!h || !h->visible || !IsWindowVisible(window)) return 0;
        // WM_TIMER has lower priority than posted input. During continuous
        // scrolling, revalidate the target before the add-on's lease can lapse.
        if (GetTickCount64() - lastPresentationCheck < presentationInterval && front()) {
            paint(window);
            return 0;
        }
        painted.revision = -1;
    }
    const bool shortcut = message == WM_HOTKEY && h && front();
    if (shortcut) {
        dispatchShortcut(window, h, wp);
        // A page key can change only the scroll offset. Commit it now, through
        // the same foreground and presentation checks as a timer tick.
        painted.revision = -1;
    }
    if (message == WM_TIMER || shortcut || message == repaintReader) {
        refreshPresentation(window, h, shortcut);
        return 0;
    }
    const bool pointerMessage = message == WM_LBUTTONDOWN || message == WM_LBUTTONUP || message == WM_MOUSEMOVE;
    POINT point{};
    if (message == WM_MOUSEWHEEL || pointerMessage) {
        if (!front()) return DefWindowProcW(window, message, wp, lp);
        point = {GET_X_LPARAM(lp), GET_Y_LPARAM(lp)};
        // Wheel coordinates arrive in screen pixels. Resolve the same point
        // for a stationary press, its release, and the first wheel event.
        if (parkedCursor.valid || message == WM_MOUSEWHEEL) {
            if (pointerMessage && !ClientToScreen(window, &point)) return 0;
            point = parkedCursor.resolve(point);
            if (parkedCursor.valid && WindowFromPoint(point) != window) return 0;
            if (!ScreenToClient(window, &point)) return 0;
        }
        if (h && h->visible) {
            if (message == WM_MOUSEWHEEL) {
                scrollReader(point, float(GET_WHEEL_DELTA_WPARAM(wp)) / WHEEL_DELTA);
                queuePaint(window);
                return 0;
            }
            if (handleDrag(window, message, wp, point)) return 0;
            if (message == WM_LBUTTONUP) {
                clickReader(window, h, point);
                return 0;
            }
        }
    }
    if (message == WM_CAPTURECHANGED || message == WM_CANCELMODE) cancelDrag();
    if (message == WM_DESTROY) {
        readerSurface.reset();
        readerMargins.close();
        for (int i = 0; i < 13; ++i)
            UnregisterHotKey(window, hotkeyId + i);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(window, message, wp, lp);
}

static WNDCLASSW overlayClass(HINSTANCE instance) {
    WNDCLASSW cls{};
    cls.hInstance = instance;
    cls.lpfnWndProc = windowProc;
    cls.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    cls.lpszClassName = L"TheOrder.GuideOverlay";
    return cls;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR, int) {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv || argc < 5) return 2;
    DWORD pid = wcstoul(argv[2], nullptr, 10);
    LONG64 stamp = _wcstoi64(argv[3], nullptr, 10);
    std::wstring name = argv[4];
    if (wcscmp(argv[1], L"--inject") == 0) {
        if (!connection.open(name) || connection.header->pid != LONG(pid) || connection.header->created != stamp) {
            LocalFree(argv);
            return 14;
        }
        int code = argc == 6 ? inject(pid, stamp, argv[5]) : 3;
        connection.header->injectResult = code;
        LocalFree(argv);
        return code;
    }
    LocalFree(argv);
    targetPid = pid;
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, pid);
    if (!process || guide::creation(process) != stamp || !connection.open(name) ||
        connection.header->pid != LONG(pid) || connection.header->created != stamp) {
        if (process) CloseHandle(process);
        return 4;
    }
    gameChat.open(name);
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    Gdiplus::GdiplusStartupInput input;
    ULONG_PTR token = 0;
    if (Gdiplus::GdiplusStartup(&token, &input, nullptr) != Gdiplus::Ok) return 5;
    auto cls = overlayClass(instance);
    RegisterClassW(&cls);
    DWORD windowStyle = WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
#ifdef GUIDE_CHAT_DESKTOP_FIXTURE
    // A separately built fixture exposes this otherwise hidden tool window to
    // desktop inspection. This macro is never set for distributed payloads.
    windowStyle = (windowStyle & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
#endif
    overlayWindow = CreateWindowExW(windowStyle, cls.lpszClassName, L"The Order · 游戏内攻略", WS_POPUP, 0, 0, 480,
                                    700, nullptr, nullptr, instance, nullptr);
    if (!overlayWindow) {
        Gdiplus::GdiplusShutdown(token);
        CloseHandle(process);
        return 6;
    }
    keyboardReady = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    keyboardThread =
        keyboardReady ? CreateThread(nullptr, 0, keyboardLoop, nullptr, 0, &keyboardThreadId) : nullptr;
    if (keyboardThread)
        WaitForSingleObject(keyboardReady, 2000);
    else
        InterlockedExchange(&keyboardState, -1);
    if (keyboardReady) {
        CloseHandle(keyboardReady);
        keyboardReady = nullptr;
    }
    bindGameWindow(GetForegroundWindow());
    const auto foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr,
                                                gameForegroundChanged, targetPid, 0, WINEVENT_OUTOFCONTEXT);
    SetTimer(overlayWindow, 1, presentationInterval, nullptr);
    MSG message{};
    while (GetMessageW(&message, nullptr, 0, 0) > 0) {
        if (WaitForSingleObject(process, 0) == WAIT_OBJECT_0) {
            DestroyWindow(overlayWindow);
            break;
        }
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    if (foregroundHook) UnhookWinEvent(foregroundHook);
    if (keyboardThread) {
        PostThreadMessageW(keyboardThreadId, WM_QUIT, 0, 0);
        if (WaitForSingleObject(keyboardThread, 5000) != WAIT_OBJECT_0) return 8;
        CloseHandle(keyboardThread);
        keyboardThread = nullptr;
    }
    if (captureJob.valid()) captureJob.get();
    if (chatInputHost) DestroyWindow(chatInputHost);
    if (chatFont) DeleteObject(chatFont);
    if (chatEditBrush) DeleteObject(chatEditBrush);
    connection.close();
    CloseHandle(process);
    Gdiplus::GdiplusShutdown(token);
    return 0;
}
