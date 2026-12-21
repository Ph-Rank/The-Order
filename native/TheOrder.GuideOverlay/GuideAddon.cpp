#include "GuideFlowCanvas.hpp"
#include "GuideLocalReader.hpp"
#include "GuidePresentation.hpp"
#include "GuideChat.hpp"
#define ImTextureID ImU64
#include <imgui.h>
#include <reshade.hpp>
#include <imm.h>
#include <d3d9.h>
#include <dxgi.h>
#pragma comment(lib, "imm32.lib")

static guide::Connection connection;
static guide::chat::Connection gameChat;
static guide::chat::Canvas chatCanvas;
static char chatInput[guide::chat::inputBytes]{};
static LONG chatDraftRevision = -1;
static bool chatFocused = false;
static HWND chatImeWindow = nullptr;
static HIMC chatImeOwned = nullptr, chatImePrevious = nullptr;

static int chatEditState(ImGuiInputTextCallbackData* data) {
    if (auto* h = gameChat.h; h && (h->caret != data->CursorPos || h->selectionStart != data->SelectionStart ||
                                    h->selectionEnd != data->SelectionEnd)) {
        h->caret = data->CursorPos;
        h->selectionStart = data->SelectionStart;
        h->selectionEnd = data->SelectionEnd;
        InterlockedIncrement(&h->editorSequence);
    }
    return 0;
}

static void chatIme(HWND window, bool focused) {
    if (!focused || chatImeWindow && chatImeWindow != window) {
        if (chatImeOwned) {
            ImmAssociateContext(chatImeWindow, chatImePrevious);
            ImmDestroyContext(chatImeOwned);
        }
        chatImeOwned = chatImePrevious = nullptr;
        chatImeWindow = nullptr;
        if (!focused) return;
    }
    if (!chatImeWindow) {
        chatImeWindow = window;
        HIMC existing = ImmGetContext(window);
        if (existing)
            ImmReleaseContext(window, existing);
        else {
            chatImeOwned = ImmCreateContext();
            chatImePrevious = ImmAssociateContext(window, chatImeOwned);
        }
    }
    HIMC context = ImmGetContext(window);
    if (!context) return;
    POINT pos{gameChat.h->imeX, gameChat.h->imeY};
    ScreenToClient(window, &pos);
    CANDIDATEFORM candidate{};
    candidate.dwStyle = CFS_CANDIDATEPOS;
    candidate.ptCurrentPos = pos;
    ImmSetCandidateWindow(context, &candidate);
    COMPOSITIONFORM composition{};
    composition.dwStyle = CFS_POINT;
    composition.ptCurrentPos = pos;
    ImmSetCompositionWindow(context, &composition);
    ImmReleaseContext(window, context);
}

static void captureGameFrame(reshade::api::effect_runtime* runtime) {
    auto* h = gameChat.h;
    if (!h || h->captureRequest == h->captureAck) return;
    int request = h->captureRequest;
    uint32_t width = 0, height = 0;
    runtime->get_screenshot_width_and_height(&width, &height);
    using reshade::api::format;
    auto pixelFormat = reshade::api::format_to_default_typed(
        runtime->get_device()->get_resource_desc(runtime->get_current_back_buffer()).texture.format, 0);
    const bool bgra = pixelFormat == format::b8g8r8a8_unorm || pixelFormat == format::b8g8r8x8_unorm;
    if (width < 1 || height < 1 || width > 8192 || height > 8192 || uint64_t(width) * height > 20000000 ||
        (!bgra && pixelFormat != format::r8g8b8a8_unorm && pixelFormat != format::r8g8b8x8_unorm)) {
        gameChat.failFrame(request);
        return;
    }
    std::vector<BYTE> pixels(size_t(width) * height * 4);
    if (runtime->capture_screenshot(pixels.data()))
        gameChat.frame(request, pixels.data(), int(width), int(height), int(width * 4), bgra);
    else
        gameChat.failFrame(request);
    SecureZeroMemory(pixels.data(), pixels.size());
}

static void chatEditor(reshade::api::effect_runtime* runtime, guide::flow::Rect box, bool hidden) {
    auto* h = gameChat.h;
    if (!h) return;
    auto* main = connection.header;
    InterlockedExchange64(&h->inputPulse, LONG64(GetTickCount64()));
    LONG revision = h->draftSequence;
    if (!(revision & 1) && revision != chatDraftRevision) {
        auto text = gameChat.draft();
        memcpy(chatInput, text.c_str(), std::min(text.size() + 1, sizeof(chatInput)));
        chatInput[sizeof(chatInput) - 1] = 0;
        chatDraftRevision = revision;
    }
    if (!h->focus) {
        chatFocused = false;
        chatIme(static_cast<HWND>(runtime->get_hwnd()), false);
        return;
    }
    if (!hidden) {
        POINT at{LONG(box.x + 12), LONG(box.y + 26)};
        ClientToScreen(static_cast<HWND>(runtime->get_hwnd()), &at);
        h->imeX = at.x;
        h->imeY = at.y;
    }
    chatIme(static_cast<HWND>(runtime->get_hwnd()), true);
    // Exact zero makes ImGui skip the editor (including keyboard input). Keep
    // layout active while every rendered alpha still rounds to zero in RGBA8.
    if (hidden) {
        ImGui::SetNextWindowPos({0, 0});
        ImGui::SetNextWindowSize({400, 120});
        ImGui::PushStyleVar(ImGuiStyleVar_Alpha, 1.f / 1024.f);
        ImGui::Begin("TheOrderChatKeyboard", nullptr,
                     ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoBackground |
                         ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoMouseInputs);
    } else
        ImGui::SetCursorScreenPos({box.x + 8, box.y + 6});
    if (!chatFocused) ImGui::SetKeyboardFocusHere();
    ImGui::PushStyleColor(ImGuiCol_FrameBg, {0, 0, 0, 0});
    ImGui::PushStyleColor(ImGuiCol_FrameBgHovered, {0, 0, 0, 0});
    ImGui::PushStyleColor(ImGuiCol_FrameBgActive, {0, 0, 0, 0});
    auto inputFlags = ImGuiInputTextFlags_EnterReturnsTrue | ImGuiInputTextFlags_CallbackAlways |
                      (ImGui::GetIO().KeyShift ? 0 : ImGuiInputTextFlags_CtrlEnterForNewLine);
    bool enter = ImGui::InputTextMultiline("##GameChatInput", chatInput, sizeof(chatInput),
                                           hidden ? ImVec2(380, 90)
                                                  : ImVec2(std::max(30.f, box.w - 16), std::max(25.f, box.h - 12)),
                                           inputFlags, chatEditState);
    ImGui::PopStyleColor(3);
    chatFocused = true;
    std::string text(chatInput);
    if (text != gameChat.draft()) {
        gameChat.draft(text);
        chatDraftRevision = h->draftSequence;
    }
    if (enter && !gameChat.state.busy && !text.empty() && gameChat.request(1, 0, text)) h->focus = 0;
    if (ImGui::IsKeyPressed(ImGuiKey_Escape)) {
        h->focus = 0;
        chatFocused = false;
    }
    if (hidden) {
        ImGui::End();
        ImGui::PopStyleVar();
    }
    if (main->visible) runtime->block_input_next_frame();
}

static bool attempted = false, keyDown = false, showOriginal = false;
using guide::reading::keys;
static bool readingKeysDown[keys.size()]{};
static int selectedSource = -1, previousRoute = -1, previousStep = -1;
static ImVec4 ink(.95f, .96f, .99f, 1), muted(.66f, .72f, .82f, 1), accent(.72f, .81f, 1, 1);
static bool light = false;
static bool compactWindow = false;
static bool jumpRequested = false;
static int pageMotion = 0;
static guide::local::State localState;
static ULONGLONG pointerDownAt = 0;

struct LocalTexture {
    reshade::api::effect_runtime* runtime = nullptr;
    reshade::api::resource resource{};
    reshade::api::resource_view view{};
    LONG revision = -1;

    void clear() {
        if (runtime && resource.handle) {
            runtime->get_command_queue()->wait_idle();
            auto* device = runtime->get_device();
            if (view.handle) device->destroy_resource_view(view);
            device->destroy_resource(resource);
        }
        resource = {};
        view = {};
        revision = -1;
        runtime = nullptr;
    }

    void update(reshade::api::effect_runtime* current, const guide::Reading& page, LONG value) {
        if (runtime == current && revision == value) return;
        clear();
        runtime = current;
        revision = value;
        if (page.pixels.empty()) return;
        using namespace reshade::api;
        subresource_data data{const_cast<BYTE*>(page.pixels.data()), uint32_t(page.width * 4),
                              uint32_t(page.width * page.height * 4)};
        auto* device = current->get_device();
        if (!device->create_resource(resource_desc(uint32_t(page.width), uint32_t(page.height), 1, 1,
                                                   format::r8g8b8a8_unorm, 1, memory_heap::default_,
                                                   resource_usage::shader_resource),
                                     &data, resource_usage::shader_resource, &resource))
            return;
        if (!device->create_resource_view(resource, resource_usage::shader_resource,
                                          resource_view_desc(format::r8g8b8a8_unorm), &view)) {
            device->destroy_resource(resource);
            resource = {};
        }
    }
};

static LocalTexture localTexture;

static void releaseLocalTexture(reshade::api::effect_runtime* runtime) {
    if (localTexture.runtime == runtime) localTexture.clear();
}

static ImFont* face(int role) {
    auto* atlas = ImGui::GetIO().Fonts;
    if (role == 2 && atlas->Fonts.Size > 2 && atlas->Fonts[2]->IsGlyphInFont(0x4e2d)) return atlas->Fonts[2];
    if (role == 1 && atlas->Fonts.Size > 1) return atlas->Fonts[1];
    return nullptr;
}

static bool plainKey(int key) {
    return guide::activeModifiers() == 0 && (GetAsyncKeyState(key) & 0x8000);
}

static bool edge(bool value, bool& old) {
    bool changed = value && !old;
    old = value;
    return changed;
}

static float measure(const std::string& value, float width, float font, float scale, int role = 0) {
    if (role == 1 && std::any_of(value.begin(), value.end(), [](unsigned char c) { return c >= 128; })) role = 0;
    ImGui::PushFont(face(role), font * scale);
    float h = ImGui::CalcTextSize(value.c_str(), nullptr, false, std::max(20.f, width)).y;
    ImGui::PopFont();
    return h;
}

static void text(const std::string& value, float font, float scale, ImVec4 color = ink, float wrap = 0,
                 int role = 0) {
    if (role == 1 && std::any_of(value.begin(), value.end(), [](unsigned char c) { return c >= 128; })) role = 0;
    ImGui::PushFont(face(role), font * scale);
    ImGui::PushStyleColor(ImGuiCol_Text, color);
    ImGui::PushTextWrapPos(wrap);
    ImGui::TextUnformatted(value.c_str(), value.c_str() + value.size());
    ImGui::PopTextWrapPos();
    ImGui::PopStyleColor();
    ImGui::PopFont();
}

static ImVec4 tone(const guide::Step& step) {
    if (light)
        return step.kind == "save"   ? ImVec4(.58f, .34f, .06f, 1)
               : step.kind == "load" ? ImVec4(.43f, .27f, .69f, 1)
               : step.achievement    ? ImVec4(.13f, .45f, .31f, 1)
                                     : accent;
    return step.kind == "save"   ? ImVec4(1, .76f, .44f, 1)
           : step.kind == "load" ? ImVec4(.78f, .71f, 1, 1)
           : step.achievement    ? ImVec4(.56f, .87f, .72f, 1)
                                 : accent;
}

static guide::reading::Rows heights;
static int readingFirst = 0, chapterFirst = 0;

static void highlightRow(ImDrawList* list, ImVec2 p, float width, float height, float scale) {
    auto fill = guide::flow::readerColors(light).selected;
    list->AddRectFilled(p, {p.x + width, p.y + height}, IM_COL32(fill.r, fill.g, fill.b, fill.a), 6 * scale);
    const float middle = p.y + height / 2;
    list->AddRectFilled({p.x, middle - 8 * scale}, {p.x + 3 * scale, middle + 8 * scale},
                        ImGui::ColorConvertFloat4ToU32(accent), 1.5f * scale);
}

static void stepRow(const guide::Step& step, int index, int selected, float width, float height, float scale,
                    float rowInset) {
    const auto p = ImGui::GetCursorScreenPos();
    auto* list = ImGui::GetWindowDrawList();
    const auto color = tone(step);
    const auto type = guide::reading::style(compactWindow);
    const float inset = rowInset * scale;
    const float available = width - inset - 12 * scale;
    ImGui::PushID(index);
    if (!step.heading) {
        if (index == selected) highlightRow(list, p, width, height - 3 * scale, scale);
        ImGui::SetCursorScreenPos(ImVec2(p.x + (compactWindow ? 5.f : 8.f) * scale, p.y + 6 * scale));
        text((step.number < 10 ? "0" : "") + std::to_string(step.number), type.label, scale, muted, 0, 1);
        ImGui::SetCursorScreenPos(
            ImVec2(p.x + (rowInset - (compactWindow ? 30.f : 35.f)) * scale, p.y + 6 * scale));
        text(guide::kind(step.kind), type.label, scale, color);
    } else {
        ImGui::SetCursorScreenPos(ImVec2(p.x + 5 * scale, p.y + (compactWindow ? 11.f : 14.f) * scale));
        text("阶段", type.label, scale, muted);
        list->AddLine(ImVec2(p.x + inset, p.y + height - 5 * scale),
                      ImVec2(p.x + width - 12 * scale, p.y + height - 5 * scale),
                      light ? IM_COL32(95, 100, 111, 36) : IM_COL32(185, 191, 202, 32), scale);
    }
    const float y =
        guide::reading::drawStep(step, p.y, scale, showOriginal, compactWindow, ink, accent, muted, color,
                                 [&](const std::string& value, float top, float font, ImVec4 textColor, int role) {
                                     ImGui::SetCursorScreenPos(ImVec2(p.x + inset, top));
                                     text(value, font, scale, textColor, ImGui::GetCursorPosX() + available, role);
                                     return measure(value, available, font, scale, role);
                                 });
    if (y > p.y + height) ++connection.header->overflowRows;
    ImGui::SetCursorScreenPos(p);
    if (ImGui::InvisibleButton("step", ImVec2(width, height - 2 * scale))) connection.header->step = index;
    ImGui::PopID();
}

static void reading(const guide::Route& route, int routeIndex, int selected, float scale, bool restore) {
    if (ImGui::BeginChild("steps", ImVec2(0, 0), ImGuiChildFlags_None)) {
        const float width = ImGui::GetContentRegionAvail().x - 8 * scale;
        const bool changedOriginal = heights.route == routeIndex && heights.original != showOriginal;
        const int firstBefore = readingFirst;
        const auto& offsets =
            heights.prepare(connection.document, routeIndex, showOriginal, compactWindow, width, scale,
                            [&](const std::string& value, float wrap, float font, int role) {
                                return measure(value, wrap, font, scale, role);
                            });
        const float y = ImGui::GetScrollY(), viewport = ImGui::GetWindowHeight();
        auto* h = connection.header;
        h->scrollY = LONG(y);
        h->visibleSteps = 0;
        h->overflowRows = 0;
        const auto type = guide::reading::style(compactWindow);
        h->rowPitch = LONG((type.body + type.padding + type.gap) * scale);
        if (!route.steps.empty() && (restore || previousStep != selected)) {
            float target = offsets[selected];
            if (restore || target < y || offsets[selected + 1] > y + viewport) ImGui::SetScrollY(target);
        }
        if (changedOriginal && !route.steps.empty())
            ImGui::SetScrollY(offsets[std::clamp(firstBefore, 0, int(route.steps.size()) - 1)]);
        if (pageMotion) {
            ImGui::SetScrollY(std::max(0.f, y + pageMotion * viewport * .8f));
            pageMotion = 0;
        }
        readingFirst = heights.first(offsets, y + 4 * scale, int(route.steps.size()));
        chapterFirst = route.steps.empty() ? 0 : route.steps[readingFirst].chapter;
        h->readingFirst = readingFirst;
        h->visibleStage = chapterFirst;
        int first =
            std::max(0, int(std::upper_bound(offsets.begin(), offsets.end(), std::max(0.f, y - 80 * scale)) -
                            offsets.begin()) -
                            1);
        for (int i = first; i < int(route.steps.size()) && offsets[i] < y + viewport + 80 * scale; ++i) {
            if (offsets[i + 1] > y && offsets[i] < y + viewport) ++h->visibleSteps;
            ImGui::SetCursorPosY(offsets[i] + 4 * scale);
            stepRow(route.steps[i], i, selected, width, offsets[i + 1] - offsets[i], scale, heights.inset);
        }
        ImGui::SetCursorPosY(offsets.back() + 14 * scale);
        text("本段结束  ·  " + route.to, 13, scale, muted);
        ImGui::Dummy(ImVec2(0, 18 * scale));
    }
    ImGui::EndChild();
}

static void routeList(const guide::Document& document, int selected, float width, float scale) {
    text("路线目录", 13, scale, muted);
    ImGui::Dummy(ImVec2(0, 8 * scale));
    for (int i = 0; i < int(document.routes.size()); ++i) {
        ImGui::PushID(i);
        const auto& route = document.routes[i];
        const auto p = ImGui::GetCursorScreenPos();
        const float wrap = width - 42 * scale;
        const std::string meta = route.to + " · " + std::to_string(guide::reading::stepCount(route)) + "步";
        const float height = measure(guide::reading::routeName(route), wrap, 17, scale, 2) +
                             measure(meta, wrap, 12, scale) + 20 * scale;
        if (i != selected && ImGui::IsMouseHoveringRect(p, ImVec2(p.x + width, p.y + height)))
            ImGui::GetWindowDrawList()->AddRectFilled(
                p, ImVec2(p.x + width, p.y + height),
                light ? IM_COL32(105, 123, 150, 10) : IM_COL32(180, 195, 220, 8), 3 * scale);
        if (i == selected) highlightRow(ImGui::GetWindowDrawList(), p, width, height, scale);
        ImGui::SetCursorScreenPos(ImVec2(p.x + 10 * scale, p.y + 10 * scale));
        text((i + 1 < 10 ? "0" : "") + std::to_string(i + 1), 11, scale, muted, 0, 1);
        ImGui::SetCursorScreenPos(ImVec2(p.x + 34 * scale, p.y + 8 * scale));
        text(guide::reading::routeName(route), 17, scale, i == selected ? accent : ink,
             ImGui::GetCursorPosX() + wrap, 2);
        ImGui::SetCursorScreenPos(ImVec2(
            p.x + 34 * scale, p.y + 12 * scale + measure(guide::reading::routeName(route), wrap, 17, scale, 2)));
        text(meta, 12, scale, muted, ImGui::GetCursorPosX() + wrap);
        ImGui::SetCursorScreenPos(p);
        if (ImGui::InvisibleButton("route", ImVec2(width, height))) {
            connection.header->openRoute(i);
            jumpRequested = true;
        }
        ImGui::Dummy(ImVec2(0, 4 * scale));
        ImGui::PopID();
    }
}

static bool tab(const char* label, bool active, float width, float scale, float height = 0) {
    const auto p = ImGui::GetCursorScreenPos();
    if (!height) height = 26 * scale;
    const bool click = ImGui::InvisibleButton(label, ImVec2(width, height));
    const bool hover = ImGui::IsItemHovered();
    const float font = 13.f;
    ImGui::PushFont(nullptr, font * scale);
    const float labelWidth = ImGui::CalcTextSize(label).x;
    ImGui::PopFont();
    const float labelX = p.x + (width - labelWidth) / 2;
    if (active) {
        const float middle = p.x + width / 2;
        ImGui::GetWindowDrawList()->AddRectFilled({middle - 9 * scale, p.y + height - 3 * scale},
                                                  {middle + 9 * scale, p.y + height - .5f * scale},
                                                  ImGui::ColorConvertFloat4ToU32(accent), scale);
    }
    ImGui::SetCursorScreenPos(ImVec2(labelX, p.y + (height - 18 * scale) / 2));
    text(label, font, scale, active || hover ? ink : muted);
    ImGui::SetCursorScreenPos(ImVec2(p.x + width, p.y));
    return click;
}

static void routeHeader(const guide::Route& route, int index, int count, float width, float scale) {
    auto note = guide::reading::routeNote(route);
    if (compactWindow) {
        text(guide::reading::routeName(route) + " · " + std::to_string(index + 1) + "/" + std::to_string(count), 17,
             scale, ink, ImGui::GetCursorPosX() + width, 2);
        text(route.from + " → " + route.to, 11, scale, muted);
        if (note) text(*note, 12, scale, muted);
        return;
    }
    text("路线 " + std::to_string(index + 1) + " / " + std::to_string(count), 12, scale, muted);
    text(guide::reading::routeName(route), 23, scale, ink, 0, 2);
    text(route.from + "  →  " + route.to, 13, scale, muted);
    if (note) text("说明：" + *note, 13, scale, muted);
}

static void indexList(const guide::Route& route, float width, float scale) {
    text("本段定位", 13, scale, muted);
    ImGui::Dummy(ImVec2(0, 6 * scale));
    bool any = false;
    for (int i = 0; i < int(route.steps.size()); ++i) {
        const auto& step = route.steps[i];
        if (!step.anchor()) continue;
        any = true;
        ImGui::PushID(i);
        const auto p = ImGui::GetCursorScreenPos();
        const float height = measure(guide::reading::primary(step), width - 16 * scale, 14, scale) + 15 * scale;
        if (ImGui::IsMouseHoveringRect(p, ImVec2(p.x + width, p.y + height)))
            ImGui::GetWindowDrawList()->AddRectFilled(
                p, ImVec2(p.x + width, p.y + height),
                light ? IM_COL32(105, 123, 150, 10) : IM_COL32(180, 195, 220, 8), 3 * scale);
        if (i == chapterFirst)
            ImGui::GetWindowDrawList()->AddLine(p, ImVec2(p.x, p.y + height - 3 * scale),
                                                ImGui::ColorConvertFloat4ToU32(accent), 2 * scale);
        ImGui::SetCursorScreenPos(ImVec2(p.x + 10 * scale, p.y + 5 * scale));
        text(guide::reading::primary(step), 14, scale, i == chapterFirst ? ink : muted,
             ImGui::GetCursorPosX() + width - 16 * scale);
        ImGui::SetCursorScreenPos(p);
        if (ImGui::InvisibleButton("anchor", ImVec2(width, height))) {
            connection.header->step = i;
            connection.header->graph = 0;
            jumpRequested = true;
        }
        ImGui::PopID();
    }
    if (!any) text("本段没有独立日期或存读档节点。", 13, scale, muted);
    ImGui::Dummy(ImVec2(0, 16 * scale));
    text("阅读位置", 12, scale, muted);
    text(guide::reading::position(route, readingFirst), 14, scale, ink, 0, 1);
}

static void overview(const guide::Document& document, float scale) {
    if (ImGui::BeginChild("overview", ImVec2(0, 0), ImGuiChildFlags_None)) {
        if (pageMotion) {
            ImGui::SetScrollY(std::max(0.f, ImGui::GetScrollY() + pageMotion * ImGui::GetWindowHeight() * .8f));
            pageMotion = 0;
        }
        for (int i = 0; i < int(document.routes.size()); ++i) {
            const auto& route = document.routes[i];
            ImGui::PushID(i);
            const float width = ImGui::GetContentRegionAvail().x - 8 * scale;
            const auto p = ImGui::GetCursorScreenPos();
            const auto meta = guide::reading::overviewMeta(route, compactWindow);
            const float height = measure(route.title, width - 24 * scale, compactWindow ? 16.f : 19.f, scale, 2) +
                                 measure(meta, width - 24 * scale, compactWindow ? 11.f : 13.f, scale) +
                                 (compactWindow ? 12.f : 43.f) * scale;
            text(route.title, compactWindow ? 16.f : 19.f, scale, ink, ImGui::GetCursorPosX() + width - 24 * scale,
                 2);
            ImGui::SetCursorScreenPos(
                ImVec2(p.x, p.y + measure(route.title, width - 24 * scale, compactWindow ? 16.f : 19.f, scale, 2) +
                                (compactWindow ? 3.f : 8.f) * scale));
            text(meta, compactWindow ? 11.f : 13.f, scale, muted);
            if (!compactWindow)
                text(std::to_string(guide::reading::stepCount(route)) + " 个步骤 · 点击阅读", 12, scale, muted);
            ImGui::GetWindowDrawList()->AddLine(
                ImVec2(p.x, p.y + height - 5 * scale), ImVec2(p.x + width, p.y + height - 5 * scale),
                light ? IM_COL32(95, 100, 111, 32) : IM_COL32(185, 191, 202, 30), scale);
            ImGui::SetCursorScreenPos(p);
            if (ImGui::InvisibleButton("overviewRoute", ImVec2(width, height))) {
                connection.header->openRoute(i);
                jumpRequested = true;
            }
            ImGui::PopID();
        }
    }
    ImGui::EndChild();
}

static guide::flow::State flowState;

struct FlowImGuiPainter {
    ImDrawList* list;

    static ImU32 color(guide::flow::Color c) { return IM_COL32(c.r, c.g, c.b, c.a); }

    void box(guide::flow::Rect r, guide::flow::Color fill, guide::flow::Color stroke, float radius,
             float thickness = 1) {
        list->AddRectFilled({r.x, r.y}, {r.x + r.w, r.y + r.h}, color(fill), radius);
        list->AddRect({r.x, r.y}, {r.x + r.w, r.y + r.h}, color(stroke), radius, 0, thickness);
    }

    void line(guide::Point a, guide::Point b, guide::flow::Color c, float width) {
        list->AddLine({a.x, a.y}, {b.x, b.y}, color(c), width);
    }

    void polyline(const std::vector<guide::Point>& points, guide::flow::Color c, float width) {
        if (points.size() < 2) return;
        std::vector<ImVec2> vertices;
        vertices.reserve(points.size());
        for (auto p : points)
            vertices.emplace_back(p.x, p.y);
        list->AddPolyline(vertices.data(), int(vertices.size()), color(c), 0, width);
    }

    void polygon(const std::vector<guide::Point>& points, guide::flow::Color fill, guide::flow::Color stroke,
                 float thickness = 1) {
        std::vector<ImVec2> vertices;
        for (auto p : points)
            vertices.emplace_back(p.x, p.y);
        list->AddConvexPolyFilled(vertices.data(), int(vertices.size()), color(fill));
        for (size_t i = 0; i < points.size(); ++i)
            line(points[i], points[(i + 1) % points.size()], stroke, thickness);
    }

    void text(const std::string& value, guide::flow::Rect r, float size, guide::flow::Color c, bool center,
              bool strong = false) {
        if (r.w < 4 || r.h < 4) return;
        ImGui::PushFont(nullptr, size);
        std::string label = value;
        if (ImGui::CalcTextSize(label.c_str()).x > r.w - 8) {
            std::vector<size_t> cuts{0};
            for (size_t i = 1; i <= label.size(); ++i)
                if (i == label.size() || (static_cast<unsigned char>(label[i]) & 0xc0) != 0x80) cuts.push_back(i);
            size_t low = 0, high = cuts.size() - 1;
            while (low < high) {
                size_t mid = (low + high + 1) / 2;
                auto part = label.substr(0, cuts[mid]) + "…";
                if (ImGui::CalcTextSize(part.c_str()).x <= r.w - 8)
                    low = mid;
                else
                    high = mid - 1;
            }
            label = label.substr(0, cuts[low]) + "…";
        }
        auto measured = ImGui::CalcTextSize(label.c_str());
        list->PushClipRect({r.x, r.y}, {r.x + r.w, r.y + r.h}, true);
        list->AddText(ImGui::GetFont(), size,
                      {center ? r.x + (r.w - measured.x) / 2 : r.x + 4, r.y + (r.h - measured.y) / 2}, color(c),
                      label.c_str());
        if (strong)
            list->AddText(ImGui::GetFont(), size,
                          {(center ? r.x + (r.w - measured.x) / 2 : r.x + 4) + std::max(.5f, size * .035f),
                           r.y + (r.h - measured.y) / 2},
                          color(c), label.c_str());
        list->PopClipRect();
        ImGui::PopFont();
    }

    void clip(guide::flow::Rect r) { list->PushClipRect({r.x, r.y}, {r.x + r.w, r.y + r.h}, true); }

    void unclip() { list->PopClipRect(); }

    float paragraph(const std::string& value, float x, float y, float width, float size, guide::flow::Color c,
                    bool strong, bool draw) {
        ImGui::PushFont(nullptr, size);
        auto measured = ImGui::CalcTextSize(value.c_str(), nullptr, false, width);
        float height = std::max(size * 1.5f, measured.y);
        if (draw) {
            list->AddText(ImGui::GetFont(), size, {x, y}, color(c), value.c_str(), nullptr, width);
            if (strong)
                list->AddText(ImGui::GetFont(), size, {x + .5f, y}, color(c), value.c_str(), nullptr, width);
        }
        ImGui::PopFont();
        return height;
    }

    float measureChatRun(std::string_view value, float size, int style) {
        ImGui::PushFont(nullptr, size);
        float width = ImGui::CalcTextSize(value.data(), value.data() + value.size(), false).x;
        ImGui::PopFont();
        return width + (style & guide::chat::bold ? std::max(.5f, size * .035f) : 0);
    }

    void drawChatRun(std::string_view value, float x, float y, float size, guide::flow::Color textColor,
                     int style) {
        ImGui::PushFont(nullptr, size);
        const auto first = list->VtxBuffer.Size;
        const auto* end = value.data() + value.size();
        list->AddText(ImGui::GetFont(), size, {x, y}, color(textColor), value.data(), end);
        if (style & guide::chat::bold)
            list->AddText(ImGui::GetFont(), size, {x + std::max(.5f, size * .035f), y}, color(textColor),
                          value.data(), end);
        if (style & guide::chat::italic)
            for (int i = first; i < list->VtxBuffer.Size; ++i)
                list->VtxBuffer[i].pos.x += .18f * (y + size * .75f - list->VtxBuffer[i].pos.y);
        ImGui::PopFont();
    }

    void draft(const std::string& value, guide::flow::Rect r, float size, guide::flow::Color c,
               const guide::chat::Header&) {
        clip(r);
        paragraph(value, r.x, r.y, r.w, size, c, false, true);
        unclip();
    }

    void image(guide::flow::Rect r, const guide::Reading&) {
        if (localTexture.view.handle) list->AddImage(localTexture.view.handle, {r.x, r.y}, {r.x + r.w, r.y + r.h});
    }
};

struct WindowScope {
    bool shown;
    int colors = 0, styles = 0;

    WindowScope(const guide::reading::Layout& layout) {
        const float s = layout.scale;
        auto style = [&](ImGuiStyleVar property, auto value) {
            ImGui::PushStyleVar(property, value);
            ++styles;
        };
        auto color = [&](ImGuiCol property, ImVec4 value) {
            ImGui::PushStyleColor(property, value);
            ++colors;
        };
        ImGui::SetNextWindowSize(ImVec2(layout.width, layout.height), ImGuiCond_Always);
        ImGui::SetNextWindowPos(ImVec2(layout.x, layout.y), ImGuiCond_Always);
        style(ImGuiStyleVar_WindowPadding,
              ImVec2((compactWindow ? 14.f : 28.f) * s, (compactWindow ? 10.f : 22.f) * s));
        style(ImGuiStyleVar_WindowRounding, 10 * s);
        style(ImGuiStyleVar_WindowBorderSize, 0.f);
        style(ImGuiStyleVar_FrameRounding, 5 * s);
        style(ImGuiStyleVar_FramePadding, ImVec2(9 * s, 5 * s));
        style(ImGuiStyleVar_ItemSpacing, ImVec2(10 * s, (compactWindow ? 5.f : 8.f) * s));
        style(ImGuiStyleVar_ScrollbarSize, 6 * s);
        style(ImGuiStyleVar_PopupRounding, 10 * s);
        auto button = light ? ImVec4(.99f, .99f, 1.f, 1) : ImVec4(.19f, .21f, .25f, 1);
        auto hover = light ? ImVec4(.86f, .87f, .87f, 1) : ImVec4(.23f, .24f, .27f, 1);
        color(ImGuiCol_Text, ink);
        color(ImGuiCol_CheckMark, accent);
        color(ImGuiCol_FrameBg, button);
        color(ImGuiCol_Button, button);
        color(ImGuiCol_ButtonHovered, hover);
        color(ImGuiCol_ButtonActive, light ? ImVec4(.80f, .82f, .83f, 1) : ImVec4(.28f, .29f, .32f, 1));
        color(ImGuiCol_Header, light ? ImVec4(.89f, .89f, .88f, 1) : ImVec4(.17f, .18f, .20f, 1));
        color(ImGuiCol_PopupBg, light ? ImVec4(.98f, .98f, .97f, 1) : ImVec4(.08f, .09f, .10f, 1));
        color(ImGuiCol_ScrollbarBg, ImVec4(0, 0, 0, 0));
        color(ImGuiCol_ScrollbarGrab, light ? ImVec4(.52f, .54f, .57f, .55f) : ImVec4(.46f, .49f, .52f, .55f));
        color(ImGuiCol_FrameBgHovered, hover);
        color(ImGuiCol_HeaderHovered, light ? ImVec4(.85f, .85f, .83f, 1) : ImVec4(.24f, .25f, .27f, 1));
        color(ImGuiCol_HeaderActive, light ? ImVec4(.81f, .82f, .80f, 1) : ImVec4(.28f, .29f, .32f, 1));
        ImGui::PushFont(nullptr, (compactWindow ? 13.f : 16.f) * s);
        const auto flags = ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoMove |
                           ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags_NoSavedSettings |
                           ImGuiWindowFlags_NoFocusOnAppearing | ImGuiWindowFlags_NoBackground |
                           ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoScrollWithMouse;
        shown = ImGui::Begin("TheOrderGuide", nullptr, flags);
    }

    WindowScope(const WindowScope&) = delete;

    ~WindowScope() {
        ImGui::End();
        ImGui::PopFont();
        ImGui::PopStyleColor(colors);
        ImGui::PopStyleVar(styles);
    }
};

static bool compositedWindow(reshade::api::effect_runtime* runtime) {
    const HWND window = static_cast<HWND>(runtime->get_hwnd());
    const auto native = runtime->get_native();
    using reshade::api::device_api;
    if (window && native) {
        switch (runtime->get_device()->get_api()) {
        case device_api::d3d9: {
            D3DPRESENT_PARAMETERS parameters{};
            if (SUCCEEDED(reinterpret_cast<IDirect3DSwapChain9*>(native)->GetPresentParameters(&parameters)))
                return parameters.Windowed != FALSE;
            break;
        }
        case device_api::d3d10:
        case device_api::d3d11:
        case device_api::d3d12: {
            BOOL fullscreen = FALSE;
            IDXGISwapChain* swapchain = nullptr;
            if (SUCCEEDED(reinterpret_cast<IUnknown*>(native)->QueryInterface(IID_PPV_ARGS(&swapchain)))) {
                const HRESULT result = swapchain->GetFullscreenState(&fullscreen, nullptr);
                swapchain->Release();
                if (SUCCEEDED(result)) return fullscreen == FALSE;
            }
            break;
        }
        default:
            break;
        }
    }
    // A caption identifies a regular window even when the API cannot report
    // fullscreen state. Keep renderer ownership for ambiguous fullscreen modes.
    return (GetWindowLongPtrW(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;
}

// Keep a selected item at the top of either picker without changing its document index.
template <typename Label>
static int pick(const char* id, const std::string& preview, int selected, int count, Label label) {
    ImGui::SetNextItemWidth(-1);
    if (!ImGui::BeginCombo(id, preview.c_str())) return -1;
    int choice = -1;
    for (int row = 0; row < count; ++row) {
        const int i = row == 0 ? selected : row <= selected ? row - 1 : row;
        ImGui::PushID(i);
        if (ImGui::Selectable(label(i).c_str(), i == selected)) choice = i;
        ImGui::PopID();
    }
    ImGui::EndCombo();
    return choice;
}

struct RouteColumn {
    guide::Header* h;
    const guide::Document& d;
    const guide::reading::Layout& layout;
    int routeIndex, selected;
    const guide::Route* route = routeIndex < 0 ? nullptr : &d.routes[routeIndex];
    const float s = layout.scale;

    void draw(ImVec2 p, float areaHeight) const {
        if (layout.sidebar > 0) {
            ImGui::SetCursorScreenPos(ImVec2(p.x + layout.inset, p.y + layout.contentTop));
            if (ImGui::BeginChild("routeRail", ImVec2(layout.sidebar, areaHeight), ImGuiChildFlags_None))
                routeList(d, routeIndex, layout.sidebar - 6 * s, s);
            ImGui::EndChild();
        }
        ImGui::SetCursorScreenPos(ImVec2(p.x + layout.readerX, p.y + layout.contentTop));
        if (ImGui::BeginChild("readingColumn", ImVec2(layout.readerWidth, areaHeight), ImGuiChildFlags_None,
                              ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoScrollWithMouse)) {
            selectRoute();
            heading();
            toolbar();
            content();
        }
        ImGui::EndChild();
        if (layout.tocWidth > 0 && route) {
            ImGui::SetCursorScreenPos(ImVec2(p.x + layout.tocX, p.y + layout.contentTop));
            if (ImGui::BeginChild("chapterRail", ImVec2(layout.tocWidth, areaHeight), ImGuiChildFlags_None)) {
                if (!h->graph)
                    indexList(*route, layout.tocWidth - 6 * s, s);
                else {
                    text("阅读提示", 13, s, muted);
                    ImGui::Dummy(ImVec2(0, 12 * s));
                    text("选择路线进入正文。", 14, s, ink);
                    text("路线段按原攻略顺序排列，存读档关联保持不变。", 13, s, muted);
                }
            }
            ImGui::EndChild();
        }
    }

    void selectRoute() const {
        if (d.sources.size() > 1) {
            const int current = std::clamp(int(h->selected), 0, int(d.sources.size()) - 1);
            const int choice = pick("##source", d.sources[current], current, int(d.sources.size()),
                                    [&](int i) -> const std::string& { return d.sources[i]; });
            if (choice >= 0) h->selectSource(choice);
        }
        if (layout.sidebar != 0 || !route || h->graph) return;
        const auto label =
            guide::reading::routeName(*route) +
            (compactWindow ? " · " + std::to_string(routeIndex + 1) + "/" + std::to_string(d.routes.size()) : "");
        const int choice = pick("##route", label, routeIndex, int(d.routes.size()),
                                [&](int i) { return d.routes[i].title + " → " + d.routes[i].to; });
        if (choice >= 0) {
            h->openRoute(choice);
            jumpRequested = true;
        }
    }

    void heading() const {
        if (h->graph && compactWindow) {
            const auto head = ImGui::GetCursorScreenPos();
            text("路线概览", 17, s, ink, 0, 2);
            ImGui::SetCursorScreenPos(ImVec2(head.x + 94 * s, head.y + 6 * s));
            text(std::to_string(d.routes.size()) + " 条路线 · " + std::to_string(guide::reading::stepCount(d)) +
                     " 步",
                 11, s, muted);
            ImGui::SetCursorScreenPos(ImVec2(head.x, head.y + 28 * s));
        } else if (h->graph) {
            text("攻略结构", 12, s, muted);
            text("路线概览", 23, s, ink, 0, 2);
            text(std::to_string(d.routes.size()) + " 条路线段 · " + std::to_string(guide::reading::stepCount(d)) +
                     " 个步骤",
                 13, s, muted);
        } else if (route) {
            if (compactWindow && layout.sidebar == 0) {
                text(route->from + " → " + route->to, 11, s, muted);
                if (auto note = guide::reading::routeNote(*route)) text(*note, 12, s, muted);
            } else
                routeHeader(*route, routeIndex, int(d.routes.size()), layout.readerWidth, s);
        }
    }

    void toolbar() const {
        const auto toolbar = ImGui::GetCursorScreenPos();
        if (tab(d.flow.nodes.empty() ? "路线概览" : "流程图", h->graph != 0, 80 * s, s)) h->graph = 1;
        ImGui::SetCursorScreenPos(ImVec2(toolbar.x + 96 * s, toolbar.y));
        if (tab("连续阅读", !h->graph, 96 * s, s)) h->graph = 0;
        ImGui::SetCursorScreenPos(ImVec2(toolbar.x + layout.readerWidth - 116 * s, toolbar.y + 2 * s));
        ImGui::BeginDisabled(h->graph != 0);
        ImGui::PushFont(nullptr, 13 * s);
        ImGui::Checkbox("原文对照", &showOriginal);
        ImGui::PopFont();
        ImGui::EndDisabled();
        ImGui::SetCursorScreenPos(ImVec2(toolbar.x, toolbar.y + (compactWindow ? 30.f : 39.f) * s));
        if (!d.status.empty()) text(d.status, 18, s, accent);
    }

    void content() const {
        if (!route) return;
        if (!h->graph) {
            const int first = std::clamp(readingFirst, 0, std::max(0, int(route->steps.size()) - 1));
            text(guide::reading::sectionAt(*route, first) + "  ·  阅读位置 " +
                     guide::reading::position(*route, first),
                 compactWindow ? 11.f : 12.f, s, muted);
        }
        if (h->graph)
            overview(d, s);
        else {
            reading(*route, routeIndex, selected, s, jumpRequested || previousRoute != routeIndex);
            jumpRequested = false;
        }
    }
};

static void drawChat(reshade::api::effect_runtime* runtime, FlowImGuiPainter& painter, guide::Header* h,
                     guide::flow::Rect area, float s) {
    auto& io = ImGui::GetIO();
    guide::chat::render(painter, chatCanvas, gameChat, area, s, light, gameChat.h && gameChat.h->focus);
    guide::Point mouse{io.MousePos.x, io.MousePos.y};
    if (ImGui::IsMouseReleased(0)) {
        localState.up(mouse, connection);
        chatCanvas.click(mouse, gameChat);
    }
    if (io.MouseWheel) chatCanvas.wheel(mouse, io.MouseWheel);
    chatEditor(runtime, chatCanvas.input, false);
    h->layoutMode = 5;
    h->navigationWidth = h->indexWidth = 0;
}

static void drawLocal(reshade::api::effect_runtime* runtime, FlowImGuiPainter& painter, guide::Header* h,
                      const guide::Document& d, guide::flow::Rect area, float s) {
    auto& io = ImGui::GetIO();
    localTexture.update(runtime, d.reading, d.revision);
    guide::local::render(painter, localState, d, h, area, s, light);
    ImGui::SetCursorScreenPos({area.x, area.y});
    ImGui::InvisibleButton("LocalReadingCanvas", {area.w, area.h});
    guide::Point mouse{io.MousePos.x, io.MousePos.y};
    if (ImGui::IsMouseClicked(0)) {
        pointerDownAt = GetTickCount64();
        localState.down(mouse);
    }
    if (ImGui::IsMouseDown(0)) localState.move(mouse);
    if (ImGui::IsMouseReleased(0)) localState.up(mouse, connection);
    if (io.MouseWheel) localState.wheel(mouse, io.MouseWheel, &connection);
    localState.report(*h, d, area.w);
    h->overflowRows = d.reading.pixels.empty() ? 0 : localTexture.view.handle ? 0 : 1;
}

static void drawFlow(FlowImGuiPainter& localPainter, guide::Header* h, const guide::Document& d,
                     const guide::reading::Layout& layout, guide::flow::Rect panel, bool besideModes,
                     guide::flow::Color caption) {
    auto& io = ImGui::GetIO();
    const ImVec2 toolbar(panel.x, panel.y);
    const float controlWidth = panel.w, areaHeight = panel.h, s = layout.scale;
    const float modes = guide::reading::flowModeHeight(layout);
    ImGui::SetCursorScreenPos(toolbar);
    tab("流程图", true, 64 * s, s, modes);
    ImGui::SetCursorScreenPos(ImVec2(toolbar.x + 68 * s, toolbar.y));
    if (tab("连续阅读", false, 76 * s, s, modes)) h->graph = 0;
    if (besideModes)
        localPainter.text(d.attribution, {toolbar.x + 154 * s, toolbar.y, controlWidth - 154 * s, modes}, 11 * s,
                          caption, false);
    guide::flow::Rect area{toolbar.x, toolbar.y + modes + 2 * s, controlWidth, areaHeight - modes - 2 * s};
    guide::flow::render(localPainter, flowState, d, area, s, light);
    ImGui::SetCursorScreenPos({area.x, area.y});
    ImGui::InvisibleButton("GuideFlowCanvas", {area.w, area.h});
    guide::Point mouse{io.MousePos.x, io.MousePos.y};
    if (ImGui::IsMouseClicked(0)) {
        pointerDownAt = GetTickCount64();
        flowState.down(mouse);
    }
    if (ImGui::IsMouseDown(0)) flowState.move(mouse);
    if (ImGui::IsMouseReleased(0)) flowState.up(mouse, d);
    if (io.MouseWheel) flowState.wheel(mouse, io.MouseWheel);
    if (pageMotion) {
        flowState.panY -= pageMotion * flowState.canvas.h * .75f;
        flowState.autoFit = false;
        pageMotion = 0;
    }
    if (flowState.openSelection(*h)) jumpRequested = true;
    flowState.report(*h);
}

static void drawContents(reshade::api::effect_runtime* runtime, guide::Header* h, guide::reading::Layout layout,
                         int routeIndex, int selected) {
    auto& io = ImGui::GetIO();
    const auto& d = connection.document;
    const float s = layout.scale;
    auto p = ImGui::GetWindowPos();
    auto end = ImVec2(p.x + layout.width, p.y + layout.height);
    auto* list = ImGui::GetWindowDrawList();
    ImGui::GetBackgroundDrawList()->AddRectFilled(ImVec2(0, 0), io.DisplaySize, IM_COL32(0, 0, 0, light ? 40 : 70));
    list->AddRectFilled(p, end, light ? IM_COL32(244, 246, 250, 247) : IM_COL32(34, 37, 43, 244), 10 * s);
    list->AddRect(p, end, light ? IM_COL32(90, 92, 98, 45) : IM_COL32(200, 203, 210, 40), 10 * s, 0, s);
    const bool attribution = h->channel == 0 && !d.attribution.empty();
    const bool besideModes =
        attribution && h->graph && !d.flow.nodes.empty() && guide::reading::attributionBesideFlowModes(layout);
    const int sources = guide::local::sourceCount(d, *h);
    const auto heading = guide::reading::header(layout, sources, attribution && !besideModes);
    layout.contentTop = heading.contentTop;
    const ImVec2 origin(p.x + layout.controlInset, p.y + heading.top);
    const float controlWidth = layout.width - 2 * layout.controlInset;
    const float closeX = end.x - layout.controlInset - heading.closeWidth;
    FlowImGuiPainter localPainter{list};
    const auto colors = guide::flow::readerColors(light);
    const auto caption = colors.muted;
    localPainter.text(d.title, {origin.x, origin.y, heading.titleWidth, heading.rowHeight},
                      (compactWindow ? 16.f : 18.f) * s, colors.ink, false, true);
    ImGui::SetCursorScreenPos(ImVec2(closeX, origin.y));
    ImGui::PushFont(nullptr, 13 * s);
    if (ImGui::Button("收起", ImVec2(heading.closeWidth, heading.rowHeight))) h->visible = h->interactive = 0;
    ImGui::PopFont();
    if (attribution && !besideModes)
        localPainter.text(d.attribution, {origin.x, p.y + heading.attributionY, controlWidth, 14 * s}, 11 * s,
                          caption, false);
    list->AddLine(ImVec2(origin.x, p.y + heading.ruleY), ImVec2(end.x - layout.controlInset, p.y + heading.ruleY),
                  light ? IM_COL32(95, 100, 111, 28) : IM_COL32(185, 191, 202, 28), s);
    guide::local::sourceBar(localPainter, localState, h,
                            {p.x + heading.sourceX, p.y + heading.sourceY, heading.sourceWidth, heading.rowHeight},
                            sources, s, light);
    const float areaHeight = layout.contentBottom - layout.contentTop;
    const guide::flow::Rect area{origin.x, p.y + layout.contentTop, controlWidth, areaHeight};
    if (h->channel == 3)
        drawChat(runtime, localPainter, h, area, s);
    else if (h->channel != 0)
        drawLocal(runtime, localPainter, h, d, area, s);
    else if (h->graph && !d.flow.nodes.empty())
        drawFlow(localPainter, h, d, layout, area, besideModes, caption);
    else {
        guide::flow::readingSheet(localPainter, layout, {p.x, p.y}, light);
        RouteColumn{h, d, layout, routeIndex, selected}.draw(p, areaHeight);
    }
    if (ImGui::IsMouseReleased(0) && h->channel == 0) localState.up({io.MousePos.x, io.MousePos.y}, connection);
    io.MouseDrawCursor = false;
}

static void pollReaderKeys(guide::Header* h, bool front) {
    const bool typing = gameChat.valid(h) && h->channel == 3 && h->visible && gameChat.h->focus;
    if (edge((GetAsyncKeyState(guide::shortcutKey(h->hotkey)) & 0x8000) != 0, keyDown) && front && !typing &&
        h->status != 2 && guide::shortcutMatches(h->hotkey, guide::activeModifiers()))
        connection.toggle();
    for (size_t i = 0; i < keys.size(); ++i)
        if (edge(plainKey(keys[i]), readingKeysDown[i]) && front && h->visible && h->channel != 3 && !typing) {
            if (h->channel == 1 || h->channel == 2)
                localState.navigate(keys[i], connection);
            else if (connection.navigate()) {
                if (keys[i] == VK_RIGHT)
                    InterlockedIncrement(&h->step);
                else if (keys[i] == VK_LEFT)
                    InterlockedDecrement(&h->step);
                else if (keys[i] == VK_NEXT || keys[i] == VK_SPACE)
                    pageMotion = 1;
                else if (keys[i] == VK_PRIOR)
                    pageMotion = -1;
            }
        }
}

static bool isWindowed(reshade::api::effect_runtime* runtime, ULONGLONG now) {
    static reshade::api::effect_runtime* checkedRuntime = nullptr;
    static ULONGLONG checkedAt = 0;
    static bool windowed = false;
    if (checkedRuntime != runtime || !guide::freshPulse(checkedAt, now, 150)) {
        checkedRuntime = runtime;
        checkedAt = now;
        windowed = compositedWindow(runtime);
    }
    return windowed;
}

// Coordinate with the window host before either renderer consumes mouse input.
static bool ownsFrame(reshade::api::effect_runtime* runtime, guide::Header* h) {
    auto& io = ImGui::GetIO();
    const ULONGLONG now = GetTickCount64();
    const HWND game = GetAncestor(static_cast<HWND>(runtime->get_hwnd()), GA_ROOT);
    const HWND foreground = GetForegroundWindow();
    const bool sourceEnabled = IsWindowEnabled(game);
    const bool front =
        sourceEnabled && guide::presentation::onSurface(game, foreground) && guide::presentation::gameRoot(game);
    const bool windowed = isWindowed(runtime, now);
    InterlockedExchange64(&h->windowedPulse, windowed ? LONG64(now) : 0);
    InterlockedExchange64(&h->rendererPulse, LONG64(now));
    const auto surface = guide::companionSurface(h, now);
    const bool scaled = surface == guide::CompanionSurface::Scaled;
    const bool companion = scaled || (windowed && surface == guide::CompanionSurface::Window);
    if (gameChat.valid(h)) {
        gameChat.refresh();
        captureGameFrame(runtime);
        DWORD foregroundPid = 0;
        if (scaled) GetWindowThreadProcessId(foreground, &foregroundPid);
        const bool scaledInput = scaled && sourceEnabled && (front || foregroundPid != GetCurrentProcessId());
        if (h->channel == 3 && h->visible && scaledInput)
            chatEditor(runtime, {}, true);
        else if (companion || !front || h->channel != 3 || !h->visible) {
            InterlockedExchange64(&gameChat.h->inputPulse, 0);
            if (!sourceEnabled || h->channel != 3 || !h->visible) gameChat.h->focus = 0;
            chatFocused = false;
            chatIme(static_cast<HWND>(runtime->get_hwnd()), false);
        }
    }
    if (companion) {
        // The game stays in the foreground under IB. Hit testing on the
        // reader alone cannot stop raw input or polled mouse buttons.
        if (front && h->visible) runtime->block_input_next_frame();
        io.MouseDrawCursor = false;
        flowState.cancel();
        localState.dragging = false;
        // Preserve a held key through a renderer handoff without a second toggle.
        keyDown = (GetAsyncKeyState(guide::shortcutKey(h->hotkey)) & 0x8000) != 0;
        for (size_t i = 0; i < keys.size(); ++i)
            readingKeysDown[i] = plainKey(keys[i]);
        return false;
    }
    pollReaderKeys(h, front);
    io.MouseDrawCursor = false;
    if (!front || !h->visible) {
        flowState.cancel();
        localState.dragging = false;
        return false;
    }
    if ((flowState.dragging || localState.dragging) &&
        guide::mouseReleasedAfter(h->mouseSample, pointerDownAt, GetTickCount64()) && !ImGui::IsMouseReleased(0)) {
        flowState.cancel();
        localState.dragging = false;
    }
    h->interactive = 1;
    runtime->block_input_next_frame();
    return true;
}

static void drawReader(reshade::api::effect_runtime* runtime, guide::Header* h) {
    auto& io = ImGui::GetIO();
    auto& d = connection.document;
    light = h->lightTheme != 0;
    const auto colors = guide::flow::readerColors(light);
    ink = ImGui::ColorConvertU32ToFloat4(FlowImGuiPainter::color(colors.ink));
    muted = ImGui::ColorConvertU32ToFloat4(FlowImGuiPainter::color(colors.muted));
    accent = ImGui::ColorConvertU32ToFloat4(FlowImGuiPainter::color(colors.accent));
    if (selectedSource != h->selected) {
        if (selectedSource >= 0) h->route = h->step = 0;
        selectedSource = h->selected;
        previousRoute = -1;
        readingFirst = chapterFirst = 0;
    }
    const int routeIndex = d.routeIndex(h->route);
    h->route = std::max(0, routeIndex);
    const guide::Route* route = routeIndex < 0 ? nullptr : &d.routes[routeIndex];
    int selected = route ? std::clamp(int(h->step), 0, std::max(0, int(route->steps.size()) - 1)) : 0;
    h->step = selected;
    const UINT dpi = GetDpiForWindow(static_cast<HWND>(runtime->get_hwnd()));
    h->dpi = LONG(dpi ? dpi : 96);
    auto layout = guide::reading::layout(io.DisplaySize.x, io.DisplaySize.y, float(h->dpi));
    compactWindow = layout.compact;
    guide::reading::reportLayout(*h, layout, guide::reading::Backend::Addon, showOriginal,
                                 ImGui::GetIO().Fonts->Fonts.Size);
    if (previousRoute != routeIndex) readingFirst = chapterFirst = 0;
    WindowScope window(layout);
    if (window.shown) drawContents(runtime, h, layout, routeIndex, selected);
    previousRoute = routeIndex;
    previousStep = selected;
    InterlockedIncrement(&h->renderedFrames);
}

static void draw(reshade::api::effect_runtime* runtime) {
    try {
        if (!attempted) {
            attempted = true;
            wchar_t name[128]{};
            DWORD n = GetEnvironmentVariableW(L"THE_ORDER_GUIDE_SESSION", name, 128);
            if (n == 0 || n >= 128 || !connection.open(name)) return;
            gameChat.open(name);
        }
        auto* h = connection.header;
        auto& io = ImGui::GetIO();
        if (!h || h->pid != LONG(GetCurrentProcessId()) || h->created != guide::creation(GetCurrentProcess()) ||
            !connection.refresh()) {
            io.MouseDrawCursor = false;
            return;
        }
        if (ownsFrame(runtime, h)) drawReader(runtime, h);
    } catch (...) {
        ImGui::GetIO().MouseDrawCursor = false;
        if (connection.header) connection.header->visible = connection.header->interactive = 0;
    }
}

extern "C" __declspec(dllexport) const char* NAME = "The Order Guide";
extern "C" __declspec(dllexport) const char* DESCRIPTION =
    "Read-only game walkthrough companion. No game data or credentials are read.";

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        if (!reshade::register_addon(module)) return FALSE;
        reshade::register_event<reshade::addon_event::reshade_overlay>(draw);
        reshade::register_event<reshade::addon_event::destroy_effect_runtime>(releaseLocalTexture);
    } else if (reason == DLL_PROCESS_DETACH)
        reshade::unregister_addon(module);
    return TRUE;
}
