#pragma once
#include "GuideProtocol.hpp"
#include <cmath>
#include <dwmapi.h>
#pragma comment(lib, "dwmapi.lib")

namespace guide::presentation {
// Both players publish the source and destination in screen coordinates.
// IB's isolated player is unowned and only marks the frame ready after presentation.
constexpr wchar_t magpieClass[] = L"Window_Magpie_967EB565-6F73-4E94-AE53-00CC42592A22";
constexpr wchar_t illusoryBodyClass[] = L"VN_Upscaler_Scaling";

struct Surface {
    HWND window = nullptr, source = nullptr;
    RECT bounds{};
    UINT dpi = 96;
    bool screenCapture = false, projectedInput = false;
    RECT destination{};        // Full projection, before clipping to the output or monitor.
    bool illusoryBody = false; // A full-screen 1:1 picture may use direct mouse input.
};

inline bool area(const RECT& r) {
    return r.right > r.left && r.bottom > r.top;
}

inline bool available(HWND window, bool allowHidden = false) {
    if (!IsWindow(window) || (!allowHidden && !IsWindowVisible(window)) || IsIconic(window)) return false;
    DWORD cloaked = 0;
    return FAILED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) || !cloaked;
}

inline bool gameRoot(HWND window) {
    if (!window || GetAncestor(window, GA_ROOT) != window || GetWindow(window, GW_OWNER)) return false;
    wchar_t windowClass[32]{};
    return GetClassNameW(window, windowClass, 32) && wcscmp(windowClass, L"#32770") != 0;
}

inline bool onSurface(HWND window, HWND foreground) {
    return window && foreground && (foreground == window || IsChild(window, foreground));
}

inline bool clientBounds(HWND window, RECT& r) {
    if (!GetClientRect(window, &r) || !area(r)) return false;
    POINT corners[] = {{r.left, r.top}, {r.right, r.bottom}};
    if (!ClientToScreen(window, &corners[0]) || !ClientToScreen(window, &corners[1])) return false;
    r = {corners[0].x, corners[0].y, corners[1].x, corners[1].y};
    return area(r);
}

inline RECT readingBounds(const RECT& output, const RECT& screen) {
    RECT visible{};
    if (!IntersectRect(&visible, &output, &screen) || visible.right - visible.left < 320 ||
        visible.bottom - visible.top < 240)
        return {};
    return visible;
}

inline RECT readingBounds(const Surface& surface) {
    MONITORINFO monitor{sizeof(monitor)};
    if (!GetMonitorInfoW(MonitorFromRect(&surface.bounds, MONITOR_DEFAULTTONEAREST), &monitor)) return {};
    // A windowed scaled image can extend beyond the desktop. Keep the reader
    // on its visible monitor rather than centering controls off screen.
    return readingBounds(surface.bounds, monitor.rcMonitor);
}

inline RECT windowBounds(HWND window) {
    Surface surface{};
    if (!available(window) || !clientBounds(window, surface.bounds)) return {};
    return readingBounds(surface);
}

inline bool readScaler(HWND window, DWORD gamePid, Surface& result, HWND preferredSource = nullptr,
                       bool editing = false) {
    wchar_t name[96]{};
    if (!GetClassNameW(window, name, 96)) return false;
    const bool player = wcscmp(name, illusoryBodyClass) == 0;
    if ((!player && wcscmp(name, magpieClass)) || !available(window, player && editing && preferredSource))
        return false;
    const HWND source = static_cast<HWND>(GetPropW(window, L"Magpie.SrcHWND"));
    if (!source || (player && preferredSource && source != preferredSource)) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(source, &pid);
    if (!gamePid || pid != gamePid || !available(source)) return false;
    RECT output{};
    if (!clientBounds(window, output)) return false;
    RECT dest{LONG(INT_PTR(GetPropW(window, L"Magpie.DestLeft"))),
              LONG(INT_PTR(GetPropW(window, L"Magpie.DestTop"))),
              LONG(INT_PTR(GetPropW(window, L"Magpie.DestRight"))),
              LONG(INT_PTR(GetPropW(window, L"Magpie.DestBottom")))};
    // DestRect is in screen pixels, including negative monitor coordinates.
    // Crop oversized effects to the actual output window; do not span black
    // bars or fall back to an unrelated primary monitor for incomplete props.
    RECT visible{};
    if (!area(dest) || !IntersectRect(&visible, &dest, &output) || visible.right - visible.left < 320 ||
        visible.bottom - visible.top < 260)
        return false;
    if (GetPropW(window, L"Magpie.SrcHWND") != source ||
        (player && GetPropW(window, L"VN.PresentationReady") != source))
        return false;
    // Desktop Duplication excludes Magpie's own output from screen capture.
    // Mirror that policy only for this capture path; ordinary window capture
    // should still allow the user to take screenshots of the reader.
    DWORD affinity = 0;
    const bool screenCapture = GetWindowDisplayAffinity(window, &affinity) &&
                               (affinity & WDA_EXCLUDEFROMCAPTURE) == WDA_EXCLUDEFROMCAPTURE;
    const bool projected = player && IsWindowVisible(window) && GetPropW(window, L"VN.ProjectedInput");
    result = {window, source, visible, GetDpiForWindow(window), screenCapture, projected, dest, player};
    if (!result.dpi) result.dpi = 96;
    return true;
}

inline Surface resolve(DWORD gamePid, HWND preferredSource, HWND previous = nullptr, bool editing = false) {
    // IB suspends its picture while the companion's native editor has focus.
    // Only the previously verified player can keep the layout during that pause.
    Surface current{};
    if (previous && readScaler(previous, gamePid, current, preferredSource, editing)) return current;

    struct Search {
        DWORD pid;
        HWND preferred;
        Surface match;
        bool ambiguous = false;
    };

    Search search{gamePid, preferredSource, {}};
    EnumWindows(
        [](HWND window, LPARAM value) -> BOOL {
            auto& s = *reinterpret_cast<Search*>(value);
            Surface candidate{};
            if (!readScaler(window, s.pid, candidate, s.preferred)) return TRUE;
            if (candidate.source == s.preferred) {
                s.match = candidate;
                s.ambiguous = false;
                return FALSE;
            }
            if (s.match.window)
                s.ambiguous = true;
            else
                s.match = candidate;
            return TRUE;
        },
        reinterpret_cast<LPARAM>(&search));
    return search.ambiguous ? Surface{} : search.match;
}

inline bool foreground(const Surface& surface, HWND foregroundWindow) {
    return onSurface(surface.window, foregroundWindow);
}

// IB parks the Windows pointer on a source pixel while showing the cursor
// on the scaled image. Convert once when the reader takes over hit testing.
// The endpoints are pixel centers. The destination here must be uncropped.
inline bool displayPoint(POINT point, RECT source, RECT destination, RECT visible, POINT& result) {
    if (!area(source) || !area(destination) || !PtInRect(&source, point)) return false;
    auto axis = [](LONG at, LONG start, LONG end, LONG first, LONG last) {
        const auto span = LONG64(end) - start - 1;
        const auto extent = LONG64(last) - first - 1;
        return LONG(first + (span ? std::llround((double(at) - start) * extent / span) : extent / 2));
    };
    result = {axis(point.x, source.left, source.right, destination.left, destination.right),
              axis(point.y, source.top, source.bottom, destination.top, destination.bottom)};
    return PtInRect(&visible, result) != FALSE;
}

struct ParkedCursor {
    POINT native{}, display{};
    bool valid = false;

    void sample(const Surface& surface, RECT target) {
        valid = false;
        const auto player = surface.window;
        if (!surface.projectedInput || GetForegroundWindow() != surface.source ||
            !(GetWindowLongPtrW(player, GWL_EXSTYLE) & WS_EX_TRANSPARENT) || !GetPhysicalCursorPos(&native) ||
            !onSurface(surface.source, WindowFromPoint(native)))
            return;
        const auto value = [player](const wchar_t* name) { return LONG(INT_PTR(GetPropW(player, name))); };
        const RECT src{value(L"Magpie.SrcLeft"), value(L"Magpie.SrcTop"), value(L"Magpie.SrcRight"),
                       value(L"Magpie.SrcBottom")};
        valid = GetPropW(player, L"Magpie.SrcHWND") == surface.source &&
                GetPropW(player, L"VN.PresentationReady") == surface.source &&
                displayPoint(native, src, surface.destination, target, display);
    }

    // The first motion belongs to the desktop. Never warp the system cursor
    // or reuse an old projection when the mouse later revisits this pixel.
    POINT resolve(POINT screen) {
        if (screen.x != native.x || screen.y != native.y) valid = false;
        return valid ? display : screen;
    }
};

// A point in the exposed border of the enlarged picture can project underneath
// the reader on the original game. IB then repeatedly opens and cancels input.
// Keep those points out of projection while reading, without painting any pixels.
class ReaderMargins {
    static constexpr wchar_t className[] = L"TheOrder.GuideMargins";
    HWND window = nullptr;

    static LRESULT CALLBACK proc(HWND hwnd, UINT message, WPARAM wp, LPARAM lp) {
        if (message == WM_MOUSEACTIVATE) return MA_NOACTIVATEANDEAT;
        return DefWindowProcW(hwnd, message, wp, lp);
    }

    // The player can reorder its picture or pointer surface without hiding
    // either window. A covered reader is still WS_VISIBLE and blocks the game.
    // Stop at the first relevant window, leaving the toolbar and other apps alone.
    bool keepReaderAbove(HWND reader, HWND player, bool opening) const {
        struct Order {
            HWND reader, player, margin;
            bool opening;
            HWND first = nullptr;
            DWORD pid = 0;
        };

        Order order{reader, player, window, opening};
        GetWindowThreadProcessId(player, &order.pid);
        if (!order.pid) return false;
        EnumWindows(
            [](HWND hwnd, LPARAM data) -> BOOL {
                auto& o = *reinterpret_cast<Order*>(data);
                // On first show the hidden reader's old position is meaningless.
                // Insert it just above the picture/input, never over a raised toolbar.
                if (o.opening && hwnd == o.reader) return TRUE;
                if (hwnd != o.reader && hwnd != o.player && hwnd != o.margin) {
                    DWORD pid = 0;
                    GetWindowThreadProcessId(hwnd, &pid);
                    if (pid != o.pid || !IsWindowVisible(hwnd)) return TRUE;
                    wchar_t name[64]{};
                    if (!GetClassNameW(hwnd, name, 64) || wcscmp(name, L"VN_Upscaler_PointerSurface")) return TRUE;
                }
                o.first = hwnd;
                return FALSE;
            },
            reinterpret_cast<LPARAM>(&order));
        if (!order.first) return false;
        if (order.first == reader) return true;
        const HWND above = GetWindow(order.first, GW_HWNDPREV);
        UINT flags = SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_NOOWNERZORDER;
        if (opening) flags |= SWP_SHOWWINDOW;
        if (above == reader) flags |= SWP_NOZORDER;
        return SetWindowPos(reader, above ? above : HWND_TOPMOST, 0, 0, 0, 0, flags) != FALSE;
    }

  public:
    void close() {
        if (window) {
            DestroyWindow(window);
            window = nullptr;
        }
    }

    void sync(HWND reader, const Surface& surface, const RECT& target, bool opening = false) {
        if (!surface.illusoryBody || !area(target) || !IsWindowVisible(surface.window) ||
            (!opening && !IsWindowVisible(reader)) || !keepReaderAbove(reader, surface.window, opening)) {
            close();
            return;
        }
        // Z order also matters in direct fullscreen. Only projected input needs
        // an additional surface over the margins outside the reading panel.
        if (!surface.projectedInput) {
            close();
            return;
        }
        if (!window) {
            static const ATOM cls = [] {
                WNDCLASSW wc{};
                wc.lpfnWndProc = proc;
                wc.hInstance = GetModuleHandleW(nullptr);
                wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
                wc.lpszClassName = className;
                return RegisterClassW(&wc);
            }();
            if (!cls) return;
            window =
                CreateWindowExW(WS_EX_NOREDIRECTIONBITMAP | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, className, nullptr,
                                WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
            if (!window) return;
        }
        // Insert directly above the picture. This keeps the panel and toolbar
        // usable and lets an existing IB mouse gesture finish its handoff.
        const HWND above = GetWindow(surface.window, GW_HWNDPREV);
        if (!above) {
            close();
            return;
        }
        RECT current{};
        UINT flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_SHOWWINDOW;
        if (above == window) {
            if (IsWindowVisible(window) && GetWindowRect(window, &current) && EqualRect(&target, &current)) return;
            flags |= SWP_NOZORDER;
        }
        if (!SetWindowPos(window, above, target.left, target.top, target.right - target.left,
                          target.bottom - target.top, flags))
            close();
    }
};
}
