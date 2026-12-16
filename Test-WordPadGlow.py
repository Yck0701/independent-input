"""Check the packaged typing indicator in two temporary WordPad windows."""
import argparse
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
glow = runpy.run_path(str(ROOT / "Test-ActivityGlow.py"))
motion, win, require = glow["motion"], glow["win"], glow["require"]


def bounds(hwnd):
    rect = wintypes.RECT()
    win["check"](motion["get_rect"](hwnd, ctypes.byref(rect)))
    return [rect.left, rect.top, rect.right, rect.bottom]


def sample_rendered_layer(layer, started, probes, duration, interval):
    # Print only the plugin's HWND over black. Windows may return the underlying
    # per-pixel ink before applying UpdateLayeredWindow's global alpha.
    user32, native, check = win["user"], win["native"], win["check"]
    gdi = ctypes.WinDLL("gdi32", use_last_error=True)
    get_dc = native(user32, "GetDC", wintypes.HDC, wintypes.HWND)
    release_dc = native(user32, "ReleaseDC", ctypes.c_int, wintypes.HWND, wintypes.HDC)
    create_dc = native(gdi, "CreateCompatibleDC", wintypes.HDC, wintypes.HDC)
    create_bitmap = native(gdi, "CreateCompatibleBitmap", wintypes.HBITMAP, wintypes.HDC, ctypes.c_int, ctypes.c_int)
    select = native(gdi, "SelectObject", wintypes.HANDLE, wintypes.HDC, wintypes.HANDLE)
    clear = native(gdi, "PatBlt", wintypes.BOOL, wintypes.HDC, ctypes.c_int, ctypes.c_int,
                   ctypes.c_int, ctypes.c_int, wintypes.DWORD)
    print_window = native(user32, "PrintWindow", wintypes.BOOL, wintypes.HWND, wintypes.HDC, wintypes.UINT)
    pixel = native(gdi, "GetPixel", wintypes.DWORD, wintypes.HDC, ctypes.c_int, ctypes.c_int)
    hwnd = layer["hwnd"]
    left, top, right, bottom = layer["bounds"]
    width, height = right - left, bottom - top
    scale = check(native(user32, "GetDpiForWindow", wintypes.UINT, wintypes.HWND)(hwnd)) / 96
    with ExitStack() as cleanup:
        screen = check(get_dc(hwnd))
        cleanup.callback(release_dc, hwnd, screen)
        memory = check(create_dc(screen))
        cleanup.callback(native(gdi, "DeleteDC", wintypes.BOOL, wintypes.HDC), memory)
        bitmap = check(create_bitmap(screen, width, height))
        cleanup.callback(native(gdi, "DeleteObject", wintypes.BOOL, wintypes.HANDLE), bitmap)
        previous = check(select(memory, bitmap))
        cleanup.callback(select, memory, previous)
        samples = []
        while time.monotonic() - started < duration and motion["test"]["is_visible"](hwnd):
            check(clear(memory, 0, 0, width, height, 0x00000042))  # BLACKNESS
            if not print_window(hwnd, memory, 2):
                require(not motion["test"]["is_visible"](hwnd), "Could not capture the visible layered window")
                break
            row = {"ms": round((time.monotonic() - started) * 1000)}
            for key, (x, y) in probes.items():
                color = pixel(memory, round((36 + x) * scale), round((36 + y) * scale))
                require(color != 0xffffffff, "Could not read a layered-window pixel")
                row[key] = [color & 255, (color >> 8) & 255, (color >> 16) & 255]
            samples.append(row)
            time.sleep(interval)
    require(len(samples) >= 5, "Could not sample the layered animation")
    return samples


def check_arrow_glow(layer, started):
    parts = ("tip", "body", "tail", "edge")
    rows = sample_rendered_layer(layer, started,
                                 {"tip": (6, 5), "body": (15, 12), "tail": (18, 36),
                                  "edge": (25, 8), "outsideLeft": (-19, 0), "outsideAbove": (0, -19)},
                                 2.8, .065)
    require(all(any(b >= g > r and b > 10 for r, g, b in (s[part] for s in rows)) for part in parts),
            "The entire arrow did not glow cyan-blue")
    require(all(s["outsideLeft"][2] <= 4 and s["outsideAbove"][2] <= 4 for s in rows),
            "Keyboard-only input still paints a circle near the arrow tip")
    if all(s[k] == rows[0][k] for s in rows for k in parts):
        return rows, "cached-ink-only"
    breathing = [row for row in rows if row["ms"] < 1575]
    bright = max(breathing, key=lambda s: sum(s[k][2] for k in parts))
    dim = min(breathing, key=lambda s: sum(s[k][2] for k in parts))
    require(all(bright[k][2] >= dim[k][2] + 4 for k in parts), "Arrow parts did not breathe together")
    require(all(rows[-1][k][2] <= bright[k][2] // 3 for k in parts), "Arrow did not dim before hiding")
    return rows, "global-alpha-observed"


def check_click_halo(layer, started):
    rows = sample_rendered_layer(layer, started,
                                 {"core": (0, 0), "inner": (-8, 0), "outer": (-19, 0)}, .78, .03)
    require(any(b["outer"][2] > a["outer"][2] + 12 and b["inner"][2] < a["inner"][2] - 4
                for index, a in enumerate(rows) for b in rows[index + 1:]),
            "The click pulse did not expand from the arrow tip")
    return rows


def check_layer_order(layers):
    # GetWindow(GW_HWNDPREV) walks from the cursor toward the front of its own
    # desktop. An ink layer behind the opaque pointer cannot illuminate its face.
    previous = win["native"](win["user"], "GetWindow", wintypes.HWND, wintypes.HWND, wintypes.UINT)
    current = layers[glow["cursor_title"]]["hwnd"]
    visited = set()
    while current and current not in visited:
        visited.add(current)
        current = previous(current, 3)
        if current == layers[glow["glow_title"]]["hwnd"]:
            return
    raise AssertionError("The illumination layer did not sit above the opaque arrow")


def worker(desktop, folder):
    desk = win["thread_desk"](win["thread_id"]())
    displayed = win["check"](glow["focus"]["open_input_desktop"](0, False, 0x0001))
    try:
        require(desktop.startswith("WordPadGlowTest") and win["desktop_name"](desk) == desktop and
                win["desktop_name"](displayed) != desktop, "WordPad test requires an undisplayed desktop")
    finally:
        win["check"](win["close_desk"](displayed))
    win["check"](win["native"](win["user"], "SetThreadDpiAwarenessContext", wintypes.HANDLE, wintypes.HANDLE)(-4))

    with ExitStack() as files:
        binary = Path(os.environ["ProgramFiles"]) / "Windows NT/Accessories/wordpad.exe"
        documents = []
        for index, seed in enumerate(("User document", "AI document")):
            path = folder / ("document-" + str(index) + ".rtf")
            path.write_text(r"{\rtf1\ansi " + seed + "}", encoding="ascii")
            process = win["PrivateProcess"]([binary, path], desktop)
            files.callback(process.release)
            window, editor = win["editor"](process, path, desktop)
            win["check"](motion["place"](window, None, 60 + 940 * index, 80, 850, 620, 0x04 | 0x10))
            documents.append({"pid": process.pid, "hwnd": window, "control": editor})

        user, target = documents
        ribbons = [hwnd for hwnd, name in win["windows"](target["pid"], target["hwnd"]) if name == "NetUIHWND"]
        require(ribbons, "Test WordPad ribbon was missing")
        win["focus_test_ribbon"](ribbons[0])
        win["focus_test_ribbon"](user["control"])

        def input_state():
            return [win["input_state"](document["control"]) for document in documents]

        initial = input_state()
        require(initial == [[user["control"], None], [ribbons[0], None]], "Could not establish test focus")
        client = motion["Connection"](files, folder, desktop)

        def call(name, args=None):
            reply = glow["focus"]["rpc"](client, name, args)
            require("effect" in reply, repr(reply))
            return reply["effect"]

        def sample():
            return glow["layers"](desk, client.child.pid)

        def glow_is_visible():
            return glow["visible"](sample(), glow["glow_title"])

        body_before = call("read", target)["text"]
        require(body_before == "AI document" and not sample(), "Reading should leave the indicator hidden")
        lo, hi = win["selected_range"](target["control"])
        suffix = " \u9752\u84dd\U0001f642"
        expected = body_before[:lo] + suffix + body_before[hi:]
        require(call("type", dict(target, text=suffix))["delivered"], "WordPad did not acknowledge typing")
        started = time.monotonic()
        glow["wait_for"](glow_is_visible, "Typing did not show the glow")
        layers = sample()
        target_bounds, user_bounds = bounds(target["control"]), bounds(user["control"])
        glow_bounds = layers[glow["glow_title"]]["bounds"]
        require(glow["overlaps"](glow_bounds, target_bounds) and not glow["overlaps"](glow_bounds, user_bounds),
                "Glow did not appear at the targeted WordPad editor")
        require(not glow["visible"](layers, glow["click_title"]), "Keyboard-only input produced a click halo")
        check_layer_order(layers)
        glow["assert_pass_through"](target["hwnd"], layers)
        require(input_state() == initial, "Typing changed WordPad's focus or capture")
        require(call("read", target)["text"] == expected and call("read", user)["text"] == "User document",
                "The text did not remain in its designated document")
        rendered, capture_mode = check_arrow_glow(layers[glow["glow_title"]], started)
        require(not glow_is_visible(), "The idle glow never disappeared")
        idle_ms = round((time.monotonic() - started) * 1000)
        require(input_state() == initial, "The glow changed focus or capture during fade-out")

        call("key", dict(target, key="end"))
        glow["wait_for"](glow_is_visible, "An editing key did not restart the indicator")
        # WordPad clips the RichEdit HWND to its visible page. Use a client point
        # Windows resolves to the actual editor so it exercises the no-focus path.
        child_at = win["native"](win["user"], "ChildWindowFromPointEx", wintypes.HWND,
                                 wintypes.HWND, wintypes.POINT, wintypes.UINT)
        editor_client = wintypes.RECT()
        win["check"](win["get_rect"](target["control"], ctypes.byref(editor_client)))
        click_point = None
        for x in range(16, editor_client.right, 12):
            point = wintypes.POINT(x, 20)
            win["map_points"](target["control"], target["hwnd"], ctypes.byref(point), 1)
            if child_at(target["hwnd"], point, 7) == target["control"]:
                click_point = point
                break
        require(click_point is not None, "Could not find the WordPad page hit target")
        click = call("click", {"pid": target["pid"], "hwnd": target["hwnd"], "x": click_point.x, "y": click_point.y})
        pulse_start = time.monotonic()
        require(click.get("delivery") == "editor-selection", "Click did not use editor selection")
        click_layers = sample()
        require(glow["visible"](click_layers, glow["click_title"]) and glow_is_visible(),
                "Click did not show its own pulse alongside the glow")
        check_layer_order(click_layers)
        pulse = check_click_halo(click_layers[glow["click_title"]], pulse_start)
        require(not glow["visible"](sample(), glow["click_title"]) and glow_is_visible(),
                "Click pulse and whole-pointer glow did not expire separately")
        require(input_state() == initial, "Click feedback changed WordPad's focus or capture")
        require(not call("hide")["visible"] and not any(layer["visible"] for layer in sample().values()),
                "Hide left the indicator visible")
        call("key", dict(target, key="end"))
        call("type", dict(target, text="!"))
        glow["wait_for"](glow_is_visible, "Typing did not restart the indicator after hide")
        require(input_state() == initial and call("read", target)["text"] == expected + "!",
                "Focus or text changed unexpectedly after restarting the indicator")
        client.tx.close()
        require(client.child.finish(4000) == 0 and not sample(), "EOF left an indicator window open")
        return {"version": client.version, "privateDesktop": True, "inputMethod": "packaged MCP stdio",
                "distinctWordPadProcesses": user["pid"] != target["pid"],
                "targetEditorBounds": target_bounds, "userEditorBounds": user_bounds,
                "keyboardActivityGlowBounds": glow_bounds, "unicodeReachedTargetOnly": True,
                "activityLayerPixelSource": "PrintWindow of live plugin HWND",
                "activityLayerCaptureMode": capture_mode, "activityInFrontOfArrow": True,
                "wholeArrowLayerPixelsOnBlack": rendered, "independentClickPulsePixelsOnBlack": pulse,
                "focusAndCapturePreserved": True, "idleGlowHiddenMsAfterReply": idle_ms,
                "hideClearedLayers": True, "allLayersGoneOnEof": True}


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        folder = Path(sys.argv[3])
        (folder / "result.json").write_text(json.dumps(worker(sys.argv[2], folder)), encoding="utf-8")
        return
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    desktop = "WordPadGlowTest" + uuid.uuid4().hex
    desk = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, None))
    try:
        with tempfile.TemporaryDirectory(prefix="wordpad-glow-") as temp:
            directory = Path(temp)
            with zipfile.ZipFile(args.package) as archive:
                manifest = json.loads(archive.read("manifest.json"))
                binary = archive.read("native/IndependentInputMcp.exe")
            (directory / "IndependentInputMcp.exe").write_bytes(binary)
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
            require(result["version"] == manifest["version"], "Packaged program and manifest versions differ")
            result.update(packageSha256=hashlib.sha256(args.package.read_bytes()).hexdigest(),
                          nativeSha256=hashlib.sha256(binary).hexdigest())
        payload = json.dumps(result, indent=2)
        if args.out:
            args.out.write_text(payload + "\n", encoding="utf-8")
        print(payload)
    finally:
        win["check"](win["close_desk"](desk))


if __name__ == "__main__":
    main()
