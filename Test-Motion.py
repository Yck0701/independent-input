"""Measure packaged move RTT and actual overlay HWND positions on an undisplayed desktop."""
import argparse
from contextlib import ExitStack
import ctypes
from ctypes import wintypes
import hashlib
import json
import math
import os
from pathlib import Path
from queue import Queue
import runpy
import sys
import tempfile
import threading
import time
import uuid
import zipfile


ROOT = Path(__file__).resolve().parent
test = runpy.run_path(str(ROOT / "Test-Plugin.py"))
win = test["win"]
require = test["require"]
native = win["native"]
user = win["user"]
get_rect = native(user, "GetWindowRect", wintypes.BOOL, wintypes.HWND, ctypes.POINTER(wintypes.RECT))
place = native(user, "SetWindowPos", wintypes.BOOL, wintypes.HWND, wintypes.HWND,
               ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.UINT)
clock = time.perf_counter_ns


def metrics(samples):
    ordered = sorted(samples)
    return {"count": len(ordered),
            **{label: round(ordered[math.ceil(len(ordered) * p) - 1], 3)
               for label, p in (("p50Ms", .5), ("p95Ms", .95), ("maxMs", 1)) if ordered}}


def steady_stream(client, root, hwnd, steps_per_leg):
    """Measure retargeting lag over two seconds of repeated 220px traversals."""
    anchor = origin(hwnd)  # caller has settled at the left endpoint (20, 88)
    samples = []
    ready, done = threading.Event(), threading.Event()

    def observe():
        set_dpi = native(user, "SetThreadDpiAwarenessContext", wintypes.HANDLE, wintypes.HANDLE)
        win["check"](set_dpi(-4))
        ready.set()
        while not done.is_set():
            samples.append((clock(), origin(hwnd)))
            time.sleep(.002)

    observer = threading.Thread(target=observe)
    observer.start()
    requests = []
    try:
        require(ready.wait(2), "HWND sampler could not start")
        first = clock()
        for i in range(1, 241):
            due = first + i * 1_000_000_000 // 120
            wait = (due - clock()) / 1e9
            if wait > 0:
                time.sleep(wait)
            period = steps_per_leg * 2
            phase = i % period
            dx = round(220 * min(phase, period - phase) / steps_per_leg)
            sent = client.move(root, (20 + dx, 88))
            arrived, _ = client.receive()
            requests.append((sent, arrived, anchor[0] + dx))
        deadline = clock() + 1_000_000_000
        while origin(hwnd) != anchor and clock() < deadline:
            time.sleep(.002)
        settled = clock()
        require(origin(hwnd) == anchor, "Stream ended with an incorrect overlay origin")
    finally:
        done.set()
        observer.join(2)
    require(not observer.is_alive() and samples, "Position sampler did not finish")
    index = 0
    errors = []
    updates = []
    previous = anchor
    for moment, location in samples:
        if not requests[0][0] <= moment <= requests[-1][1]:
            continue
        while index + 1 < len(requests) and requests[index + 1][0] <= moment:
            index += 1
        errors.append(abs(location[0] - requests[index][2]))
        if location != previous:
            updates.append(moment)
            previous = location
    require(errors and updates, "The observer missed the tracking interval")
    errors.sort()
    return {"requestedHz": 120, "stepsPerLeg": steps_per_leg, "meanStepPx": round(220 / steps_per_leg, 2),
            "requests": len(requests), "spanMs": round((requests[-1][1] - first) / 1e6, 2),
            "rtt": metrics([(ack - start) / 1e6 for start, ack, _ in requests]),
            "sentIntervals": metrics([(b[0] - a[0]) / 1e6 for a, b in zip(requests, requests[1:])]),
            "visiblePositionChanges": len(updates),
            "positionIntervals": metrics([(b - a) / 1e6 for a, b in zip(updates, updates[1:])]),
            "lagToLastCommandPx": {"p50": errors[math.ceil(len(errors) * .50) - 1],
                                   "p95": errors[math.ceil(len(errors) * .95) - 1], "max": errors[-1]},
            "endSettleAfterReplyMs": round((settled - requests[-1][1]) / 1e6, 2),
            "finalWindowOrigin": anchor}


class Connection:
    """Read replies continuously, so the benchmark's position sampler does not time the RPC."""
    def __init__(self, files, directory, desktop):
        read_in, write_in = os.pipe()
        read_out, write_out = os.pipe()
        source = files.enter_context(os.fdopen(read_in, "rb", buffering=0))
        self.tx = files.enter_context(os.fdopen(write_in, "wb", buffering=0))
        rx = files.enter_context(os.fdopen(read_out, "rb"))
        sink = files.enter_context(os.fdopen(write_out, "wb", buffering=0))
        err = files.enter_context((directory / "mcp.stderr").open("w+b"))
        self.child = win["PrivateProcess"]([directory / "IndependentInputMcp.exe"], desktop, [source, sink, err])
        files.callback(self.child.release)
        source.close()
        sink.close()
        self.replies = Queue()
        self.seq = 0

        def consume():
            for line in rx:
                arrival = clock()
                self.replies.put((arrival, json.loads(line)))

        threading.Thread(target=consume, daemon=True).start()
        self.send("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                 "clientInfo": {"name": "motion-benchmark", "version": "1"}})
        self.version = self.receive()[1]["serverInfo"]["version"]
        self.tx.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n')

    def send(self, method, params):
        self.seq += 1
        data = json.dumps({"jsonrpc": "2.0", "id": self.seq, "method": method, "params": params}).encode() + b"\n"
        started = clock()
        self.tx.write(data)
        return started

    def receive(self, expected_id=None):
        arrival, response = self.replies.get(timeout=8)
        require(response.get("id") == (self.seq if expected_id is None else expected_id)
                and "result" in response, repr(response))
        result = response["result"]
        require(not result.get("isError"), repr(result))
        return arrival, result

    def move(self, root, point):
        return self.send("tools/call", {"name": "move", "arguments": dict(root, x=point[0], y=point[1])})


def origin(hwnd):
    rect = wintypes.RECT()
    win["check"](get_rect(hwnd, ctypes.byref(rect)))
    return rect.left, rect.top


def find_overlay(desk, pid):
    found = []

    @win["EnumProc"]
    def find(hwnd, unused):
        owner = wintypes.DWORD()
        win["window_thread"](hwnd, ctypes.byref(owner))
        if owner.value == pid and test["is_visible"](hwnd):
            caption = ctypes.create_unicode_buffer(64)
            win["get_title"](hwnd, caption, len(caption))
            if caption.value == "AI cursor":
                found.append(hwnd)
        return True

    win["check"](test["enum_desktop_windows"](desk, find, 0))
    require(len(found) == 1, "Expected exactly one visible AI cursor on private desktop")
    return found[0]


def hide_while_moving(client, root, hwnd, desk, left_origin):
    client.move(root, (20, 88))
    client.receive()
    deadline = clock() + 1_000_000_000
    while origin(hwnd) != left_origin and clock() < deadline:
        time.sleep(.002)
    require(origin(hwnd) == left_origin, "Could not establish the starting position for hide")
    client.move(root, (240, 88))
    client.receive()
    time.sleep(.020)
    before = origin(hwnd)
    client.send("tools/call", {"name": "hide", "arguments": {}})
    _, result = client.receive()
    require(json.loads(result["content"][0]["text"])["visible"] is False, "Hide did not acknowledge the change")
    deadline = clock() + 400_000_000
    while clock() < deadline:
        require(not test["is_visible"](hwnd), "An overlay became visible again after hide")
        time.sleep(.004)
    require(not any(pid == client.child.pid and visible for pid, _, visible in test["overlays"](desk)),
            "Hide left a visible overlay on the private desktop")
    return {"observedHiddenForMs": 400, "relativeXBeforeHide": before[0] - left_origin[0]}


def sample_move(client, root, hwnd, start, end):
    anchor = origin(hwnd)
    expected = tuple(a + e - s for a, e, s in zip(anchor, end, start))
    changes = [(0, anchor)]
    times = []
    started = client.move(root, end)
    stop = started + 2_500_000_000
    while clock() < stop:
        point = origin(hwnd)
        at = clock()
        times.append((at - started) / 1e6)
        if point != changes[-1][1]:
            changes.append((times[-1], point))
        if point == expected:
            break
        time.sleep(.002)
    require(changes[-1][1] == expected, "Cursor did not reach the expected HWND position")
    ack, result = client.receive()
    payload = json.loads(result["content"][0]["text"])
    require((payload["x"], payload["y"]) == end, "Move acknowledged a different destination")
    # Intermediate updates are observed HWND positions, not physical scanout frames.
    updates = [t for t, _ in changes[1:]]
    ack_ms = (ack - started) / 1e6
    return {"startClient": start, "endClient": end, "startWindowOrigin": anchor,
            "expectedWindowOrigin": expected, "finalWindowOrigin": changes[-1][1], "rttMs": round(ack_ms, 3),
            "firstPositionChangeMs": round(updates[0], 3), "arrivalMs": round(updates[-1], 3),
            "intermediatePositions": len(updates) - 1,
            "intermediateBeforeReply": sum(t < ack_ms for t in updates[:-1]),
            "positionIntervals": metrics([b - a for a, b in zip(updates, updates[1:])]),
            "samplingIntervals": metrics([b - a for a, b in zip(times, times[1:])])}


def launch_fixture(files, desktop, report):
    fixture = win["PrivateProcess"]([test["FIXTURE"], report, "--slow-pointer"], desktop)
    files.callback(fixture.release)
    data = test["fixture_info"](report)
    root = {"pid": fixture.pid, "hwnd": data["hwnd"]}
    owner = wintypes.DWORD()
    tid = win["window_thread"](root["hwnd"], ctypes.byref(owner))
    require(owner.value == fixture.pid and win["desktop_name"](win["thread_desk"](tid)) == desktop,
            "Fixture must belong to the undisplayed test desktop")
    win["check"](place(root["hwnd"], None, 100, 100, 0, 0, 0x1 | 0x4 | 0x10))
    return data, root


def busy_stream(client, desk, root, data, report, latest_only):
    """Generate 13 hover intents while the target blocks the first move for 750 ms."""
    start = (20, 88)
    client.move(root, start)
    client.receive()
    hwnd = find_overlay(desk, client.child.pid)
    anchor = origin(hwnd)
    points = [(232 - i * 16, data["searchY"] + 11) for i in range(13)]
    end = tuple(a + e - s for a, e, s in zip(anchor, points[-1], start))
    intents, requests, acks = [], [], []

    def submit(index):
        sent = client.move(root, points[index])
        requests.append((client.seq, index, sent))

    def read_reply():
        request_id, index, _ = requests[len(acks)]
        at, result = client.receive(request_id)
        payload = json.loads(result["content"][0]["text"])
        require((payload["x"], payload["y"]) == points[index], "Unexpected acknowledged endpoint")
        acks.append(at)

    first_final = None
    first = clock()
    deadline = first + 4_000_000_000
    while clock() < deadline:
        now = clock()
        index = len(intents)
        if index < len(points) and now >= first + index * 25_000_000:
            intents.append(now)
            if index == 0 or not latest_only:
                submit(index)
        while not client.replies.empty():
            read_reply()
            if latest_only and len(acks) == 1:
                require(len(intents) == len(points), "Slow hover ended before the input burst")
                submit(len(intents) - 1)
        current = origin(hwnd)
        sampled = clock()
        if len(intents) == len(points) and current == end and first_final is None:
            first_final = sampled
        if first_final is not None and len(acks) == len(requests):
            break
        time.sleep(.002)
    require(first_final is not None and len(acks) == len(requests), "Timed out waiting for the final move")
    require(intents[-1] < acks[0], "Last intent did not precede the first response")
    state = test["fixture_info"](report)
    delivered = state["searchMoves"] - data["searchMoves"]
    require(state["firstMoveMs"] >= 650 and
            (state["firstSearchHoverX"], state["firstSearchHoverY"]) == points[0],
            "The target did not run the slow handler on the first point")
    require(delivered == len(requests), "Target handler count does not match submitted moves")
    require((state["searchDowns"], state["searchUps"]) == (0, 0), "Unexpected target click")

    def ms(ticks):
        return round(ticks / 1e6, 3)

    return {"intentCount": len(intents), "intentIntervalMs": 25, "targetFirstHandlerMs": state["firstMoveMs"],
            "targetSearchMoveCount": delivered, "firstMoveAcknowledgedMs": ms(acks[0] - first),
            "lastIntentMs": ms(intents[-1] - first),
            "lastIntentToFinalVisibleMs": ms(first_final - intents[-1]),
            "lastIntentToFinalAckMs": ms(acks[-1] - intents[-1]),
            "lastSubmitToFinalVisibleMs": ms(first_final - requests[-1][2]),
            "lastSubmitToFinalAckMs": ms(acks[-1] - requests[-1][2]),
            "expectedFinalOverlayOrigin": end, "observedFinalOverlayOrigin": current,
            "moves": [{"id": rpc_id, "intentIndex": index, "clientPoint": points[index],
                       "sentMs": ms(sent - first), "replyMs": ms(ack - first)}
                      for (rpc_id, index, sent), ack in zip(requests, acks)]}


def worker(desktop, folder, busy):
    desk = win["thread_desk"](win["thread_id"]())
    require(win["desktop_name"](desk) == desktop and desktop.startswith("CursorMotionTest"), "Private desktop required")
    set_dpi = native(user, "SetThreadDpiAwarenessContext", wintypes.HANDLE, wintypes.HANDLE)
    win["check"](set_dpi(-4))
    with ExitStack() as files:
        if busy:
            client = Connection(files, folder, desktop)
            cases = {}
            for name in ("everyHover", "latestPendingHover"):
                with ExitStack() as targets:
                    report = folder / (name + ".json")
                    data, root = launch_fixture(targets, desktop, report)
                    cases[name] = busy_stream(client, desk, root, data, report, name == "latestPendingHover")
            # An agent that already identified its destination can use the normal one-move path.
            # Keep the target and final point identical to the live-retarget cases.
            with ExitStack() as targets:
                report = folder / "known-endpoint.json"
                data, root = launch_fixture(targets, desktop, report)
                start, end = (20, 88), (40, data["searchY"] + 11)
                client.move(root, start)
                client.receive()
                hwnd = find_overlay(desk, client.child.pid)
                trace = sample_move(client, root, hwnd, start, end)
                state = test["fixture_info"](report)
                require(state["searchMoves"] == 1 and state["firstMoveMs"] >= 650 and
                        (state["firstSearchHoverX"], state["firstSearchHoverY"]) == end and
                        state["searchDowns"] == state["searchUps"] == 0,
                        "Expected one hover at the known endpoint and no click")
                cases["knownEndpoint"] = dict(trace, targetSearchMoveCount=state["searchMoves"],
                                              targetHandlerMs=state["firstMoveMs"])
            client.tx.close()
            require(client.child.finish(5000) == 0, "MCP did not finish cleanly")
            return {"version": client.version, "coordinateSource": "GetWindowRect on undisplayed desktop",
                    "deliveryCountSource": "fixture WM_MOUSEMOVE search-area handler counter",
                    "requestSource": "same native stdio session; new delayed fixture for each policy",
                    "requestedSampleMs": 2, **cases}
        report = folder / "fixture.json"
        data, root = launch_fixture(files, desktop, report)
        client = Connection(files, folder, desktop)
        left, right = (20, 88), (240, 88)
        client.move(root, left)
        client.receive()
        time.sleep(.3)
        hwnd = find_overlay(desk, client.child.pid)
        # First search-area message incurs a deliberate 750ms delay in the fixture.
        slow_end = (240, data["searchY"] + 11)
        slow = sample_move(client, root, hwnd, left, slow_end)
        observed = test["fixture_info"](report)
        require(observed["firstMoveMs"] >= 650 and
                (observed["firstSearchHoverX"], observed["firstSearchHoverY"]) == slow_end,
                "Fixture did not handle the slow hover at its endpoint")
        slow["targetHandlerMs"] = observed["firstMoveMs"]
        client.move(root, left)
        client.receive()
        time.sleep(.3)
        position = left
        traces = []
        for i in range(10):
            destination = right if i % 2 == 0 else left
            traces.append(sample_move(client, root, hwnd, position, destination))
            position = destination
        stream = steady_stream(client, root, hwnd, steps_per_leg=60)
        fast_stream = steady_stream(client, root, hwnd, steps_per_leg=15)
        hot_rtt = []
        for i in range(220):
            started = client.move(root, (20 + i % 210, 90))
            ack, _ = client.receive()
            if i >= 20:
                hot_rtt.append((ack - started) / 1e6)
        hidden = hide_while_moving(client, root, hwnd, desk, tuple(traces[0]["startWindowOrigin"]))
        client.tx.close()
        require(client.child.finish(5000) == 0, "MCP did not finish cleanly")
        return {"version": client.version, "coordinateSource": "GetWindowRect on undisplayed desktop",
                "requestSource": "persistent local stdio; sequential replies", "requestedSampleMs": 2,
                "fastSteadyRtt": metrics(hot_rtt), "longMoves": traces, "slowMove": slow, "tracking": stream,
                "fastTracking": fast_stream, "hideWhileMoving": hidden}


def main():
    if len(sys.argv) == 4 and sys.argv[1] in ("--worker", "--busy-worker"):
        directory = Path(sys.argv[3])
        result = worker(sys.argv[2], directory, sys.argv[1] == "--busy-worker")
        (directory / "result.json").write_text(json.dumps(result), encoding="utf-8")
        return
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path, help="Windows MCP server ZIP to measure")
    parser.add_argument("--out", type=Path)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--check-smooth", action="store_true",
                       help="Require observed intermediate positions with both a fast and a blocked target")
    modes.add_argument("--busy-stream", action="store_true",
                       help="Compare queued hover calls with client-side latest-only pending hover on a busy target")
    args = parser.parse_args()
    desktop = "CursorMotionTest" + uuid.uuid4().hex
    desk = win["check"](win["create_desk"](desktop, None, None, 0, 0x01ff, None))
    try:
        with tempfile.TemporaryDirectory(prefix="cursor-motion-") as tmp:
            folder = Path(tmp)
            with zipfile.ZipFile(args.package) as archive:
                binary = archive.read("native/IndependentInputMcp.exe")
                manifest = json.loads(archive.read("manifest.json"))
            (folder / "IndependentInputMcp.exe").write_bytes(binary)
            with (folder / "in").open("w+b") as tx, (folder / "out").open("w+b") as rx, (folder / "err").open("w+b") as err:
                worker_mode = "--busy-worker" if args.busy_stream else "--worker"
                proc = win["PrivateProcess"]([sys.executable, Path(__file__).resolve(), worker_mode, desktop, folder],
                                             desktop, [tx, rx, err])
                try:
                    status = proc.finish(60000)
                finally:
                    proc.release()
                err.seek(0)
                require(status == 0, err.read().decode(errors="replace"))
            result = json.loads((folder / "result.json").read_text(encoding="utf-8"))
            require(result["version"] == manifest["version"], "ZIP and MCP versions differ")
            result.update(zipSha256=hashlib.sha256(args.package.read_bytes()).hexdigest(),
                          nativeSha256=hashlib.sha256(binary).hexdigest())
        content = json.dumps(result, indent=2)
        if args.out:
            args.out.write_text(content + "\n", encoding="utf-8")
        print(content)
        if args.check_smooth:
            require(min(t["intermediatePositions"] for t in result["longMoves"]) >= 2,
                    "A long move jumped to the endpoint without two observed intermediate positions")
            require(result["slowMove"]["intermediateBeforeReply"] >= 2,
                    "The cursor failed to progress during a slow target's hover")
            tracking = result["fastTracking"]
            require(tracking["lagToLastCommandPx"]["p95"] <= math.ceil(tracking["meanStepPx"]) * 2,
                    "High-rate input accumulated more than two requested steps of tracking lag")
    finally:
        win["check"](win["close_desk"](desk))


if __name__ == "__main__":
    main()
