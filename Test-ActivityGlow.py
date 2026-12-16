"""Verify the activity indicator using the packaged MCP on an undisplayed desktop."""
import argparse
from contextlib import ExitStack
import ctypes
from ctypes import wintypes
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
focus = runpy.run_path(str(ROOT / "Test-FocusIsolation.py"))
motion = focus["motion"]
win, require, user = focus["win"], focus["require"], focus["user"]
native = win["native"]
cursor_title, glow_title, click_title = "AI cursor", "AI activity glow", "AI click halo"
get_style = native(user, "GetWindowLongPtrW", ctypes.c_ssize_t, wintypes.HWND, ctypes.c_int)
get_window = native(user, "GetWindow", wintypes.HWND, wintypes.HWND, wintypes.UINT)


def layers(desk, pid):
    found = {}

    @win["EnumProc"]
    def inspect(hwnd, _):
        owner = wintypes.DWORD()
        win["window_thread"](hwnd, ctypes.byref(owner))
        if owner.value == pid:
            name = ctypes.create_unicode_buffer(64)
            win["get_title"](hwnd, name, len(name))
            if name.value in (cursor_title, glow_title, click_title):
                require(name.value not in found, "Duplicate indicator layer")
                rect = wintypes.RECT()
                win["check"](motion["get_rect"](hwnd, ctypes.byref(rect)))
                found[name.value] = {"visible": bool(motion["test"]["is_visible"](hwnd)),
                                     "hwnd": hwnd, "bounds": [rect.left, rect.top, rect.right, rect.bottom]}
        return True

    win["check"](motion["test"]["enum_desktop_windows"](desk, inspect, 0))
    return found


def visible(sample, title):
    return sample.get(title, {}).get("visible", False)


def wait_for(predicate, message, timeout=2):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(.02)
    raise AssertionError(message)


def assert_pass_through(fixture_window, windows):
    for layer in windows.values():
        hwnd, (left, top, right, bottom) = layer["hwnd"], layer["bounds"]
        style = get_style(hwnd, -20)
        required = 0x00000020 | 0x00080000 | 0x08000000  # transparent, layered, no activate
        require((style & required) == required, "A visible indicator can intercept pointer or focus")
        x, y = (left + right) // 2, (top + bottom) // 2
        lparam = (x & 0xffff) | ((y & 0xffff) << 16)
        result = ctypes.c_size_t()
        win["check"](win["send_timeout"](hwnd, 0x0084, 0, lparam, 0x22, 1000, ctypes.byref(result)))
        require(ctypes.c_ssize_t(result.value).value == -1, "A visible indicator did not return HTTRANSPARENT")
        win["check"](win["send_timeout"](hwnd, 0x0021, fixture_window, 0, 0x22, 1000, ctypes.byref(result)))
        require(result.value == 3, "A visible indicator did not return MA_NOACTIVATE")


def overlaps(first, second):
    return first[0] < second[2] and second[0] < first[2] and first[1] < second[3] and second[1] < first[3]


def require_above(upper, lower):
    # GW_HWNDPREV follows the Z order toward the front, including on an undisplayed desktop.
    seen = {lower}
    hwnd = get_window(lower, 3)
    while hwnd and hwnd not in seen:
        if hwnd == upper:
            return
        seen.add(hwnd)
        hwnd = get_window(hwnd, 3)
    raise AssertionError("The activity ink is hidden behind the opaque arrow")


def worker(desktop, directory):
    desk = win["thread_desk"](win["thread_id"]())
    active = win["check"](focus["open_input_desktop"](0, False, 0x0001))
    try:
        require(desktop.startswith("ActivityGlowTest") and win["desktop_name"](desk) == desktop and
                win["desktop_name"](active) != desktop, "The fixture requires an undisplayed desktop")
    finally:
        win["check"](win["close_desk"](active))
    set_dpi = native(user, "SetThreadDpiAwarenessContext", wintypes.HANDLE, wintypes.HANDLE)
    win["check"](set_dpi(-4))

    with ExitStack() as files:
        user_app = focus["EditorFixture"](files, directory, desktop, "user", companion="target")
        target_app = focus["EditorFixture"](files, directory, desktop, "target", existing=user_app.proc)
        target_app.send(focus["Reset"])
        initial = user_app.send(focus["Reset"], 1)
        target_before = target_app.send(focus["Snapshot"])
        editor = target_before["target"]["hwnd"]
        control = dict(target_app.root, control=editor)
        read_control = {k: control[k] for k in ("pid", "hwnd", "control")}
        require(initial["focus"] == initial["user"]["hwnd"], "Fixture did not start with user editor focused")
        client = motion["Connection"](files, directory, desktop)

        def call(name, args=None):
            effect = focus["rpc"](client, name, args)
            require("effect" in effect, repr(effect))
            return effect["effect"]

        def sample():
            return layers(desk, client.child.pid)

        def expect_glow(reason):
            def lit():
                current = sample()
                return current if visible(current, glow_title) else None

            return wait_for(lit, reason)

        def any_visible():
            return any(window["visible"] for window in sample().values())

        call("read", read_control)
        require(not any_visible(), "Merely observing text showed the activity indicator")
        call("type", dict(control, text=""))
        require(not any_visible(), "Empty type woke the activity indicator")
        require("error" in focus["rpc"](client, "type", dict(user_app.root, control=initial["user"]["hwnd"], text="X"))
                and not any_visible(), "Rejected typing illuminated the user's input field")

        call("type", dict(control, text="青蓝🙂"))
        first = expect_glow("Keyboard-only input did not show the activity glow")
        require(visible(first, cursor_title) and not visible(first, click_title),
                "Keyboard-only input should illuminate the cursor without a click pulse")
        require(first[glow_title]["bounds"] == first[cursor_title]["bounds"], "The ink is offset from the arrow")
        require_above(first[glow_title]["hwnd"], first[cursor_title]["hwnd"])
        target_rect = wintypes.RECT()
        win["check"](motion["get_rect"](editor, ctypes.byref(target_rect)))
        editor_bounds = [target_rect.left, target_rect.top, target_rect.right, target_rect.bottom]
        require(overlaps(first[glow_title]["bounds"], editor_bounds), "Keyboard indicator was not over the targeted editor")
        assert_pass_through(user_app.hwnd, first)
        require(user_app.type_user("U")["focus"] == initial["user"]["hwnd"], "User input lost its target")
        require(call("read", read_control)["text"] == "t青蓝🙂get-field", "Directed keyboard input missed the target selection")

        for x in (25, 215):
            call("move", dict(target_app.root, x=x, y=44))
            time.sleep(.22)
            current = expect_glow("Hover movement did not show the activity glow")
            if x == 25:
                left = current
        for title in (cursor_title, glow_title):
            require(current[title]["bounds"][0] - left[title]["bounds"][0] == 190,
                    title + " did not follow the pointer endpoint")

        # Keep moving for longer than one entire idle window. If later moves fail
        # to renew activity the first glow will disappear during this sequence.
        start = time.monotonic()
        updates = 0
        while time.monotonic() - start < 2.8:
            call("move", dict(target_app.root, x=140 + 10 * (updates % 2), y=44))
            updates += 1
            next_move = time.monotonic() + .25
            while time.monotonic() < next_move:
                require(visible(sample(), glow_title), "Activity went dark during a continuous move stream")
                time.sleep(.035)
        stream_ms = round((time.monotonic() - start) * 1000)

        call("click", dict(target_app.root, x=55, y=66))
        clicked = expect_glow("Click did not sustain the glow")
        require(visible(clicked, click_title), "Activity glow replaced the click pulse")
        require_above(clicked[glow_title]["hwnd"], clicked[cursor_title]["hwnd"])
        assert_pass_through(user_app.hwnd, clicked)
        wait_for(lambda: not visible(sample(), click_title), "Click halo did not expire")
        require(visible(sample(), glow_title), "Activity glow expired with the short click halo")

        # Make an edit after the click halo has already completed. The glow must linger
        # beyond the original click's deadline, then disappear when no more actions occur.
        start = time.monotonic()
        call("key", dict(control, key="end"))
        while time.monotonic() - start < 1.85:
            require(visible(sample(), glow_title), "The indicator extinguished while activity was still recent")
            time.sleep(.06)
        wait_for(lambda: not visible(sample(), glow_title), "The idle indicator did not fade out", 2.2)
        fade_ms = round((time.monotonic() - start) * 1000)

        before = user_app.send(focus["Snapshot"])
        target_after = target_app.send(focus["Snapshot"])
        require(before["focus"] == initial["focus"] and before["capture"] == initial["capture"] and
                before["user"]["text"] == "usUfield" and before["user"]["lost"] == 0,
                "Illuminated typing changed the user's focus, capture, or text")
        require(target_after["target"]["gained"] == target_after["target"]["downs"] ==
                target_after["target"]["captureChanges"] == 0, "The indicator changed the target editor input state")

        call("key", dict(control, key="end"))
        expect_glow("Editing key did not restart the indicator after idle")
        call("click", dict(target_app.root, x=50, y=65))
        call("hide")
        deadline = time.monotonic() + .45
        while time.monotonic() < deadline:
            require(not any_visible(), "Hide left or brought back an indicator layer")
            time.sleep(.02)

        call("type", dict(control, text="OK"))
        expect_glow("Typing did not restore the indicator after hide")
        client.tx.close()
        require(client.child.finish(4000) == 0 and not sample(), "EOF did not remove indicator windows")
        return {"version": client.version, "privateDesktop": True,
                "keyboardOnlyPosition": first[glow_title]["bounds"], "targetEditor": editor_bounds,
                "movementDeltaPx": 190, "continuousMoves": updates, "continuousMoveSpanMs": stream_ms,
                "clickAndActivityVisibleTogether": True, "idleHiddenAfterMs": fade_ms,
                "activityLayerAboveArrow": True, "allLayersTransparentAndNonactivating": True,
                "focusAndCapturePreserved": True,
                "afterHideCanRestart": True, "allLayersGoneOnEof": True}


def check_frames(compiler, directory, binary):
    probe = directory / "ActivityGlowFrames.exe"
    subprocess.run([str(compiler), "/nologo", "/platform:x64", "/reference:System.Drawing.dll",
                    "/reference:System.Web.Extensions.dll", "/out:" + str(probe),
                    str(ROOT / "ActivityGlowFrames.cs")], check=True)
    frames = json.loads(subprocess.check_output([str(probe), str(binary)], encoding="utf-8", timeout=10))
    require([f["scale"] for f in frames] == [1, 1.5, 2], "The probe did not exercise all three scales")
    for frame in frames:
        start, rise, peak, fall, end = [s["pixels"] for s in frame["activity"]]
        idle, ink, faded, gone = [frame[key] for key in ("idle", "ink", "faded", "extinguished")]
        require(start == end and rise == fall, "The breathing loop has an asymmetric or discontinuous envelope")
        require(gone == idle, "The glow did not fade back to the idle arrow")
        require(ink["cyan"] > .9 * ink["colored"] and ink["edgeAlpha"] == 0 and peak["edgeAlpha"] == 0,
                "The full-arrow highlight is not cyan-blue or extends to the edge of the overlay")
        require(peak["brightness"]["behindTip"] == 0,
                "The activity animation still produces a circular ripple around the tip")
        for region in ("head", "body", "tail", "outerRim"):
            trough = start["brightness"][region]
            bright = peak["brightness"][region]
            resting = idle["brightness"][region]
            require(bright >= trough + 1.5 and trough < rise["brightness"][region] < bright,
                    "The activity glow did not visibly brighten the " + region)
            require(resting < faded["brightness"][region] < bright,
                    "Fade did not reduce the activity brightness in the " + region)

        click_start, click_mid, click_wide, click_end = [s["pixels"] for s in frame["clicks"]]
        require(click_start["visibleRadius"] < click_mid["visibleRadius"] < click_wide["visibleRadius"] and
                click_wide["brightness"]["behindTip"] > 0 and click_end["alphaMass"] == 0,
                "The original short click wave did not expand around the tip and disappear")
    return frames


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--worker":
        directory = Path(sys.argv[3])
        (directory / "result.json").write_text(json.dumps(worker(sys.argv[2], directory)), encoding="utf-8")
        return
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    desktop = "ActivityGlowTest" + uuid.uuid4().hex
    desk = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, None))
    try:
        with tempfile.TemporaryDirectory(prefix="input-activity-") as temp:
            directory = Path(temp)
            compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
            subprocess.run([str(compiler), "/nologo", "/target:winexe", "/platform:x64",
                            "/reference:System.Windows.Forms.dll", "/reference:System.Drawing.dll",
                            "/reference:System.Web.Extensions.dll", "/out:" + str(directory / "FocusFixture.exe"),
                            str(ROOT / "FocusFixture.cs")], check=True)
            with zipfile.ZipFile(args.package) as archive:
                manifest = json.loads(archive.read("manifest.json"))
                binary = archive.read("native/IndependentInputMcp.exe")
            exe = directory / "IndependentInputMcp.exe"
            exe.write_bytes(binary)
            with (directory / "stdin").open("w+b") as tx, (directory / "stdout").open("w+b") as rx, (
                    directory / "stderr").open("w+b") as err:
                proc = win["PrivateProcess"]([sys.executable, Path(__file__).resolve(), "--worker", desktop, directory],
                                             desktop, [tx, rx, err])
                try:
                    code = proc.finish(25000)
                finally:
                    proc.release()
                err.seek(0)
                require(code == 0, err.read().decode("utf-8", errors="replace"))
            result = json.loads((directory / "result.json").read_text(encoding="utf-8"))
            require(result["version"] == manifest["version"], "Packaged MCP and manifest versions differ")
            result.update(packageSha256=hashlib.sha256(args.package.read_bytes()).hexdigest(),
                          nativeSha256=hashlib.sha256(binary).hexdigest(),
                          renderedFrames=check_frames(compiler, directory, exe))
        if args.out:
            args.out.parent.mkdir(parents=True, exist_ok=True)
            args.out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(result, indent=2))
    finally:
        win["check"](win["close_desk"](desk))


if __name__ == "__main__":
    main()
