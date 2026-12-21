#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <stdexcept>
#include <string>
#include <vector>

namespace guide {
constexpr unsigned magic = 0x31474f54, version = 4, capacity = 16 * 1024 * 1024;

struct Header {
    unsigned magic, version;
    volatile LONG sequence, length, visible, interactive;
    volatile LONG64 rendererPulse, hostPulse;
    LONG pid;
    volatile LONG status;
    LONG64 created;
    volatile LONG command, argument, route, step, graph, hotkey;
    volatile LONG mouseSample;
    LONG selected;
    float opacity, fontSize;
    LONG flowNodes, flowEdges, flowSelected, flowZoom;
    LONG ownerPid, readerAck;
    volatile LONG64 lastToggle;
    volatile LONG renderedFrames, gameFrames, injectResult, renderApi;
    LONG guideChannel, sourceFlags;
    volatile LONG64 presentationPulse, windowedPulse, navigationPulse;
    volatile LONG channel, everOpened;
    volatile LONG panelWidth, panelHeight, bodyFontPx, visibleSteps, scrollY, showOriginal, readerBackend,
        lightTheme, dpi;
    volatile LONG readingWidth, navigationWidth, indexWidth, overflowRows, rowPitch, visibleStage, readingFirst,
        layoutMode, fontRoles;

    void openRoute(LONG index, LONG position = 0) {
        route = index;
        step = position;
        graph = 0;
    }

    void selectSource(LONG index) {
        argument = index;
        MemoryBarrier();
        command = 1;
    }
};

static_assert(sizeof(Header) == 256 && offsetof(Header, lastToggle) == 120);
static_assert(offsetof(Header, panelWidth) == 184 && offsetof(Header, readerBackend) == 208);
static_assert(offsetof(Header, presentationPulse) == 152 && offsetof(Header, windowedPulse) == 160 &&
              offsetof(Header, navigationPulse) == 168);

inline bool freshPulse(ULONGLONG pulse, ULONGLONG now, ULONGLONG age) {
    return pulse != 0 && now >= pulse && now - pulse < age;
}

inline bool rendererActive(Header* header, ULONGLONG now, ULONGLONG age = 1300) {
    return freshPulse(ULONGLONG(InterlockedCompareExchange64(&header->rendererPulse, 0, 0)), now, age);
}

inline bool windowedPresentation(Header* header, ULONGLONG now) {
    return freshPulse(ULONGLONG(InterlockedCompareExchange64(&header->windowedPulse, 0, 0)), now, 1300);
}
// A short lease gives the companion the physical display surface. The sign
// distinguishes a scaler (source-side IME) from an ordinary window (native EDIT).
enum class CompanionSurface {
    None,
    Window,
    Scaled
};

inline CompanionSurface companionSurface(Header* header, ULONGLONG now) {
    const LONG64 lease = InterlockedCompareExchange64(&header->presentationPulse, 0, 0);
    const ULONGLONG tick = lease < 0 ? 0ULL - ULONGLONG(lease) : ULONGLONG(lease);
    if (!freshPulse(tick, now, 1000)) return CompanionSurface::None;
    return lease < 0 ? CompanionSurface::Window : CompanionSurface::Scaled;
}

inline int shortcutKey(int shortcut) {
    return shortcut & 255;
}

inline UINT shortcutModifiers(int shortcut) {
    return UINT(shortcut >> 16) & 7U;
}

inline UINT activeModifiers() {
    return ((GetAsyncKeyState(VK_MENU) & 0x8000) ? MOD_ALT : 0U) |
           ((GetAsyncKeyState(VK_CONTROL) & 0x8000) ? MOD_CONTROL : 0U) |
           ((GetAsyncKeyState(VK_SHIFT) & 0x8000) ? MOD_SHIFT : 0U) |
           (((GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000) ? MOD_WIN : 0U);
}

inline bool shortcutMatches(int shortcut, UINT modifiers) {
    return shortcutModifiers(shortcut) == modifiers;
}

// The companion samples outside the game's input hooks. Tick and left-button
// state share the former reserved field; zero means no companion observation.
inline LONG mouseSample(bool down, ULONGLONG tick) {
    return LONG(((DWORD(tick) & 0x3fffffffU) << 1) | (down ? 1U : 0U));
}

inline bool mouseReleasedAfter(LONG sample, ULONGLONG started, ULONGLONG now) {
    if (!sample || (sample & 1)) return false;
    const DWORD mask = 0x3fffffffU, tick = DWORD(sample) >> 1;
    const DWORD after = (tick - DWORD(started)) & mask;
    return ((DWORD(now) - tick) & mask) < 400 && after > 0 && after < 0x20000000U;
}

struct Alternative {
    std::string original, display;
    bool machine = false;
};

struct Step {
    std::string kind, original, display;
    bool machine = false;
    std::string saveKey;
    bool achievement = false, heading = false;
    std::vector<Alternative> alternatives;
    int number = 0, chapter = 0;

    bool anchor() const { return heading || kind == "save" || kind == "load"; }
};

struct Route {
    std::string key, title, from, to;
    std::vector<Step> steps;
};

struct Point {
    float x = 0, y = 0;
};

struct FlowNode {
    std::string kind, label, endingType;
    float x, y, width, height;
};

struct FlowEdge {
    int from, to, route, start, count, choices, section;
    bool unlock;
    std::vector<Point> points;
    Point label;
};

struct Flow {
    float width = 0, height = 0;
    bool truncated = false;
    std::vector<FlowNode> nodes;
    std::vector<FlowEdge> edges;
};

struct ReadingBlock {
    std::string kind, text;
    std::vector<std::vector<std::string>> rows;
};

// The wire always uses RGBA. Decode each revision directly for its renderer
// so the window host never keeps a second, full-size page between draws.
enum class PixelOrder {
    Rgba,
    Bgra
};

struct Reading {
    bool present = false, network = false, guides = false, notes = false;
    int channel = 0, file = 0, page = 0, pages = 0, width = 0, height = 0;
    float progress = 0, zoom = 1;
    std::string notice, label;
    std::vector<std::string> files;
    std::vector<ReadingBlock> blocks;
    std::vector<BYTE> pixels;
};

struct Document {
    std::string title, attribution, status;
    std::vector<std::string> sources;
    std::vector<Route> routes;
    Flow flow;
    Reading reading;
    LONG revision = -1;

    int routeIndex(int requested) const {
        return routes.empty() ? -1 : std::clamp(requested, 0, int(routes.size()) - 1);
    }
};

struct Cursor {
    const BYTE* data;
    size_t size, offset = 0;

    int number() {
        if (offset + 4 > size) throw std::runtime_error("wire");
        int n;
        memcpy(&n, data + offset, 4);
        offset += 4;
        return n;
    }

    int count(int maximum) {
        int n = number();
        if (n < 0 || n > maximum) throw std::runtime_error("count");
        return n;
    }

    bool flag() { return count(1) != 0; }

    float real() {
        int bits = number();
        float value;
        memcpy(&value, &bits, 4);
        if (!std::isfinite(value) || value < 0 || value > 32768) throw std::runtime_error("geometry");
        return value;
    }

    std::string text() {
        const int n = count(131072);
        if (offset + n > size) throw std::runtime_error("text");
        std::string value(reinterpret_cast<const char*>(data + offset), n);
        offset += n;
        if (value.find('\0') != std::string::npos ||
            (n && MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), n, nullptr, 0) == 0))
            throw std::runtime_error("utf8");
        return value;
    }
};

// Same section order as GuideOverlayWire.Encode. Derive display offsets locally.
inline Step readStep(Cursor& c) {
    Step step;
    step.kind = c.text();
    step.original = c.text();
    step.display = c.text();
    step.machine = c.flag();
    step.saveKey = c.text();
    step.achievement = c.flag();
    step.heading = c.flag();
    for (int remaining = c.count(128); remaining--;) {
        Alternative choice;
        choice.original = c.text();
        choice.display = c.text();
        choice.machine = c.flag();
        step.alternatives.push_back(std::move(choice));
    }
    return step;
}

inline void readRoutes(Cursor& c, std::vector<Route>& routes) {
    int total = 0;
    for (int n = c.count(2048); n--;) {
        Route route;
        route.key = c.text();
        route.title = c.text();
        route.from = c.text();
        route.to = c.text();
        int steps = c.count(16384);
        if ((total += steps) > 16384) throw std::runtime_error("steps");
        // Derived once per decoded route, never serialized. Headings do not count as choices.
        route.steps.reserve(steps);
        int number = 0, chapter = 0;
        while (steps--) {
            auto step = readStep(c);
            if (step.anchor()) chapter = int(route.steps.size());
            if (!step.heading) ++number;
            step.number = number;
            step.chapter = chapter;
            route.steps.push_back(std::move(step));
        }
        routes.push_back(std::move(route));
    }
}

inline void readFlow(Cursor& c, Flow& flow, const std::vector<Route>& routes) {
    flow.width = c.real();
    flow.height = c.real();
    flow.truncated = c.flag();
    for (int n = c.count(512); n--;) {
        FlowNode node;
        node.kind = c.text();
        node.label = c.text();
        node.endingType = c.text();
        node.x = c.real();
        node.y = c.real();
        node.width = c.real();
        node.height = c.real();
        flow.nodes.push_back(std::move(node));
    }
    int points = 0;
    for (int n = c.count(768); n--;) {
        FlowEdge edge;
        edge.from = c.count(511);
        edge.to = c.count(511);
        edge.route = c.count(2047);
        edge.start = c.count(16384);
        edge.count = c.count(16384);
        edge.choices = c.count(16384);
        edge.section = c.count(511);
        edge.unlock = c.flag();
        if (edge.from >= int(flow.nodes.size()) || edge.to >= int(flow.nodes.size()) ||
            edge.route >= int(routes.size()) || edge.start > int(routes[edge.route].steps.size()) - edge.count ||
            edge.choices > edge.count)
            throw std::runtime_error("flow reference");
        int length = c.count(1024);
        if (length < 4 || (length - 1) % 3 != 0 || (points += length) > 32768)
            throw std::runtime_error("flow points");
        while (length--)
            edge.points.push_back({c.real(), c.real()});
        edge.label = {c.real(), c.real()};
        flow.edges.push_back(std::move(edge));
    }
}

inline void readReading(Cursor& c, Reading& reading, PixelOrder order) {
    reading.present = true;
    reading.channel = c.count(2);
    reading.network = c.flag();
    reading.guides = c.flag();
    reading.notes = c.flag();
    for (int n = c.count(128); n--;)
        reading.files.push_back(c.text());
    reading.file = c.count(127);
    reading.page = c.count(2000);
    reading.pages = c.count(2000);
    reading.notice = c.text();
    reading.label = c.text();
    for (int n = c.count(2048); n--;) {
        ReadingBlock block;
        block.kind = c.text();
        block.text = c.text();
        for (int rows = c.count(128); rows--;) {
            std::vector<std::string> row;
            for (int columns = c.count(128); columns--;)
                row.push_back(c.text());
            block.rows.push_back(std::move(row));
        }
        reading.blocks.push_back(std::move(block));
    }
    reading.width = c.count(4096);
    reading.height = c.count(4096);
    int size = c.count(12000000);
    if (int64_t(reading.width) * reading.height > 3000000 || size != int64_t(reading.width) * reading.height * 4 ||
        c.offset + size > c.size)
        throw std::runtime_error("pixels");
    reading.pixels.assign(c.data + c.offset, c.data + c.offset + size);
    if (order == PixelOrder::Bgra) {
        for (size_t i = 0; i < reading.pixels.size(); i += 4)
            std::swap(reading.pixels[i], reading.pixels[i + 2]);
    }
    c.offset += size;
    reading.progress = c.real();
    reading.zoom = c.real();
    if (reading.progress > 1 || reading.zoom < .6f || reading.zoom > 4) throw std::runtime_error("position");
}

inline Document decode(const std::vector<BYTE>& data, PixelOrder order = PixelOrder::Rgba) {
    Cursor c{data.data(), data.size()};
    Document document;
    document.title = c.text();
    document.attribution = c.text();
    document.status = c.text();
    for (int n = c.count(128); n--;)
        document.sources.push_back(c.text());
    readRoutes(c, document.routes);
    if (c.flag()) readFlow(c, document.flow, document.routes);
    if (c.flag()) readReading(c, document.reading, order);
    if (c.offset != c.size) throw std::runtime_error("trailing");
    return document;
}

inline bool validName(const std::wstring& name) {
    const std::wstring prefix = L"Local\\TheOrder.Guide.";
    return name.size() == prefix.size() + 32 && name.compare(0, prefix.size(), prefix) == 0 &&
           std::all_of(name.begin() + prefix.size(), name.end(),
                       [](wchar_t c) { return (c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f'); });
}

inline LONG64 creation(HANDLE process) {
    FILETIME c{}, e{}, k{}, u{};
    return GetProcessTimes(process, &c, &e, &k, &u) ? (LONG64(c.dwHighDateTime) << 32) | c.dwLowDateTime : 0;
}

class Connection {
    const PixelOrder pixelOrder;
    HANDLE mapping = nullptr;
    BYTE* memory = nullptr;

  public:
    Header* header = nullptr;
    Document document;

    explicit Connection(PixelOrder order = PixelOrder::Rgba) : pixelOrder(order) {}

    Connection(const Connection&) = delete;

    bool open(const std::wstring& name) {
        if (!validName(name)) return false;
        mapping = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name.c_str());
        if (!mapping) return false;
        memory = static_cast<BYTE*>(MapViewOfFile(mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, capacity));
        if (!memory) {
            CloseHandle(mapping);
            mapping = nullptr;
            return false;
        }
        header = reinterpret_cast<Header*>(memory);
        return header->magic == magic && header->version == version;
    }

    bool live() const {
        const auto now = static_cast<LONG64>(GetTickCount64());
        return header && header->hostPulse > 0 && now >= header->hostPulse && now - header->hostPulse < 5000;
    }

    bool refresh() {
        if (!live()) return false;
        LONG seq = header->sequence;
        if (seq == document.revision || (seq & 1)) return true;
        MemoryBarrier();
        LONG length = header->length;
        if (length < 0 || length > LONG(capacity - sizeof(Header))) return false;
        std::vector<BYTE> data(length);
        memcpy(data.data(), memory + sizeof(Header), length);
        MemoryBarrier();
        if (seq != header->sequence || (header->sequence & 1)) return true;
        try {
            document = decode(data, pixelOrder);
            document.revision = seq;
        } catch (...) {
            return false;
        }
        return true;
    }

    void toggle() {
        if (!header) return;
        LONG64 now = static_cast<LONG64>(GetTickCount64()), previous = header->lastToggle;
        if (now - previous < 220 || InterlockedCompareExchange64(&header->lastToggle, now, previous) != previous)
            return;
        InterlockedXor(&header->visible, 1);
        InterlockedExchange(&header->interactive, header->visible ? 1 : 0);
        if (header->visible) InterlockedExchange(&header->everOpened, 1);
    }

    bool request(int command, int argument) {
        if (!header || header->command) return false;
        header->argument = argument;
        MemoryBarrier();
        InterlockedExchange(&header->command, command);
        return true;
    }

    bool navigate() {
        if (!header) return false;
        auto* stamp = &header->navigationPulse;
        LONG64 now = static_cast<LONG64>(GetTickCount64()), previous = *stamp;
        return now - previous >= 220 && InterlockedCompareExchange64(stamp, now, previous) == previous;
    }

    void close() {
        if (memory) UnmapViewOfFile(memory);
        if (mapping) CloseHandle(mapping);
        memory = nullptr;
        mapping = nullptr;
        header = nullptr;
    }

    ~Connection() { close(); }
};

inline const char* kind(const std::string& k) {
    return k == "save" ? "存档" : k == "load" ? "读档" : k == "choice" ? "选择" : k == "action" ? "操作" : "提示";
}
}
