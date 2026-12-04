"""Observe a human unplug/replug test; never starts/stops acquisition itself."""
import argparse
import asyncio
from datetime import datetime
import json
from pathlib import Path
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from meter_mcp.client import Bridge
from meter_mcp.service import Service


async def verify_mcp():
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client
    async with stdio_client(StdioServerParameters(command=sys.executable, args=[str(ROOT / "run.py")], cwd=str(ROOT))) as (read, write):
        async with ClientSession(read, write) as session:
            await session.initialize()
            names = {t.name for t in (await session.list_tools()).tools}
            result = await session.call_tool("meter_serial_binding", {"action": "status"})
            if result.isError:
                raise RuntimeError(str(result.content))
            return {"tool_count": len(names), "binding_tool_discovered": "meter_serial_binding" in names, "binding_call": json.loads(result.content[0].text)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=int, default=240)
    parser.add_argument("--stable-seconds", type=int, default=60)
    parser.add_argument("--require-port-change", action="store_true", help="Require changing COM numbers in addition to a captured unplug/replug")
    parser.add_argument("--resume", action="store_true", help="Continue the same captured human test after observer timeout")
    args = parser.parse_args()
    bridge = Bridge()
    output = ROOT / "acceptance/usb-hotplug-live.json"
    if args.resume:
        report = json.loads(output.read_text(encoding="utf-8"))
        before = report["before"]
        report.setdefault("observer_timeouts", []).append(report.pop("error", "Observer resumed"))
        report["resumed_at"] = datetime.now().astimezone().isoformat()
    else:
        before = bridge.call("status")
        if not before["acquiring"] or not before["serial_binding"]["binding"]["enabled"]:
            raise RuntimeError("Start the agreed measurement before observing hotplug")
        report = {"before": before, "samples": [], "started_at": datetime.now().astimezone().isoformat()}
    deadline = time.monotonic() + args.seconds
    unplugged = bool(report.get("unplugged_at"))
    stable_since = None
    recovered_epoch = None
    last_summary = None
    while time.monotonic() < deadline:
        status = bridge.call("status")
        channels = bridge.call("channels", {"hardware_id": 1})
        binding = status["serial_binding"]
        good = len(channels) == 8 and all(c["quality"] == "good" and c["value"] is not None for c in channels)
        sample = {"time": datetime.now().astimezone().isoformat(), "acquiring": status["acquiring"], "binding": binding, "serial": status["serial_connections"], "channels": channels}
        report["samples"].append(sample)
        summary = {"state": binding["state"], "port": binding["resolved_port"], "acquiring": status["acquiring"], "eight_fresh": good}
        if summary != last_summary:
            print(json.dumps(summary, ensure_ascii=True), flush=True)
            last_summary = summary
        if binding["state"] == "device_missing" and not status["acquiring"] and binding["resume_requested"]:
            unplugged = True
            report.setdefault("unplugged_at", sample["time"])
        if unplugged and status["acquiring"] and good:
            if stable_since is None:
                stable_since = time.monotonic()
                recovered_epoch = int(time.time())
            if time.monotonic() - stable_since >= args.stable_seconds:
                report["after"] = status
                report["history_after_recovery"] = Service(bridge).history(1, recovered_epoch + 1, int(time.time()), 1000)
                rows = report["history_after_recovery"]["rows"]
                report["port_changed"] = status["hardware"][0]["Comport"] != before["hardware"][0]["Comport"]
                report["tests"] = {"unplug_auto_paused": unplugged, "replug_auto_resumed": True, "eight_channels_fresh_for_%ds" % args.stable_seconds: True, "new_records_nonempty": len(rows)>=max(8,args.stable_seconds-5) and all(len(r["values"]) == 8 and all(v is not None for v in r["values"].values()) for r in rows)}
                if args.require_port_change:
                    report["tests"]["port_changed"] = report["port_changed"]
                report["mcp"] = asyncio.run(verify_mcp())
                report["passed"] = all(report["tests"].values()) and report["mcp"]["binding_tool_discovered"]
                break
        else:
            stable_since = None
        output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        time.sleep(2)
    else:
        report["passed"] = False
        report["error"] = "Timeout waiting for a captured unplug and stable replug; no acquisition command was sent"
    report["finished_at"] = datetime.now().astimezone().isoformat()
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"passed": report["passed"], "tests": report.get("tests"), "report": str(output)}, ensure_ascii=True), flush=True)
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
