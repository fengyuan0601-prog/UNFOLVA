// SPDX-License-Identifier: MIT
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <string>

// The sparse package owns this executable, not the archive UI. Explorer COM
// commands still start the UI directly over the existing authenticated pipe.
// There is no file activation contract here and no command-line forwarding.
int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    wchar_t path[32768];
    DWORD length = GetModuleFileNameW(nullptr, path, 32768);
    if (!length || length >= 32768) return 1;
    try {
        std::wstring folder(path, length);
        auto slash = folder.find_last_of(L"\\/");
        if (slash == std::wstring::npos) return 1;
        folder.resize(slash + 1);
        std::wstring exe = folder + L"Ideorin.Archiver.exe";
        std::wstring command = L"\"" + exe + L"\"";
        STARTUPINFOW startup{}; startup.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE,
                            0, nullptr, folder.c_str(), &startup, &process)) {
            MessageBoxW(nullptr, L"无法启动启匣。请保留完整安装目录后重试。",
                        L"启匣 UNFOLVA", MB_OK | MB_ICONERROR);
            return 1;
        }
        CloseHandle(process.hThread); CloseHandle(process.hProcess);
        return 0;
    } catch (...) { return 1; }
}
