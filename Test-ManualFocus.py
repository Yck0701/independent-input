"""Check real typing in A while a verified plugin package edits B. Both are test windows."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import ctypes
import hashlib
import io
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
win, require = motion["win"], motion["require"]
Snapshot, StartPrivate, PrivateDigit, ShowResult, Stop = range(0x8051, 0x8056)
PACKAGE_ID = "yuanchenkai.independent-input"


def verified_binary(package, expected_sha):
    raw = package.read_bytes()
    package_sha = hashlib.sha256(raw).hexdigest()
    require(package_sha == expected_sha.lower(), "Package SHA-256 differs from the verified build")
    with zipfile.ZipFile(io.BytesIO(raw)) as archive:
        manifest = json.loads(archive.read("manifest.json"))
        require(manifest["id"] == PACKAGE_ID, "Unexpected plugin ID")
        binary = archive.read("native/IndependentInputMcp.exe")
    return manifest["version"], binary, package_sha


class Fixture:
    def __init__(self, files, directory, desktop, private):
        self.report = directory / "windows.json"
        cmd = [directory / "ManualFocusFixture.exe", self.report]
        self.private = private
        if private:
            cmd.append("--private")
        self.child = win["PrivateProcess"](cmd, desktop)
        files.callback(self.child.release)
        deadline = time.monotonic() + 6
        while True:
            try:
                self.initial = self.read()
                break
            except (OSError, ValueError):
                require(time.monotonic() < deadline, "Test fixture did not start")
                time.sleep(.04)
        threads = []
        for field in ("windowA", "windowB", "controlA", "controlB"):
            owner = win["DWORD"]()
            thread = win["window_thread"](self.initial[field], ctypes.byref(owner))
            require(thread and owner.value == self.child.pid and win["desktop_name"](win["thread_desk"](thread)) == desktop,
                    "A test HWND failed process or desktop validation")
            threads.append(thread)
        require(len(set(threads)) == 1, "The fixture must exercise one shared GUI thread")

    def read(self):
        return json.loads(self.report.read_text(encoding="utf-8-sig"))

    def command(self, message, value=0):
        hwnd = self.initial["windowA"]
        owner = win["DWORD"]()
        require(win["window_thread"](hwnd, ctypes.byref(owner)) and owner.value == self.child.pid,
                "The user closed the test window")
        result = ctypes.c_size_t()
        win["check"](win["send_timeout"](hwnd, message, value, 0, 0x22, 1000, ctypes.byref(result)))
        require(result.value == 1, "The test fixture did not acknowledge the command")

    def snapshot(self):
        self.command(Snapshot)
        return self.read()

    def wait_for_digits(self, count, deadline):
        while time.monotonic() < deadline:
            state = self.snapshot()
            if (state["userDigits"] >= count and state["focus"] == self.initial["controlA"] and
                    (self.private or state["active"] == self.initial["windowA"])):
                return state
            time.sleep(.07)
        return None

    def write_private_user(self):
        # This method is unused in live mode. The undisplayed fixture accepts only
        # the next expected digit and routes it only to one of its own two editors.
        require(self.private, "Private-only keyboard routing requested")
        for digit in "1234567890":
            self.command(PrivateDigit, ord(digit))
            time.sleep(.26)


def call(client, tool, arguments=None):
    client.send("tools/call", {"name": tool, "arguments": arguments or {}})
    _, response = client.receive()
    return json.loads(response["content"][0]["text"])


def isolated_during_input(baseline, observations):
    # The form can receive focus while opening or while the user chooses A.
    # Compare the cumulative Windows event counters to the sample before the first AI action.
    counters = ("aiMouseDowns", "aiCaptures", "aiFocusGains")
    return bool(observations) and all(row[k] == baseline[k] for row in observations for k in counters)


def run_test(files, directory, desktop, manifest_version, private):
    client = motion["Connection"](files, directory, desktop)
    require(client.version == manifest_version, "Server version differs from package manifest")
    fixture = Fixture(files, directory, desktop, private)
    info = fixture.initial
    opened = time.monotonic()
    if private:
        fixture.command(StartPrivate)
        worker = files.enter_context(ThreadPoolExecutor(max_workers=1))
        worker.submit(fixture.write_private_user)
    else:
        print("请点击窗口 A，按提示慢慢输入测试数字。两窗会自行关闭。", flush=True)

    a = fixture.wait_for_digits(1, opened + (26 if private else 180))
    if a is None:
        fixture.command(Stop)
        client.tx.close()
        require(fixture.child.finish(4000) == client.child.finish(4000) == 0, "Test processes did not exit")
        return {"outcome": "no-test-input", "windows": info}

    typing_deadline = time.monotonic() + 40
    b = {"pid": fixture.child.pid, "hwnd": info["windowB"]}
    attempts = []
    for index in range(1, 9):
        trigger = fixture.wait_for_digits(index, typing_deadline)
        if trigger is None:
            break
        clicked = call(client, "click", dict(b, x=info["clickX"], y=info["clickY"]))
        require(clicked["delivery"] == "editor-selection", "The click used the mouse button delivery path")
        # On high-DPI displays the text may eventually scroll within this fixed-size edit.
        call(client, "key", dict(b, control=info["controlB"], key="end"))
        typed = call(client, "type", dict(b, control=info["controlB"], text="AI-{:02d} ".format(index)))
        require(typed["delivered"], "The target editor did not acknowledge typing")
        attempts.append(dict(fixture.snapshot(), triggerUserDigits=trigger["userDigits"]))

    call(client, "hide")
    completed = fixture.wait_for_digits(10, typing_deadline)
    last = completed or fixture.snapshot()
    overlap = max(0, attempts[-1]["userDigits"] - a["userDigits"]) if attempts else 0
    focus_preserved = all(s["focus"] == info["controlA"] and s["active"] == a["active"] and
                          s["userFocusLosses"] == 0 for s in attempts + [last])
    foreground_a = None if private else all(s["active"] == info["windowA"] for s in [a] + attempts + [last])
    target_isolated = isolated_during_input(a, attempts + [last])
    target_correct = last["aiCorrect"] and all(s["aiChars"] == i * 6 for i, s in enumerate(attempts, 1))
    distinct_trigger_counts = len({s["triggerUserDigits"] for s in attempts})
    if not focus_preserved or not target_isolated:
        outcome = "focus-or-capture-change-observed"
    elif completed is None or len(attempts) != 8:
        outcome = "test-sequence-incomplete"
    elif not target_correct:
        outcome = "ai-output-mismatch"
    elif distinct_trigger_counts < 4:
        outcome = "insufficient-overlap"
    else:
        outcome = "passed"

    fixture.command(ShowResult, int(outcome == "passed"))
    if private:
        worker.shutdown(wait=True)
    else:
        time.sleep(3)
    fixture.command(Stop)
    require(fixture.child.finish(4000) == 0, "Test windows did not close")
    client.tx.close()
    require(client.child.finish(4000) == 0, "Plugin did not exit after stdin was closed")
    return {"outcome": outcome, "userStart": a, "observations": attempts, "userFinal": last,
            "userSequenceComplete": completed is not None, "overlappingUserDigits": overlap,
            "distinctTriggerDigitCounts": distinct_trigger_counts, "foregroundA": foreground_a,
            "focusPreserved": focus_preserved, "targetIsolated": target_isolated, "targetCorrect": target_correct}


def main():
    if len(sys.argv) == 5 and sys.argv[1] == "--worker":
        _, _, desktop, folder, version = sys.argv
        directory = Path(folder)
        require(desktop.startswith("ManualFocusTest") and
                win["desktop_name"](win["thread_desk"](win["thread_id"]())) == desktop,
                "The test worker requires the private desktop")
        with ExitStack() as files:
            result = run_test(files, directory, desktop, version, True)
        (directory / "observation.json").write_text(json.dumps(result), encoding="utf-8")
        return 0

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--sha256", required=True, help="Already verified SHA-256 of package")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--live", action="store_true", help="Show two nonactivating windows and wait for the user")
    mode.add_argument("--private", action="store_true", help="Use simulated test digits on an undisplayed desktop")
    parser.add_argument("--out", type=Path, help="Save counts and focus observations, without recording user text")
    args = parser.parse_args()
    version, binary, package_sha = verified_binary(args.package, args.sha256)

    with ExitStack() as files:
        if args.private:
            desktop = "ManualFocusTest" + uuid.uuid4().hex
            desk = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, None))
            files.callback(lambda: win["check"](win["close_desk"](desk)))
        else:
            desktop = win["desktop_name"](win["thread_desk"](win["thread_id"]()))
        directory = Path(files.enter_context(tempfile.TemporaryDirectory(prefix="manual-input-focus-")))
        (directory / "IndependentInputMcp.exe").write_bytes(binary)
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([str(compiler), "/nologo", "/target:winexe", "/platform:x64",
                        "/reference:System.Drawing.dll", "/reference:System.Windows.Forms.dll",
                        "/reference:System.Web.Extensions.dll", "/out:" + str(directory / "ManualFocusFixture.exe"),
                        str(ROOT / "ManualFocusFixture.cs")], check=True)
        if args.private:
            with (directory / "stdin").open("w+b") as tx, (directory / "stdout").open("w+b") as rx, (
                    directory / "stderr").open("w+b") as err:
                worker = win["PrivateProcess"]([sys.executable, Path(__file__).resolve(), "--worker", desktop,
                                                 directory, version], desktop, [tx, rx, err])
                try:
                    code = worker.finish(50000)
                finally:
                    worker.release()
                err.seek(0)
                require(code == 0, err.read().decode(errors="replace"))
            result = json.loads((directory / "observation.json").read_text(encoding="utf-8"))
        else:
            result = run_test(files, directory, desktop, version, False)

    result.update(version=version, private=args.private, packageSha256=package_sha,
                  nativeSha256=hashlib.sha256(binary).hexdigest())
    if args.out:
        args.out.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({k: result[k] for k in ("outcome", "private", "version")}))
    return 0 if result["outcome"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
