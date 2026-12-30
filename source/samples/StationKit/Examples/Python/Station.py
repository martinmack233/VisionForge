"""Windows x64, Python 3.10+. Single consumer, one process per station, raw pixels only."""
import json
import mmap
from pathlib import Path
from queue import Queue, Empty
from subprocess import CREATE_NO_WINDOW, PIPE, Popen
from threading import Thread, Lock
from uuid import uuid4


class Station:
    def __init__(self, root=Path(__file__).resolve().parents[2]):
        folder = Path(root).resolve()
        settings = json.loads((folder / "station.json").read_text(encoding="utf-8-sig"))
        self.timeout = settings["TimeoutMs"] / 1000.0
        self._slot = None
        self._guard = Lock()
        self._answers = Queue()
        self._ready = False
        self._child = Popen([str(folder / "CuttingWorker.exe")], stdin=PIPE, stdout=PIPE,
                            creationflags=CREATE_NO_WINDOW)
        Thread(target=self._read, daemon=True).start()
        try:
            reply = self._command({"Action": "load", "Options": settings})
            if reply["State"] != "WarmingUp":
                raise RuntimeError("Unexpected load handshake")
        except BaseException:
            self.close()
            raise

    def _read(self):
        try:
            for line in self._child.stdout:
                self._answers.put(line)
        finally:
            self._answers.put(None)

    def _command(self, command):
        self._child.stdin.write((json.dumps(command) + "\n").encode("utf-8"))
        self._child.stdin.flush()
        while True:
            try:
                line = self._answers.get(timeout=self.timeout)
            except Empty as exc:
                raise TimeoutError("Station timed out") from exc
            if not line:
                raise RuntimeError("Station closed the pipe")
            reply = json.loads(line)
            if reply.get("Protocol") != "VFStation1" or reply.get("Error"):
                raise RuntimeError(reply.get("Error") or "Protocol mismatch")
            if command["Action"] != "warm" or reply["State"] != "WarmingUp":
                return reply

    def warm(self, pixels, width, height, stride, fmt="Mono8"):
        return self._frame("warm", 0, pixels, width, height, stride, fmt)

    def inspect(self, sequence, pixels, width, height, stride, fmt="Mono8"):
        return self._frame("inspect", sequence, pixels, width, height, stride, fmt)

    def _frame(self, action, seq, pixels, w, h, stride, fmt):
        if not self._guard.acquire(blocking=False):
            raise RuntimeError("Station busy")
        try:
            if (action == "warm") == self._ready:
                raise RuntimeError("Call warm once before inspection")
            data = memoryview(pixels).cast("B")
            if not 0 < w <= 65536 or not 0 < h <= 65536 or not w <= stride <= 1048576 or not 0 < len(data) == stride*h <= (1 << 30):
                raise ValueError("Invalid frame dimensions or length")
            if self._slot is None or len(self._slot) < len(data):
                if self._slot is not None:
                    self._slot.close()
                self._name = "Local\\VFStation-" + uuid4().hex
                self._slot = mmap.mmap(-1, len(data), tagname=self._name)
            self._slot[:len(data)] = data
            reply = self._command(dict(Action=action, Sequence=seq, Mapping=self._name, Width=w,
                                       Height=h, Stride=stride, Format=fmt))
            if reply["State"] != "Ready":
                raise RuntimeError("Station not ready")
            if action == "warm":
                if not reply["WarmUp"]["Stable"]:
                    raise RuntimeError("Unstable warm-up")
                self._ready = True
                return reply["WarmUp"]
            result = reply["Result"]
            if (result["Sequence"], result["Width"], result["Height"]) != (seq, w, h):
                raise RuntimeError("Mismatched frame")
            return result
        except BaseException:
            self.close()
            raise
        finally:
            self._guard.release()

    def close(self):
        self._ready = False
        try:
            if self._child.poll() is None:
                self._child.stdin.close()
                self._child.wait(timeout=2)
        except Exception:
            self._child.kill()
            self._child.wait()
        if self._slot is not None:
            self._slot.close()
            self._slot = None

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()
