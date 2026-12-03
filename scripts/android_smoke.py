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


def nodes():
    path = "/sdcard/eratw-window.xml"
    result = adb("shell", "uiautomator", "dump", path, check=False)
    if "dumped to" not in result:
        return []
    xml = adb("exec-out", "cat", path)
    start = xml.find("<?xml")
    end = xml.find("</hierarchy>")
    if start == -1 or end == -1:
        return []
    return list(ET.fromstring(xml[start:end + len("</hierarchy>")]).iter("node"))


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


def play():
    adb("logcat", "-c")
    tap("Play")

    def ready():
        log = adb("logcat", "-d", "-s", "EraTW:I")
        return "Interpreter ready" in log and "Game surface rendered" in log

    wait_for(ready, "interpreter startup and first rendered frame")
    wait_for(lambda: find("OK"), "game input controls")
    if adb("logcat", "-b", "crash", "-d").strip():
        raise RuntimeError("Android crash buffer is not empty after game launch")


def main():
    aapt = sorted(Path(os.environ["ANDROID_HOME"]).glob("build-tools/*/aapt"))[-1]
    metadata = subprocess.check_output([aapt, "dump", "badging", sys.argv[1]], text=True)
    assert f"package: name='{PACKAGE}'" in metadata, "Unexpected Android package ID"
    assert f"launchable-activity: name='{PACKAGE}.MainActivity'" in metadata, "Missing launcher activity"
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
        adb("install", sys.argv[1])
        adb("shell", "mkdir", "-p", "/sdcard/Download")
        adb("push", str(archive), "/sdcard/Download/" + FIXTURE)
        launch()
        tap("Import GitGud ZIP")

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
        adb("shell", "am", "force-stop", PACKAGE)
        launch()
        play()
        print("Installed the signed APK, imported the offline fixture, rendered it, and reopened it after force-stop.")


if __name__ == "__main__":
    main()
