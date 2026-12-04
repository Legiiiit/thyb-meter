import json
import os
from pathlib import Path
import subprocess

from meter_mcp.client import ROOT


def test_readonly_request_and_framing_crc_noise_exceptions(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    binary = tmp_path / "ThteFrames.exe"
    built = subprocess.run([
        str(compiler), "/nologo", "/platform:x86", "/reference:System.Core.dll",
        "/reference:System.Web.Extensions.dll", f"/out:{binary}",
        str(ROOT / "bridge/ThteTransport.cs"), str(ROOT / "tests/ThteTransportHarness.cs"),
    ], capture_output=True)
    assert built.returncode == 0, built.stdout
    result = subprocess.run([str(binary)], check=True, capture_output=True, text=True)
    assert json.loads(result.stdout)["passed"] == 27
