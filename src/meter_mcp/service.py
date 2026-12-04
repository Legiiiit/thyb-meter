from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import csv
from datetime import datetime, timezone, timedelta
import json
import os
from pathlib import Path
import threading
import time
import uuid

from .client import Bridge, BridgeError, ROOT


def epoch(value: str | int) -> int:
    if isinstance(value, int):
        result = value
    else:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=timezone(timedelta(hours=8)))
        result = int(parsed.timestamp())
    if not 0 <= result <= 2147483647:
        raise ValueError("Date must fit the original application's 32-bit epoch")
    return result


class Service:
    def __init__(self, bridge: Bridge | None = None):
        self.bridge = bridge or Bridge()
        self.pool = ThreadPoolExecutor(max_workers=2, thread_name_prefix="meter-export")
        self.lock = threading.Lock()

    def status(self) -> dict:
        try:
            return {"connected": True, **self.bridge.call("status")}
        except BridgeError as exc:
            return {"connected": False, "data_dir": str(self.bridge.data_dir), "error": str(exc), "operation_id": exc.operation_id}

    def start_job(self, function, **params) -> dict:
        operation_id = uuid.uuid4().hex
        job = {"operation_id": operation_id, "status": "queued", "created_at": datetime.now().astimezone().isoformat()}

        def save():
            target = self.bridge.state_dir / f"op-{operation_id}.json"
            temp = target.with_suffix(".tmp")
            with self.lock:
                temp.write_text(json.dumps(job, ensure_ascii=False, default=str), encoding="utf-8")
                # Windows readers may briefly deny delete sharing. Keep the
                # existing complete JSON visible and retry only the rename.
                for attempt in range(40):
                    try:
                        os.replace(temp, target)
                        return
                    except PermissionError:
                        if attempt == 39:
                            raise
                        time.sleep(0.01)

        save()

        def work():
            job["status"] = "running"
            save()
            try:
                result = function(**params)
                if isinstance(result, dict) and result.get("operation_id") and result.get("status") in {"queued", "running"}:
                    bridge_id = result["operation_id"]
                    job["bridge_operation_id"] = bridge_id
                    save()
                    while result.get("status") in {"queued", "running"}:
                        time.sleep(0.2)
                        result = self.bridge.operation(bridge_id)
                    if result.get("status") == "failed":
                        raise BridgeError(result.get("error", "Bridge operation failed"), bridge_id)
                    if result.get("status") == "unknown":
                        raise BridgeError("Bridge operation has an unknown outcome", bridge_id, uncertain=True)
                    result = result.get("result", result)
                job["result"] = result
                job["status"] = "unknown" if isinstance(result, dict) and result.get("status") == "unknown" else "complete"
            except Exception as exc:
                job["status"] = "failed"
                job["error"] = str(exc)
                if isinstance(exc, BridgeError):
                    job["bridge_operation_id"] = exc.operation_id
                    if exc.uncertain:
                        job["status"] = "unknown"
            job["finished_at"] = datetime.now().astimezone().isoformat()
            save()

        self.pool.submit(work)
        return {"operation_id": operation_id, "status": "queued"}

    def history(self, hardware_id: int, start: str | int, end: str | int, limit: int = 1000, cursor: dict | None = None, channel_ids: list[int] | None = None) -> dict:
        status = self.bridge.call("status")
        hardware = next((h for h in status["hardware"] if h["ID"] == hardware_id), None)
        if hardware is None:
            raise ValueError("Enabled hardware ID not found")
        slot = hardware["record_slot"]
        channels = self.bridge.call("channels", {"hardware_id": hardware_id})
        selected = [c for c in channels if c["RegType"] == 0 and c["RegChannel"] < hardware["HardMaxChannel"] and (not channel_ids or c["ID"] in channel_ids)]
        if channel_ids and len(selected) != len(set(channel_ids)):
            raise ValueError("A requested channel ID is not a measurement channel on this hardware")
        query = {"slot": slot, "start": epoch(start), "end": epoch(end), "limit": limit}
        if cursor:
            query.update(after_day=int(cursor["day"]), after_id=int(cursor["id"]))
        result = self.bridge.db("history", **query)
        for row in result["rows"]:
            values = row["values"]
            row["values"] = {str(c["ID"]): values[c["channel_index"]] if len(values) > c["channel_index"] else None for c in selected}
        result["channels"] = [{"id": c["ID"], "name": c["CSName"], "unit": c["CSUnit"]} for c in selected]
        return result

    def output_path(self, path: str | None, suffix: str) -> Path:
        target = Path(path) if path else ROOT / "exports" / (datetime.now().strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:8] + suffix)
        target = target.resolve()
        if target.exists():
            raise ValueError("Output exists; choose another filename")
        if target.suffix.lower() != suffix:
            raise ValueError(f"Output extension must be {suffix}")
        target.parent.mkdir(parents=True, exist_ok=True)
        return target

    def export_history(self, hardware_id: int, start: str, end: str, format: str = "csv", path: str | None = None, channel_ids: list[int] | None = None) -> dict:
        if format not in {"csv", "xls_legacy"}:
            raise ValueError("format must be csv or xls_legacy")
        target = self.output_path(path, ".csv" if format == "csv" else ".xls")
        part = target.with_suffix(target.suffix + ".part")
        count = 0
        cursor = None
        missing = set()
        try:
            with part.open("x", encoding="utf-8-sig" if format == "csv" else "gb2312", errors="strict", newline="") as stream:
                writer = csv.writer(stream, delimiter="," if format == "csv" else "\t")
                first = True
                while True:
                    page = self.history(hardware_id, start, end, 5000, cursor, channel_ids)
                    if first:
                        if format == "xls_legacy":
                            writer.writerow([f"Hardware {hardware_id}"])
                        headers = [c["name"] + (f" ({c['unit']})" if c["unit"] else "") for c in page["channels"]]
                        writer.writerow(["时间", *[("'" + h if h.startswith(("=", "+", "-", "@", "\t", "\r")) else h) for h in headers]])
                        first = False
                    for row in page["rows"]:
                        writer.writerow([row["time"], *[row["values"].get(str(c["id"])) for c in page["channels"]]])
                        count += 1
                    missing.update(page["missing_files"])
                    cursor = page["next_cursor"]
                    if cursor is None:
                        break
            part.replace(target)
        except Exception:
            if part.exists():
                part.unlink()
            raise
        return {"path": str(target), "rows": count, "format": format, "mime_type": "text/csv" if format == "csv" else "text/tab-separated-values", "missing_files": sorted(missing)}

    def delete_history(self, cutoff: str, dry_run: bool = True) -> dict:
        if not dry_run and self.bridge.call("status")["acquiring"]:
            raise ValueError("Stop acquisition before deleting records")
        backup = self.bridge.state_dir / "backups" / (datetime.now().strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:8] + "-records")
        result = self.bridge.db("delete", start=0, end=epoch(cutoff), dry_run=dry_run, backup_dir=str(backup))
        if not dry_run:
            result["backup"] = str(backup)
        return result

    def coverage(self) -> dict:
        path = ROOT / "coverage.json"
        return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {"status": "coverage report not generated"}
