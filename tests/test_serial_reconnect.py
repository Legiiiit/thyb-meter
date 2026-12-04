import json
import os
from pathlib import Path
import subprocess

from meter_mcp.client import ROOT


def test_hotplug_policy_without_touching_serial_ports(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    executable = tmp_path / "ReconnectPolicy.exe"
    subprocess.run([
        str(compiler), "/nologo", "/platform:x86", "/reference:System.Core.dll",
        "/reference:System.Web.Extensions.dll", f"/out:{executable}",
        str(ROOT / "bridge/SerialReconnect.cs"), str(ROOT / "tests/SerialReconnectHarness.cs"),
    ], check=True, capture_output=True)
    result = subprocess.run([str(executable)], check=True, capture_output=True, text=True)
    assert json.loads(result.stdout)["passed"] >= 18


def test_setupapi_inventory_is_read_only_and_excludes_bluetooth(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    executable = tmp_path / "Inventory.exe"
    subprocess.run([
        str(compiler), "/nologo", "/platform:x86", "/reference:System.Core.dll",
        "/reference:System.Web.Extensions.dll", f"/out:{executable}",
        str(ROOT / "bridge/SerialReconnect.cs"), str(ROOT / "tests/SerialReconnectHarness.cs"),
    ], check=True, capture_output=True)
    result = subprocess.run([str(executable), "inventory"], check=True, capture_output=True, text=True)
    devices = json.loads(result.stdout)
    assert all(d["instance_id"].upper().startswith("USB\\") for d in devices)
    assert all(d["vendor_product"].startswith("VID_") and d["port"].startswith("COM") for d in devices)
