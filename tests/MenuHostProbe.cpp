// SPDX-License-Identifier: MIT
#ifndef UNICODE
#define UNICODE
#endif
#include <windows.h>
#include <string>

// Non-UI fixture executable. The native host must locate it next to itself,
// irrespective of the caller's current directory or Unicode/spaces in the path.
int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    wchar_t cwd[32768];
    DWORD length = GetCurrentDirectoryW(32768, cwd);
    if (!length || length >= 32768) return 1;
    std::wstring data = std::wstring(GetCommandLineW()) + L"\n" + std::wstring(cwd, length);
    HANDLE file = CreateFileW(L"host-launch-marker.txt", GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return 2;
    DWORD written = 0, bytes = static_cast<DWORD>(data.size() * sizeof(wchar_t));
    BOOL ok = WriteFile(file, data.data(), bytes, &written, nullptr);
    CloseHandle(file);
    return ok && written == bytes ? 0 : 3;
}
