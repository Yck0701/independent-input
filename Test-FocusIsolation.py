"""Exercise packaged virtual editor clicks and concurrent typing on an undisplayed desktop."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import ctypes
from ctypes import wintypes as w
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile


ROOT = Path(__file__).resolve().parent
motion = runpy.run_path(str(ROOT / "Test-Motion.py"))
win = motion["win"]
native, require, user = win["native"], motion["require"], win["user"]
Snapshot, Reset, TypeIntoFocus = 0x8041, 0x8042, 0x8043
get_cursor = native(user, "GetCursorPos", w.BOOL, ctypes.POINTER(w.POINT))
open_input_desktop = native(user, "OpenInputDesktop", w.HANDLE, w.DWORD, w.BOOL, w.DWORD)
client_to_screen = native(user, "ClientToScreen", w.BOOL, w.HWND, ctypes.POINTER(w.POINT))


def cursor():
    point = w.POINT()
    win["check"](get_cursor(ctypes.byref(point)))
    return [point.x, point.y]


class EditorFixture:
    def __init__(self, files, directory, desktop, name, companion=None, existing=None):
        self.report = directory / (name + ".json")
        if existing:
            self.proc = existing
        else:
            args = [directory / "FocusFixture.exe", self.report]
            if companion:
                args.append(directory / (companion + ".json"))
            self.proc = win["PrivateProcess"](args, desktop)
            files.callback(self.proc.release)
        deadline = time.monotonic() + 8
        while True:
            try:
                initial = self.read()
                self.hwnd = initial["hwnd"]
                break
            except (OSError, ValueError):
                require(time.monotonic() < deadline, "Test fixture did not start")
                time.sleep(.025)
        self.root = {"pid": self.proc.pid, "hwnd": self.hwnd, "allowForeground": True}
        owner = w.DWORD()
        thread = win["window_thread"](self.hwnd, ctypes.byref(owner))
        require(owner.value == self.proc.pid and win["desktop_name"](win["thread_desk"](thread)) == desktop,
                "Fixture is not on the undisplayed desktop")

    def read(self):
        return json.loads(self.report.read_text(encoding="utf-8-sig"))

    def send(self, message, value=0):
        result = ctypes.c_size_t()
        win["check"](win["send_timeout"](self.hwnd, message, value, 0, 0x22, 2000, ctypes.byref(result)))
        require(result.value == 1, "Unexpected fixture command reply")
        return self.read()

    def type_user(self, char):
        return self.send(TypeIntoFocus, ord(char))["routed"][-1]

    def frame(self):
        rect, origin = w.RECT(), w.POINT()
        win["check"](win["get_rect"](self.hwnd, ctypes.byref(rect)))
        win["check"](client_to_screen(self.hwnd, ctypes.byref(origin)))
        return {"pid": self.proc.pid, "window_id": self.hwnd, "capture_id": uuid.uuid4().hex,
                "window_bounds": {"x": origin.x, "y": origin.y, "width": rect.right, "height": rect.bottom},
                "screenshot_width": rect.right, "screenshot_height": rect.bottom}


def rpc(client, name, args=None):
    client.send("tools/call", {"name": name, "arguments": args or {}})
    _, result = client.replies.get(timeout=8)
    require(result.get("id") == client.seq and "result" in result, repr(result))
    output = result["result"]
    message = output["content"][0]["text"]
    return {"effect": json.loads(message)} if not output.get("isError") else {"error": message}


def same_window(client, app, supports_editor_selection):
    before = app.send(Reset, 1)
    require(before["focus"] == before["user"]["hwnd"] and before["user"]["start"] == 2
            and before["user"]["length"] == 3, "Missing starting user focus and selection")
    clicked = rpc(client, "click", dict(app.root, x=45, y=65))
    require("effect" in clicked, repr(clicked))
    after_click = app.send(Snapshot)
    routed = app.type_user("U")
    after_typing = app.send(Snapshot)
    active = app.send(Reset, 1)
    region = dict(app.root, control=active["user"]["hwnd"])
    replies = [rpc(client, "click", dict(app.root, x=45, y=20)),
               rpc(client, "type", dict(region, text="X")), rpc(client, "key", dict(region, key="delete"))]
    if supports_editor_selection:
        replies.append(rpc(client, "frame_pointer", {"action": "select_editor", "frame": app.frame(),
                                                      "x": 45, "y": 20, "allowForeground": True}))
    active_editor = {"before": active, "replies": replies, "after": app.send(Snapshot)}
    outside_editor = None
    if supports_editor_selection:
        result = rpc(client, "frame_pointer", {"action": "select_editor", "frame": app.frame(),
                                               "x": 45, "y": 100, "allowForeground": True})
        outside_editor = {"result": result, "after": app.send(Snapshot)}
    return {"before": before, "clickReply": clicked, "afterClick": after_click,
            "routed": routed, "afterTyping": after_typing, "activeEditorGuard": active_editor,
            "outsideEditor": outside_editor}


def separate_windows(client, user_app, target_app, select_named_editor=False):
    target_app.send(Reset)
    user_before = user_app.send(Reset, 1)
    target_before = target_app.send(Snapshot)
    require(user_before["focus"] == user_before["user"]["hwnd"], "Cannot set the private user's initial editor focus")
    receivers = [user_app.type_user("A")]
    frame_args = {"allowForeground": True, "x": 28, "y": 65}
    with ThreadPoolExecutor(max_workers=1) as user_keys:
        def pair(char, kind, fields):
            current = user_keys.submit(user_app.type_user, char)
            response = rpc(client, kind, fields)
            receivers.append(current.result(timeout=3))
            require("effect" in response, repr(response))
            return response["effect"]

        pair("B", "frame_pointer", dict(frame_args, action="move", frame=target_app.frame()))
        time.sleep(.18)
        action = "select_editor" if select_named_editor else "click"
        click_reply = pair("C", "frame_pointer", dict(frame_args, action=action, frame=target_app.frame()))
        after_click = target_app.send(Snapshot)
        control = target_before["target"]["hwnd"]
        if select_named_editor:
            require(click_reply.get("control") == control and click_reply.get("delivery") == "editor-selection",
                    "Expected an explicit virtual-editor selection with the exact native edit HWND")
            control = click_reply["control"]
        region = dict(target_app.root, control=control)
        operations = [
            pair("D", "key", dict(region, key="end")),
            pair("E", "type", dict(region, text=" AI-")),
            pair("F", "type", dict(region, text="中文!")),
            pair("G", "key", dict(region, key="backspace")),
            pair("H", "type", dict(region, text="🙂")),
        ]
    receivers.append(user_app.type_user("I"))
    return {"userBefore": user_before, "targetBefore": target_before, "afterClick": after_click, "clickReply": click_reply,
            "userAfter": user_app.send(Snapshot), "targetAfter": target_app.send(Snapshot), "routes": receivers,
            "aiOperationReplies": operations}


def worker(desktop, folder):
    private_desktop = win["desktop_name"](win["thread_desk"](win["thread_id"]()))
    active_desktop = win["check"](open_input_desktop(0, False, 0x0001))
    try:
        require(desktop == private_desktop and desktop.startswith("FocusIsolation") and
                desktop != win["desktop_name"](active_desktop), "Tests require an undisplayed desktop")
    finally:
        win["check"](win["close_desk"](active_desktop))
    with ExitStack() as files:
        user_app = EditorFixture(files, folder, desktop, "user", companion="same-thread")
        peer = EditorFixture(files, folder, desktop, "same-thread", existing=user_app.proc)
        target_app = EditorFixture(files, folder, desktop, "target")
        client = motion["Connection"](files, folder, desktop)
        client.send("tools/list", {})
        tools = client.receive()[1]["tools"]
        pointer = next(tool for tool in tools if tool["name"] == "frame_pointer")
        supports_editor_selection = "select_editor" in pointer["inputSchema"]["properties"]["action"]["enum"]
        before = rpc(client, "state")
        same = same_window(client, user_app, supports_editor_selection)
        separate = separate_windows(client, user_app, target_app, supports_editor_selection)
        same_thread = separate_windows(client, user_app, peer)
        after = rpc(client, "state")
        rpc(client, "hide")
        client.tx.close()
        require(client.child.finish(5000) == 0, "Native server did not exit on EOF")
    return {"version": client.version, "sameWindow": same, "separateWindows": separate,
            "sameThreadWindows": same_thread,
            "privateDesktop": True,
            "userKeySimulation": "WM_CHAR sent only to private test fixture editor resolved through GetGUIThreadInfo",
            "statusBefore": before, "statusAfter": after}


def assert_behavior(report, expect_fix):
    same = report["sameWindow"]
    first, second, routed = same["before"], same["afterClick"], same["routed"]
    double = report["separateWindows"]
    shared_queue = report["sameThreadWindows"]
    for case in ([double, shared_queue] if expect_fix else [double]):
        user_before, user_after = case["userBefore"], case["userAfter"]
        target_after = case["targetAfter"]
        require(user_after["focus"] == user_before["focus"] and
                all(i["focus"] == user_before["user"]["hwnd"] for i in case["routes"]) and
                user_after["user"]["text"] == "usABCDEFGHIfield", "User characters did not land in the user window")
        require(target_after["target"]["text"] == "target-field AI-中文🙂" and
                target_after["user"]["text"] == "user-field", "AI characters went to the wrong edit control")
        if expect_fix:
            require(case["afterClick"]["focus"] == case["targetBefore"]["focus"] and
                    target_after["target"]["gained"] == target_after["target"]["captureChanges"] == 0,
                    "The AI-window editor changed that thread's focus or capture")
    if expect_fix:
        require(same["outsideEditor"] is not None, "The published tool is missing select_editor")
        require(first["user"] == second["user"] and routed["focus"] == first["user"]["hwnd"] and
                second["target"]["downs"] == second["target"]["captureChanges"] == 0 and
                second["target"]["gained"] == 0 and first["focus"] == second["focus"] and
                first["capture"] == second["capture"], "Native editor click changed keyboard focus, selection or capture")
        require(second["target"]["length"] == 0 and second["target"]["start"] > 0,
                "Clicked target did not get the intended caret selection")
        require(same["afterTyping"]["user"]["text"] == "usUfield" and
                same["afterTyping"]["target"]["text"] == first["target"]["text"],
                "The user's next character did not replace the original selection")
        guard = same["activeEditorGuard"]
        require(all("error" in item for item in guard["replies"]) and
                guard["before"]["user"] == guard["after"]["user"], "The active user's editor was modified")
        outside = same["outsideEditor"]
        require("error" in outside["result"] and outside["after"] == guard["after"],
                "Explicit editor selection affected a non-editor location")
    else:
        require(second["target"]["downs"] == 1 and
                (second["focus"] != first["focus"] or second["target"]["captureChanges"] > 0),
                "Baseline did not reproduce the native message path's focus or capture interference")
        require(any(x["focus"] == shared_queue["targetAfter"]["target"]["hwnd"] for x in shared_queue["routes"]),
                "Baseline did not redirect user characters from the first window to the second")


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        directory = Path(sys.argv[3])
        result = worker(sys.argv[2], directory)
        (directory / "result.json").write_text(json.dumps(result), encoding="utf-8")
        return
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--expect", choices=("baseline", "isolated"), required=True)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    desktop = "FocusIsolation" + uuid.uuid4().hex
    handle = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, None))
    try:
        with tempfile.TemporaryDirectory(prefix="input-focus-") as temp:
            directory = Path(temp)
            compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
            subprocess.run([str(compiler), "/nologo", "/target:winexe", "/platform:x64",
                            "/reference:System.Windows.Forms.dll", "/reference:System.Drawing.dll",
                            "/reference:System.Web.Extensions.dll", "/out:" + str(directory / "FocusFixture.exe"),
                            str(ROOT / "FocusFixture.cs")], check=True)
            with zipfile.ZipFile(args.package) as z:
                manifest = json.loads(z.read("manifest.json"))
                binary = z.read("native/IndependentInputMcp.exe")
            (directory / "IndependentInputMcp.exe").write_bytes(binary)
            before = cursor()
            with (directory / "in").open("w+b") as tx, (directory / "out").open("w+b") as rx, (
                    directory / "err").open("w+b") as err:
                proc = win["PrivateProcess"]([sys.executable, Path(__file__).resolve(), "--worker", desktop, directory],
                                             desktop, [tx, rx, err])
                try:
                    code = proc.finish(25000)
                finally:
                    proc.release()
                err.seek(0)
                require(code == 0, err.read().decode(errors="replace"))
            result = json.loads((directory / "result.json").read_text(encoding="utf-8"))
            after = cursor()
            # A real user can move the physical pointer on the displayed desktop while the
            # fixture is running. These observations cannot attribute a change to the fixture.
            result.update(physicalCursorBefore=before, physicalCursorAfter=after, physicalCursorSamplesEqual=before == after,
                          packageSha256=hashlib.sha256(args.package.read_bytes()).hexdigest(),
                          nativeSha256=hashlib.sha256(binary).hexdigest())
            require(result["version"] == manifest["version"], "Native and manifest version mismatch")
        if args.out:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        assert_behavior(result, args.expect == "isolated")
        print("Verified " + args.expect + " in packaged " + result["version"])
    finally:
        win["check"](win["close_desk"](handle))


if __name__ == "__main__":
    main()
