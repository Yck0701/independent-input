"""Exercise two real WordPad processes on a non-displayed Win32 desktop (Windows x64)."""
import ctypes as c
from ctypes import wintypes as w
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import traceback
import uuid

user = c.WinDLL("user32", use_last_error=True)
kernel = c.WinDLL("kernel32", use_last_error=True)
HANDLE = w.HANDLE
DWORD = w.DWORD
VOID = c.c_void_p
EnumProc = c.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)


def native(dll, name, result, *args):
    fn = getattr(dll, name)
    fn.restype, fn.argtypes = result, args
    return fn


class Startup(c.Structure):
    _fields_ = [("cb", DWORD), ("lpReserved", w.LPWSTR), ("lpDesktop", w.LPWSTR),
                ("lpTitle", w.LPWSTR), ("dwX", DWORD), ("dwY", DWORD),
                ("dwXSize", DWORD), ("dwYSize", DWORD), ("dwXCountChars", DWORD),
                ("dwYCountChars", DWORD), ("dwFillAttribute", DWORD), ("dwFlags", DWORD),
                ("wShowWindow", w.WORD), ("cbReserved2", w.WORD), ("lpReserved2", VOID),
                ("hStdInput", HANDLE), ("hStdOutput", HANDLE), ("hStdError", HANDLE)]


class ProcessInfo(c.Structure):
    _fields_ = [("process", HANDLE), ("thread", HANDLE), ("pid", DWORD), ("tid", DWORD)]


create_desk = native(user, "CreateDesktopW", HANDLE, w.LPCWSTR, VOID, VOID, DWORD, DWORD, VOID)
close_desk = native(user, "CloseDesktop", w.BOOL, HANDLE)
thread_desk = native(user, "GetThreadDesktop", HANDLE, DWORD)
object_info = native(user, "GetUserObjectInformationW", w.BOOL, HANDLE, c.c_int, VOID, DWORD, c.POINTER(DWORD))
thread_id = native(kernel, "GetCurrentThreadId", DWORD)
create = native(kernel, "CreateProcessW", w.BOOL, w.LPCWSTR, w.LPWSTR, VOID, VOID,
                w.BOOL, DWORD, VOID, w.LPCWSTR, c.POINTER(Startup), c.POINTER(ProcessInfo))
wait = native(kernel, "WaitForSingleObject", DWORD, HANDLE, DWORD)
exit_code = native(kernel, "GetExitCodeProcess", w.BOOL, HANDLE, c.POINTER(DWORD))
terminate = native(kernel, "TerminateProcess", w.BOOL, HANDLE, w.UINT)
close = native(kernel, "CloseHandle", w.BOOL, HANDLE)
enum_windows = native(user, "EnumWindows", w.BOOL, EnumProc, w.LPARAM)
enum_children = native(user, "EnumChildWindows", w.BOOL, w.HWND, EnumProc, w.LPARAM)
window_thread = native(user, "GetWindowThreadProcessId", DWORD, w.HWND, c.POINTER(DWORD))
class_name = native(user, "GetClassNameW", c.c_int, w.HWND, w.LPWSTR, c.c_int)
get_title = native(user, "GetWindowTextW", c.c_int, w.HWND, w.LPWSTR, c.c_int)
send_timeout = native(user, "SendMessageTimeoutW", w.LPARAM, w.HWND, w.UINT, w.WPARAM,
                      w.LPARAM, w.UINT, w.UINT, c.POINTER(c.c_size_t))
map_points = native(user, "MapWindowPoints", c.c_int, w.HWND, w.HWND, c.POINTER(w.POINT), w.UINT)
get_rect = native(user, "GetClientRect", w.BOOL, w.HWND, c.POINTER(w.RECT))
peek_message = native(user, "PeekMessageW", w.BOOL, c.POINTER(w.MSG), w.HWND, w.UINT, w.UINT, w.UINT)
attach_input = native(user, "AttachThreadInput", w.BOOL, DWORD, DWORD, w.BOOL)
set_focus = native(user, "SetFocus", w.HWND, w.HWND)
get_focus = native(user, "GetFocus", w.HWND)


class GuiThreadInfo(c.Structure):
    _fields_ = [("size", DWORD), ("flags", DWORD), ("active", w.HWND), ("focus", w.HWND), ("capture", w.HWND),
                ("menu", w.HWND), ("movesize", w.HWND), ("caret", w.HWND), ("caretRect", w.RECT)]


get_thread_gui = native(user, "GetGUIThreadInfo", w.BOOL, DWORD, c.POINTER(GuiThreadInfo))


def input_state(hwnd):
    info = GuiThreadInfo(size=c.sizeof(GuiThreadInfo))
    check(get_thread_gui(check(window_thread(hwnd, None)), c.byref(info)))
    return [info.focus, info.capture]


def check(value):
    if not value:
        raise c.WinError(c.get_last_error())
    return value


def desktop_name(handle):
    name, size = c.create_unicode_buffer(512), DWORD()
    check(object_info(handle, 2, name, c.sizeof(name), c.byref(size)))
    return name.value


class PrivateProcess:
    def __init__(self, args, desktop, streams=None):
        info = Startup()
        info.cb, info.lpDesktop = c.sizeof(info), "WinSta0\\" + desktop
        process = ProcessInfo()
        inherited = []
        if streams:
            import msvcrt
            info.dwFlags = 0x100
            for stream in streams:
                handle = msvcrt.get_osfhandle(stream.fileno())
                os.set_handle_inheritable(handle, True)
                inherited.append(handle)
            info.hStdInput, info.hStdOutput, info.hStdError = inherited
        try:
            command = c.create_unicode_buffer(subprocess.list2cmdline([str(arg) for arg in args]))
            check(create(str(args[0]), command, None, None, bool(streams), 0x08000000,
                         None, None, c.byref(info), c.byref(process)))
        finally:
            for handle in inherited:
                os.set_handle_inheritable(handle, False)
        close(process.thread)
        self.handle, self.pid = process.process, process.pid

    def finish(self, timeout):
        status = wait(self.handle, timeout)
        if status == 0x102:
            raise TimeoutError("Private process timed out")
        if status != 0:
            raise c.WinError(c.get_last_error())
        code = DWORD()
        check(exit_code(self.handle, c.byref(code)))
        return code.value

    def release(self):
        if wait(self.handle, 0) == 0x102:
            check(terminate(self.handle, 1))
            self.finish(5000)
        check(close(self.handle))


def windows(pid, parent=None):
    found = []

    @EnumProc
    def visit(hwnd, _):
        owner = DWORD()
        window_thread(hwnd, c.byref(owner))
        if owner.value == pid:
            name = c.create_unicode_buffer(256)
            class_name(hwnd, name, len(name))
            found.append((hwnd, name.value))
        return True

    if parent is None:
        enum_windows(visit, 0)
    else:
        enum_children(parent, visit, 0)
    return found


def editor(process, path, desktop):
    deadline = time.monotonic() + 6
    while time.monotonic() < deadline:
        for hwnd, name in windows(process.pid):
            if name != "WordPadClass":
                continue
            title = c.create_unicode_buffer(512)
            get_title(hwnd, title, len(title))
            if path.stem not in title.value:
                continue
            body = [child for child, name in windows(process.pid, hwnd) if name.lower() == "richedit50w"]
            if len(body) == 1:
                tid = window_thread(body[0], None)
                if desktop_name(thread_desk(tid)) != desktop:
                    raise ValueError("Unexpected editor desktop")
                return hwnd, body[0]
        time.sleep(0.05)
    raise ValueError("No uniquely identified WordPad document")


def route(commands, folder, desktop):
    binary = Path(__file__).resolve().parent / "bin" / "IndependentInput.exe"
    with (folder / "in").open("w+b") as tx, (folder / "out").open("w+b") as rx, (folder / "err").open("w+b") as error:
        for index, request in enumerate([*commands, {"action": "stop"}]):
            tx.write((json.dumps(dict(request, id=index)) + "\n").encode("ascii"))
        tx.seek(0)
        proc = PrivateProcess([binary, "--no-overlay"], desktop, [tx, rx, error])
        try:
            if proc.finish(7000) != 0:
                raise ValueError("Router failed to exit cleanly")
        finally:
            proc.release()
        rx.seek(0)
        replies = [json.loads(line) for line in rx]
        if len(replies) != len(commands) + 1:
            raise ValueError("Missing replies")
        for index, reply in enumerate(replies):
            if reply["id"] != index or not reply["ok"]:
                action = commands[index]["action"] if index < len(commands) else "stop"
                raise ValueError(action + " in " + repr([item["action"] for item in commands]) + ": " + reply.get("error", "Unexpected reply"))
        return [reply["result"] for reply in replies[:-1]]


def selected_range(control):
    # EM_GETSEL packs the two UTF-16 indices into the result for short documents.
    result = c.c_size_t()
    check(send_timeout(control, 0x00b0, 0, 0, 0x22, 1500, c.byref(result)))
    return (result.value & 0xffff, (result.value >> 16) & 0xffff)


def focus_test_ribbon(hwnd):
    # The undisplayed test desktop has no foreground HWND. WordPad initially puts each
    # thread's focus in its document; use its own ribbon for the fixture's keyboard focus.
    peek_message(c.byref(w.MSG()), None, 0, 0, 0)
    here, there = thread_id(), check(window_thread(hwnd, None))
    check(attach_input(here, there, True))
    try:
        set_focus(hwnd)
        if get_focus() != hwnd:
            raise ValueError("Could not move focus off the test document")
    finally:
        check(attach_input(here, there, False))


def worker(desktop, folder):
    native(user, "SetProcessDpiAwarenessContext", w.BOOL, w.HANDLE)(-4)
    if desktop_name(thread_desk(thread_id())) != desktop:
        raise ValueError("Worker did not start on its assigned private desktop")
    binary = Path(os.environ["ProgramFiles"]) / "Windows NT" / "Accessories" / "wordpad.exe"
    processes, docs = [], []
    result = {}
    try:
        for name in ("A", "B"):
            seed = name + "-" + uuid.uuid4().hex[:12]
            path = folder / (seed + ".rtf")
            path.write_text(r"{\rtf1\ansi " + seed + "}", encoding="ascii")
            proc = PrivateProcess([binary, path], desktop)
            processes.append(proc)
            root, control = editor(proc, path, desktop)
            bind = {"action": "bind", "pid": proc.pid, "hwnd": root}
            read = {"action": "read", "control": control}
            if route([bind, read], folder, desktop)[-1]["text"] != seed:
                raise ValueError("Test marker did not match the editor")
            controls = windows(proc.pid, root)
            destinations = [h for h, name in controls if name == "NetUIHWND"]
            if not destinations:
                raise ValueError("No WordPad ribbon candidate: " + repr(controls))
            focus_test_ribbon(destinations[0])
            docs.append((seed, path, root, control, bind, read))
        def focus_and_capture():
            return [input_state(doc[3]) for doc in docs]
        starting_input = focus_and_capture()
        result["inputBefore"] = starting_input
        result["focusChecks"] = []
        def verify_input(operation):
            state = focus_and_capture()
            result["focusChecks"].append({"action": operation, "states": state})
            if state != starting_input:
                raise ValueError("Focus or capture changed after " + operation)
        expected = [doc[0] for doc in docs]
        for idx, suffix in enumerate((" 中文🙂", " 独立键盘")):
            seed, _, _, control, bind, read = docs[idx]
            changes = [bind, {"action": "key", "key": "END", "control": control},
                       {"action": "type", "text": suffix + "!", "control": control}, read,
                       {"action": "key", "key": "BACKSPACE", "control": control}, read]
            replies = [None]
            for request in changes[1:]:
                replies.append(route([bind, request], folder, desktop)[1])
                verify_input(request["action"] + "/" + str(idx))
            if replies[3]["text"] != seed + suffix + "!" or replies[5]["text"] != seed + suffix:
                raise ValueError("Unexpected text after Unicode insertion or Backspace: " +
                                 repr((replies[3]["text"], replies[5]["text"])))
            expected[idx] += suffix
            for n, (_, _, _, _, bind_other, read_other) in enumerate(docs):
                if route([bind_other, read_other], folder, desktop)[-1]["text"] != expected[n]:
                    raise ValueError("Edits crossed document boundaries")
        result.update(twoDistinctPids=processes[0].pid != processes[1].pid,
                      bothUnicodeAndBackspace=True, crossDocumentChecks=4)
        # Validate the editor's response to a directed click by observing where a new
        # character is inserted. The test documents remain on the undisplayed desktop.
        _, _, root, control, bind, read = docs[0]
        rect = w.RECT()
        check(get_rect(control, c.byref(rect)))
        result["bodyGeometry"] = [rect.right, rect.bottom]
        child_at = native(user, "ChildWindowFromPointEx", w.HWND, w.HWND, w.POINT, w.UINT)
        def root_point(x, y):
            point = w.POINT(x, y)
            map_points(control, root, c.byref(point), 1)
            return point

        # WordPad clips the edit HWND to its page. If the window has a gutter,
        # the root can still give focus to the editor when handling a click there.
        gutter, page = None, None
        for x in range(0, rect.right, 4):
            probe = root_point(x, 20)
            hit = child_at(root, probe, 7)
            if hit == root and gutter is None:
                gutter = probe
            if hit == control:
                page = root_point(min(rect.right - 1, x + 65), 20)
                break
        if page is None or child_at(root, page, 7) != control:
            raise ValueError("No verified WordPad editing point on the page")
        if gutter is not None:
            before_gutter = selected_range(control)
            try:
                route([bind, {"action": "click", "x": gutter.x, "y": gutter.y}], folder, desktop)
            except ValueError as error:
                if "Windows \u672a\u547d\u4e2d\u7f16\u8f91\u63a7\u4ef6" not in str(error):
                    raise
            else:
                raise ValueError("Ambiguous WordPad gutter click was sent")
            verify_input("ambiguous-gutter")
            if selected_range(control) != before_gutter:
                raise ValueError("Rejected gutter click moved the selection")
        result["gutterGuardVerified"] = gutter is not None

        # Set an initial caret away from the click. Verify the known selection message
        # and the full hit-test + TOM + selection path independently.
        native_selection = c.c_size_t()
        check(send_timeout(control, 0x00b1, 0, 0, 0x22, 1500, c.byref(native_selection)))
        verify_input("EM_SETSEL")
        before_click = selected_range(control)
        click = route([bind, {"action": "click", "x": page.x, "y": page.y}], folder, desktop)[1]
        if click["delivery"] != "editor-selection":
            raise ValueError("WordPad page click did not use the edit-control path")
        verify_input("editor-selection")
        result["clickDelivery"] = click["delivery"]
        after_click = selected_range(control)
        reports = route([bind, {"action": "type", "text": "@", "control": control}, read], folder, desktop)
        verify_input("type-at-click")
        clicked = reports[-1]["text"]
        original = expected[0].encode("utf-16-le")
        offset, end = after_click
        predicted = (original[:2*offset] + "@".encode("utf-16-le") + original[2*end:]).decode("utf-16-le")
        result.update(selectionBeforeClick=before_click, selectionAfterClick=after_click,
                      clickChangedSelection=before_click != after_click, insertedAtClick=predicted == clicked)
        if before_click == after_click or predicted != clicked:
            raise ValueError("The click did not change the selection as verified by subsequent insertion")
        # WordPad is an MFC application. Send its Save command only to the uniquely
        # identified test window, then independently verify the temporary disk file.
        for doc, target in zip(docs, (clicked, expected[1])):
            _, path, root, _, _, _ = doc
            before_save = path.read_bytes()
            lresult = c.c_size_t()
            check(send_timeout(root, 0x0111, 0xe103, 0, 0x22, 3000, c.byref(lresult)))
            saved_bytes = path.read_bytes()
            if saved_bytes == before_save:
                raise ValueError("WordPad did not persist the edited test file")
            copy_path = path.with_stem(path.stem + "-reopened")
            copy_path.write_bytes(saved_bytes)
            reopened = PrivateProcess([binary, copy_path], desktop)
            processes.append(reopened)
            reopened_root, reopened_control = editor(reopened, copy_path, desktop)
            read_back = route([{"action": "bind", "pid": reopened.pid, "hwnd": reopened_root},
                               {"action": "read", "control": reopened_control}], folder, desktop)[1]["text"]
            result.setdefault("savedDiskMatches", []).append(read_back == target)
        if not all(result["savedDiskMatches"]):
            raise ValueError("The saved temporary documents did not match their editors")
    finally:
        for proc in processes:
            proc.release()
    result["testProcessesExited"] = True
    return result


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        folder = Path(sys.argv[3])
        try:
            results = worker(sys.argv[2], folder)
        except Exception as error:
            (folder / "report.json").write_text(json.dumps({"error": str(error), "detail": traceback.format_exc()}), encoding="utf-8")
            raise
        (folder / "report.json").write_text(json.dumps(results), encoding="utf-8")
        return
    desktop = "LocalInputTest" + uuid.uuid4().hex
    desk_handle = check(create_desk(desktop, None, None, 0, 0x01ff, None))
    try:
        with tempfile.TemporaryDirectory(prefix="independent-wordpad-") as temp:
            process = PrivateProcess([sys.executable, Path(__file__).resolve(), "--worker", desktop, temp], desktop)
            try:
                code = process.finish(60000)
            finally:
                process.release()
            report = json.loads((Path(temp) / "report.json").read_text(encoding="utf-8"))
        print(json.dumps(report, ensure_ascii=True, indent=2))
        if code or "error" in report:
            raise SystemExit(1)
    finally:
        check(close_desk(desk_handle))


if __name__ == "__main__":
    main()
