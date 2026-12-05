#include "styles.h"
#include <commctrl.h>
#include <shellapi.h>
#include <xamlom.h>
#include <ocidl.h>
#include <unordered_map>
#include <mutex>
#include <atomic>

using namespace winrt;
using namespace magm;
namespace {
HMODULE module;
Shared* shared=nullptr;
HANDLE mapping=nullptr,hostProcess=nullptr,hostWait=nullptr;
std::atomic<bool> stopping=false;
std::atomic<bool> observerStopped=true;
std::mutex initLock;
const UINT attachMessage=RegisterWindowMessageW(AttachMessage);
const UINT updateMessage=RegisterWindowMessageW(UpdateMessage);
const UINT stopMessage=RegisterWindowMessageW(StopMessage);
constexpr UINT Revisit=WM_APP+44;
constexpr UINT_PTR RevisitTimer=0x4d47;
constexpr UINT_PTR GeometryTimer=0x4d48;
constexpr UINT_PTR RestoreTimer=0x4d49;
constexpr UINT GeometryRetryInterval=60;
constexpr ULONGLONG GeometryRetryWindow=900;
const CLSID TapClass={0x0476aa92,0x2461,0x4c27,{0xb2,0xe2,0x86,0x6f,0x66,0x92,0x42,0x09}};
// XAML's diagnostics lifetime interface: release each diagnostic handle once
// discovery finishes. Keeping these handles would retain removed shell elements.
struct __declspec(uuid("735941a2-3ee3-495a-8da9-972627003075")) DiagnosticsLifetime:IUnknown {
    virtual HRESULT STDMETHODCALLTYPE UnregisterInstance(InstanceHandle)=0;
    virtual HRESULT STDMETHODCALLTYPE TryGetDispatcherQueueForObject(InstanceHandle,void**)=0;
};
struct Bar { HWND window; RECT original; UINT originalDpi=96; bool resized=false; HMONITOR workMonitor=nullptr; LONG writtenBottom=0; };
struct PendingElement { weak_ref<xaml::FrameworkElement> element; ULONGLONG deadline; };
struct Context {
    HWND window=nullptr;
    Slot* slot=nullptr;
    std::vector<Bar> bars;
    std::unordered_map<InstanceHandle,std::unique_ptr<StyledElement>> elements;
    std::unordered_map<InstanceHandle,PendingElement> pending;
    Settings settings{};
    ULONGLONG geometryDeadline=0;
    ULONGLONG restorationDeadline=0;
    LONG restoreErrors=0;
    bool revisitQueued=false,updateQueued=false;
    com_ptr<DiagnosticsLifetime> lifetime;
    std::vector<InstanceHandle> releases;
};
thread_local Context* context=nullptr;
com_ptr<IVisualTreeService3> treeService;
std::mutex serviceLock;

bool initialize(DWORD host=0) {
    std::lock_guard lock(initLock);
    if(shared&&(!host||shared->hostPid==host)) return !stopping;
    if(!host) return false;
    if(shared) {
        if(!stopping||!observerStopped) return false;
        for(auto& slot:shared->slots) if(slotWindow(slot,GetCurrentProcessId())) return false;
        if(hostWait) UnregisterWaitEx(hostWait,INVALID_HANDLE_VALUE);
        hostWait=nullptr;CloseHandle(hostProcess);hostProcess=nullptr;
        UnmapViewOfFile(shared);shared=nullptr;CloseHandle(mapping);mapping=nullptr;
    }
    mapping=OpenFileMappingW(FILE_MAP_ALL_ACCESS,FALSE,mappingName(GetCurrentProcessId(),host).c_str());
    if(!mapping) return false;
    auto candidate=static_cast<Shared*>(MapViewOfFile(mapping,FILE_MAP_ALL_ACCESS,0,0,sizeof(Shared)));
    if(!candidate||candidate->magic!=Magic||candidate->version!=Version) {
        if(candidate) UnmapViewOfFile(candidate);
        CloseHandle(mapping);mapping=nullptr;return false;
    }
    shared=candidate;stopping=false;
    HMODULE pin=nullptr;GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,reinterpret_cast<LPCWSTR>(&initialize),&pin);
    hostProcess=OpenProcess(SYNCHRONIZE,FALSE,shared->hostPid);
    if(!hostProcess) {stopping=true;return false;}
    RegisterWaitForSingleObject(&hostWait,hostProcess,[](void*,BOOLEAN){
        stopping=true;
        if(shared) for(auto& slot:shared->slots)
            if(auto window=slotWindow(slot,GetCurrentProcessId())) PostMessageW(window,stopMessage,0,0);
    },nullptr,INFINITE,WT_EXECUTEONLYONCE);
    return true;
}
bool restoreWorkArea(Bar& bar) {
    if(!bar.workMonitor) return true;
    auto monitor=MonitorFromWindow(bar.window,MONITOR_DEFAULTTONEAREST);
    MONITORINFO info{sizeof(info)};
    if(!GetMonitorInfoW(monitor,&info)) return false;
    if(monitor==bar.workMonitor&&info.rcWork.bottom==bar.writtenBottom) {
        APPBARDATA data{sizeof(data)};data.hWnd=bar.window;
        auto restored=restoredWorkArea(info.rcWork,info.rcMonitor,GetDpiForWindow(bar.window),
            bar.original.bottom-bar.original.top,bar.originalDpi,(SHAppBarMessage(ABM_GETSTATE,&data)&ABS_AUTOHIDE)!=0);
        if(!SystemParametersInfoW(SPI_SETWORKAREA,0,&restored,SPIF_SENDCHANGE)) return false;
    }
    bar.workMonitor=nullptr;
    return true;
}
void workArea(Bar& bar,const RECT& desired) {
#ifdef MAGM_HARNESS
    (void)bar;(void)desired;
    return; // The isolated surface is not the real shell and owns no work area.
#else
    MONITORINFO info{sizeof(info)};
    if(!GetMonitorInfoW(MonitorFromWindow(bar.window,MONITOR_DEFAULTTONEAREST),&info)) return;
    APPBARDATA data{sizeof(data)};data.hWnd=bar.window;
    bool autoHide=(SHAppBarMessage(ABM_GETSTATE,&data)&ABS_AUTOHIDE)!=0;
    if(autoHide) {
        restoreWorkArea(bar);return;
    }
    auto monitor=MonitorFromWindow(bar.window,MONITOR_DEFAULTTONEAREST);
    // Preserve other appbars and only adjust the bottom strip owned by Explorer.
    LONG originalTop=info.rcMonitor.bottom-MulDiv(bar.original.bottom-bar.original.top,GetDpiForWindow(bar.window),bar.originalDpi);
    if(info.rcWork.bottom!=originalTop&&(monitor!=bar.workMonitor||info.rcWork.bottom!=bar.writtenBottom)) return;
    RECT next=info.rcWork;next.bottom=desired.top;
    if(!EqualRect(&next,&info.rcWork)&&SystemParametersInfoW(SPI_SETWORKAREA,0,&next,SPIF_SENDCHANGE)) {
        bar.workMonitor=monitor;bar.writtenBottom=next.bottom;
    }
#endif
}
bool autoHiding(HWND window) {
#ifdef MAGM_HARNESS
    (void)window;return false;
#else
    APPBARDATA data{sizeof(data)};data.hWnd=window;
    return (SHAppBarMessage(ABM_GETSTATE,&data)&ABS_AUTOHIDE)!=0;
#endif
}
bool matchesBarGeometry(const RECT& actual,const RECT& target,bool autoHide) {
    return actual.bottom-actual.top==target.bottom-target.top&&
        (autoHide?actual.top>=target.top:actual.bottom==target.bottom);
}
LONG resizeBars(Context& ctx,bool enabled,LONG* failure=nullptr) {
    LONG errors=0;
    auto fail=[&](LONG code){
        errors++;
        if(failure&&(!*failure||*failure==ERROR_RETRY)) *failure=code?code:ERROR_GEN_FAILURE;
    };
    for(auto& bar:ctx.bars) {
        if(!IsWindow(bar.window)||(!enabled&&!bar.resized)) continue;
        MONITORINFO info{sizeof(info)};
        if(!GetMonitorInfoW(MonitorFromWindow(bar.window,MONITOR_DEFAULTTONEAREST),&info)) {fail(GetLastError());continue;}
        RECT actual{};
        if(!GetWindowRect(bar.window,&actual)) {fail(GetLastError());continue;}
        UINT dpi=GetDpiForWindow(bar.window);
        if(!dpi) {fail(ERROR_INVALID_WINDOW_HANDLE);continue;}
        bool autoHide=autoHiding(bar.window);
        if(enabled) {
            RECT target=barRect(info.rcMonitor,dpi,ctx.settings.height);
            bar.resized=true;
            if(!matchesBarGeometry(actual,target,autoHide)) {
                int y=autoHide?resizedAutoHideTop(actual,info.rcMonitor.bottom,target.top,dpi):target.top;
                if(!SetWindowPos(bar.window,nullptr,actual.left,y,actual.right-actual.left,target.bottom-target.top,SWP_NOZORDER|SWP_NOACTIVATE)) {
                    fail(GetLastError());continue;
                }
                if(!GetWindowRect(bar.window,&actual)) {fail(GetLastError());continue;}
                if(!matchesBarGeometry(actual,target,autoHide)) {fail(ERROR_RETRY);continue;}
            }
            workArea(bar,target);
        } else {
            bool workRestored=restoreWorkArea(bar);
            if(!workRestored) fail(ERROR_RETRY);
            int height=MulDiv(bar.original.bottom-bar.original.top,dpi,bar.originalDpi);
            int y=info.rcMonitor.bottom-height;
            RECT target{actual.left,y,actual.right,info.rcMonitor.bottom};
            if(!matchesBarGeometry(actual,target,autoHide)) {
                if(autoHide) y=resizedAutoHideTop(actual,info.rcMonitor.bottom,y,dpi);
                if(!SetWindowPos(bar.window,nullptr,actual.left,y,actual.right-actual.left,height,SWP_NOZORDER|SWP_NOACTIVATE)||
                   !GetWindowRect(bar.window,&actual)) {fail(GetLastError());continue;}
                if(!matchesBarGeometry(actual,target,autoHide)) {fail(ERROR_RETRY);continue;}
            }
            bar.resized=!workRestored;
        }
    }
    return errors;
}
LONG restoreElements(Context& ctx) {
    LONG errors=0;
    for(auto& [id,element]:ctx.elements) element->stopObserving();
    // Restore leaf values before containers. Explorer may recalculate icon
    // sizes as the frame returns to its original height; keep that final value.
    for(bool containers:{false,true}) for(auto& [id,element]:ctx.elements) {
        bool container=element->kind==Kind::Frame||element->kind==Kind::Content||element->kind==Kind::Tray;
        if(container==containers&&!element->restore()) errors++;
    }
    return errors;
}
void update(Context& ctx) {
    Settings value{};if(!shared||!read(shared,value)) return;
    if(stopping) return;
    std::erase_if(ctx.bars,[](const auto& bar){return !bar.window;});
    if(value.enabled&&!ctx.settings.enabled) for(auto& bar:ctx.bars) {
        if(bar.resized) continue;
        RECT original{};
        if(auto dpi=GetDpiForWindow(bar.window);dpi&&GetWindowRect(bar.window,&original)) {
            bar.original=original;bar.originalDpi=dpi;
        }
    }
    if(ctx.settings.sequence!=value.sequence||ctx.settings.enabled!=value.enabled) {
        KillTimer(ctx.window,GeometryTimer);
        ctx.geometryDeadline=0;
    }
    ctx.settings=value;
    LONG errors=0,code=0,stage=0;
    if(!value.enabled) {errors+=restoreElements(ctx);if(errors) {code=E_FAIL;stage=3;}}
    else for(auto& [id,element]:ctx.elements) try {element->apply(value);} catch(...) {
        errors++;if(!code) {code=to_hresult();stage=1;}
    }
    for(auto& [id,element]:ctx.elements) try {element->updateIconLift(value);} catch(...) {
        errors++;if(!code) {code=to_hresult();stage=1;}
    }
    refreshIconEffects();
    LONG geometryError=0;errors+=resizeBars(ctx,value.enabled!=0,&geometryError);
    if(!code&&geometryError==ERROR_RETRY) {
        auto now=GetTickCount64();
        if(!ctx.geometryDeadline) ctx.geometryDeadline=now+GeometryRetryWindow;
        // Explorer can finish an appbar or XAML layout pass after SetWindowPos.
        // Retry on the UI queue and acknowledge only the confirmed geometry.
        if(now<ctx.geometryDeadline&&SetTimer(ctx.window,GeometryTimer,GeometryRetryInterval,nullptr)) return;
    }
    KillTimer(ctx.window,GeometryTimer);
    if(!geometryError) ctx.geometryDeadline=0;
    if(!code&&geometryError) {code=geometryError;stage=2;}
    InterlockedExchange(&ctx.slot->errors,errors);
    InterlockedExchange(&ctx.slot->errorCode,code);
    InterlockedExchange(&ctx.slot->failureStage,stage);
    InterlockedExchange(&ctx.slot->applied,static_cast<LONG>(value.sequence));
}
void queueUpdate(Context& ctx) {
    if(!ctx.updateQueued) ctx.updateQueued=PostMessageW(ctx.window,updateMessage,0,0)!=FALSE;
}
LRESULT CALLBACK barProcedure(HWND window,UINT message,WPARAM wp,LPARAM lp,UINT_PTR,DWORD_PTR data) {
    auto& ctx=*reinterpret_cast<Context*>(data);
    if(message==WM_WINDOWPOSCHANGING&&ctx.settings.enabled&&!stopping) {
        auto result=DefSubclassProc(window,message,wp,lp);
        auto pos=reinterpret_cast<WINDOWPOS*>(lp);
        if(!(pos->flags&SWP_NOSIZE)||!(pos->flags&SWP_NOMOVE)) {
            MONITORINFO info{sizeof(info)};
            if(GetMonitorInfoW(MonitorFromWindow(window,MONITOR_DEFAULTTONEAREST),&info)) {
                RECT current{};
                if(GetWindowRect(window,&current)) anchorBarPosition(*pos,current,info.rcMonitor,GetDpiForWindow(window),ctx.settings.height,autoHiding(window));
            }
        }
        return result;
    }
    if(message==WM_DPICHANGED||message==WM_DISPLAYCHANGE||message==WM_SETTINGCHANGE) queueUpdate(ctx);
    if(message==WM_NCDESTROY) {
        RemoveWindowSubclass(window,barProcedure,1);
        for(auto& bar:ctx.bars) if(bar.window==window) bar.window=nullptr;
        InterlockedDecrement(&ctx.slot->bars);
        InterlockedCompareExchange64(&ctx.slot->primaryBar,0,reinterpret_cast<LONG64>(window));
        queueUpdate(ctx);
    }
    return DefSubclassProc(window,message,wp,lp);
}
bool underTaskbar(xaml::FrameworkElement element) {
    for(int depth=0;element&&depth<30;depth++) {
        auto type=get_class_name(element);
#ifdef MAGM_HARNESS
        if(element.Name()==L"MagmPaper.Test.Frame") return true;
#endif
        if(type==L"Taskbar.TaskbarFrame"||type==L"SystemTray.SystemTrayFrame") return true;
        element=xaml::Media::VisualTreeHelper::GetParent(element).try_as<xaml::FrameworkElement>();
    }
    return false;
}
bool remember(Context& ctx,InstanceHandle id,xaml::FrameworkElement element,const std::wstring& type) {
    auto kind=classify(type,std::wstring(element.Name()),underTaskbar(element));
    if(kind==Kind::None) return false;
    bool added=!ctx.elements.contains(id),complete=true;
    if(added) ctx.elements.emplace(id,std::make_unique<StyledElement>(element,kind));
    if(kind==Kind::Frame) {
        if(added) InterlockedIncrement(&ctx.slot->frames);
        // The outer XAML island content grid also constrains the frame's height.
        auto parent=xaml::Media::VisualTreeHelper::GetParent(element).try_as<xaml::FrameworkElement>();
        if(parent) {
            auto parentId=reinterpret_cast<InstanceHandle>(get_abi(parent));
            if(!ctx.elements.contains(parentId)) {
                auto styled=std::make_unique<StyledElement>(parent,Kind::Content);
                if(ctx.settings.enabled) styled->apply(ctx.settings);
                ctx.elements.emplace(parentId,std::move(styled));
            }
        }
        else complete=false;
    }
    if(added&&kind==Kind::Icon) InterlockedIncrement(&ctx.slot->icons);
    if(added&&kind==Kind::Background) InterlockedIncrement(&ctx.slot->backgrounds);
    if(added&&ctx.settings.enabled) ctx.elements.at(id)->apply(ctx.settings);
    return complete;
}
LRESULT CALLBACK contextProcedure(HWND window,UINT message,WPARAM wp,LPARAM lp) {
    auto ctx=reinterpret_cast<Context*>(GetWindowLongPtrW(window,GWLP_USERDATA));
    if(message==WM_NCCREATE) {ctx=static_cast<Context*>(reinterpret_cast<CREATESTRUCT*>(lp)->lpCreateParams);SetWindowLongPtrW(window,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(ctx));}
    if(!ctx) return DefWindowProcW(window,message,wp,lp);
    try {
        if(message==Revisit||(message==WM_TIMER&&wp==RevisitTimer)) {
            if(stopping) return 0;
            bool refresh=message==Revisit;
            if(refresh) ctx->revisitQueued=false;
            auto pending=std::move(ctx->pending);ctx->pending.clear();
            for(auto& [id,entry]:pending) if(auto element=entry.element.get()) {
                if(remember(*ctx,id,element,std::wstring(get_class_name(element)))) refresh=true;
                else if(GetTickCount64()<entry.deadline) ctx->pending.emplace(id,std::move(entry));
            }
            // Retry only the short template/parent initialization burst. There
            // is no polling timer once all candidates settle or expire.
            if(ctx->pending.empty()) KillTimer(window,RevisitTimer);
            else SetTimer(window,RevisitTimer,100,nullptr);
            if(ctx->lifetime) for(auto id:ctx->releases) ctx->lifetime->UnregisterInstance(id);
            ctx->releases.clear();
            if(refresh) update(*ctx);return 0;
        }
        if(message==updateMessage||(message==WM_TIMER&&wp==GeometryTimer)) {
            if(message==updateMessage) ctx->updateQueued=false;
            update(*ctx);return 0;
        }
        if(message==stopMessage||(message==WM_TIMER&&wp==RestoreTimer)) {
            stopping=true;
            if(!ctx->restorationDeadline) {
                KillTimer(window,RevisitTimer);
                KillTimer(window,GeometryTimer);
                ctx->settings.enabled=0;
                ctx->restorationDeadline=GetTickCount64()+2000;
                ctx->restoreErrors=restoreElements(*ctx);
            }
            LONG geometryError=0;
            if(resizeBars(*ctx,false,&geometryError)&&GetTickCount64()<ctx->restorationDeadline&&SetTimer(window,RestoreTimer,GeometryRetryInterval,nullptr)) return 0;
            KillTimer(window,RestoreTimer);
            InterlockedExchange(&ctx->slot->errorCode,geometryError?geometryError:ctx->restoreErrors?E_FAIL:0);
            for(auto& bar:ctx->bars) RemoveWindowSubclass(bar.window,barProcedure,1);
            ctx->elements.clear();ctx->pending.clear();
            if(ctx->lifetime) for(auto id:ctx->releases) ctx->lifetime->UnregisterInstance(id);
            ctx->releases.clear();
            InterlockedExchange64(&ctx->slot->window,0);InterlockedExchange(&ctx->slot->thread,0);
            DestroyWindow(window);context=nullptr;delete ctx;return 0;
        }
    } catch(...) {if(ctx->slot) InterlockedIncrement(&ctx->slot->errors);}
    return DefWindowProcW(window,message,wp,lp);
}
Context* getContext() {
    if(context) return context;
    if(!initialize()) return nullptr;
    auto ctx=std::make_unique<Context>();
    const auto owner=GetCurrentProcessId();
    const LONG current=static_cast<LONG>(GetCurrentThreadId());
    for(auto& slot:shared->slots) {
        const LONG previous=slot.thread;
        if(previous) {
            if(!slot.window||slotWindow(slot,owner)) continue;
            if(previous!=current) {
                auto thread=OpenThread(SYNCHRONIZE,FALSE,static_cast<DWORD>(previous));
                bool exited=thread?WaitForSingleObject(thread,0)==WAIT_OBJECT_0:GetLastError()==ERROR_INVALID_PARAMETER;
                if(thread) CloseHandle(thread);
                if(!exited) continue;
            }
        }
        if(InterlockedCompareExchange(&slot.thread,current,previous)!=previous) continue;
        InterlockedExchange64(&slot.window,0);InterlockedExchange64(&slot.primaryBar,0);
        slot.applied=0;slot.frames=0;slot.icons=0;slot.backgrounds=0;
        slot.errors=0;slot.errorCode=0;slot.failureStage=0;slot.bars=0;
        ctx->slot=&slot;break;
    }
    if(!ctx->slot) return nullptr;
    WNDCLASSW klass{};klass.lpfnWndProc=contextProcedure;klass.hInstance=module;klass.lpszClassName=L"MagmPaperTaskbar.Thread.1";RegisterClassW(&klass);
    ctx->window=CreateWindowExW(0,klass.lpszClassName,L"",0,0,0,0,0,HWND_MESSAGE,nullptr,module,ctx.get());
    if(!ctx->window) {InterlockedExchange(&ctx->slot->thread,0);return nullptr;}
    InterlockedExchange64(&ctx->slot->window,reinterpret_cast<LONG64>(ctx->window));read(shared,ctx->settings);
    context=ctx.release();return context;
}
// Documented XAML diagnostics callback, independent of Windhawk and symbol hooks.
struct Watcher:implements<Watcher,IVisualTreeServiceCallback2> {
    com_ptr<IXamlDiagnostics> diagnostics;
    com_ptr<DiagnosticsLifetime> lifetime;
    DWORD owner=0;
    explicit Watcher(IUnknown* site):owner(shared->hostPid) {
        check_hresult(site->QueryInterface(guid_of<IXamlDiagnostics>(),diagnostics.put_void()));
        check_hresult(site->QueryInterface(__uuidof(DiagnosticsLifetime),lifetime.put_void()));
    }
    HRESULT STDMETHODCALLTYPE OnVisualTreeChange(ParentChildRelation relation,VisualElement element,VisualMutationType mutation) noexcept override {
        if(stopping||!shared||shared->hostPid!=owner) return S_OK;
        try {
            auto ctx=getContext();if(!ctx) return S_OK;
            ctx->lifetime=lifetime;
            ctx->releases.push_back(element.Handle);
            if(relation.Parent) ctx->releases.push_back(relation.Parent);
            if(!ctx->revisitQueued) {ctx->revisitQueued=true;PostMessageW(ctx->window,Revisit,0,0);}
            if(mutation==Add) {
                Windows::Foundation::IInspectable object{nullptr};
                check_hresult(diagnostics->GetIInspectableFromHandle(element.Handle,reinterpret_cast<::IInspectable**>(put_abi(object))));
                if(auto value=object.try_as<xaml::FrameworkElement>()) {
                    auto type=std::wstring(get_class_name(value));
                    bool deferredIcon=(ctx->slot->frames>0||!ctx->bars.empty())&&
                        (type==L"Windows.UI.Xaml.Controls.Image"||type==L"Windows.UI.Xaml.Controls.ImageIcon"||type==L"Microsoft.UI.Xaml.Controls.AnimatedVisualPlayer");
                    if(classify(type,std::wstring(value.Name()),true)!=Kind::None||deferredIcon) {
                        // Names and parent links can appear after the diagnostic
                        // Add callback, including when a taskbar icon is recycled.
                        if(!remember(*ctx,element.Handle,value,type))
                            ctx->pending.insert_or_assign(element.Handle,PendingElement{make_weak(value),GetTickCount64()+1000});
                    }
                }
            } else if(mutation==Remove) {
                ctx->pending.erase(element.Handle);
                auto found=ctx->elements.find(element.Handle);
                if(found!=ctx->elements.end()) {
                    if(found->second->kind==Kind::Frame) InterlockedDecrement(&ctx->slot->frames);
                    if(found->second->kind==Kind::Icon) InterlockedDecrement(&ctx->slot->icons);
                    if(found->second->kind==Kind::Background) InterlockedDecrement(&ctx->slot->backgrounds);
                    ctx->elements.erase(found);
                }
            }
        } catch(...) {if(shared) InterlockedExchange(&shared->error,to_hresult());}
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnElementStateChanged(InstanceHandle,VisualElementState,LPCWSTR) noexcept override {return S_OK;}
};
com_ptr<Watcher> watcher;
HRESULT observe(IUnknown* site) noexcept {
    try {
        if(shared->observing) return S_OK;
        auto service=winrt::com_ptr<IVisualTreeService3>();
        check_hresult(site->QueryInterface(guid_of<IVisualTreeService3>(),service.put_void()));
        auto observer=make_self<Watcher>(site);
        {std::lock_guard lock(serviceLock);treeService=service;watcher=observer;}
        // Advising can synchronously visit UI threads. Never do it under a UI callback.
        using Work=std::pair<com_ptr<IVisualTreeService3>,com_ptr<Watcher>>;
        auto data=new Work(service,observer);observerStopped=false;
        InterlockedExchange(&shared->observing,1);
        HANDLE thread=CreateThread(nullptr,0,[](void* value)->DWORD {
            std::unique_ptr<Work> pair(static_cast<Work*>(value));
            HRESULT result=pair->first->AdviseVisualTreeChange(pair->second.get());
            if(FAILED(result)&&shared) InterlockedExchange(&shared->error,result);
            WaitForSingleObject(hostProcess,INFINITE);
            stopping=true;pair->first->UnadviseVisualTreeChange(pair->second.get());
            observerStopped=true;
            return 0;
        },data,0,nullptr);
        if(!thread) {delete data;observerStopped=true;InterlockedExchange(&shared->observing,0);return HRESULT_FROM_WIN32(GetLastError());}
        CloseHandle(thread);return S_OK;
    } catch(...) {return to_hresult();}
}
struct Tap:implements<Tap,IObjectWithSite> {
    com_ptr<IUnknown> site;
    HRESULT STDMETHODCALLTYPE SetSite(IUnknown* value) noexcept override {
        if(!value) {site=nullptr;return S_OK;}
        if(!initialize()) return E_FAIL;
        site.copy_from(value);
        return observe(value);
    }
    HRESULT STDMETHODCALLTYPE GetSite(REFIID id,void** result) noexcept override {return site?site->QueryInterface(id,result):E_FAIL;}
};
struct Factory:implements<Factory,IClassFactory> {
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer,REFIID id,void** result) noexcept override {
        if(outer) return CLASS_E_NOAGGREGATION;
        try {return make<Tap>().as(id,result);} catch(...) {return to_hresult();}
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override {return S_OK;}
};
}
extern "C" __declspec(dllexport) LRESULT CALLBACK MagmTaskbarHook(int code,WPARAM wp,LPARAM lp) {
    if(code>=0) {
        auto message=reinterpret_cast<CWPSTRUCT*>(lp);
        if(message->message==attachMessage) try {
            if(!initialize(static_cast<DWORD>(message->wParam))) return CallNextHookEx(nullptr,code,wp,lp);
            auto ctx=getContext();
            if(ctx&&std::none_of(ctx->bars.begin(),ctx->bars.end(),[&](auto& bar){return bar.window==message->hwnd;})) {
                wchar_t name[64]{};GetClassNameW(message->hwnd,name,64);
                if(wcscmp(name,MainBarClass)==0||wcscmp(name,SecondaryBarClass)==0) {
                    RECT rect{};GetWindowRect(message->hwnd,&rect);
                    if(rect.right-rect.left>rect.bottom-rect.top&&SetWindowSubclass(message->hwnd,barProcedure,1,reinterpret_cast<DWORD_PTR>(ctx))) {
                        auto dpi=GetDpiForWindow(message->hwnd);
                        ctx->bars.push_back({message->hwnd,rect,dpi?dpi:96});
                        InterlockedIncrement(&ctx->slot->bars);
                        if(wcscmp(name,MainBarClass)==0) InterlockedExchange64(&ctx->slot->primaryBar,reinterpret_cast<LONG64>(message->hwnd));
                        queueUpdate(*ctx);
                        // XAML diagnostics remains in Explorer after a helper exits. Reuse
                        // that service with a fresh observer instead of reinjecting its TAP.
                        if(observerStopped&&treeService) {
                            HRESULT result=observe(treeService.get());
                            if(FAILED(result)) InterlockedExchange(&shared->error,result);
                        }
                    }
                }
            }
        } catch(...) {}
    }
    return CallNextHookEx(nullptr,code,wp,lp);
}
STDAPI DllGetClassObject(REFCLSID cls,REFIID id,void** result) {
    if(!result) return E_POINTER;*result=nullptr;
    if(cls!=TapClass) return CLASS_E_CLASSNOTAVAILABLE;
    try {return make<Factory>().as(id,result);} catch(...) {return to_hresult();}
}
STDAPI DllCanUnloadNow() {return S_FALSE;}
BOOL WINAPI DllMain(HINSTANCE instance,DWORD reason,void*) {if(reason==DLL_PROCESS_ATTACH){module=instance;DisableThreadLibraryCalls(instance);}return TRUE;}
