#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define WIN32_LEAN_AND_MEAN

#include <windows.h>
#include <wchar.h>

#ifndef TARGET_EXE
#define TARGET_EXE L"IdeviceGui.exe"
#endif

#ifndef LAUNCHER_TITLE
#define LAUNCHER_TITLE L"Legacy IPA Manager"
#endif

static const wchar_t *skip_first_token(const wchar_t *cmd) {
    if (!cmd) {
        return L"";
    }
    while (*cmd == L' ' || *cmd == L'\t') {
        ++cmd;
    }
    if (*cmd == L'"') {
        ++cmd;
        while (*cmd && *cmd != L'"') {
            ++cmd;
        }
        if (*cmd == L'"') {
            ++cmd;
        }
    } else {
        while (*cmd && *cmd != L' ' && *cmd != L'\t') {
            ++cmd;
        }
    }
    while (*cmd == L' ' || *cmd == L'\t') {
        ++cmd;
    }
    return cmd;
}

static BOOL contains_token(const wchar_t *args, const wchar_t *needle) {
    if (!args || !needle || !*needle) {
        return FALSE;
    }
    size_t nlen = wcslen(needle);
    BOOL in_quotes = FALSE;
    const wchar_t *p = args;
    while (*p) {
        if (*p == L'"') {
            in_quotes = !in_quotes;
            ++p;
            continue;
        }
        if (!in_quotes && (*p == L' ' || *p == L'\t')) {
            ++p;
            continue;
        }
        if (!in_quotes) {
            const wchar_t *tok_start = p;
            while (*p && *p != L' ' && *p != L'\t' && *p != L'"') {
                ++p;
            }
            size_t tok_len = (size_t)(p - tok_start);
            if (tok_len == nlen && wcsncmp(tok_start, needle, nlen) == 0) {
                return TRUE;
            }
            if (tok_len > nlen && wcsncmp(tok_start, needle, nlen) == 0 && tok_start[nlen] == L'=') {
                return TRUE;
            }
        } else {
            ++p;
        }
    }
    return FALSE;
}

static void show_error(const wchar_t *message) {
    MessageBoxW(NULL, message, LAUNCHER_TITLE, MB_OK | MB_ICONERROR);
}

int WINAPI wWinMain(HINSTANCE hInstance, HINSTANCE hPrevInstance, PWSTR lpCmdLine, int nCmdShow) {
    (void)hInstance;
    (void)hPrevInstance;
    (void)lpCmdLine;
    (void)nCmdShow;

    wchar_t self_path[32768];
    DWORD len = GetModuleFileNameW(NULL, self_path, (DWORD)(sizeof(self_path) / sizeof(self_path[0])));
    if (len == 0 || len >= (DWORD)(sizeof(self_path) / sizeof(self_path[0]))) {
        show_error(L"Failed to resolve launcher path.");
        return 1;
    }

    wchar_t *last_slash = wcsrchr(self_path, L'\\');
    if (!last_slash) {
        show_error(L"Invalid launcher path.");
        return 1;
    }
    *last_slash = L'\0';

    const wchar_t *suffix = L"\\bin\\" TARGET_EXE;
    size_t target_cap = wcslen(self_path) + wcslen(suffix) + 1;
    wchar_t *target_path = (wchar_t *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, target_cap * sizeof(wchar_t));
    if (!target_path) {
        return 1;
    }
    wcscpy_s(target_path, target_cap, self_path);
    wcscat_s(target_path, target_cap, suffix);

    DWORD attrs = GetFileAttributesW(target_path);
    if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        wchar_t msg[1024];
        _snwprintf_s(msg, sizeof(msg) / sizeof(msg[0]), _TRUNCATE,
            L"Missing executable: bin\\%s\nPlease re-extract the complete archive.", TARGET_EXE);
        show_error(msg);
        HeapFree(GetProcessHeap(), 0, target_path);
        return 1;
    }

    const wchar_t *extra_args = skip_first_token(GetCommandLineW());
    size_t cmd_cap = wcslen(target_path) + wcslen(extra_args) + 8;
    wchar_t *cmd_buf = (wchar_t *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, cmd_cap * sizeof(wchar_t));
    if (!cmd_buf) {
        HeapFree(GetProcessHeap(), 0, target_path);
        return 1;
    }
    if (*extra_args) {
        _snwprintf_s(cmd_buf, cmd_cap, _TRUNCATE, L"\"%s\" %s", target_path, extra_args);
    } else {
        _snwprintf_s(cmd_buf, cmd_cap, _TRUNCATE, L"\"%s\"", target_path);
    }

    BOOL wait_for_child = contains_token(extra_args, L"--pipe") || contains_token(extra_args, L"--self-check");

    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);
    if (wait_for_child) {
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
        si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
        si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    }

    BOOL ok = CreateProcessW(
        target_path,
        cmd_buf,
        NULL,
        NULL,
        wait_for_child,
        0,
        NULL,
        NULL,
        &si,
        &pi);

    HeapFree(GetProcessHeap(), 0, cmd_buf);
    if (!ok) {
        wchar_t msg[1024];
        _snwprintf_s(msg, sizeof(msg) / sizeof(msg[0]), _TRUNCATE,
            L"Failed to launch bin\\%s (error %lu).", TARGET_EXE, GetLastError());
        show_error(msg);
        HeapFree(GetProcessHeap(), 0, target_path);
        return 1;
    }

    DWORD exit_code = 0;
    if (wait_for_child) {
        WaitForSingleObject(pi.hProcess, INFINITE);
        GetExitCodeProcess(pi.hProcess, &exit_code);
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    HeapFree(GetProcessHeap(), 0, target_path);
    return (int)exit_code;
}
