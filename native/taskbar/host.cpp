#include "protocol.h"
#include <oleacc.h>
#include <xamlom.h>
#include <shellapi.h>
#include <iostream>
#include <sstream>
#include <thread>
#include <memory>
#include <iterator>
#include <string_view>

using namespace magm;
namespace {
HWND window=nullptr;
HMODULE library=nullptr;
HANDLE mapping=nullptr,parent=nullptr,parentWait=nullptr;
Shared* shared=nullptr;
DWORD explorer=0,diagnosticsPid=0;
HWND primaryBar=nullptr;
Settings desired{};
bool connected=false,closing=false;
LONG shutdownError=0,diagnosticError=0;
ULONGLONG connectDeadline=0,applyDeadline=0,stopDeadline=0,nextHook=0,nextDiagnostics=0;
UINT taskbarCreated=0,attachMessage=0,updateMessage=0,stopMessage=0;
constexpr UINT Configure=WM_APP+1,Attach=WM_APP+2,DiagnosticResult=WM_APP+3;
constexpr UINT_PTR ConnectTimer=1,ApplyTimer=2,StopTimer=3;
#ifdef MAGM_HARNESS
constexpr ULONGLONG ConnectTimeout=5000,ApplyTimeout=1700;
#else
constexpr ULONGLONG ConnectTimeout=12000,ApplyTimeout=4000;
#endif
std::wstring pluginPath;

struct ShellState {
    LONG frames=0,icons=0,backgrounds=0,errors=0,code=0,stage=0;
    bool primaryAttached=false,allApplied=true;
    bool hasVisuals(const Settings& settings) const {
        return (!settings.enabled&&!settings.iconEffect)||
            (icons>0&&(!settings.enabled||(frames>0&&backgrounds>0)));
    }
};
ShellState inspectShell() {
    ShellState state;
    if(shared) for(auto& slot:shared->slots) {
        if(!slotWindow(slot,explorer)) continue;
        state.primaryAttached|=primaryBar&&reinterpret_cast<HWND>(slot.primaryBar)==primaryBar;
        state.frames+=slot.frames;state.icons+=slot.icons;state.backgrounds+=slot.backgrounds;
        if(!slot.bars&&!slot.frames&&!slot.icons&&!slot.backgrounds) continue;
        bool applied=slot.applied>=static_cast<LONG>(desired.sequence);
        state.allApplied&=applied;
        if(applied) {
            state.errors+=slot.errors;
            if(slot.errorCode&&!state.code) {state.code=slot.errorCode;state.stage=slot.failureStage;}
        }
    }
    return state;
}
void event(const char* name,uint32_t sequence=0,LONG code=0) {
    auto state=inspectShell();
    std::cout<<"{\"event\":\""<<name<<"\",\"sequence\":"<<sequence<<",\"code\":"<<code
        <<",\"frames\":"<<state.frames<<",\"icons\":"<<state.icons<<",\"backgrounds\":"<<state.backgrounds
        <<",\"errors\":"<<state.errors<<",\"nativeError\":"<<state.code<<",\"failureStage\":"<<state.stage
        <<",\"diagnosticError\":"<<(shared&&shared->error?shared->error:diagnosticError)<<"}"<<std::endl;
}
void signal(UINT message) {
    if(shared) for(auto& slot:shared->slots)
        if(auto target=slotWindow(slot,explorer)) PostMessageW(target,message,0,0);
}
void releaseMapping() {
    if(shared) {UnmapViewOfFile(shared);shared=nullptr;}
    if(mapping) {CloseHandle(mapping);mapping=nullptr;}
}
bool isTaskbar(HWND bar) {
    wchar_t name[64]{};GetClassNameW(bar,name,64);
    return wcscmp(name,MainBarClass)==0||wcscmp(name,SecondaryBarClass)==0;
}
void hookBar(HWND bar) {
    DWORD pid=0;
    DWORD thread=GetWindowThreadProcessId(bar,&pid);
    if(!thread||pid!=explorer) return;
    auto procedure=reinterpret_cast<HOOKPROC>(GetProcAddress(library,"MagmTaskbarHook"));
    if(!procedure) return;
    if(auto hook=SetWindowsHookExW(WH_CALLWNDPROC,procedure,library,thread)) {
        DWORD_PTR result=0;
        SendMessageTimeoutW(bar,attachMessage,GetCurrentProcessId(),0,SMTO_ABORTIFHUNG|SMTO_BLOCK,200,&result);
        UnhookWindowsHookEx(hook);
    }
}
void hookBars() {
    if(primaryBar) hookBar(primaryBar);
    EnumWindows([](HWND bar,LPARAM)->BOOL {
        if(bar!=primaryBar&&isTaskbar(bar)) hookBar(bar);
        return TRUE;
    },0);
}
void startDiagnostics(DWORD pid) {
    diagnosticsPid=pid;
    std::thread([pid]{
        HRESULT result=E_NOINTERFACE;
        HMODULE xaml=LoadLibraryExW(L"Windows.UI.Xaml.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
        if(xaml) {
            auto initialize=reinterpret_cast<decltype(&InitializeXamlDiagnosticsEx)>(GetProcAddress(xaml,"InitializeXamlDiagnosticsEx"));
            if(initialize) {
                CLSID cls={0x0476aa92,0x2461,0x4c27,{0xb2,0xe2,0x86,0x6f,0x66,0x92,0x42,0x09}};
                for(int i=1;i<=64;i++) {
                    auto name=L"VisualDiagConnection"+std::to_wstring(i);
                    result=initialize(name.c_str(),pid,L"",pluginPath.c_str(),cls,nullptr);
                    if(result!=HRESULT_FROM_WIN32(ERROR_NOT_FOUND)) break;
                }
            }
            FreeLibrary(xaml);
        }
        PostMessageW(window,DiagnosticResult,pid,result);
    }).detach();
}
void stop() {
    if(closing) return;
    closing=true;
    KillTimer(window,ConnectTimer);KillTimer(window,ApplyTimer);
    if(shared) {
        auto off=desired;off.enabled=0;off.iconEffect=0;
        publish(shared,off);signal(stopMessage);
    }
    stopDeadline=GetTickCount64()+4000;
    SetTimer(window,StopTimer,50,nullptr);
}
void failConnection(LONG code) {
    event("error",desired.sequence,code);
    stop();
}
bool mapShell(DWORD pid) {
    signal(stopMessage);
    releaseMapping();
    explorer=pid;diagnosticsPid=0;diagnosticError=0;nextHook=0;nextDiagnostics=0;
    mapping=CreateFileMappingW(INVALID_HANDLE_VALUE,nullptr,PAGE_READWRITE,0,sizeof(Shared),mappingName(pid,GetCurrentProcessId()).c_str());
    if(!mapping||GetLastError()==ERROR_ALREADY_EXISTS) return false;
    shared=static_cast<Shared*>(MapViewOfFile(mapping,FILE_MAP_ALL_ACCESS,0,0,sizeof(Shared)));
    if(!shared) return false;
    new(shared) Shared{};shared->hostPid=GetCurrentProcessId();
    return true;
}
void apply() {
    publish(shared,desired);signal(updateMessage);
    applyDeadline=GetTickCount64()+ApplyTimeout;
    SetTimer(window,ApplyTimer,20,nullptr);
}
void checkConnection() {
    auto now=GetTickCount64();
    HWND bar=FindWindowW(MainBarClass,nullptr);
    DWORD pid=0;
    if(!bar||!GetWindowThreadProcessId(bar,&pid)) {
        primaryBar=nullptr;
        if(now>=connectDeadline) failConnection(ERROR_NOT_READY);
        return;
    }
    if(!shared||pid!=explorer) {
        if(!mapShell(pid)) {failConnection(GetLastError());return;}
    }
    if(primaryBar!=bar) {primaryBar=bar;nextHook=0;}
    auto state=inspectShell();
    if(!state.primaryAttached&&now>=nextHook) {
        hookBars();
        nextHook=GetTickCount64()+400;
        state=inspectShell();
    }
    if(shared->error) {failConnection(shared->error);return;}
    if(state.primaryAttached&&state.hasVisuals(desired)) {
        KillTimer(window,ConnectTimer);
        connectDeadline=0;connected=true;
        event("ready",desired.sequence);apply();
    } else if(now>=connectDeadline) {
        auto code=!state.primaryAttached?WAIT_TIMEOUT:diagnosticError?diagnosticError:ERROR_NOT_SUPPORTED;
        failConnection(code);
    } else if(state.primaryAttached&&!shared->observing&&!diagnosticsPid&&now>=nextDiagnostics) {
        startDiagnostics(pid);
    }
}
void connect() {
    if(connectDeadline) return;
    connected=false;
    KillTimer(window,ApplyTimer);
    applyDeadline=0;
    connectDeadline=GetTickCount64()+ConnectTimeout;
    SetTimer(window,ConnectTimer,120,nullptr);
    event("connecting",desired.sequence);
    checkConnection();
}
bool primaryAvailable(const ShellState& state) {
    return state.primaryAttached&&primaryBar==FindWindowW(MainBarClass,nullptr);
}
LRESULT CALLBACK procedure(HWND hwnd,UINT msg,WPARAM wp,LPARAM lp) {
    if(msg==Configure) {
        std::unique_ptr<Settings> next(reinterpret_cast<Settings*>(lp));
        if(closing) return 0;
        desired=*next;
        if(connected&&primaryAvailable(inspectShell())) apply();
        else connect();
        return 0;
    }
    if(msg==Attach||msg==taskbarCreated) {
        if(!closing&&desired.sequence) {
            if(connected&&primaryAvailable(inspectShell())) {
                if(msg==Attach&&wp) hookBar(reinterpret_cast<HWND>(wp));
                else hookBars();
            } else connect();
        }
        return 0;
    }
    if(msg==DiagnosticResult) {
        if(wp==diagnosticsPid) {
            diagnosticsPid=0;
            diagnosticError=FAILED(static_cast<HRESULT>(lp))?static_cast<LONG>(lp):0;
            nextDiagnostics=GetTickCount64()+1000;
        }
        return 0;
    }
    if(msg==WM_CLOSE) {stop();return 0;}
    if(msg==WM_TIMER) {
        if(wp==ConnectTimer&&!closing&&connectDeadline) checkConnection();
        if(wp==ApplyTimer&&!closing&&connected&&applyDeadline) {
            auto state=inspectShell();
            if(!primaryAvailable(state)) connect();
            else if(state.allApplied&&(state.errors||state.hasVisuals(desired))) {
                KillTimer(hwnd,ApplyTimer);
                applyDeadline=0;
                event(state.errors?"error":"applied",desired.sequence,state.errors?(state.code?state.code:ERROR_INVALID_DATA):0);
            } else if(GetTickCount64()>=applyDeadline) failConnection(WAIT_TIMEOUT);
        }
        if(wp==StopTimer) {
            bool done=true;
            if(shared) for(auto& slot:shared->slots) done&=slotWindow(slot,explorer)==nullptr;
            if(done||GetTickCount64()>=stopDeadline) {
                if(!done) shutdownError=WAIT_TIMEOUT;
                else if(shared) for(auto& slot:shared->slots) if(slot.errorCode&&!slot.thread) {shutdownError=slot.errorCode;break;}
                KillTimer(hwnd,StopTimer);event("stopped",0,shutdownError);DestroyWindow(hwnd);PostQuitMessage(0);
            }
        }
        return 0;
    }
    return DefWindowProcW(hwnd,msg,wp,lp);
}
void CALLBACK shellEvent(HWINEVENTHOOK,DWORD eventId,HWND bar,LONG object,LONG child,DWORD,DWORD) {
    if(object!=OBJID_WINDOW||child!=CHILDID_SELF||closing) return;
    if(eventId==EVENT_OBJECT_CREATE&&isTaskbar(bar)) PostMessageW(window,Attach,reinterpret_cast<WPARAM>(bar),0);
    if(eventId==EVENT_OBJECT_DESTROY&&bar==primaryBar) PostMessageW(window,Attach,0,0);
}

int watchColors(wchar_t const* pidText,wchar_t const* tokenText) {
    wchar_t* end=nullptr;
    DWORD pid=wcstoul(pidText,&end,10);
    std::wstring_view token(tokenText);
    if(!pid||*end||token.size()!=32||token.find_first_not_of(L"0123456789abcdef")!=std::wstring_view::npos) return 2;
    HANDLE owner=OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    if(!owner) return 3;
    std::wstring eventName=L"Local\\MagmPaper.Colors."+std::wstring(token);
    HANDLE restored=OpenEventW(SYNCHRONIZE,FALSE,eventName.c_str());
    if(!restored) {CloseHandle(owner);return 3;}
    wchar_t image[32768]{};
    DWORD length=static_cast<DWORD>(std::size(image));
    bool valid=QueryFullProcessImageNameW(owner,0,image,&length)!=FALSE;
    std::wstring_view fullPath(image,valid?length:0);
    auto separator=fullPath.find_last_of(L"\\/");
    if(!valid||separator==std::wstring_view::npos||_wcsicmp(image+separator+1,L"MagmPaper.exe")!=0) {
        CloseHandle(restored);CloseHandle(owner);return 3;
    }
    std::cout<<"watching"<<std::endl;
    HANDLE waits[]{restored,owner};
    DWORD result=WaitForMultipleObjects(2,waits,FALSE,INFINITE);
    CloseHandle(restored);CloseHandle(owner);
    if(result==WAIT_OBJECT_0) return 0;
    if(result!=WAIT_OBJECT_0+1) return 4;
    std::wstring command=L"\""+std::wstring(fullPath)+L"\" --restore-theme "+std::wstring(token);
    STARTUPINFOW startup{sizeof(startup)};
    PROCESS_INFORMATION process{};
    if(!CreateProcessW(image,command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&startup,&process)) return 5;
    CloseHandle(process.hThread);CloseHandle(process.hProcess);
    return 0;
}
}
int wmain(int argc,wchar_t** argv) {
    if(argc==4&&!wcscmp(argv[1],L"--watch-colors")) return watchColors(argv[2],argv[3]);
    if(argc!=3||wcscmp(argv[1],L"--parent")) return 2;
    wchar_t* end=nullptr;DWORD parentId=wcstoul(argv[2],&end,10);if(!parentId||*end) return 2;
    parent=OpenProcess(SYNCHRONIZE,FALSE,parentId);if(!parent) return 3;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    wchar_t path[32768]{};GetModuleFileNameW(nullptr,path,32768);pluginPath=path;
    pluginPath=pluginPath.substr(0,pluginPath.find_last_of(L"\\/")+1)+PluginName;
    library=LoadLibraryExW(pluginPath.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
    if(!library) {event("error",0,GetLastError());return 4;}
    taskbarCreated=RegisterWindowMessageW(L"TaskbarCreated");attachMessage=RegisterWindowMessageW(AttachMessage);
    updateMessage=RegisterWindowMessageW(UpdateMessage);stopMessage=RegisterWindowMessageW(StopMessage);
    WNDCLASSW klass{};klass.lpfnWndProc=procedure;klass.hInstance=GetModuleHandleW(nullptr);klass.lpszClassName=L"MagmPaperTaskbar.Host.1";RegisterClassW(&klass);
    window=CreateWindowExW(WS_EX_TOOLWINDOW,klass.lpszClassName,L"",WS_POPUP,0,0,0,0,nullptr,nullptr,klass.hInstance,nullptr);
    if(!window) return 5;
    RegisterWaitForSingleObject(&parentWait,parent,[](void*,BOOLEAN){PostMessageW(window,WM_CLOSE,0,0);},nullptr,INFINITE,WT_EXECUTEONLYONCE);
    HWINEVENTHOOK hook=SetWinEventHook(EVENT_OBJECT_CREATE,EVENT_OBJECT_DESTROY,nullptr,shellEvent,0,0,WINEVENT_OUTOFCONTEXT|WINEVENT_SKIPOWNPROCESS);
    std::thread([]{
        std::string line;
        while(std::getline(std::cin,line)) {
            if(line.size()>256) break;
            auto value=std::make_unique<Settings>();std::istringstream in(line);std::string extra;
            if(!(in>>value->sequence>>value->enabled>>value->height>>value->icon>>value->button>>value->color>>value->opacity
                >>value->hideWidgets>>value->radius>>value->glass>>value->glassColor>>value->iconEffect>>value->glassOutline)
                ||in>>extra||!valid(*value)) break;
            if(!PostMessageW(window,Configure,0,reinterpret_cast<LPARAM>(value.get()))) break;
            value.release();
        }
        PostMessageW(window,WM_CLOSE,0,0);
    }).detach();
    MSG message{};while(GetMessageW(&message,nullptr,0,0)>0){TranslateMessage(&message);DispatchMessageW(&message);}
    if(hook) UnhookWinEvent(hook);
    // Terminating this process also wakes the module's independent restoration watchdog.
    return shutdownError?6:0;
}
