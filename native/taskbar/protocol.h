#pragma once
#include <windows.h>
#include <cstdint>
#include <string>
#include <algorithm>

namespace magm {
#ifdef MAGM_HARNESS
inline constexpr wchar_t MainBarClass[]=L"MagmPaperTaskbar.TestSurface";
inline constexpr wchar_t SecondaryBarClass[]=L"MagmPaperTaskbar.TestSecondary";
inline constexpr wchar_t PluginName[]=L"MagmTaskbarHarness.dll";
#else
inline constexpr wchar_t MainBarClass[]=L"Shell_TrayWnd";
inline constexpr wchar_t SecondaryBarClass[]=L"Shell_SecondaryTrayWnd";
inline constexpr wchar_t PluginName[]=L"MagmTaskbar.dll";
#endif
constexpr uint32_t Magic=0x4d475431, Version=8;
constexpr size_t MaxThreads=16;
inline constexpr wchar_t AttachMessage[]=L"MagmPaper.Taskbar.Attach.8";
inline constexpr wchar_t UpdateMessage[]=L"MagmPaper.Taskbar.Update.8";
inline constexpr wchar_t StopMessage[]=L"MagmPaper.Taskbar.Stop.8";
// No paths, executable code or arbitrary property names travel over this protocol.
struct Settings {
    uint32_t sequence=0, enabled=0, height=48, icon=24, button=44;
    uint32_t color=0x171923, opacity=80, hideWidgets=0, radius=0;
    uint32_t glass=0, glassColor=0x715CD4, iconEffect=0, glassOutline=1;
};
struct Slot {
    volatile LONG thread=0, applied=0, frames=0, icons=0, backgrounds=0, errors=0;
    volatile LONG errorCode=0, failureStage=0; // 1: XAML, 2: HWND, 3: restoration
    volatile LONG bars=0;
    volatile LONG64 window=0, primaryBar=0;
};
struct Shared {
    uint32_t magic=Magic, version=Version, hostPid=0;
    volatile LONG generation=0, error=0, observing=0;
    Settings settings{};
    Slot slots[MaxThreads]{};
};
inline bool valid(const Settings& s) {
    return s.sequence>0&&s.sequence<0x7fffffff&&s.enabled<=1&&s.height>=32&&s.height<=96&&
        s.icon>=16&&s.icon<=64&&s.icon+8<=s.height&&s.button>=28&&s.button<=100&&s.button>=s.icon&&
        s.color<=0xffffff&&s.opacity<=100&&s.hideWidgets<=1&&s.radius<=24&&s.glass<=2&&s.glassColor<=0xffffff&&s.iconEffect<=3&&s.glassOutline<=1;
}
inline std::wstring mappingName(DWORD pid,DWORD host) { return L"Local\\MagmPaper.Taskbar.8."+std::to_wstring(pid)+L"."+std::to_wstring(host); }
inline HWND slotWindow(const Slot& slot,DWORD owner) {
    const LONG thread=slot.thread;
    auto window=reinterpret_cast<HWND>(slot.window);
    DWORD pid=0;
    if(!thread||!window||GetWindowThreadProcessId(window,&pid)!=static_cast<DWORD>(thread)||pid!=owner) return nullptr;
    return window;
}
inline void publish(Shared* shared,const Settings& settings) {
    InterlockedIncrement(&shared->generation);MemoryBarrier();shared->settings=settings;
    MemoryBarrier();InterlockedIncrement(&shared->generation);
}
inline bool read(Shared* shared,Settings& value) {
    for(int i=0;i<3;i++) {
        LONG a=InterlockedCompareExchange(&shared->generation,0,0);
        if(a&1) continue;
        value=shared->settings;MemoryBarrier();
        if(a==InterlockedCompareExchange(&shared->generation,0,0)) {
            auto check=value;if(check.sequence==0&&!check.enabled) check.sequence=1;
            return valid(check);
        }
    }
    return false;
}
inline RECT barRect(RECT monitor,UINT dpi,UINT height) {
    monitor.top=monitor.bottom-MulDiv(static_cast<int>(height),static_cast<int>(dpi),96);return monitor;
}
inline int resizedAutoHideTop(RECT current,int monitorBottom,int visibleTop,UINT dpi) {
    if(current.top>=monitorBottom-MulDiv(4,dpi,96)) return current.top;
    return visibleTop+std::max(0L,current.bottom-monitorBottom);
}
inline void anchorBarPosition(WINDOWPOS& position,RECT current,RECT monitor,UINT dpi,UINT height,bool autoHide) {
    // SWP_NOMOVE leaves x/y undefined. A size-only request must become a move
    // too, otherwise increasing height grows the taskbar below the screen.
    int x=(position.flags&SWP_NOMOVE)?current.left:position.x;
    if(position.flags&SWP_NOSIZE) position.cx=current.right-current.left;
    position.cy=MulDiv(static_cast<int>(height),static_cast<int>(dpi),96);
    int visibleTop=monitor.bottom-position.cy;
    // Keep the hidden offset during a size-only request while letting Explorer
    // move the bar through intermediate positions when it animates auto-hide.
    position.x=x;
    if(!autoHide) position.y=visibleTop;
    else if(position.flags&SWP_NOMOVE) position.y=resizedAutoHideTop(current,monitor.bottom,visibleTop,dpi);
    else position.y=std::max(visibleTop,position.y);
    position.flags&=~(SWP_NOMOVE|SWP_NOSIZE);
}
inline RECT restoredWorkArea(RECT current,RECT monitor,UINT dpi,LONG originalHeight,UINT originalDpi,bool autoHide) {
    // A saved absolute rectangle is invalid after a game changes resolution/DPI.
    // Preserve other appbars and restore only Explorer's strip on this monitor.
    current.bottom=monitor.bottom-(autoHide?0:MulDiv(originalHeight,dpi,originalDpi));
    return current;
}
}
