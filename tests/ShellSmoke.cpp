// SPDX-License-Identifier: MIT
#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <cstdio>
#include <cwchar>
static const CLSID clsid={0x9ca1cb78,0x282d,0x4e44,{0xa0,0x6b,0x4c,0xd9,0x63,0x42,0xd6,0xea}};
int wmain(int argc,wchar_t** argv) {
    CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    IExplorerCommand* command=nullptr;
    HMODULE module=nullptr; const wchar_t* input=nullptr; bool invokeAll=false; HRESULT hr;
    if(argc>=3 && std::wcscmp(argv[1],L"--dll")==0) {
        module=LoadLibraryW(argv[2]); if(!module) return 8;
        auto get=reinterpret_cast<HRESULT(WINAPI*)(REFCLSID,REFIID,void**)>(GetProcAddress(module,"DllGetClassObject"));
        if(!get) return 9;
        IClassFactory* factory=nullptr; hr=get(clsid,IID_IClassFactory,reinterpret_cast<void**>(&factory));
        if(FAILED(hr)) return 10;
        hr=factory->CreateInstance(nullptr,IID_PPV_ARGS(&command)); factory->Release();
        if(argc>=4) input=argv[3];
        invokeAll=argc==5 && std::wcscmp(argv[4],L"--all")==0;
    } else { hr=CoCreateInstance(clsid,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&command)); if(argc==2) input=argv[1]; }
    if(FAILED(hr)) { std::printf("COM activation failed: 0x%08lx\n",static_cast<unsigned long>(hr)); return 1; }
    PWSTR title=nullptr; command->GetTitle(nullptr,&title); std::printf("COM activation: PASS\n"); CoTaskMemFree(title);
    IEnumExplorerCommand* children=nullptr; hr=command->EnumSubCommands(&children); if(FAILED(hr)) return 2;
    int count=0; IExplorerCommand* child=nullptr; ULONG got=0;
    while(children->Next(1,&child,&got)==S_OK) {
        count++; EXPCMDSTATE state; hr=child->GetState(nullptr,FALSE,&state); if(FAILED(hr)||state!=ECS_ENABLED) return 3;
        if((count==1 || invokeAll) && input) {
            PIDLIST_ABSOLUTE item=nullptr; hr=SHParseDisplayName(input,nullptr,&item,0,nullptr); if(FAILED(hr)) return 4;
            IShellItemArray* items=nullptr; const ITEMIDLIST* ids[]={item}; hr=SHCreateShellItemArrayFromIDLists(1,ids,&items); if(FAILED(hr)) return 5;
            hr=child->Invoke(items,nullptr); items->Release(); CoTaskMemFree(item);
            if(FAILED(hr)) { std::printf("Invoke failed: 0x%08lx\n",static_cast<unsigned long>(hr)); return 6; }
            std::printf("Invoke with real IShellItemArray: PASS\n");
        }
        child->Release();
    }
    children->Release(); command->Release(); CoUninitialize(); if(module) FreeLibrary(module);
    std::printf("Subcommands: %d\n",count); return count==5?0:7;
}
