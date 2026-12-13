"""Run MyRDP --smoke on a separate Windows desktop that never becomes the input desktop."""
import ctypes as c
from ctypes import wintypes as w
from pathlib import Path
import subprocess
import sys
import uuid


class Startup(c.Structure):
    _fields_ = [
        ("size", w.DWORD), ("reserved", w.LPWSTR), ("desktop", w.LPWSTR), ("title", w.LPWSTR),
        ("geometry_and_flags", w.DWORD * 8), ("show", w.WORD), ("reserved_size", w.WORD),
        ("reserved_data", w.LPVOID), ("standard_handles", w.HANDLE * 3),
    ]


class ProcessInfo(c.Structure):
    _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]


user = c.WinDLL("user32", use_last_error=True)
kernel = c.WinDLL("kernel32", use_last_error=True)
user.CreateDesktopW.argtypes = [w.LPCWSTR, w.LPVOID, w.LPVOID, w.DWORD, w.DWORD, w.LPVOID]
user.CreateDesktopW.restype = w.HANDLE
user.CloseDesktop.argtypes = [w.HANDLE]
user.GetForegroundWindow.restype = w.HWND
user.GetWindowThreadProcessId.argtypes = [w.HWND, c.POINTER(w.DWORD)]
kernel.CreateProcessW.argtypes = [
    w.LPCWSTR, w.LPWSTR, w.LPVOID, w.LPVOID, w.BOOL, w.DWORD, w.LPVOID, w.LPCWSTR,
    c.POINTER(Startup), c.POINTER(ProcessInfo),
]
kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
kernel.GetExitCodeProcess.argtypes = [w.HANDLE, c.POINTER(w.DWORD)]
kernel.TerminateProcess.argtypes = [w.HANDLE, w.UINT]
kernel.CloseHandle.argtypes = [w.HANDLE]


def smoke(path, env=None):
    exe = Path(path).resolve(strict=True)
    prompt_test = exe.name.lower() == "tests.exe" and exe.is_relative_to(Path(__file__).resolve().parent / "bin")
    if exe.name.lower() != "myrdp.exe" and not prompt_test:
        raise ValueError("Expected MyRDP.exe or the companion prompt tests")
    name = "MyRDP-smoke-" + uuid.uuid4().hex
    desktop = user.CreateDesktopW(name, None, None, 0, 0xff, None)  # excludes DESKTOP_SWITCHDESKTOP
    if not desktop:
        raise c.WinError(c.get_last_error())
    try:
        start = Startup(size=c.sizeof(Startup), desktop=name)
        info = ProcessInfo()
        command = c.create_unicode_buffer(subprocess.list2cmdline([str(exe), "--smoke"]))
        variables = None
        if env:
            variables = c.create_unicode_buffer("".join(f"{key}={value}\0" for key, value in
                sorted(env.items(), key=lambda item: item[0].upper())))
        create_unicode_environment = 0x400
        if not kernel.CreateProcessW(str(exe), command, None, None, False, create_unicode_environment,
                                     variables, None, c.byref(start), c.byref(info)):
            raise c.WinError(c.get_last_error())
        kernel.CloseHandle(info.thread)
        try:
            # The full media, SSH, console and update suite can exceed 90 s on a busy build PC.
            for _ in range(3600):
                result = kernel.WaitForSingleObject(info.process, 50)
                if result == 0:
                    code = w.DWORD()
                    if not kernel.GetExitCodeProcess(info.process, c.byref(code)):
                        raise c.WinError(c.get_last_error())
                    print(f"{exe.name} stayed off the input desktop")
                    return code.value
                if result != 258:
                    raise c.WinError(c.get_last_error())
                owner = w.DWORD()
                user.GetWindowThreadProcessId(user.GetForegroundWindow(), c.byref(owner))
                if owner.value == info.pid:
                    raise RuntimeError("Test process took foreground focus")
            raise TimeoutError("MyRDP smoke timed out")
        finally:
            if kernel.WaitForSingleObject(info.process, 0) == 258:
                kernel.TerminateProcess(info.process, 1)
                kernel.WaitForSingleObject(info.process, 5000)
            kernel.CloseHandle(info.process)
    finally:
        user.CloseDesktop(desktop)


if __name__ == "__main__":
    raise SystemExit(smoke(sys.argv[1]))
