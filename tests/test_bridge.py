from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import time
import uuid

import pytest

from meter_mcp.client import Bridge, BridgeError, ROOT
from meter_mcp.service import Service, epoch


@pytest.fixture(scope="module")
def bridge():
    directory = ROOT / "acceptance" / ("sandbox-" + uuid.uuid4().hex[:8])
    directory.mkdir()
    for name in ["Meters.bda", "record.bda", "alert.wav"]:
        shutil.copy2(ROOT.parent / "1.07" / name, directory / name)
    (directory / ".meter-sandbox").write_text("Offline acceptance. No real serial acquisition.")
    bridge = Bridge(directory, directory / "state")
    if os.environ.get("METER_TEST_BINARY"):
        bridge.binary = Path(os.environ["METER_TEST_BINARY"])
    status = bridge.launch()
    assert status["sandbox"] and not status["acquiring"]
    yield bridge
    try:
        bridge.call("acquisition", {"action": "stop"})
        bridge.call("close")
    finally:
        time.sleep(0.8)


def test_original_fingerprint():
    import hashlib
    bridge = Bridge()
    assert hashlib.sha256(bridge.exe.read_bytes()).hexdigest().upper() == bridge.config["original_sha256"]


def test_epoch_requires_legacy_range():
    assert epoch("2026-10-01T08:00:00+08:00") == epoch("2026-10-01T00:00:00Z")
    assert epoch("2026-10-01T08:00:00") == epoch("2026-10-01T08:00:00+08:00")
    with pytest.raises(ValueError):
        epoch("2100-01-01")


def test_disconnected_is_reported_without_launch(tmp_path):
    bridge = Bridge(tmp_path / "absent", tmp_path / "state")
    result = Service(bridge).status()
    assert result["connected"] is False
    assert "not connected" in result["error"]


def test_snapshot_and_missing_values(bridge):
    channels = bridge.call("channels", {"hardware_id": 1})
    assert len(channels) == 8
    assert all(c["value"] is None and c["quality"] == "error" and not c["writable"] for c in channels)
    assert len(bridge.call("drivers")) >= 10
    with pytest.raises(BridgeError, match="Read-only"):
        bridge.call("parameter_write", {"hardware_id": 1, "parameter_id": channels[0]["ID"], "value": 25})
    with pytest.raises(BridgeError, match="sandbox"):
        bridge.call("acquisition", {"action": "start"})


def test_binding_status_and_stop_intent_in_sandbox(bridge):
    binding = bridge.call("serial_binding", {"action": "status"})
    assert binding["status"]["binding"] is None
    assert not bridge.call("status")["serial_binding"]["resume_requested"]
    with pytest.raises(BridgeError, match="sandbox"):
        bridge.call("serial_binding", {"action": "bind", "hardware_id": 1, "port": "COM8"})
    bridge.call("replay", {"hardware_id": 1, "values": list(range(8))})
    # Replay deliberately does not enable the real Start/Stop toolbar; the
    # semantic stop must still clear a replayed running state and resume intent.
    bridge.call("acquisition", {"action": "stop"})
    status = bridge.call("status")
    assert not status["acquiring"] and not status["serial_binding"]["resume_requested"]


def test_usb_remap_persists_only_in_database_copy(bridge):
    import subprocess
    original = bridge.call("hardware")[0]["Comport"]
    try:
        remapped = bridge.call("reconnect_fixture", {"hardware_id": 1, "ports": ["COM199"]})
        assert remapped["status"]["state"] == "ready"
        assert remapped["hardware"][0]["Comport"] == "COM199"
        assert not bridge.call("status")["acquiring"]
        query = subprocess.run([
            r"C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe", "-NoProfile", "-File",
            str(ROOT.parent / "diagnostics/Read-Database.ps1"), "-Database", str(bridge.data_dir / "Meters.bda"),
            "-Query", "SELECT Comport FROM Hard WHERE ID=1",
        ], check=True, capture_output=True, text=True)
        assert json.loads(query.stdout)["Comport"] == "COM199"
        ambiguous = bridge.call("reconnect_fixture", {"hardware_id": 1, "ports": ["COM198", "COM197"]})
        assert ambiguous["status"]["state"] == "ambiguous"
        assert ambiguous["hardware"][0]["Comport"] == "COM199"
        missing = bridge.call("reconnect_fixture", {"hardware_id": 1, "ports": []})
        assert missing["status"]["state"] == "device_missing"
        assert missing["hardware"][0]["Comport"] == "COM199"
        assert list((bridge.state_dir / "backups").glob("*-usb-port-remap/Meters.bda"))
    finally:
        bridge.call("hardware_save", {"hardware_id": 1, "changes": {"Comport": original}})


def test_reconnect_rebuilds_polling_runtime_in_copy(bridge):
    before = bridge.call("status")["serial_binding"]["serial_generation"]
    port = bridge.call("hardware")[0]["Comport"]
    response = bridge.call("reconnect_fixture", {"hardware_id": 1, "ports": [port], "reset_runtime": True})
    assert response["status"]["serial_generation"] == before + 1
    assert response["runtime"]["hard0"] == response["runtime"]["mode0"] == 0
    assert all(length == 0 for length in response["runtime"]["buffer_lengths"])
    assert response["hardware"][0]["m_CurParmnums"] == 0
    assert not bridge.call("status")["acquiring"]


def test_validated_thte_frame_uses_original_decoder_and_rejects_crc(bridge):
    from meter_mcp.client import BridgeError
    raw = [1, 4, 16, 0, 43, 0, 44, 0, 37, 0, 43, 0, 39, 0, 144, 0, 41, 0, 42]
    crc = 0xFFFF
    for byte in raw:
        crc ^= byte
        for _ in range(8):
            crc = (crc >> 1) ^ 0xA001 if crc & 1 else crc >> 1
    raw += [crc & 255, crc >> 8]
    try:
        result = bridge.call("thte_fixture", {"hardware_id": 1, "frame": raw})
        assert [c["value"] for c in result] == [4.3, 4.4, 3.7, 4.3, 3.9, 14.4, 4.1, 4.2]
        assert all(c["quality"] == "good" for c in result)
        corrupted = raw.copy()
        corrupted[4] ^= 1
        with pytest.raises(BridgeError, match="Invalid addressed THTE"):
            bridge.call("thte_fixture", {"hardware_id": 1, "frame": corrupted})
        assert [c["CSValue"] for c in bridge.call("channels", {"hardware_id": 1})] == [c["CSValue"] for c in result]
    finally:
        bridge.call("acquisition", {"action": "stop"})


def test_replay_matches_original_grid_and_error_quality(bridge):
    values = [20.25 + index for index in range(8)]
    channels = bridge.call("replay", {"hardware_id": 1, "values": values})
    assert [c["value"] for c in channels] == values
    bridge.call("view_open", {"view": "hardware"})
    catalog = bridge.call("ui_catalog")
    assert any(form["type"] == "WndList" for form in catalog)
    bad = bridge.call("replay", {"hardware_id": 1, "values": values, "error_count": 10})
    assert all(c["value"] is None and c["quality"] == "error" for c in bad)
    bridge.call("acquisition", {"action": "stop"})


def test_config_roundtrip_quotes_and_validation(bridge):
    channel = bridge.call("channels", {"hardware_id": 1})[0]
    result = bridge.call("channel_save", {"hardware_id": 1, "parameter_id": channel["ID"], "changes": {"CSName": "probe's temperature", "CSUnit": "C"}})
    assert Path(result["backup"]).joinpath("Meters.bda").exists()
    assert bridge.call("channels", {"hardware_id": 1})[0]["CSName"] == "probe's temperature"
    with pytest.raises(BridgeError):
        bridge.call("settings", {"changes": {"record_seconds": 0}})
    assert bridge.call("settings")["record_seconds"] >= 1
    bridge.call("channel_save", {"hardware_id": 1, "parameter_id": channel["ID"], "changes": {"CSName": channel["CSName"], "CSUnit": channel["CSUnit"]}})


def test_request_id_deduplicates_mutation(bridge):
    request_id = uuid.uuid4().hex
    params = {"changes": {"record_seconds": 2}}
    first = bridge.call("settings", params, request_id=request_id)
    before = len(list((bridge.state_dir / "backups").iterdir()))
    second = bridge.call("settings", params, request_id=request_id)
    assert first == second
    assert len(list((bridge.state_dir / "backups").iterdir())) == before
    assert bridge.operation(request_id)["status"] == "complete"
    bridge.call("settings", {"changes": {"record_seconds": 1}})


def test_hardware_add_edit_delete_and_writable_submission(bridge):
    saved = bridge.call("hardware_save", {"changes": {"HardName": "acceptance-device", "Comport": "COM99", "Baud": 9600, "Bit": 8, "StopBit": 1, "CrcBit": 0, "Addr": 2, "DiverId": 1, "HardMaxChannel": 1}})
    hid = saved["hardware"]["ID"]
    assert hid != 1
    channels = bridge.call("channels", {"hardware_id": hid})
    writable = next(c for c in channels if c["writable"])
    value = float(writable["MinValue"] + writable["MaxValue"]) / 2
    response = bridge.call("parameter_write", {"hardware_id": hid, "parameter_id": writable["ID"], "value": value, "simulate": True})
    assert response["status"] == "submitted"
    check = bridge.call("write_status", {"hardware_id": hid, "parameter_id": writable["ID"], "value": value, "baseline_update": response["baseline_update"]})
    assert check["status"] != "verified"
    bridge.call("hardware_save", {"hardware_id": hid, "changes": {"HardName": "acceptance-renamed"}})
    bridge.call("hardware_delete", {"hardware_id": hid})
    assert all(h["ID"] != hid for h in bridge.call("hardware"))


def test_display_order_persists_and_restores(bridge):
    before = bridge.call("layout")
    ids = [c["ID"] for c in bridge.call("channels", {"hardware_id": 1})]
    reverse = [{"hardware_id": 1, "parameter_id": cid} for cid in reversed(ids)]
    assert [r["parameter_id"] for r in bridge.call("layout", {"channels": reverse})] == list(reversed(ids))
    bridge.call("layout", {"channels": [{"hardware_id": r["hardware_id"], "parameter_id": r["parameter_id"]} for r in before]})


def test_cross_day_pagination_export_delete_restore(bridge):
    service = Service(bridge)
    start = epoch("2026-10-01T00:00:00Z")
    rows = [{"timestamp": start, "values": "1|2|3|4|5|6|7|8"}, {"timestamp": start + 1, "values": ""}, {"timestamp": start + 86400, "values": "9|10|11|12|13|14|15|16"}]
    bridge.db("fixture", rows=rows)
    first = service.history(1, start, start + 86400, 1)
    assert len(first["rows"]) == 1 and first["next_cursor"]
    second = service.history(1, start, start + 86400, 1, first["next_cursor"])
    assert second["rows"][0]["quality"] == "missing"
    assert all(v is None for v in second["rows"][0]["values"].values())
    third = service.history(1, start, start + 86400, 1, second["next_cursor"])
    assert third["rows"][0]["timestamp"] == start + 86400 and third["next_cursor"] is None
    exported = service.export_history(1, "2026-10-01T00:00:00Z", "2026-10-02T00:00:00Z", "csv", str(bridge.data_dir / "history.csv"))
    assert exported["rows"] == 3 and Path(exported["path"]).read_bytes().startswith(b"\xef\xbb\xbf")
    legacy = service.export_history(1, "2026-10-01T00:00:00Z", "2026-10-02T00:00:00Z", "xls_legacy", str(bridge.data_dir / "history.xls"))
    assert legacy["mime_type"] == "text/tab-separated-values"
    backup = bridge.call("backup")["backup"]
    preview = service.delete_history("2026-10-01T00:00:01Z", True)
    assert sum(f["count"] for f in preview["files"]) == 2
    service.delete_history("2026-10-01T00:00:01Z", False)
    assert len(service.history(1, start, start + 86400)["rows"]) == 1
    bridge.call("restore", {"backup": backup})
    assert len(service.history(1, start, start + 86400)["rows"]) == 3


@pytest.mark.parametrize("view", ["hardware", "trend", "waveform", "meters", "table", "report", "history", "bar", "system", "sms", "chart_settings", "waveform_settings", "add_hardware", "hardware_wizard", "delete_records"])
def test_original_views_open_and_catalog(bridge, view):
    response = bridge.call("view_open", {"view": view})
    assert response["form"]
    catalog = bridge.call("ui_catalog")
    assert any(c["type"] == response["type"] for c in catalog)
    bridge.call("view_action", {"view": view, "action": "close"})


def test_images_alarm_sms_and_invalid_external_targets(bridge):
    bridge.call("view_open", {"view": "meters"})
    image = bridge.data_dir / "meters.png"
    bridge.call("screenshot", {"path": str(image), "control": "MainMeter"})
    assert image.read_bytes().startswith(b"\x89PNG")
    assert "text" in bridge.call("alarms", {"visible": True, "acknowledge": True})
    assert "text" in bridge.call("serial_monitor", {"visible": True})
    before = bridge.call("sms_settings")
    bridge.call("sms_settings", {"port": "COM99", "phones": ["123456789"]})
    assert bridge.call("sms_settings")["phones"][0] == "123456789"
    bridge.call("sms_settings", {"port": before["port"] or "COM99", "phones": before["phones"]})
    with pytest.raises(BridgeError, match="sandbox"):
        bridge.call("sms_test", {"port": "COM99", "phone": "123456789"})
    with pytest.raises(BridgeError, match="printer"):
        bridge.call("print", {"printer": "nonexistent-acceptance-printer"})
    with pytest.raises(BridgeError, match="sandbox"):
        bridge.call("mobile", {"enabled": True})


def test_mcp_stdio_handshake_and_lifetime(bridge):
    import asyncio
    import os
    import sys
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client

    async def run():
        params = StdioServerParameters(command=sys.executable, args=[str(ROOT / "run.py")], env={**os.environ, "METER_DATA_DIR": str(bridge.data_dir), "METER_STATE_DIR": str(bridge.state_dir)})
        async with stdio_client(params) as (read, write):
            async with ClientSession(read, write) as session:
                initialized = await session.initialize()
                tools = await session.list_tools()
                names = {tool.name for tool in tools.tools}
                assert len(names) >= 35
                assert {"meter_status", "meter_channels", "meter_parameter_write", "meter_history", "meter_restore", "meter_serial_binding"} <= names
                result = await session.call_tool("meter_status", {})
                assert not result.isError
                assert json.loads(result.content[0].text)["connected"] is True
                invalid = await session.call_tool("meter_settings_update", {"changes": {"record_seconds": 0}})
                assert invalid.isError
                (ROOT / "acceptance" / "mcp-protocol.json").write_text(json.dumps({"protocol_version": initialized.protocolVersion, "tools": sorted(names), "status_call": "passed", "invalid_setting": "rejected"}, indent=2), encoding="utf-8")
        assert bridge.call("status")["pid"] > 0

    asyncio.run(run())


def test_transmitted_timeout_is_unknown_and_not_retried(tmp_path):
    import threading
    import win32file
    import win32pipe
    bridge = Bridge(tmp_path / "no-host", tmp_path / "state")
    pipe = win32pipe.CreateNamedPipe(bridge.pipe, win32pipe.PIPE_ACCESS_DUPLEX, win32pipe.PIPE_TYPE_BYTE | win32pipe.PIPE_WAIT, 1, 4096, 4096, 0, None)
    received = []

    def slow_server():
        try:
            win32pipe.ConnectNamedPipe(pipe, None)
            received.append(win32file.ReadFile(pipe, 4096)[1])
            time.sleep(0.4)
        finally:
            win32file.CloseHandle(pipe)

    thread = threading.Thread(target=slow_server)
    thread.start()
    with pytest.raises(BridgeError) as error:
        bridge.call("parameter_write", {"value": 1}, timeout=0.1)
    thread.join()
    assert error.value.uncertain and error.value.operation_id
    assert error.value.operation_id in str(error.value)
    assert len(received) == 1


def walk(node):
    yield node
    for child in node.get("children", []):
        yield from walk(child)


def test_grid_values_and_view_actions(bridge):
    values = [20.25 + i for i in range(8)]
    bridge.call("replay", {"hardware_id": 1, "values": values})
    bridge.call("view_open", {"view": "hardware"})
    bridge.call("ui_action", {"path": "WndList/panel2/TabControl", "action": "set", "properties": {"SelectedIndex": 1}})
    catalog = bridge.call("ui_catalog")
    grid = next(node for form in catalog for node in walk(form) if node["type"] == "DataGridView" and node["row_count"] == 8)
    assert [float(row[3]) for row in grid["rows"]] == values
    bridge.call("view_open", {"view": "meters"})
    for action in ["zoom_in", "zoom_out", "first", "last", "next", "previous", "play", "stop_play"]:
        bridge.call("view_action", {"view": "meters", "action": action})
    bridge.call("screenshot", {"path": str(bridge.data_dir / "replayed-values.png"), "control": "MainMeter"})
    bridge.call("acquisition", {"action": "stop"})
    ids = [c["ID"] for c in bridge.call("channels", {"hardware_id": 1})]
    for view in ["trend", "waveform", "history"]:
        for action in ["zoom_in", "zoom_out", "refresh"]:
            bridge.call("view_action", {"view": view, "action": action})
    bridge.call("view_action", {"view": "trend", "action": "select", "hardware_id": 1, "channel_ids": ids[:2]})
    bridge.call("view_action", {"view": "history", "action": "query", "hardware_id": 1, "start": "2026-10-01T08:00:00+08:00", "end": "2026-10-02T08:00:00+08:00"})
    bridge.call("view_action", {"view": "meters", "action": "fullscreen"})
    bridge.call("view_action", {"view": "meters", "action": "fullscreen"})


def test_settings_languages_and_toolstrip_fallback(bridge):
    original = bridge.call("settings")
    for language in [2, 1, 0]:
        assert bridge.call("settings", {"changes": {"language": language}})["language"] == language
    bridge.call("ui_action", {"path": "MainFrame/mMenu/DataViewMenu/TrendMenuItem", "action": "invoke"})
    assert any(form["type"] == "TrendChart" for form in bridge.call("ui_catalog"))
    bridge.call("settings", {"changes": {"language": original["language"]}})
    assert isinstance(bridge.call("ports"), list)
