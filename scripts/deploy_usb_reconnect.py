"""Explicit local deployment: normal shutdown, backed-up binary swap, restore sampling.

Never used by MCP initialization or ordinary status checks.
"""
from datetime import datetime
import json
from pathlib import Path
import shutil
import sys

import win32api
import win32con
import win32event

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from meter_mcp.client import Bridge


def close_host(bridge):
    status = bridge.call("status")
    process = win32api.OpenProcess(win32con.SYNCHRONIZE, False, status["pid"])
    try:
        bridge.call("acquisition", {"action": "stop"})
        bridge.call("close")
        if win32event.WaitForSingleObject(process, 15000) != win32event.WAIT_OBJECT_0:
            raise RuntimeError("Host did not close normally; binary was not replaced")
    finally:
        process.Close()


def main():
    bridge = Bridge()
    before = bridge.call("status")
    if before["sandbox"]:
        raise RuntimeError("Deployment target must be the production host")
    target = next(h for h in before["hardware"] if h["ID"] == 1)
    if target["DiverId"] != 14 or target["HardMaxChannel"] != 8:
        raise RuntimeError("Target is not the expected eight-channel THTE")
    candidate = ROOT / "bridge/bin/MeterBridge.next.exe"
    if not candidate.is_file():
        raise RuntimeError("Build and verify the candidate before deployment")
    backup = ROOT / "state/backups" / (datetime.now().strftime("%Y%m%d-%H%M%S") + "-usb-reconnect-deploy")
    backup.mkdir(parents=True)
    shutil.copy2(bridge.binary, backup / "MeterBridge.exe")
    shutil.copy2(bridge.data_dir / "Meters.bda", backup / "Meters.bda")
    binding_path = bridge.state_dir / "serial-binding.json"
    had_binding = binding_path.exists()
    if had_binding:
        shutil.copy2(binding_path, backup / "serial-binding.json")
    report = {"before": before, "backup": str(backup), "physical_hotplug": "pending"}
    (backup / "before.json").write_text(json.dumps(before, ensure_ascii=False, indent=2), encoding="utf-8")
    swapped = False
    try:
        close_host(bridge)
        shutil.copy2(candidate, bridge.binary)
        swapped = True
        launched = bridge.launch()
        if launched["version"] != "1.2.0":
            raise RuntimeError("Unexpected deployed host version")
        devices = bridge.call("serial_binding", {"action": "status"})["devices"]
        candidates = [d for d in devices if d["vendor_product"] == "VID_1A86&PID_7523"]
        if len(candidates) != 1:
            raise RuntimeError("Expected exactly one present CH340 adapter; not guessing a port")
        report["binding"] = bridge.call("serial_binding", {"action": "bind", "hardware_id": 1, "port": candidates[0]["port"]})
        if before["acquiring"]:
            bridge.call("acquisition", {"action": "start"})
        report["after"] = bridge.call("status")
        report["deployed"] = True
    except Exception as error:
        report["error"] = str(error)
        if swapped:
            try:
                status = bridge.call("status")
                close_host(bridge)
            except Exception as close_error:
                report["rollback_close_error"] = str(close_error)
            try:
                shutil.copy2(backup / "MeterBridge.exe", bridge.binary)
                shutil.copy2(backup / "Meters.bda", bridge.data_dir / "Meters.bda")
                if had_binding:
                    shutil.copy2(backup / "serial-binding.json", binding_path)
                elif binding_path.exists():
                    binding_path.unlink()
                bridge.launch()
                if before["acquiring"]:
                    bridge.call("acquisition", {"action": "start"})
                report["rolled_back"] = True
            except Exception as rollback_error:
                report["rollback_error"] = str(rollback_error)
        raise
    finally:
        report["finished_at"] = datetime.now().astimezone().isoformat()
        (ROOT / "acceptance/usb-reconnect-deployment.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=True, indent=2))


if __name__ == "__main__":
    main()
