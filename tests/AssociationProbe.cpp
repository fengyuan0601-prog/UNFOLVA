// SPDX-License-Identifier: MIT
#include <windows.h>
#include <shobjidl.h>
#include <cstdio>
#include <cwchar>
int wmain(int argc, wchar_t** argv) {
    if (argc != 2) return 2;
    HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    if (FAILED(hr)) return 3;
    IEnumAssocHandlers* items = nullptr;
    hr = SHAssocEnumHandlers(argv[1], ASSOC_FILTER_NONE, &items);
    if (FAILED(hr)) { CoUninitialize(); return 4; }
    bool found = false; IAssocHandler* item = nullptr; ULONG fetched = 0;
    while (items->Next(1, &item, &fetched) == S_OK) {
        PWSTR name = nullptr; PWSTR label = nullptr;
        item->GetName(&name); item->GetUIName(&label);
        if (name && (wcsstr(name, L"Ideorin.Archiver.exe") || wcsstr(name, L"Unfolva.Archive"))) {
            found = true;
            std::wprintf(L"%ls: %ls | %ls | recommended=%d\n", argv[1], name, label ? label : L"", item->IsRecommended() == S_OK);
        }
        CoTaskMemFree(name); CoTaskMemFree(label); item->Release();
    }
    items->Release(); CoUninitialize();
    if (!found) std::wprintf(L"%ls: UNFOLVA not enumerated\n", argv[1]);
    return found ? 0 : 1;
}
