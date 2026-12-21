#pragma once
#include "GuideProtocol.hpp"
#include <array>
#include <optional>
#include <string_view>

namespace guide::reading {
inline constexpr std::array keys{VK_NEXT, VK_PRIOR, VK_RIGHT, VK_LEFT, VK_HOME, VK_END, VK_SPACE};

constexpr float opacity = .94f, bodyFont = 20.f, originalFont = 16.f;
constexpr float textInset = 66.f, stepGap = 4.f;

struct Layout {
    float x, y, width, height, scale, sidebar;
    float inset, controlInset, readerX, readerWidth, tocX, tocWidth, contentTop, contentBottom, footerY;
    bool compact;
};

struct HeaderLayout {
    float top, rowHeight, titleWidth, closeWidth, sourceX, sourceY, sourceWidth, attributionY, ruleY, contentTop;
};

inline HeaderLayout header(const Layout& layout, int sourceCount, bool attribution) {
    const float s = layout.scale, inset = layout.controlInset, available = layout.width - 2 * inset;
    const float top = (layout.compact ? 6.f : 9.f) * s, rowHeight = (layout.compact ? 24.f : 27.f) * s;
    const float closeWidth = (layout.compact ? 46.f : 52.f) * s, gap = 8 * s;
    const float preferredSources =
        (sourceCount * (layout.compact ? 59.f : 70.f) + std::max(0, sourceCount - 1) * 4.f) * s;
    const bool inlineSources = sourceCount > 0 && available >= preferredSources + closeWidth + 2 * gap + 86 * s;
    const float sourceWidth = std::min(preferredSources, available);
    const float titleWidth = available - closeWidth - gap - (inlineSources ? sourceWidth + gap : 0);
    const float sourceX = inlineSources ? layout.width - inset - closeWidth - gap - sourceWidth : inset;
    const float sourceY = inlineSources ? top : top + rowHeight + 4 * s;
    const float rowBottom = (sourceCount > 0 && !inlineSources ? sourceY : top) + rowHeight;
    const float attributionY = rowBottom + 3 * s, ruleY = attribution ? attributionY + 15 * s : rowBottom + 4 * s;
    return {top,     rowHeight,   titleWidth,   closeWidth, sourceX,
            sourceY, sourceWidth, attributionY, ruleY,      ruleY + 5 * s};
}

inline bool attributionBesideFlowModes(const Layout& layout) {
    return layout.width - 2 * layout.controlInset >= 300 * layout.scale;
}

inline float flowModeHeight(const Layout& layout) {
    return (layout.compact ? 23.f : 26.f) * layout.scale;
}

inline Layout layout(float width, float height, float dpi = 96.f) {
    const float density = std::clamp(dpi / 96.f, 1.f, 3.f);
    const bool compact = width / density < 820 || height / density < 600;
    // Fit the controls at the desktop DPI, with a smaller logical scale on very short windows.
    const float scale = std::min(density, std::max(.8f, std::min(width / 440.f, height / 360.f)));
    const float w = std::min(width * (compact ? .96f : .92f), 1160 * scale), h = height * (compact ? .94f : .90f);
    const float navigation = w >= 820 * scale ? (compact ? 168.f : 184.f) * scale : 0;
    const float toc = !compact && w >= 1056 * scale ? 136 * scale : 0;
    const float gaps = (navigation > 0 ? 24 * scale : 0) + (toc > 0 ? 24 * scale : 0);
    const float reader = std::min(640 * scale, w - (compact ? 28.f : 48.f) * scale - navigation - toc - gaps);
    const float inset = (w - navigation - toc - gaps - reader) / 2;
    const float readerX = inset + navigation + (navigation > 0 ? 24 * scale : 0);
    const float controlInset = (compact ? 12.f : 20.f) * scale;
    return {(width - w) / 2,
            (height - h) / 2,
            w,
            h,
            scale,
            navigation,
            inset,
            controlInset,
            readerX,
            reader,
            readerX + reader + (toc > 0 ? 24 * scale : 0),
            toc,
            (compact ? 56.f : 86.f) * scale,
            h - 10 * scale,
            h - 10 * scale,
            compact};
}

struct Style {
    float body, original, heading, padding, stagePadding, gap, label, alternative, alternativeOriginal;
};

inline Style style(bool compact) {
    return compact ? Style{16, 13, 18, 10, 18, 2, 10, 13, 12} : Style{20, 16, 22, 14, 24, 4, 12, 16, 15};
}

enum class Backend : LONG {
    Addon = 1,
    Window = 2
};

inline void reportLayout(Header& h, const Layout& layout, Backend backend, bool original, int fontRoles) {
    h.panelWidth = LONG(layout.width);
    h.panelHeight = LONG(layout.height);
    h.bodyFontPx = LONG(style(layout.compact).body * layout.scale);
    h.showOriginal = original;
    h.readerBackend = LONG(backend);
    h.readingWidth = LONG(layout.readerWidth);
    h.navigationWidth = LONG(layout.sidebar);
    h.indexWidth = LONG(layout.tocWidth);
    h.layoutMode = layout.tocWidth > 0 ? 3 : layout.sidebar > 0 ? 2 : 1;
    h.fontRoles = fontRoles;
}

inline constexpr std::string_view noteSeparator = " · ";

inline std::string routeName(const Route& route) {
    return route.title.substr(0, route.title.find(noteSeparator));
}

inline std::optional<std::string> routeNote(const Route& route) {
    auto split = route.title.find(noteSeparator);
    if (split == std::string::npos) return std::nullopt;
    return route.title.substr(split + noteSeparator.size());
}

inline int stepCount(const Route& route) {
    return route.steps.empty() ? 0 : route.steps.back().number;
}

inline std::string overviewMeta(const Route& route, bool compact) {
    return route.from + " → " + route.to + (compact ? " · " + std::to_string(stepCount(route)) + "步" : "");
}

inline float rowInset(int count, bool compact = false) {
    return (compact ? 54.f : textInset) + std::max(0, int(std::to_string(std::max(1, count)).size()) - 2) * 7.f;
}

inline int stepCount(const Document& document) {
    int count = 0;
    for (const auto& route : document.routes)
        count += stepCount(route);
    return count;
}

inline std::string position(const Route& route, int index) {
    const int total = stepCount(route);
    if (total == 0) return "—";
    const int at = std::clamp(index, 0, int(route.steps.size()) - 1);
    const int number = std::clamp(route.steps[at].number + (route.steps[at].heading ? 1 : 0), 1, total);
    return std::to_string(number) + " / " + std::to_string(total);
}

inline std::string sectionAt(const Route& route, int index) {
    for (int i = std::min(index, int(route.steps.size()) - 1); i >= 0; --i)
        if (route.steps[i].heading)
            return route.steps[i].display.empty() ? route.steps[i].original : route.steps[i].display;
    return "步骤";
}

template <class T> inline const std::string& primary(const T& step) {
    return step.display.empty() ? step.original : step.display;
}

template <class T> inline bool translated(const T& step) {
    return !step.display.empty() && step.display != step.original;
}

// Both renderers use the same paragraph order and baselines. The backend owns
// glyph measurement (font roles differ between ImGui and GDI+).
template <class Color, class Draw>
inline float drawStep(const Step& step, float y, float scale, bool original, bool compact, Color ink, Color accent,
                      Color muted, Color marker, Draw draw) {
    const auto type = style(compact);
    auto line = [&](const std::string& value, float font, Color color, int role = 0) {
        y += draw(value, y, font, color, role);
    };
    y += (step.heading ? (compact ? 10.f : 13.f) : (compact ? 4.f : 5.f)) * scale;
    line(primary(step), step.heading ? type.heading : type.body, step.heading ? accent : ink, step.heading ? 2 : 0);
    const float gap = (compact ? 4.f : 6.f) * scale;
    if (original && translated(step)) {
        y += gap;
        line(step.original, type.original, muted);
    }
    if (step.achievement) {
        y += gap;
        line("成就相关", type.label, marker);
    }
    if (!step.alternatives.empty()) {
        y += (compact ? 5.f : 7.f) * scale;
        line("其他选项", type.label, muted);
        y += (compact ? 3.f : 5.f) * scale;
        const float space = (compact ? 3.f : 4.f) * scale;
        for (const auto& alt : step.alternatives) {
            line("· " + primary(alt), type.alternative, muted);
            y += space;
            if (original && translated(alt)) {
                line(alt.original, type.alternativeOriginal, muted);
                y += space;
            }
        }
    }
    return y;
}

template <class Measure>
inline float rowHeight(const Step& step, float width, float scale, bool original, Measure measure,
                       float inset = textInset, bool compact = false) {
    const auto type = style(compact);
    const float textWidth = std::max(32 * scale, width - (inset + 12) * scale);
    float h = (step.heading ? type.stagePadding : type.padding) * scale +
              measure(primary(step), textWidth, step.heading ? type.heading : type.body, step.heading ? 2 : 0);
    if (original && translated(step))
        h += (compact ? 4.f : 6.f) * scale + measure(step.original, textWidth, type.original, 0);
    if (step.achievement) h += (compact ? 14.f : 18.f) * scale;
    if (!step.alternatives.empty()) {
        h += (compact ? 18.f : 24.f) * scale;
        for (const auto& a : step.alternatives) {
            h += measure("· " + primary(a), textWidth, type.alternative, 0) + (compact ? 3.f : 4.f) * scale;
            if (original && translated(a))
                h += measure(a.original, textWidth, type.alternativeOriginal, 0) + (compact ? 3.f : 4.f) * scale;
        }
    }
    return h + type.gap * scale;
}

// One layout per renderer. Only the revision of the decoded snapshot may key a cache:
// the producer can already be publishing another document during a paint.
struct Rows {
    LONG revision = -1;
    int route = -1;
    bool original = false, compact = false;
    float width = 0, scale = 0, inset = 0;
    std::vector<float> offsets;

    template <class Measure>
    const std::vector<float>& prepare(const Document& d, int index, bool show, bool isCompact, float w, float s,
                                      Measure measure) {
        if (revision == d.revision && route == index && original == show && compact == isCompact && width == w &&
            scale == s)
            return offsets;
        const auto& selected = d.routes[index];
        const float margin = rowInset(stepCount(selected), isCompact);
        std::vector<float> next;
        next.reserve(selected.steps.size() + 1);
        next.push_back(0);
        for (const auto& step : selected.steps)
            next.push_back(next.back() + rowHeight(step, w, s, show, measure, margin, isCompact));
        *this = {d.revision, index, show, isCompact, w, s, margin, std::move(next)};
        return offsets;
    }

    static int first(const std::vector<float>& y, float top, int count) {
        return std::clamp(int(std::upper_bound(y.begin(), y.end(), top) - y.begin()) - 1, 0,
                          std::max(0, count - 1));
    }
};
}
