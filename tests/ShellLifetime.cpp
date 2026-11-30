// SPDX-License-Identifier: MIT
// Load an isolated copy, never register a COM class or interact with Explorer.
#include <windows.h>
#include <shobjidl.h>
#include <cstdio>
static const CLSID clsid={0x9ca1cb78,0x282d,0x4e44,{0xa0,0x6b,0x4c,0xd9,0x63,0x42,0xd6,0xea}};
int wmain(int argc,wchar_t** argv) {
    if(argc!=2) return 1;
    if(FAILED(CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED))) return 2;
    HMODULE module=LoadLibraryW(argv[1]); if(!module) return 3;
    auto canUnload=reinterpret_cast<HRESULT(WINAPI*)()>(GetProcAddress(module,"DllCanUnloadNow"));
    auto get=reinterpret_cast<HRESULT(WINAPI*)(REFCLSID,REFIID,void**)>(GetProcAddress(module,"DllGetClassObject"));
    if(!canUnload || !get || canUnload()!=S_OK) return 4;
    IClassFactory* factory=nullptr;
    if(FAILED(get(clsid,IID_IClassFactory,reinterpret_cast<void**>(&factory))) || canUnload()!=S_FALSE) return 5;
    factory->LockServer(TRUE);factory->Release();
    if(canUnload()!=S_FALSE) return 6;
    if(FAILED(get(clsid,IID_IClassFactory,reinterpret_cast<void**>(&factory)))) return 7;
    factory->LockServer(FALSE);factory->Release();
    if(canUnload()!=S_OK) return 8;
    for(int iteration=0;iteration<1000;iteration++) {
        if(FAILED(get(clsid,IID_IClassFactory,reinterpret_cast<void**>(&factory)))) return 9;
        IExplorerCommand* command=nullptr;
        if(FAILED(factory->CreateInstance(nullptr,IID_PPV_ARGS(&command)))) return 10;
        factory->Release();
        if(canUnload()!=S_FALSE) return 11;
        IEnumExplorerCommand* children=nullptr;
        if(FAILED(command->EnumSubCommands(&children))) return 12;
        IEnumExplorerCommand* clone=nullptr;
        if(FAILED(children->Clone(&clone))) return 13;
        clone->Release();command->Release();
        if(canUnload()!=S_FALSE) return 14;
        IExplorerCommand* child=nullptr;ULONG got=0;int count=0;
        while(children->Next(1,&child,&got)==S_OK) {
            count++;PWSTR title=nullptr;
            if(FAILED(child->GetTitle(nullptr,&title))) return 15;
            CoTaskMemFree(title);child->Release();
        }
        children->Release();
        if(count!=5 || canUnload()!=S_OK) return 16;
    }
    // S_OK means COM may unload us; it does not mean the host has done so yet.
    HANDLE write=CreateFileW(argv[1],GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,0,nullptr);
    DWORD mappedWriteError=write==INVALID_HANDLE_VALUE?GetLastError():0;
    if(write!=INVALID_HANDLE_VALUE) CloseHandle(write);
    if(!FreeLibrary(module)) return 17;
    CoUninitialize();
    write=CreateFileW(argv[1],GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,0,nullptr);
    if(write==INVALID_HANDLE_VALUE) return 18;
    CloseHandle(write);
    std::printf("{\"passed\":true,\"iterations\":1000,\"lockServerPaired\":true,\"allReferencesReleased\":true,\"mappedWriteError\":%lu,\"writeAllowedAfterUnload\":true}\n",static_cast<unsigned long>(mappedWriteError));
    return 0;
}
