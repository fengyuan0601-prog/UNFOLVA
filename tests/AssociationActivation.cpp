// SPDX-License-Identifier: MIT
// Integration probe: activate the installed handler with explicit synthetic paths.
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <iostream>
#include <vector>

int wmain(int argc, wchar_t** argv) {
    if(argc<3)return 2;
    HRESULT hr=CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    if(FAILED(hr))return 1;
    std::vector<PCIDLIST_ABSOLUTE> paths;
    for(int i=2;i<argc;i++){
        PIDLIST_ABSOLUTE id=nullptr;
        hr=SHParseDisplayName(argv[i],nullptr,&id,0,nullptr);
        if(FAILED(hr))break;
        paths.push_back(id);
    }
    IShellItemArray* selection=nullptr;
    IApplicationActivationManager* activation=nullptr;
    DWORD process=0;
    if(SUCCEEDED(hr))hr=SHCreateShellItemArrayFromIDLists((UINT)paths.size(),paths.data(),&selection);
    if(SUCCEEDED(hr))hr=CoCreateInstance(CLSID_ApplicationActivationManager,nullptr,CLSCTX_LOCAL_SERVER,IID_PPV_ARGS(&activation));
    if(SUCCEEDED(hr))hr=activation->ActivateForFile(argv[1],selection,L"open",&process);
    std::cout<<"{\"succeeded\":"<<(SUCCEEDED(hr)?"true":"false")<<",\"processId\":"<<process<<",\"requestedFiles\":"<<paths.size()<<",\"hresult\":"<<(unsigned long)hr<<"}\n";
    if(activation)activation->Release();if(selection)selection->Release();
    for(auto path:paths)CoTaskMemFree((void*)path);
    CoUninitialize();return SUCCEEDED(hr)?0:1;
}
