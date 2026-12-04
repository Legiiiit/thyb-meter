from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
import uuid

import pywintypes
import win32con
import win32file
import win32pipe

ROOT = Path(__file__).resolve().parents[2]


class BridgeError(RuntimeError):
    def __init__(self, message: str, operation_id: str | None = None, *, uncertain: bool = False):
        super().__init__(message + (f" [operation_id={operation_id}]" if operation_id else ""))
        self.operation_id = operation_id
        self.uncertain = uncertain


class Bridge:
    def __init__(self, data_dir: str | Path | None = None, state_dir: str | Path | None = None):
        self.config = json.loads((ROOT / "settings.json").read_text(encoding="utf-8-sig"))
        self.data_dir = Path(data_dir or os.environ.get("METER_DATA_DIR") or ROOT / self.config["data_dir"]).resolve()
        self.exe = (ROOT / self.config["original_exe"]).resolve()
        self.state_dir = Path(state_dir or os.environ.get("METER_STATE_DIR") or ROOT / "state").resolve()
        self.state_dir.mkdir(parents=True, exist_ok=True)
        self.sandbox = (self.data_dir / ".meter-sandbox").is_file()
        self.binary = ROOT / "bridge" / "bin" / "MeterBridge.exe"
        key = hashlib.sha256(str(self.data_dir).rstrip("\\").lower().encode()).hexdigest()[:24]
        self.pipe = rf"\\.\pipe\thyb-meter-{key}"

    def call(self, command: str, params: dict | None = None, *, request_id: str | None = None, timeout: float = 15) -> object:
        """Never retry a transmitted request. An unknown outcome retains its operation ID."""
        request_id = request_id or uuid.uuid4().hex
        handle = None
        transmitted = False
        try:
            win32pipe.WaitNamedPipe(self.pipe, int(min(timeout, 2) * 1000))
            handle = win32file.CreateFile(self.pipe, win32con.GENERIC_READ | win32con.GENERIC_WRITE, 0, None, win32con.OPEN_EXISTING, 0, None)
            message = json.dumps({"request_id": request_id, "command": command, "params": params or {}}, ensure_ascii=False, allow_nan=False).encode() + b"\n"
            if len(message) > 1024 * 1024:
                raise ValueError("Request exceeds 1 MiB")
            transmitted = True
            win32file.WriteFile(handle, message)
            deadline = time.monotonic() + timeout
            chunks = bytearray()
            while time.monotonic() < deadline:
                available = win32pipe.PeekNamedPipe(handle, 0)[1]
                if available:
                    chunks.extend(win32file.ReadFile(handle, min(available, 65536))[1])
                    if len(chunks) > 64 * 1024 * 1024:
                        raise BridgeError("Response exceeds 64 MiB", request_id)
                    if chunks.endswith(b"\n"):
                        response = json.loads(chunks)
                        if response["status"] == "failed":
                            raise BridgeError(response["error"], request_id)
                        return response["result"] if response["status"] == "complete" else response
                else:
                    time.sleep(0.025)
            raise BridgeError("Outcome unknown after timeout; use meter_operation with the operation ID before taking further action", request_id, uncertain=True)
        except pywintypes.error as exc:
            detail = "Outcome unknown; query operation before any resubmission" if transmitted else "Bridge is not connected; use meter_app_control(action='launch')"
            raise BridgeError(f"{detail}: Windows error {exc.winerror}", request_id if transmitted else None, uncertain=transmitted) from exc
        finally:
            if handle is not None:
                win32file.CloseHandle(handle)

    def launch(self) -> dict:
        try:
            return self.call("status", timeout=2)
        except BridgeError as exc:
            if exc.operation_id:
                raise
        actual = hashlib.sha256(self.exe.read_bytes()).hexdigest().upper()
        if actual != self.config["original_sha256"]:
            raise BridgeError("Original executable fingerprint changed; compatibility must be checked before launching")
        command = [str(self.binary), "--data-dir", str(self.data_dir), "--state-dir", str(self.state_dir), "--exe", str(self.exe), "--sandbox", str(self.sandbox).lower()]
        log = self.state_dir / "launcher.log"
        with log.open("ab") as output:
            process = subprocess.Popen(command, cwd=self.data_dir, stdin=subprocess.DEVNULL, stdout=output, stderr=output, creationflags=subprocess.CREATE_NO_WINDOW)
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            if process.poll() is not None:
                raise BridgeError(f"Host exited with code {process.returncode}; see {log}")
            try:
                return self.call("status", timeout=0.25)
            except BridgeError as exc:
                if exc.operation_id:
                    raise
                time.sleep(0.1)
        raise BridgeError(f"Host did not become ready; see {log}")

    def db(self, action: str, **params) -> dict:
        request = {"data_dir": str(self.data_dir), "action": action, **params}
        try:
            result = subprocess.run([str(self.binary), "--db"], input=json.dumps(request, ensure_ascii=False, allow_nan=False).encode(), capture_output=True, timeout=120, creationflags=subprocess.CREATE_NO_WINDOW)
        except subprocess.TimeoutExpired as exc:
            raise BridgeError("Database worker timed out; inspect backup and affected records before further deletion", uncertain=action == "delete" and not params.get("dry_run", True)) from exc
        if result.returncode:
            raise BridgeError(result.stderr.decode("utf-8-sig", errors="replace").strip())
        return json.loads(result.stdout.decode("utf-8-sig"))

    def operation(self, operation_id: str) -> dict:
        if not operation_id or not all(c in "0123456789abcdef-" for c in operation_id.lower()):
            raise ValueError("Invalid operation ID")
        path = self.state_dir / f"op-{operation_id}.json"
        if path.exists():
            # Allow the host to atomically replace a journal while it is read.
            handle = win32file.CreateFile(str(path), win32con.GENERIC_READ, win32con.FILE_SHARE_READ | win32con.FILE_SHARE_WRITE | win32con.FILE_SHARE_DELETE, None, win32con.OPEN_EXISTING, 0, None)
            try:
                size = win32file.GetFileSize(handle)
                raw = win32file.ReadFile(handle, size)[1] if size else b"{}"
                return json.loads(raw.decode("utf-8-sig"))
            finally:
                win32file.CloseHandle(handle)
        return {"operation_id": operation_id, "status": "unknown", "message": "No durable completion record; do not assume failure or resubmit a write"}
