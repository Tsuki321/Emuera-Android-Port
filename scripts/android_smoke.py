import os
import re
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


PACKAGE = "io.github.tsuki321.eratw"
FIXTURE = "EraTW-CI.zip"
REVISION = "a" * 40


def adb(*args, check=True):
    result = subprocess.run(["adb", *args], capture_output=True, text=True, timeout=45)
    if check and result.returncode:
        raise RuntimeError(f"adb {' '.join(args)} failed: {result.stderr.strip()} {result.stdout.strip()}")
    return result.stdout


def wait_for(probe, description, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = probe()
        if value:
            return value
        time.sleep(1)
    print("Visible labels:", [(n.get("text"), n.get("content-desc"), n.get("enabled")) for n in nodes()
                              if n.get("text") or n.get("content-desc")])
    print(adb("logcat", "-b", "crash", "-d", check=False))
    raise RuntimeError(f"Timed out waiting for {description}")


def hierarchy():
    path = "/sdcard/eratw-window.xml"
    result = adb("shell", "uiautomator", "dump", path, check=False)
    if "dumped to" not in result:
        return None
    xml = adb("exec-out", "cat", path)
    start = xml.find("<?xml")
    end = xml.find("</hierarchy>")
    if start == -1 or end == -1:
        return None
    return ET.fromstring(xml[start:end + len("</hierarchy>")])


def nodes():
    tree = hierarchy()
    return list(tree.iter("node")) if tree is not None else []


def find(label):
    for node in nodes():
        if node.get("enabled") == "false":
            continue
        if label.casefold() in {node.get("text", "").casefold(), node.get("content-desc", "").casefold()}:
            return node.attrib
    return None


def click_node(node):
    x1, y1, x2, y2 = map(int, re.findall(r"\d+", node["bounds"]))
    adb("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))


def tap(label, timeout=60):
    click_node(wait_for(lambda: find(label), label, timeout))


def launch():
    print(adb("shell", "am", "start", "-W", "-n", PACKAGE + "/.MainActivity").strip())


def play(timeout=60, controls="OK"):
    adb("logcat", "-c")
    tap("Play", timeout)

    def ready():
        log = adb("logcat", "-d", "-s", "EraTW:I")
        return "Interpreter ready" in log and "Game surface rendered" in log

    wait_for(ready, "interpreter startup and first rendered frame", timeout)
    wait_for(lambda: find(controls), "game input controls")
    if adb("logcat", "-b", "crash", "-d").strip():
        raise RuntimeError("Android crash buffer is not empty after game launch")


def navigation_bar_hidden():
    displays = adb("shell", "dumpsys", "window", "displays")
    visibility = set(re.findall(r"\btype=navigationBars\b[^\n]*\bvisible=(true|false)\b", displays))
    return visibility == {"false"}


def rotate_to(rotation):
    adb("shell", "wm", "user-rotation", "lock", str(rotation))

    def rotated():
        tree = hierarchy()
        return tree is not None and tree.get("rotation") == str(rotation)

    wait_for(rotated, f"display rotation {rotation}")


def check_display_controls():
    tap("Hide controls")
    wait_for(lambda: find("Show controls"), "collapsed input bar")
    assert find("OK") is None, "Input buttons are visible with the controls hidden"
    wait_for(navigation_bar_hidden, "hidden Android navigation bar")

    rotate_to(1)
    wait_for(lambda: find("Show controls"), "collapsed input bar in landscape")
    wait_for(navigation_bar_hidden, "hidden Android navigation bar in landscape")
    tap("Show controls")
    wait_for(lambda: find("OK"), "restored input bar in landscape")

    rotate_to(0)
    wait_for(lambda: find("OK"), "restored input bar in portrait")
    assert adb("logcat", "-d", "-s", "EraTW:I").count("Interpreter ready") == 1, "Rotation restarted the game"

    tap("Zoom in")
    wait_for(lambda: find("115%"), "zoomed-in indicator")
    tap("Zoom out")
    wait_for(lambda: find("100%"), "reset zoom indicator")

    tap("Toggle text wrap")
    tap("Toggle text wrap")
    wait_for(lambda: find("OK"), "responsive input bar after toggling text wrap")

    tap("Toggle numpad")
    wait_for(lambda: find("0"), "expanded numpad")
    tap("Toggle numpad")
    wait_for(lambda: find("0") is None, "collapsed numpad")

    ok_node = find("OK")
    assert ok_node is not None
    x1, y1, x2, y2 = map(int, re.findall(r"\d+", ok_node["bounds"]))
    adb("shell", "input", "tap", str(max(100, x1 // 2)), str(max(100, y1 // 2)))
    if adb("logcat", "-b", "crash", "-d").strip():
        raise RuntimeError("Android crash buffer is not empty after surface tap")

    tap("Hide controls")
    wait_for(lambda: find("Show controls"), "collapsed controls before reopening the app")
    print("Rotation kept the interpreter running, nav bar controls worked, and the Android three-button navigation bar stayed hidden.")


def main():
    aapt = sorted(Path(os.environ["ANDROID_HOME"]).glob("build-tools/*/aapt"))[-1]
    metadata = subprocess.check_output([aapt, "dump", "badging", sys.argv[1]], text=True)
    assert f"package: name='{PACKAGE}'" in metadata, "Unexpected Android package ID"
    assert f"launchable-activity: name='{PACKAGE}.MainActivity'" in metadata, "Missing launcher activity"
    assert re.search(r"(?m)^application-icon-\d+:'[^']+/era_launcher\.xml'", metadata), "Missing ERA launcher icon"
    with tempfile.TemporaryDirectory() as temp:
        archive = Path(temp) / FIXTURE
        fixture = Path("fixtures/compatibility")
        with ZipFile(archive, "w", ZIP_DEFLATED) as zip_file:
            zip_file.comment = REVISION.encode("ascii")
            for file in sorted(fixture.glob("*/*")):
                zip_file.write(file, "anon-tw-ci/" + file.relative_to(fixture).as_posix())
        adb("shell", "cmd", "connectivity", "airplane-mode", "enable")
        adb("shell", "svc", "wifi", "disable")
        adb("shell", "svc", "data", "disable")
        adb("shell", "cmd", "overlay", "enable-exclusive", "--category", "com.android.internal.systemui.navbar.threebutton")
        adb("shell", "wm", "user-rotation", "lock", "0")
        adb("install", sys.argv[1])
        adb("shell", "mkdir", "-p", "/sdcard/Download")
        adb("push", str(archive), "/sdcard/Download/" + FIXTURE)
        launch()
        import_label = "Import GitGud ZIP"
        prompt_or_import = wait_for(lambda: find("Got it") or find(import_label), "fullscreen hint or launcher")
        if prompt_or_import.get("text", "").casefold() == "got it":
            click_node(prompt_or_import)
        wait_for(navigation_bar_hidden, "hidden Android navigation bar on the launcher")
        tap(import_label)

        def archive_or_drawer():
            return find(FIXTURE) or find("Show roots")

        choice = wait_for(archive_or_drawer, "Android document picker")
        if choice.get("content-desc") == "Show roots":
            click_node(choice)
            tap("Downloads")
            tap(FIXTURE)
        else:
            click_node(choice)
        play()
        check_display_controls()
        adb("shell", "am", "force-stop", PACKAGE)
        launch()
        play(controls="Show controls")
        tap("Show controls")
        wait_for(lambda: find("OK"), "restored input bar after reopening")
        print("Installed the signed APK, imported the offline fixture, rendered it, and reopened it after force-stop.")

    if os.environ.get("ERATW_LIVE_EMULATOR") == "true":
        adb("shell", "pm", "clear", PACKAGE)
        adb("shell", "cmd", "connectivity", "airplane-mode", "disable")
        adb("shell", "svc", "wifi", "enable")
        adb("shell", "svc", "data", "enable")
        launch()
        tap("Download from GitGud")
        play(240)
        summary = adb("shell", "dumpsys", "meminfo", PACKAGE)
        for line in summary.splitlines():
            if "TOTAL PSS:" in line:
                print(line.strip())
        print("EraTW downloaded from GitGud and rendered on the Android emulator.")


if __name__ == "__main__":
    main()
