"""Read-only real-hardware observation. Does not launch or restart acquisition."""
import argparse
from datetime import datetime
import json
from pathlib import Path
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from meter_mcp.client import Bridge
from meter_mcp.service import Service


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=int, default=600)
    args = parser.parse_args()
    bridge = Bridge()
    time.sleep(3)
    before = bridge.call("status")
    if not before["acquiring"] or before.get("serial_transport", {}).get("mode") != "thte_persistent":
        raise RuntimeError("Expected already-running persistent THTE acquisition")
    report = {"before": before, "started_at": datetime.now().astimezone().isoformat(), "samples": []}
    target = ROOT / "acceptance/recurrence-20261026-1758/persistent-live.json"
    started = time.monotonic()
    epoch_start = int(time.time())
    previous_minute = -1
    while time.monotonic() - started < args.seconds:
        status = bridge.call("status")
        channels = bridge.call("channels", {"hardware_id": 1})
        sample = {"time": datetime.now().astimezone().isoformat(), "status": status, "channels": channels}
        report["samples"].append(sample)
        minute = int((time.monotonic() - started) / 60)
        if minute != previous_minute:
            transport = status.get("serial_transport") or {}
            print(json.dumps({"elapsed_s": round(time.monotonic()-started), "eight_fresh": len(channels)==8 and all(c["quality"]=="good" for c in channels), "transport": transport, "generation": status["serial_binding"]["serial_generation"]}, ensure_ascii=True), flush=True)
            previous_minute = minute
        target.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        time.sleep(5)
    after = bridge.call("status")
    rows = Service(bridge).history(1, epoch_start+1, int(time.time()), 1000)["rows"]
    report["history"] = {"rows": len(rows), "missing_values": sum(v is None for r in rows for v in r["values"].values()), "first": rows[0] if rows else None, "last": rows[-1] if rows else None, "timestamp_deltas": [b["timestamp"]-a["timestamp"] for a,b in zip(rows,rows[1:])]}
    report["after"] = after
    report["tests"] = {
        "ten_minutes_observed": time.monotonic()-started>=args.seconds,
        "all_samples_eight_fresh": all(len(s["channels"])==8 and all(c["quality"]=="good" and c["value"] is not None for c in s["channels"]) for s in report["samples"]),
        "same_host_no_restarts": all(s["status"]["pid"]==before["pid"] and s["status"]["serial_binding"]["serial_generation"]==before["serial_binding"]["serial_generation"] for s in report["samples"]),
        "single_open_no_transport_errors": all(s["status"].get("serial_transport") is not None and s["status"]["serial_transport"]["open_count"]==1 and s["status"]["serial_transport"]["timeouts"]==0 and s["status"]["serial_transport"]["crc_errors"]==0 for s in report["samples"]),
        "history_values_valid": len(rows)>=args.seconds-10 and all(len(r["values"])==8 and all(v is not None for v in r["values"].values()) for r in rows),
    }
    bridge.call("view_open", {"view": "hardware"})
    bridge.call("ui_action", {"path": "WndList/panel2/TabControl", "action": "set", "properties": {"SelectedIndex": 1}})
    time.sleep(1.2)
    def walk(node):
        yield node
        for child in node.get("children", []):
            yield from walk(child)
    catalog = bridge.call("ui_catalog")
    grid = next(n for form in catalog for n in walk(form) if n["type"]=="DataGridView" and n["row_count"]==8)
    shown = [float(r[3]) for r in grid["rows"]]
    current = bridge.call("channels", {"hardware_id": 1})
    report["gui"] = {"shown": shown, "mcp": [c["value"] for c in current]}
    report["tests"]["gui_matches_mcp"] = all(c["value"] is not None and abs(v-c["value"])<=0.2 for v,c in zip(shown,current))
    bridge.call("view_open", {"view": "meters"})
    report["finished_at"] = datetime.now().astimezone().isoformat()
    report["passed"] = all(report["tests"].values())
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"passed": report["passed"], "tests": report["tests"], "history": report["history"], "report": str(target)}, ensure_ascii=True), flush=True)
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
