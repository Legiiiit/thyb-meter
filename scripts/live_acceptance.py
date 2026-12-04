"""Explicitly requested real acquisition acceptance. Never writes device parameters."""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import sys
import time

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src"))
from meter_mcp.client import Bridge
from meter_mcp.service import Service

parser = argparse.ArgumentParser()
parser.add_argument("--seconds", type=int, default=65)
parser.add_argument("--restore-running", action="store_true")
args = parser.parse_args()
bridge = Bridge()
service = Service(bridge)
before = bridge.call("status")
start = int(time.time())
report = {"started_at": datetime.now().astimezone().isoformat(), "before": before, "tests": {}, "samples": []}
report_path = root / "acceptance" / "live-hardware.json"
try:
    if before["sandbox"]:
        raise RuntimeError("Real acceptance cannot run on a sandbox")
    hardware = next(h for h in before["hardware"] if h["ID"] == 1)
    if hardware["DiverId"] != 14 or hardware["HardMaxChannel"] != 8:
        raise RuntimeError("Configured target is not the agreed eight-channel THTE")
    if before["settings"]["record_seconds"] != 1:
        raise RuntimeError("Expected existing one-second record interval")
    if not before["acquiring"]:
        bridge.call("acquisition", {"action": "start"})
    bridge.call("view_open", {"view": "hardware"})
    bridge.call("ui_action", {"path": "WndList/panel2/TabControl", "action": "set", "properties": {"SelectedIndex": 1}})
    for index in range(max(10, args.seconds)):
        time.sleep(1)
        if index % 10 == 3:
            channels = bridge.call("channels", {"hardware_id": 1})
            report["samples"].append({"time": datetime.now().astimezone().isoformat(), "channels": channels})
            print(json.dumps({"elapsed_seconds": index + 1, "quality": [c["quality"] for c in channels], "values": [c["value"] for c in channels]}), flush=True)
    end = int(time.time())
    report["tests"]["eight_channels_fresh"] = len(report["samples"]) >= 2 and all(len(sample["channels"]) == 8 and all(c["quality"] == "good" and c["value"] is not None for c in sample["channels"]) for sample in report["samples"])
    page = service.history(1, start + 1, end, 1000)
    rows = page["rows"]
    deltas = [b["timestamp"] - a["timestamp"] for a, b in zip(rows, rows[1:])]
    report["records"] = {"count": len(rows), "deltas": deltas, "first": rows[0] if rows else None, "last": rows[-1] if rows else None}
    report["tests"]["one_second_records"] = len(rows) >= max(8, args.seconds - 5) and bool(deltas) and all(delta == 1 for delta in deltas)
    report["tests"]["record_values_valid"] = bool(rows) and all(len(row["values"]) == 8 and all(v is not None for v in row["values"].values()) for row in rows)

    def walk(node):
        yield node
        for child in node.get("children", []):
            yield from walk(child)

    channels = bridge.call("channels", {"hardware_id": 1})
    catalog = bridge.call("ui_catalog")
    grid = next(node for form in catalog for node in walk(form) if node["type"] == "DataGridView" and node["row_count"] == 8)
    shown = [float(row[3]) for row in grid["rows"]]
    report["gui_comparison"] = {"gui_values": shown, "mcp_values": [c["value"] for c in channels], "tolerance": 0.2}
    report["tests"]["gui_matches_mcp"] = all(c["value"] is not None and abs(value - c["value"]) <= 0.2 for value, c in zip(shown, channels))
    bridge.call("view_open", {"view": "meters"})
    bridge.call("screenshot", {"path": str(root / "acceptance" / "live-meters.png"), "control": "MainMeter"})
    report["after"] = bridge.call("status")
    report["passed"] = all(report["tests"].values())
except Exception as exc:
    report["passed"] = False
    report["error"] = str(exc)
finally:
    if not before["acquiring"] and not args.restore_running:
        try:
            bridge.call("acquisition", {"action": "stop"})
        except Exception as exc:
            report["restore_error"] = str(exc)
    report["finished_at"] = datetime.now().astimezone().isoformat()
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"passed": report["passed"], "tests": report["tests"], "report": str(report_path)}, ensure_ascii=True), flush=True)
raise SystemExit(0 if report["passed"] else 1)
