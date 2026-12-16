"""Exercise the packaged Windows MCP entry point on a non-displayed desktop."""
from contextlib import ExitStack
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import runpy
import sys
import tempfile
import time
import uuid
import zipfile


ROOT = Path(__file__).resolve().parent
# Reuse the private-desktop process launcher from the WordPad acceptance test.
win = runpy.run_path(str(ROOT / "Test-WordPad.py"))
SERVER = ROOT / "bin/IndependentInputMcp.exe"
MANIFEST = json.loads((ROOT / "manifest.json").read_text(encoding="utf-8-sig"))
RELEASE = ROOT / "release" / MANIFEST["version"] / "independent-input-windows-x64.zip"
FIXTURE = ROOT / "bin/InputFixture.exe"
enum_desktop_windows = win["native"](win["user"], "EnumDesktopWindows", wintypes.BOOL,
                                     wintypes.HANDLE, win["EnumProc"], wintypes.LPARAM)
is_visible = win["native"](win["user"], "IsWindowVisible", wintypes.BOOL, wintypes.HWND)


def require(condition, explanation):
    if not condition:
        raise RuntimeError(explanation)


def fixture_info(path):
    deadline = time.monotonic() + 5
    while time.monotonic() < deadline:
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            if data["hwnd"] and data["editor"]:
                return data
        except (OSError, ValueError, KeyError):
            pass
        time.sleep(0.03)
    raise TimeoutError("Fixture did not report its window and editor")


class Exchange:
    def __init__(self):
        self.requests = []
        self.expected = []
        self.settle_after = set()

    def request(self, method, params=None, label=None):
        req = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            req["params"] = params
        if label is not None:
            req["id"] = len(self.expected) + 1
            self.expected.append((label, req["id"]))
        self.requests.append(req)

    def call(self, label, tool, arguments=None):
        self.request("tools/call", {"name": tool, "arguments": arguments or {}}, label)

    def settle_pointer(self):
        self.settle_after.add(self.expected[-1][1])

    def run(self, directory, desktop, while_connected=None):
        with ExitStack() as files:
            read_fd, write_fd = os.pipe()
            reader = files.enter_context(os.fdopen(read_fd, "rb"))
            writer = files.enter_context(os.fdopen(write_fd, "wb"))
            rx = files.enter_context((directory / "output").open("w+b"))
            err = files.enter_context((directory / "errors").open("w+b"))
            child = win["PrivateProcess"]([directory / SERVER.name], desktop, [reader, rx, err])
            files.callback(child.release)
            reader.close()
            try:
                for request in self.requests:
                    writer.write((json.dumps(request, ensure_ascii=False) + "\n").encode("utf-8"))
                    request_id = request.get("id")
                    if request_id in self.settle_after:
                        writer.flush()
                        # Responses are in ID order. Read separately from the inherited stdout
                        # handle so that the reader never repositions the server's write offset.
                        deadline = time.monotonic() + 5
                        while (directory / "output").read_bytes().count(b"\n") < request_id:
                            if time.monotonic() >= deadline:
                                raise TimeoutError("No reply before pointer dwell for request " + str(request_id))
                            time.sleep(.01)
                        time.sleep(.20)
                writer.flush()
                if while_connected:
                    while_connected(child.pid)
            finally:
                writer.close()
                require(child.finish(15000) == 0, "Plugin did not exit cleanly after stdio EOF")
            rx.seek(0)
            replies = [json.loads(line) for line in rx]
        require(len(replies) == len(self.expected), "Unexpected response count on MCP stdout")
        results = {}
        for (label, request_id), reply in zip(self.expected, replies):
            require(reply.get("jsonrpc") == "2.0" and reply.get("id") == request_id and "result" in reply,
                    "Invalid JSON-RPC reply for " + label)
            result = reply["result"]
            if "content" in result:
                content = result["content"][0]
                require(content["type"] == "text", "Expected MCP text content")
                if label.startswith("reject_"):
                    require(result.get("isError"), "Unexpectedly accepted " + label)
                    result = content["text"]
                else:
                    require(not result.get("isError"), label + " failed: " + content["text"])
                    result = json.loads(content["text"])
            results[label] = result
        return results


def overlays(desk):
    found = []

    @win["EnumProc"]
    def find(hwnd, unused):
        name = ctypes.create_unicode_buffer(64)
        win["get_title"](hwnd, name, len(name))
        if name.value in ("AI cursor", "AI click halo", "AI activity glow"):
            owner = wintypes.DWORD()
            win["window_thread"](hwnd, ctypes.byref(owner))
            found.append((owner.value, name.value, bool(is_visible(hwnd))))
        return True

    ctypes.set_last_error(0)
    if not enum_desktop_windows(desk, find, 0) and ctypes.get_last_error():
        raise ctypes.WinError(ctypes.get_last_error())
    return found


def session():
    exchange = Exchange()
    exchange.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                     "clientInfo": {"name": "package-test", "version": "1"}}, "init")
    exchange.request("notifications/initialized")
    return exchange


def frame_regression(folder, desktop, target, report):
    """Derive frame metadata from Win32 on our own desktop, without a Host CU session."""
    api, native = win["user"], win["native"]
    show = native(api, "ShowWindowAsync", wintypes.BOOL, wintypes.HWND, ctypes.c_int)
    iconic = native(api, "IsIconic", wintypes.BOOL, wintypes.HWND)
    place = native(api, "SetWindowPos", wintypes.BOOL, wintypes.HWND, wintypes.HWND,
                   ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.UINT)
    rect = native(api, "GetWindowRect", wintypes.BOOL, wintypes.HWND, ctypes.POINTER(wintypes.RECT))
    to_screen = native(api, "ClientToScreen", wintypes.BOOL, wintypes.HWND, ctypes.POINTER(wintypes.POINT))
    dwm_rect = native(ctypes.WinDLL("dwmapi"), "DwmGetWindowAttribute", ctypes.c_long,
                      wintypes.HWND, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD)
    hwnd = target["hwnd"]
    owner = wintypes.DWORD()
    thread = win["window_thread"](hwnd, ctypes.byref(owner))
    require(owner.value == target["pid"] and win["desktop_name"](win["thread_desk"](thread)) == desktop,
            "Geometry tests require our fixture on the assigned private desktop")

    def set_position(x, y):
        win["check"](place(hwnd, None, x, y, 0, 0, 0x01 | 0x04 | 0x10))  # no resize, reorder or activation

    def bounds():
        box = wintypes.RECT()
        win["check"](rect(hwnd, ctypes.byref(box)))
        return {"x": box.left, "y": box.top, "width": box.right - box.left, "height": box.bottom - box.top}

    def make_frame(box, width=None, height=None):
        return {"pid": target["pid"], "window_id": hwnd, "window_bounds": box, "screenshot_frame_valid": True,
                "screenshot_width": box["width"] if width is None else width,
                "screenshot_height": box["height"] if height is None else height}

    set_position(80, 90)
    win["check"](show(hwnd, 7))  # SW_SHOWMINNOACTIVE
    end = time.monotonic() + 2
    while not iconic(hwnd) and time.monotonic() < end:
        time.sleep(.02)
    require(iconic(hwnd), "Fixture did not minimize")
    exchange = session()
    exchange.call("minimized", "list_windows", {"processName": "InputFixture"})
    exchange.call("restore", "restore_window", target)
    exchange.call("visible", "restore_window", target)
    result = exchange.run(folder, desktop)
    mini = next(i for i in result["minimized"]["windows"] if i["hwnd"] == hwnd)
    restored = result["restore"]
    require(mini["minimized"] and mini["clientWidth"] == mini["clientHeight"] == 0, "Misleading minimized size")
    client = wintypes.RECT()
    win["check"](win["get_rect"](hwnd, ctypes.byref(client)))
    require(restored["restored"] and restored["ready"] and not iconic(hwnd) and
            (restored["clientWidth"], restored["clientHeight"]) == (client.right, client.bottom)
            and result["visible"]["status"] == "already_visible", "Unconfirmed restore or incorrect returned layout")

    stale = make_frame(bounds())
    set_position(235, 137)
    raw = bounds()
    require(raw != stale["window_bounds"], "Fixture did not move for the stale-frame test")
    frame = make_frame(raw)
    point = wintypes.POINT(27, 92)  # inside the fixture's counted click surface
    win["check"](to_screen(hwnd, ctypes.byref(point)))
    rx, ry = point.x - raw["x"], point.y - raw["y"]
    clicked = frame
    ix, iy = rx, ry
    # Where supplied, also exercise raw window_bounds with image dimensions cropped
    # to the DWM visible frame minus a 1px border. These are test geometry, not a CU screenshot.
    dwm = wintypes.RECT()
    mode = "raw-window"
    if dwm_rect(hwnd, 9, ctypes.byref(dwm), ctypes.sizeof(dwm)) == 0:
        left, top, right, bottom = dwm.left + 1, dwm.top + 1, dwm.right - 1, dwm.bottom - 1
        if (raw["x"] <= left <= point.x < right <= raw["x"] + raw["width"] and
                raw["y"] <= top <= point.y < bottom <= raw["y"] + raw["height"]):
            clicked = make_frame(raw, right - left, bottom - top)
            ix, iy = point.x - left, point.y - top
            mode = "dwm-inset-1"

    # Current Host receipts can omit the validity flag when the image carries a
    # capture ID. Preserve the old explicit-true form for the move call.
    without_flag = {k: v for k, v in clicked.items() if k != "screenshot_frame_valid"}
    identified = dict(without_flag, capture_id="fixture-capture-1")
    exchange = session()
    exchange.call("raw_move", "frame_pointer", {"action": "move", "frame": frame, "x": rx, "y": ry})
    exchange.settle_pointer()
    exchange.call("frame_click", "frame_pointer", {"action": "click", "frame": identified, "x": ix, "y": iy})
    for label, rejected in (
            ("explicit_false", dict(identified, screenshot_frame_valid=False)),
            ("missing_validity_and_id", without_flag),
            ("empty_id", dict(without_flag, capture_id="")),
            ("blank_id", dict(without_flag, capture_id="  ")),
            ("non_string_id", dict(without_flag, capture_id=1)),
            ("non_bool_flag", dict(identified, screenshot_frame_valid="true"))):
        exchange.call("reject_" + label, "frame_pointer", {"action": "move", "frame": rejected, "x": ix, "y": iy})
    exchange.call("reject_stale", "frame_pointer", {"action": "move", "frame": stale, "x": rx, "y": ry})
    scaled = make_frame(raw, raw["width"] // 2, raw["height"] // 2)
    exchange.call("reject_scaled", "frame_pointer", {"action": "move", "frame": scaled, "x": rx // 2, "y": ry // 2})
    old = fixture_info(report)
    # Move from the counted child panel to a drawn search field on the root HWND.
    sx, sy = old["searchX"] + 35, old["searchY"] + 12
    search = {"x": rx + sx - 27, "y": ry + sy - 92}
    before_hover = dict(frame, capture_id="fixture-before-hover")
    after_hover = dict(frame, capture_id="fixture-after-hover")

    def frame_action(label, action, receipt):
        exchange.call(label, "frame_pointer", dict(search, frame=receipt, action=action))

    frame_action("reject_frame_without_hover", "click", after_hover)
    frame_action("hover_for_same_id", "move", before_hover)
    exchange.settle_pointer()
    frame_action("reject_same_frame_id", "click", before_hover)
    frame_action("hover_for_missing_id", "move", before_hover)
    exchange.settle_pointer()
    frame_action("reject_click_missing_id", "click", frame)
    exchange.call("incompatible_raw_hover", "move", dict(target, x=sx, y=sy))
    exchange.settle_pointer()
    frame_action("reject_raw_hover_frame_click", "click", after_hover)
    frame_action("old_host_hover", "move", frame)
    exchange.settle_pointer()
    frame_action("old_host_click", "click", frame)
    frame_action("fresh_hover", "move", before_hover)
    exchange.settle_pointer()
    frame_action("fresh_click", "click", after_hover)
    frame_action("reject_consumed_frame_hover", "click", dict(frame, capture_id="fixture-next-frame"))
    geometry = exchange.run(folder, desktop)
    new = fixture_info(report)
    for label in ("raw_move", "frame_click"):
        require((geometry[label]["x"], geometry[label]["y"]) == (27, 92), "Incorrect mapped client pixel")
    require(geometry["frame_click"]["delivery"] == "window" and
            (new["downs"] - old["downs"], new["ups"] - old["ups"]) == (1, 1), "Frame clicks were lost or duplicated")
    require(new["searchActive"] and (new["searchDownX"], new["searchDownY"]) == (sx, sy),
            "Post-hover screenshots failed to select the custom field")
    return {"restoreWindowVerified": True, "frameGeometrySource": "private Win32 fixture", "clickFrameMode": mode,
            "windowSize": [raw["width"], raw["height"]], "imageSize": [clicked["screenshot_width"], clicked["screenshot_height"]],
            "imagePoint": [ix, iy], "clientPoint": [27, 92], "frameClickPairs": 1,
            "staleAndScaledFramesRejected": True, "captureIdWithoutFlagVerified": True,
            "invalidFrameReceiptsRejected": True, "postHoverCaptureVerified": True, "legacyDwellVerified": True}


def custom_input_regression(folder, desktop, roots, reports, editors, expected_native_text):
    """Exercise the top-level window procedure used by a single-window, drawn UI."""
    exchange = session()
    points = []
    expected = ["搜索🙂", "过滤"]
    for index, (root, report) in enumerate(zip(roots, reports)):
        info = fixture_info(report)
        x, y = info["searchX"], info["searchY"]
        hover = (x + 5, y + 7)
        click = (x + 17, y + 11)
        points.append((hover, click))
        tag = str(index)
        args = dict(root, x=click[0], y=click[1])
        exchange.call("reject_raw_without_hover" + tag, "click", args)
        exchange.call("hover" + tag, "move", dict(root, x=hover[0], y=hover[1]))
        exchange.settle_pointer()
        exchange.call("reject_raw_wrong_point" + tag, "click", args)
        exchange.call("hover_to_hide" + tag, "move", args)
        exchange.settle_pointer()
        exchange.call("hide_point" + tag, "hide")
        exchange.call("reject_hidden_point" + tag, "click", args)
        exchange.call("hover_for_selection" + tag, "move", args)
        exchange.settle_pointer()
        exchange.call("select" + tag, "click", args)
        exchange.call("reject_consumed_hover" + tag, "click", args)
        exchange.call("window_text" + tag, "window_text", dict(root, text=expected[index] + "!"))
        exchange.call("window_key" + tag, "window_key", dict(root, key="backspace"))
    exchange.call("reject_window_text_wrong_pid", "window_text",
                  dict(roots[0], hwnd=roots[1]["hwnd"], text="wrong window"))
    exchange.call("reject_window_text_child", "window_text",
                  dict(roots[0], hwnd=editors[0]["control"], text="child control"))
    exchange.call("reject_window_key_wrong_pid", "window_key",
                  dict(roots[0], hwnd=roots[1]["hwnd"], key="backspace"))
    exchange.call("reject_window_text_too_long", "window_text", dict(roots[0], text="🙂" * 129))
    for index, editor in enumerate(editors):
        exchange.call("native" + str(index), "read", editor)
    result = exchange.run(folder, desktop)
    for index, report in enumerate(reports):
        info = fixture_info(report)
        hover, click = points[index]
        require((info["firstSearchHoverX"], info["firstSearchHoverY"]) == hover and
                (info["searchDownX"], info["searchDownY"]) == click and info["searchActive"],
                "Separate hover or click-time hover did not reach the custom field at the expected pixel")
        require(info["searchText"] == expected[index], "Top-level Unicode text or Backspace was misdirected")
        require((info["backDowns"], info["backChars"], info["backUps"]) == (1, 1, 1),
                "Expected one complete Backspace key/character sequence")
        require(result["native" + str(index)]["text"] == expected_native_text[index],
                "Top-level messages also changed a native editor")
    return {"directedHoverAndClickCoordinates": True, "customFieldWindowsVerified": len(reports),
            "topLevelUnicodeAndBackspace": True, "customAndNativeEditorsIsolated": True}


def foreground_regression(folder, desktop, target, report, schemas):
    api, native = win["user"], win["native"]
    hwnd = target["hwnd"]
    root = {"pid": target["pid"], "hwnd": hwnd}
    owner = wintypes.DWORD()
    tid = win["window_thread"](hwnd, ctypes.byref(owner))
    require(desktop.startswith("PluginInputTest") and owner.value == target["pid"] and
            win["desktop_name"](win["thread_desk"](win["thread_id"]())) == desktop and
            win["desktop_name"](win["thread_desk"](tid)) == desktop, "Expected private worker and target window")
    # Windows may decline foreground activation on an undisplayed desktop.
    # Make a request only for our fixture, after verifying this is not the input desktop.
    open_input = native(api, "OpenInputDesktop", wintypes.HANDLE, wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    current_foreground = native(api, "GetForegroundWindow", wintypes.HWND)
    set_foreground = native(api, "SetForegroundWindow", wintypes.BOOL, wintypes.HWND)
    input_desk = open_input(0, False, 0x0001)
    requested = False
    if input_desk:
        try:
            require(win["desktop_name"](input_desk) != desktop, "Test desktop must remain undisplayed")
        finally:
            win["check"](win["close_desk"](input_desk))
        set_foreground(hwnd)
        requested = True
        deadline = time.monotonic() + .3
        while current_foreground() != hwnd and time.monotonic() < deadline:
            time.sleep(.02)
    before = fixture_info(report)
    client = wintypes.RECT()
    origin = wintypes.POINT()
    to_screen = native(api, "ClientToScreen", wintypes.BOOL, wintypes.HWND, ctypes.POINTER(wintypes.POINT))
    win["check"](win["get_rect"](hwnd, ctypes.byref(client)))
    win["check"](to_screen(hwnd, ctypes.byref(origin)))
    frame = {"pid": root["pid"], "window_id": hwnd, "capture_id": "fixture-client-frame",
             "window_bounds": {"x": origin.x, "y": origin.y, "width": client.right, "height": client.bottom},
             "screenshot_width": client.right, "screenshot_height": client.bottom}
    x, y = before["searchX"] + 31, before["searchY"] + 9
    calls = {
        "move": dict(root, x=20, y=85), "click": dict(root, x=x, y=y),
        "frame_pointer": {"frame": frame, "action": "click", "x": 27, "y": 92},
        "type": dict(target, text="N!"), "key": dict(target, key="backspace"),
        "window_text": dict(root, text="自!"), "window_key": dict(root, key="backspace"),
    }
    actual_foreground = current_foreground() == hwnd
    exchange = session()
    exchange.call("native_before", "read", target)

    def prime_click(name, label):
        if name == "click":
            exchange.call(label, "move", dict(calls[name], allowForeground=True))
        elif name == "frame_pointer":
            receipt = dict(frame, capture_id=label)
            exchange.call(label, name, dict(calls[name], action="move", frame=receipt, allowForeground=True))
        else:
            return
        exchange.settle_pointer()

    for name, args in calls.items():
        schema = schemas[name]
        field = schema["properties"].get("allowForeground", {})
        require(field.get("type") == "boolean" and field.get("default") is False and
                "allowForeground" not in schema["required"], "Invalid foreground permission schema for " + name)
        exchange.call("reject_flag_" + name, name, dict(args, allowForeground="true"))
        if actual_foreground:
            prime_click(name, "prime_default_" + name)
            exchange.call("reject_default_" + name, name, args)
            prime_click(name, "prime_false_" + name)
            exchange.call("reject_false_" + name, name, dict(args, allowForeground=False))
    if not actual_foreground:
        exchange.call("false_on_background", "type", dict(target, text="", allowForeground=False))
    for name, args in calls.items():
        prime_click(name, "prime_allowed_" + name)
        if actual_foreground and name in ("window_text", "window_key"):
            exchange.call("reject_shared_" + name, name, dict(args, allowForeground=True))
            continue
        if name == "type":
            exchange.call("native_end", "key", dict(target, key="end", allowForeground=True))
        exchange.call(name, name, dict(args, allowForeground=True))
    exchange.call("native_after", "read", target)
    results = exchange.run(folder, desktop)
    still_foreground = current_foreground() == hwnd
    require(still_foreground == actual_foreground, "Private desktop foreground changed during input tests")
    for name in calls:
        require("allowForeground" in results["reject_flag_" + name], "Wrong reason for rejecting " + name)
        if actual_foreground:
            require(all("foreground" in results[prefix + name].lower() for prefix in ("reject_default_", "reject_false_")),
                    "A foreground target must require explicit permission for " + name)
    if actual_foreground:
        for name in ("window_text", "window_key"):
            require("前台自绘窗口的编辑框与用户共用输入状态" in results["reject_shared_" + name],
                    "Wrong reason for blocking edits in the foreground custom field for " + name)
    after = fixture_info(report)
    require((after["searchDownX"], after["searchDownY"]) == (x, y) and
            (after["downs"] - before["downs"], after["ups"] - before["ups"]) == (1, 1) and
            after["moves"] - before["moves"] >= 2, "Directed move or click did not reach the fixture")
    native = (results["native_before"]["text"], results["native_after"]["text"])
    custom = (before["searchText"], after["searchText"])
    require(native[1] == native[0] + "N", "Directed native editing failed: " + ascii(native))
    expected_custom = custom[0] if actual_foreground else custom[0] + "自"
    require(custom[1] == expected_custom, "Custom editing isolation failed: " + ascii((custom, actual_foreground)))
    return {"allowForegroundToolsVerified": list(calls), "nonBooleanFlagsRejected": True,
            "privateForegroundRequestMade": requested, "privateTargetObservedForeground": actual_foreground,
            "defaultAndFalseOnForegroundVerified": actual_foreground,
            "foregroundCustomTextAndBackspaceBlocked": actual_foreground}


def space_key_regression(folder, desktop, targets, reports, schema):
    roots = [{k: target[k] for k in ("pid", "hwnd")} for target in targets]
    field = schema["properties"]["holdMs"]
    require(field["type"] == "integer" and field["minimum"] == 50 and field["maximum"] == 1500 and
            "holdMs" not in schema["required"] and "space" in schema["properties"]["key"]["enum"],
            "Published window-key schema differs from its supported inputs")
    before = [fixture_info(path) for path in reports]
    exchange = session()
    for tag, hold in (("small", 49), ("large", 1501), ("string", "100"), ("bool", True), ("decimal", 50.5)):
        exchange.call("reject_hold_" + tag, "window_key", dict(roots[0], key="space", holdMs=hold))
    exchange.call("reject_hold_for_backspace", "window_key", dict(roots[0], key="backspace", holdMs=200))
    exchange.call("reject_hold_wrong_pid", "window_key", dict(roots[0], hwnd=roots[1]["hwnd"], key="space", holdMs=50))
    exchange.call("default_space", "window_key", dict(roots[0], key="space"))
    exchange.call("short_space", "window_key", dict(roots[1], key="space", holdMs=50))
    exchange.call("long_space", "window_key", dict(roots[0], key="space", holdMs=1500))
    exchange.run(folder, desktop)
    map_key = win["native"](win["user"], "MapVirtualKeyW", wintypes.UINT, wintypes.UINT, wintypes.UINT)
    scan = map_key(0x20, 0)
    require(0 < scan <= 255, "Could not look up the VK_SPACE scan code")
    down_flags = 1 | (scan << 16)
    measured = {}
    for index, holds in enumerate(((250, 1500), (50,))):
        after = fixture_info(reports[index])
        require(after["searchText"] == before[index]["searchText"] and
                after["backDowns"] == before[index]["backDowns"], "A Space or rejected hold edited the field")
        events = after["spaceEvents"][len(before[index]["spaceEvents"]):]
        require(len(events) == len(holds) * 2, "Unexpected number of space messages")
        for offset, hold in enumerate(holds):
            down, up = events[2 * offset : 2 * offset + 2]
            require(all(event["hwnd"] == roots[index]["hwnd"] and event["vk"] == 0x20 for event in (down, up)) and
                    (down["msg"], up["msg"]) == (0x0100, 0x0101) and
                    (down["flags"], up["flags"]) == (down_flags, down_flags | 0xC0000000),
                    "Unexpected Space message target, character, scan code, repeat count or key transition")
            duration = up["atMs"] - down["atMs"]
            require(hold - 15 <= duration <= hold + (175 if hold == 50 else 500),
                    "Unexpected VK_SPACE down/up interval: " + str((hold, duration)))
            measured[str(hold)] = round(duration, 2)
    return {"targetSpaceHoldMs": measured, "spaceScanCode": scan, "spaceCharacterMessages": 0,
            "spaceKeyPairs": 3, "spaceHoldArgumentRejections": True}


def test(folder, desktop, desk):
    with ExitStack() as cleanup:
        targets, reports = [], []
        for tag in ("a", "b"):
            report = folder / (tag + ".json")
            child = win["PrivateProcess"]([FIXTURE, report], desktop)
            cleanup.callback(child.release)
            info = fixture_info(report)
            targets.append({"pid": child.pid, "hwnd": info["hwnd"], "control": info["editor"]})
            reports.append(report)

        a, b = targets
        roots = [{k: row[k] for k in ("pid", "hwnd")} for row in targets]
        exchange = session()
        exchange.request("tools/list", {}, "tools")
        exchange.call("windows", "list_windows", {"processName": "InputFixture"})
        for tag, root in zip(("a", "b"), roots):
            exchange.call("editors_" + tag, "list_editors", root)
        exchange.call("move", "move", dict(roots[0], x=22, y=88))
        exchange.settle_pointer()
        exchange.call("click", "click", dict(roots[0], x=22, y=88))
        texts = ["窗口甲🙂", "窗口乙独立"]
        exchange.call("type_a", "type", dict(a, text=texts[0] + "!"))
        exchange.call("b_still_empty", "read", b)
        exchange.call("type_b", "type", dict(roots[1], text=texts[1]))
        exchange.call("a_before_key", "read", a)
        exchange.call("backspace", "key", dict(a, key="backspace"))
        exchange.call("reject_wrong_root", "type", dict(a, hwnd=b["hwnd"], text="unexpected"))
        exchange.call("reject_wrong_control", "type", dict(a, control=b["control"], text="unexpected"))
        exchange.call("read_a", "read", a)
        exchange.call("read_b", "read", b)
        exchange.call("hide", "hide")

        def verify_hidden(pid):
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                frames = {title: visible for owner, title, visible in overlays(desk) if owner == pid}
                if frames == {"AI cursor": False, "AI click halo": False, "AI activity glow": False}:
                    return
                time.sleep(0.03)
            raise TimeoutError("Hide did not make all three native overlay windows invisible")

        result = exchange.run(folder, desktop, while_connected=verify_hidden)
        require(result["init"]["protocolVersion"] == "2025-06-18", "Handshake version mismatch")
        info = result["init"]["serverInfo"]
        require(info["name"] == MANIFEST["id"] and info["version"] == MANIFEST["version"],
                "MCP server identity differs from plugin manifest")
        frame_tool = next(tool for tool in result["tools"]["tools"] if tool["name"] == "frame_pointer")
        schema = frame_tool["inputSchema"]["properties"]["frame"]
        require({"capture_id", "screenshot_frame_valid"} <= set(schema["properties"]) and
                set(schema["required"]) == {"pid", "window_id", "window_bounds", "screenshot_width", "screenshot_height"},
                "Published frame schema does not allow the two supported Host receipt forms")
        names = {tool["name"] for tool in result["tools"]["tools"]}
        required = {"list_windows", "list_editors", "move", "click", "type", "key", "read", "state", "hide", "demo",
                    "restore_window", "frame_pointer", "window_text", "window_key"}
        require(required <= names, "Missing published tools")
        discovered = {(item["pid"], item["hwnd"]) for item in result["windows"]["windows"]}
        require(discovered == {(t["pid"], t["hwnd"]) for t in targets}, "Incorrect window discovery")
        for tag, target in zip(("a", "b"), targets):
            editors = result["editors_" + tag]["editors"]
            require(len(editors) == 1 and editors[0]["control"] == target["control"] and editors[0]["writable"],
                    "Incorrect editor discovery")
        require(result["hide"]["visible"] is False, "AI cursor did not acknowledge hiding")
        require(result["b_still_empty"]["text"] == "" and result["a_before_key"]["text"] == texts[0] + "!",
                "Initial typing crossed between windows")
        require([result["read_a"]["text"], result["read_b"]["text"]] == texts,
                "Final typing, Backspace or routing isolation failed")
        counters = [fixture_info(path) for path in reports]
        require([(c["downs"], c["ups"]) for c in counters] == [(1, 1), (0, 0)], "Click reached the wrong window")
        checks = {"toolsDiscovered": len(names), "windowsVerified": 2, "editorHandlesVerified": 2,
                  "directedClicksVerified": 1, "unicodeAndBackspace": True,
                  "rejectedWrongRootAndControl": True, "hideAndEof": True}
        checks.update(custom_input_regression(folder, desktop, roots, reports, targets, texts))
        schemas = {tool["name"]: tool["inputSchema"] for tool in result["tools"]["tools"]}
        checks.update(space_key_regression(folder, desktop, targets, reports, schemas["window_key"]))
        checks.update(frame_regression(folder, desktop, roots[1], reports[1]))
        checks.update(foreground_regression(folder, desktop, b, reports[1], schemas))
        return checks


def test_demo(folder, desktop, desk):
    open_process = win["native"](win["kernel"], "OpenProcess", wintypes.HANDLE,
                                 wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    preview_child = None

    def observe_preview(server_pid):
        nonlocal preview_child
        deadline = time.monotonic() + 7
        while time.monotonic() < deadline:
            candidates = [pid for pid, title, visible in overlays(desk)
                          if title == "AI cursor" and visible and pid != server_pid]
            if candidates:
                require(len(candidates) == 1, "More than one demo router produced an overlay")
                preview_child = win["check"](open_process(0x100000, False, candidates[0]))  # SYNCHRONIZE
                return
            time.sleep(0.04)
        raise TimeoutError("Demo child did not produce a cursor on the private desktop")

    exchange = session()
    exchange.call("first", "demo")
    exchange.call("again", "demo")
    try:
        result = exchange.run(folder, desktop, while_connected=observe_preview)
        first, again = result["first"], result["again"]
        require(first["visible"] and not first["alreadyOpen"] and again["alreadyOpen"] and
                first["hwnd"] == again["hwnd"], "Repeated demo call created another window")
        require(win["wait"](preview_child, 3000) == 0, "Demo child survived server EOF")
        return {"demoIdempotent": True, "demoChildExitedAfterEof": True}
    finally:
        if preview_child:
            win["check"](win["close"](preview_child))


def test_slow_window(folder, desktop):
    report = folder / "slow.json"
    fixture = win["PrivateProcess"]([FIXTURE, report, "--slow-pointer"], desktop)
    try:
        info = fixture_info(report)
        hwnd = info["hwnd"]
        owner = wintypes.DWORD()
        tid = win["window_thread"](hwnd, ctypes.byref(owner))
        require(owner.value == fixture.pid and win["desktop_name"](win["thread_desk"](tid)) == desktop,
                "Delay test requires the private fixture")
        x, y = info["searchX"] + 10, info["searchY"] + 8
        args = {"pid": fixture.pid, "hwnd": hwnd, "x": x, "y": y}
        exchange = session()
        exchange.call("delayed_hover", "move", args)
        exchange.settle_pointer()
        exchange.call("reject_delayed_click", "click", args)
        result = exchange.run(folder, desktop)
        # Allow an already delivered button message to finish in the target.
        # WM_NULL waits on that UI thread and sends no additional input.
        unused = ctypes.c_size_t()
        win["check"](win["send_timeout"](hwnd, 0, 0, 0, 0x22, 2500, ctypes.byref(unused)))
        actual = fixture_info(report)
        require(result["delayed_hover"]["delivery"] == "window" and actual["firstMoveMs"] >= 650 and
                (actual["firstSearchHoverX"], actual["firstSearchHoverY"]) == (x, y) and actual["searchMoves"] == 1,
                "Slow hover did not complete exactly once at the requested point")
        require(actual["firstDownMs"] >= 4000 and actual["searchDowns"] == 1 and actual["searchUps"] <= 1,
                "Unexpected timeout result: " + ascii((result["reject_delayed_click"], actual["firstDownMs"],
                                                       actual["searchDowns"], actual["searchUps"])))
        require("按下结果未知" in result["reject_delayed_click"] and "重新观察" in result["reject_delayed_click"],
                "MCP omitted the uncertain click outcome or the instruction to observe again")
        return {"delayedHoverHandlerMs": actual["firstMoveMs"], "delayedHoverClientPoint": [x, y],
                "delayedHoverMessages": actual["searchMoves"], "timedOutDownHandlerMs": actual["firstDownMs"],
                "timedOutDownMessages": actual["searchDowns"], "cleanupUpMessages": actual["searchUps"],
                "timedOutClickMcpError": result["reject_delayed_click"],
                "timeoutReportedUnknown": "按下结果未知" in result["reject_delayed_click"]}
    finally:
        fixture.release()


class SecurityAttributes(ctypes.Structure):
    _fields_ = [("length", wintypes.DWORD), ("descriptor", ctypes.c_void_p), ("inherit", wintypes.BOOL)]


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        desktop, folder = sys.argv[2], Path(sys.argv[3])
        desk = win["thread_desk"](win["thread_id"]())
        require(win["desktop_name"](desk) == desktop, "Worker did not start on its private desktop")
        # Match the native plugin's physical coordinate space when querying geometry.
        set_dpi = win["native"](win["user"], "SetThreadDpiAwarenessContext", wintypes.HANDLE, wintypes.HANDLE)
        win["check"](set_dpi(-4))
        result = test(folder, desktop, desk)
        result.update(test_slow_window(folder, desktop))
        result.update(test_demo(folder, desktop, desk))
        (folder / "report.json").write_text(json.dumps(result), encoding="utf-8")
        return

    desktop = "PluginInputTest" + uuid.uuid4().hex
    # Let the MCP's redirected demo child inherit this desktop as well.
    attributes = SecurityAttributes(ctypes.sizeof(SecurityAttributes), None, True)
    desk = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, ctypes.byref(attributes)))
    try:
        with tempfile.TemporaryDirectory(prefix="independent-input-mcp-") as tmp:
            folder = Path(tmp)
            with zipfile.ZipFile(RELEASE) as archive:
                binary = archive.read("native/" + SERVER.name)
                version = json.loads(archive.read("manifest.json"))["version"]
            require(version == MANIFEST["version"] and binary == SERVER.read_bytes(),
                    "Release ZIP version or executable differs from staging")
            (folder / SERVER.name).write_bytes(binary)
            with (folder / "worker.in").open("w+b") as tx, (folder / "worker.out").open("w+b") as rx, (
                folder / "worker.err"
            ).open("w+b") as err:
                worker = win["PrivateProcess"]([sys.executable, Path(__file__).resolve(), "--worker", desktop, folder],
                                               desktop, [tx, rx, err])
                try:
                    exit_code = worker.finish(45000)
                finally:
                    worker.release()
                err.seek(0)
                require(exit_code == 0, err.read().decode("utf-8", errors="replace"))
            result = json.loads((folder / "report.json").read_text(encoding="utf-8"))
            result.update(releaseVersion=version, serverSha256=hashlib.sha256(binary).hexdigest())
        print(json.dumps(result, indent=2))
    finally:
        win["check"](win["close_desk"](desk))


if __name__ == "__main__":
    main()
