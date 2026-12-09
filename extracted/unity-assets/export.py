"""Export both AssetRipper 2.0.0 views through its local HTTP interface."""

from pathlib import Path
from queue import Queue, Empty
import re
import subprocess
import sys
from threading import Thread
from urllib.parse import urlencode
from urllib.request import Request, urlopen


def main():
    executable, game, output, work = map(Path, sys.argv[1:])
    output.mkdir()
    addresses = Queue()
    server_log = (work / "server.log").open("w", encoding="utf-8")
    process = subprocess.Popen(
        [
            str(executable),
            "--headless",
            "--port", "0",
            "--log-path", str(work / "asset-ripper.log"),
        ],
        cwd=work,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    )

    def capture():
        for line in process.stdout:
            server_log.write(line)
            server_log.flush()
            match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", line)
            if match:
                addresses.put(match[1])
        addresses.put(None)

    reader = Thread(target=capture, daemon=True)
    reader.start()
    try:
        try:
            address = addresses.get(timeout=60)
        except Empty:
            raise RuntimeError("AssetRipper did not start within 60 seconds") from None
        if address is None:
            raise RuntimeError("AssetRipper exited before starting; see server.log")

        def post(endpoint, path):
            request = Request(
                address + endpoint,
                data=urlencode({"Path": str(path), "CreateSubfolder": "false"}).encode(),
            )
            with urlopen(request, timeout=3600) as response:
                response.read()
            if process.poll() is not None:
                raise RuntimeError("AssetRipper exited during export")

        print("Loading the game in AssetRipper...", flush=True)
        post("/LoadFolder", game)
        for endpoint, folder in [
            ("/Export/PrimaryContent", "primary-content"),
            ("/Export/UnityProject", "unity-project"),
        ]:
            print(f"Exporting {folder}...", flush=True)
            post(endpoint, output / folder)

        for folder in [
            output / "primary-content/Assets",
            output / "unity-project/ExportedProject/Assets",
        ]:
            if not folder.is_dir() or not any(folder.iterdir()):
                raise RuntimeError(f"Missing or empty export: {folder}")
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
        reader.join(timeout=5)
        server_log.close()


if __name__ == "__main__":
    main()
