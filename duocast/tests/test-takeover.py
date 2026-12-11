"""验证「旧实例卡死 → 新实例接管」。

做法：启动实例 A，用 NtSuspendProcess 挂起它的全部线程（等价于界面线程死锁），
再启动实例 B，看 B 是否结束 A 并自己开出窗口。

用法: python tests/test-takeover.py
"""
import ctypes
import os
import subprocess
import sys
import time
from ctypes import wintypes

user32 = ctypes.WinDLL("user32", use_last_error=True)
ntdll = ctypes.WinDLL("ntdll")
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
user32.SetProcessDPIAware()

EXE = r"C:\Users\ASUS\AppData\Local\Programs\DuoCast\DuoCast.exe"
LOG = r"C:\Users\ASUS\AppData\Roaming\DuoCast\logs\duocast-" + time.strftime("%Y%m%d") + ".log"
TITLE = "DuoCast · 多路音频分发器"
EnumProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

SYNCHRONIZE = 0x00100000
WAIT_TIMEOUT = 0x102


def say(*a):
    print(*a, flush=True)


def find_window():
    hits = []

    def cb(hwnd, _):
        buf = ctypes.create_unicode_buffer(512)
        user32.GetWindowTextW(hwnd, buf, 512)
        if buf.value == TITLE:
            hits.append(hwnd)
        return True

    user32.EnumWindows(EnumProc(cb), 0)
    return hits[0] if hits else 0


def window_pid(hwnd):
    pid = wintypes.DWORD()
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def alive(pid):
    h = kernel32.OpenProcess(SYNCHRONIZE, False, pid)
    if not h:
        return False
    try:
        return kernel32.WaitForSingleObject(h, 0) == WAIT_TIMEOUT
    finally:
        kernel32.CloseHandle(h)


def log_tail():
    try:
        with open(LOG, encoding="utf-8", errors="replace") as f:
            return f.readlines()[-6:]
    except OSError:
        return []


def main():
    start_marker = len(log_tail())

    a = subprocess.Popen([EXE], cwd=os.path.dirname(EXE),
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(6)
    hwnd = find_window()
    if not hwnd:
        say("实例 A 没有出窗口，测试中止")
        a.kill()
        return

    pid_a = window_pid(hwnd)
    say(f"实例 A: pid={pid_a} hwnd={hwnd} 窗口已出（{alive(pid_a)}）")

    # 挂起 A 的全部线程
    h = kernel32.OpenProcess(0x0800, False, pid_a)  # PROCESS_SUSPEND_RESUME
    status = ntdll.NtSuspendProcess(wintypes.HANDLE(h))
    kernel32.CloseHandle(h)
    say(f"已挂起 A 的所有线程（0x{status & 0xFFFFFFFF:08X}），等 3 秒…")
    time.sleep(3)

    # 启动 B
    t0 = time.time()
    b = subprocess.Popen([EXE], cwd=os.path.dirname(EXE),
                         stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    try:
        b.wait(timeout=30)
        say(f"实例 B 退出，码 {b.returncode}，用时 {time.time() - t0:.2f} s")
    except subprocess.TimeoutExpired:
        say(f"实例 B 仍在运行（{time.time() - t0:.1f} s 未退出）—— 说明它接管了，成为主实例")

    time.sleep(2)
    hwnd2 = find_window()
    pid_after = window_pid(hwnd2) if hwnd2 else 0

    say(f"当前窗口 pid={pid_after}")
    say(f"A 存活={alive(pid_a)}  B 存活={alive(b.pid)}")
    say("—" * 12 + " 日志尾部 " + "—" * 12)
    for line in log_tail():
        say("  " + line.rstrip())

    if pid_after == b.pid:
        say("结论: 接管成功（旧实例被结束，新实例开出窗口）")
    elif pid_after == pid_a:
        say("结论: 仍是旧实例的窗口 —— 接管没有发生")
    else:
        say("结论: 无窗口或状态异常")

    for p in (a, b):
        try:
            p.kill()
        except Exception:
            pass


if __name__ == "__main__":
    main()
