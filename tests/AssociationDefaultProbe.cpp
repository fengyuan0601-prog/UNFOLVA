// SPDX-License-Identifier: MIT
// Read-only integration diagnostic: Windows' effective archive handler.
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <shobjidl.h>
#include <iostream>

int wmain() {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    if (FAILED(hr)) return 1;
    IApplicationAssociationRegistration* registration = nullptr;
    hr = CoCreateInstance(CLSID_ApplicationAssociationRegistration, nullptr,
        CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&registration));
    if (FAILED(hr)) { CoUninitialize(); return 1; }
    for (auto extension : {L".zip", L".7z", L".rar"}) {
        LPWSTR handler = nullptr;
        hr = registration->QueryCurrentDefault(extension, AT_FILEEXTENSION,
            AL_EFFECTIVE, &handler);
        std::wcout << extension << L"\t" << (SUCCEEDED(hr) ? handler : L"<unavailable>")
            << L"\t" << static_cast<unsigned long>(hr) << L"\n";
        CoTaskMemFree(handler);
    }
    registration->Release();
    CoUninitialize();
    return 0;
}
