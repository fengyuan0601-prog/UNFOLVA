// SPDX-License-Identifier: MIT
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <sddl.h>
#include <memory>
#include <atomic>
#include <string>
#include <vector>
#include <new>
// Generated at build time from ArchiveFormats.Extensions, so the menu and the application agree.
#include "ArchiveExtensions.h"

// Native IExplorerCommand behind the Explorer menu.
// No archive scanning or output writes occur while constructing a menu.
static const CLSID CLSID_Unfolva = {0x68bfe7c6,0x5d93,0x45df,{0x9d,0xa9,0xa2,0x94,0x34,0x19,0x74,0xb5}};
static HMODULE moduleHandle;
static std::atomic<long> objects{0};
static std::atomic<long> locks{0};
static constexpr ULONG commandCount = 5;
struct Handle {
    HANDLE value;
    explicit Handle(HANDLE h):value(h) {}
    ~Handle() { if(value && value!=INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&)=delete; Handle& operator=(const Handle&)=delete;
};
static HRESULT PipeSecurity(PSECURITY_DESCRIPTOR* descriptor) {
    HANDLE token=nullptr;
    if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token)) return HRESULT_FROM_WIN32(GetLastError());
    DWORD bytes=0; GetTokenInformation(token,TokenUser,nullptr,0,&bytes);
    std::vector<BYTE> buffer(bytes);
    BOOL ok=GetTokenInformation(token,TokenUser,buffer.data(),bytes,&bytes); CloseHandle(token);
    if(!ok) return HRESULT_FROM_WIN32(GetLastError());
    PWSTR sid=nullptr;
    if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(buffer.data())->User.Sid,&sid)) return HRESULT_FROM_WIN32(GetLastError());
    std::wstring identity(sid); LocalFree(sid);
    std::wstring sddl=L"D:P(A;;FA;;;SY)(A;;FA;;;"+identity+L")";
    if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(),SDDL_REVISION_1,descriptor,nullptr)) return HRESULT_FROM_WIN32(GetLastError());
    return S_OK;
}
// Waits for a pipe operation, but stops at once if the application exits first (for example when
// it cannot start), instead of waiting for the full timeout.
static HRESULT Complete(HANDLE pipe, OVERLAPPED& overlapped, DWORD& transferred, HANDLE child) {
    HANDLE waits[]={overlapped.hEvent,child};
    DWORD wait=WaitForMultipleObjects(2,waits,FALSE,15000);
    if(wait!=WAIT_OBJECT_0) {
        CancelIoEx(pipe,&overlapped); GetOverlappedResult(pipe,&overlapped,&transferred,TRUE);
        return HRESULT_FROM_WIN32(wait==WAIT_OBJECT_0+1 ? ERROR_PROCESS_ABORTED : ERROR_TIMEOUT);
    }
    return GetOverlappedResult(pipe,&overlapped,&transferred,FALSE)?S_OK:HRESULT_FROM_WIN32(GetLastError());
}
static std::wstring ExePath();
// Paths travel through an ephemeral current-user-only local pipe, never a
// selection file. The application receives only an unpredictable identifier.
static HRESULT Deliver(const std::wstring& content) {
    GUID id; if(FAILED(CoCreateGuid(&id))) return E_FAIL;
    wchar_t guid[40]; StringFromGUID2(id,guid,40);
    std::wstring identifier(guid+1,36), name=L"\\\\.\\pipe\\Unfolva-Public-Shell-"+identifier;
    PSECURITY_DESCRIPTOR descriptor=nullptr; HRESULT hr=PipeSecurity(&descriptor); if(FAILED(hr)) return hr;
    SECURITY_ATTRIBUTES attributes{sizeof(SECURITY_ATTRIBUTES),descriptor,FALSE};
    Handle pipe(CreateNamedPipeW(name.c_str(),PIPE_ACCESS_OUTBOUND|FILE_FLAG_OVERLAPPED|FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE|PIPE_WAIT|PIPE_REJECT_REMOTE_CLIENTS,1,65536,0,15000,&attributes));
    LocalFree(descriptor); if(pipe.value==INVALID_HANDLE_VALUE) return HRESULT_FROM_WIN32(GetLastError());
    Handle event(CreateEventW(nullptr,TRUE,FALSE,nullptr)); if(!event.value) return HRESULT_FROM_WIN32(GetLastError());
    OVERLAPPED pending{}; pending.hEvent=event.value;
    BOOL connected=ConnectNamedPipe(pipe.value,&pending); DWORD connectError=connected?ERROR_SUCCESS:GetLastError();
    if(!connected && connectError!=ERROR_IO_PENDING && connectError!=ERROR_PIPE_CONNECTED) return HRESULT_FROM_WIN32(connectError);
    auto exe=ExePath(); std::wstring command=L"\""+exe+L"\" --shell-pipe \""+identifier+L"\"";
    STARTUPINFOW startup{}; startup.cb=sizeof(startup); PROCESS_INFORMATION process{};
    if(!CreateProcessW(exe.c_str(),command.data(),nullptr,nullptr,FALSE,0,nullptr,nullptr,&startup,&process)) {
        hr=HRESULT_FROM_WIN32(GetLastError()); CancelIoEx(pipe.value,&pending); DWORD ignored=0; GetOverlappedResult(pipe.value,&pending,&ignored,TRUE); return hr;
    }
    Handle child(process.hProcess); CloseHandle(process.hThread);
    DWORD transferred=0;
    if(connectError==ERROR_IO_PENDING) { hr=Complete(pipe.value,pending,transferred,child.value); if(FAILED(hr)) return hr; }
    ULONG client=0;
    if(!GetNamedPipeClientProcessId(pipe.value,&client) || client!=process.dwProcessId) return E_ACCESSDENIED;
    ResetEvent(event.value); pending={}; pending.hEvent=event.value;
    DWORD size=static_cast<DWORD>(content.size()*sizeof(wchar_t));
    if(!WriteFile(pipe.value,content.data(),size,&transferred,&pending)) {
        if(GetLastError()!=ERROR_IO_PENDING) return HRESULT_FROM_WIN32(GetLastError());
        hr=Complete(pipe.value,pending,transferred,child.value); if(FAILED(hr)) return hr;
    }
    return transferred==size?S_OK:E_FAIL;
}
// The handoff runs on its own thread so that Explorer never waits for the application to start.
// The thread holds a reference to this DLL, so Explorer cannot unload it while the thread runs. It also counts as a
// lock: the Windows 11 menu runs in a surrogate process that may exit once DllCanUnloadNow says so, which would drop
// the selection of an application that is still starting.
static DWORD WINAPI HandoffThread(void* parameter) {
    std::unique_ptr<std::wstring> content(static_cast<std::wstring*>(parameter));
    HRESULT hr=E_FAIL;
    try { hr=Deliver(*content); } catch(...) {}
    content.reset();
    if(FAILED(hr))
        MessageBoxW(nullptr,L"启匣没有启动，所选项目未能交给启匣。请稍后重试；如果仍然失败，请重新安装启匣。",
                    L"启匣 UNFOLVA",MB_OK|MB_ICONWARNING|MB_SETFOREGROUND);
    locks--;
    FreeLibraryAndExitThread(moduleHandle,0);
}
static HRESULT StartHandoff(std::wstring content) {
    HMODULE self=nullptr;
    if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,reinterpret_cast<LPCWSTR>(&HandoffThread),&self)) return HRESULT_FROM_WIN32(GetLastError());
    auto job=new(std::nothrow) std::wstring(std::move(content));
    locks++;
    HANDLE thread=job ? CreateThread(nullptr,0,HandoffThread,job,0,nullptr) : nullptr;
    if(!thread) { DWORD error=job?GetLastError():ERROR_OUTOFMEMORY; delete job; locks--; FreeLibrary(self); return HRESULT_FROM_WIN32(error); }
    CloseHandle(thread); return S_OK;
}
// Which commands apply to a selection. Only names and shell attributes are read: no archive is opened.
struct Selection { bool files=false; bool archives=false; };
static bool IsArchiveName(const std::wstring& path) {
    auto slash=path.find_last_of(L"\\/"); auto dot=path.find_last_of(L'.');
    if(dot==std::wstring::npos || (slash!=std::wstring::npos && dot<slash)) return false;
    for(auto extension:archiveExtensions) if(!_wcsicmp(path.c_str()+dot,extension)) return true;
    return false;
}
static Selection Classify(IShellItemArray* items) {
    Selection result; DWORD count=0;
    if(!items || FAILED(items->GetCount(&count)) || !count) return result;
    bool archives=true;
    for(DWORD i=0;i<count;i++) {
        IShellItem* item=nullptr; if(FAILED(items->GetItemAt(i,&item))) return result;
        SFGAOF attributes=0; HRESULT hr=item->GetAttributes(SFGAO_FILESYSTEM|SFGAO_FOLDER|SFGAO_STREAM,&attributes);
        PWSTR path=nullptr; if(SUCCEEDED(hr)) hr=item->GetDisplayName(SIGDN_FILESYSPATH,&path);
        item->Release();
        if(FAILED(hr) || !(attributes&SFGAO_FILESYSTEM)) { CoTaskMemFree(path); return result; }
        // A ZIP file reports itself as a folder too, but unlike a real folder it is also a stream.
        bool folder=(attributes&SFGAO_FOLDER) && !(attributes&SFGAO_STREAM);
        if(folder || !IsArchiveName(path)) archives=false;
        CoTaskMemFree(path);
    }
    result.files=true; result.archives=archives; return result;
}
static std::wstring ExePath() {
    wchar_t path[32768]; DWORD n = GetModuleFileNameW(moduleHandle, path, 32768);
    std::wstring value(path, n); auto slash = value.find_last_of(L"\\/");
    return value.substr(0, slash + 1) + L"Unfolva.Public.exe";
}
class Command;
class Enumerator final : public IEnumExplorerCommand {
    std::atomic<ULONG> refs{1}; ULONG index = 0;
public:
    Enumerator() { objects++; } ~Enumerator() { objects--; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override { if (!out) return E_POINTER; *out=nullptr; if (iid==IID_IUnknown || iid==IID_IEnumExplorerCommand) { *out=this; AddRef(); return S_OK; } return E_NOINTERFACE; }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n=--refs; if(!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE Next(ULONG count, IExplorerCommand** out, ULONG* fetched) override;
    HRESULT STDMETHODCALLTYPE Skip(ULONG count) override { ULONG left=commandCount-index; index += count < left ? count : left; return count<=left?S_OK:S_FALSE; }
    HRESULT STDMETHODCALLTYPE Reset() override { index=0; return S_OK; }
    HRESULT STDMETHODCALLTYPE Clone(IEnumExplorerCommand** out) override { if(!out) return E_POINTER; auto e=new(std::nothrow) Enumerator; if(!e) return E_OUTOFMEMORY; e->index=index; *out=e; return S_OK; }
};
class Command final : public IExplorerCommand {
    std::atomic<ULONG> refs{1}; int mode;
public:
    explicit Command(int m=0):mode(m) { objects++; } ~Command() { objects--; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override { if(!out) return E_POINTER; *out=nullptr; if(iid==IID_IUnknown || iid==IID_IExplorerCommand) { *out=this; AddRef(); return S_OK; } return E_NOINTERFACE; }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n=--refs; if(!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE GetTitle(IShellItemArray*, PWSTR* out) override {
        const wchar_t* title = mode==1 ? L"打开压缩包" : mode==2 ? L"解压到包名文件夹…" : mode==3 ? L"创建 ZIP / 7z…" : mode==4 ? L"解压到指定位置…" : mode==5 ? L"压缩为 ZIP…" : L"启匣 UNFOLVA";
        return SHStrDupW(title,out);
    }
    HRESULT STDMETHODCALLTYPE GetIcon(IShellItemArray*, PWSTR* out) override { auto path=ExePath()+L",0"; return SHStrDupW(path.c_str(),out); }
    HRESULT STDMETHODCALLTYPE GetToolTip(IShellItemArray*, PWSTR* out) override { if(out) *out=nullptr; return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetCanonicalName(GUID* out) override { if(!out) return E_POINTER; *out=CLSID_Unfolva; out->Data1 += mode; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* out) override {
        if(!out) return E_POINTER;
        // Opening and extracting apply to archives only; creating applies to any files and folders.
        Selection selection=Classify(items);
        bool shown=(mode==1 || mode==2 || mode==4) ? selection.archives : selection.files;
        *out=shown ? ECS_ENABLED : ECS_HIDDEN; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetFlags(EXPCMDFLAGS* out) override { if(!out) return E_POINTER; *out=mode==0 ? ECF_HASSUBCOMMANDS : ECF_DEFAULT; return S_OK; }
    HRESULT STDMETHODCALLTYPE EnumSubCommands(IEnumExplorerCommand** out) override { if(!out) return E_POINTER; *out=nullptr; if(mode) return E_NOTIMPL; *out=new(std::nothrow) Enumerator; return *out?S_OK:E_OUTOFMEMORY; }
    HRESULT STDMETHODCALLTYPE Invoke(IShellItemArray* items, IBindCtx*) override {
      try {
        if(!mode || !items) return E_INVALIDARG;
        DWORD count=0; HRESULT hr=items->GetCount(&count); if(FAILED(hr)) return hr;
        if(!count) return E_INVALIDARG;
        std::wstring content = mode==3 ? L"--create\n" : mode==2 ? L"--extract-here\n" : mode==4 ? L"--extract-to\n" : mode==5 ? L"--create-zip\n" : L"--open\n";
        for(DWORD i=0;i<count;i++) {
            IShellItem* item=nullptr; PWSTR path=nullptr;
            hr=items->GetItemAt(i,&item); if(FAILED(hr)) return hr;
            hr=item->GetDisplayName(SIGDN_FILESYSPATH,&path); item->Release();
            if(FAILED(hr)) return hr;
            std::wstring selected(path); CoTaskMemFree(path);
            if(selected.find_first_of(L"\r\n")!=std::wstring::npos) return E_INVALIDARG;
            content += selected; content += L"\n";
            if(content.size()>16*1024*1024) return HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW);
        }
        return StartHandoff(std::move(content));
      } catch(const std::bad_alloc&) { return E_OUTOFMEMORY; } catch(...) { return E_FAIL; }
    }
};
HRESULT Enumerator::Next(ULONG count,IExplorerCommand** out,ULONG* fetched) {
    if(!out || (!fetched && count!=1)) return E_POINTER;
    ULONG n=0; if(fetched) *fetched=0;
    constexpr int modes[]={1,2,4,5,3};
    while(n<count && index<commandCount) { auto c=new(std::nothrow) Command(modes[index]); if(!c) { if(fetched) *fetched=n; return E_OUTOFMEMORY; } out[n++]=c; index++; }
    if(fetched) *fetched=n; return n==count?S_OK:S_FALSE;
}
class Factory final : public IClassFactory {
    std::atomic<ULONG> refs{1};
public:
    Factory() { objects++; } ~Factory() { objects--; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override { if(!out) return E_POINTER; *out=nullptr; if(iid==IID_IUnknown || iid==IID_IClassFactory) { *out=this; AddRef(); return S_OK; } return E_NOINTERFACE; }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { ULONG n=--refs; if(!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer,REFIID iid,void** out) override { if(outer) return CLASS_E_NOAGGREGATION; auto c=new(std::nothrow) Command; if(!c) return E_OUTOFMEMORY; auto hr=c->QueryInterface(iid,out); c->Release(); return hr; }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { if(lock) locks++; else locks--; return S_OK; }
};
extern "C" __declspec(dllexport) HRESULT __stdcall DllGetClassObject(REFCLSID clsid,REFIID iid,void** out) { if(clsid!=CLSID_Unfolva) return CLASS_E_CLASSNOTAVAILABLE; auto f=new(std::nothrow) Factory; if(!f) return E_OUTOFMEMORY; auto hr=f->QueryInterface(iid,out); f->Release(); return hr; }
extern "C" __declspec(dllexport) HRESULT __stdcall DllCanUnloadNow() { return objects==0 && locks==0 ? S_OK:S_FALSE; }
BOOL WINAPI DllMain(HINSTANCE instance,DWORD reason,LPVOID) { if(reason==DLL_PROCESS_ATTACH) { moduleHandle=instance; DisableThreadLibraryCalls(instance); } return TRUE; }
