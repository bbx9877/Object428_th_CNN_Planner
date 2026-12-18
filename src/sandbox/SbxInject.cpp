#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>

// 32-bit DLL injector for 32-bit th07.exe (shares kernel32 LoadLibraryA address cleanly).
// Usage: SbxInject.exe <pid> <full_path_to_Th07Sandbox.dll>
int main(int argc, char** argv) {
    if (argc < 3) {
        fprintf(stderr, "Usage: SbxInject.exe <pid> <dll_path>\n");
        return 2;
    }
    DWORD pid = (DWORD)strtoul(argv[1], NULL, 10);
    const char* dllPath = argv[2];
    if (GetFileAttributesA(dllPath) == INVALID_FILE_ATTRIBUTES) {
        fprintf(stderr, "DLL not found: %s\n", dllPath);
        return 3;
    }

    HANDLE hProc = OpenProcess(
        PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION |
        PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
        FALSE, pid);
    if (!hProc) {
        fprintf(stderr, "OpenProcess(%lu) failed: %lu\n", pid, GetLastError());
        return 4;
    }

    size_t len = strlen(dllPath) + 1;
    LPVOID mem = VirtualAllocEx(hProc, NULL, len, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!mem) {
        fprintf(stderr, "VirtualAllocEx failed: %lu\n", GetLastError());
        CloseHandle(hProc);
        return 5;
    }
    if (!WriteProcessMemory(hProc, mem, dllPath, len, NULL)) {
        fprintf(stderr, "WriteProcessMemory failed: %lu\n", GetLastError());
        VirtualFreeEx(hProc, mem, 0, MEM_RELEASE);
        CloseHandle(hProc);
        return 6;
    }

    FARPROC loadLib = GetProcAddress(GetModuleHandleA("kernel32.dll"), "LoadLibraryA");
    HANDLE hThread = CreateRemoteThread(hProc, NULL, 0, (LPTHREAD_START_ROUTINE)loadLib, mem, 0, NULL);
    if (!hThread) {
        fprintf(stderr, "CreateRemoteThread failed: %lu\n", GetLastError());
        VirtualFreeEx(hProc, mem, 0, MEM_RELEASE);
        CloseHandle(hProc);
        return 7;
    }

    DWORD waitRes = WaitForSingleObject(hThread, 10000);
    DWORD exitCode = 0;
    GetExitCodeThread(hThread, &exitCode);
    CloseHandle(hThread);
    VirtualFreeEx(hProc, mem, 0, MEM_RELEASE);
    CloseHandle(hProc);

    if (waitRes != WAIT_OBJECT_0 || exitCode == 0) {
        fprintf(stderr, "Inject failed: wait=%lu hMod=0x%08lX\n", waitRes, exitCode);
        return 8;
    }
    printf("SBX_INJECT_OK pid=%lu hMod=0x%08lX\n", pid, exitCode);
    return 0;
}
