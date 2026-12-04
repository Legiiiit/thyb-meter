"""Inventory original event handlers, retaining empty/unwired actions as such."""
import ast
from collections import Counter
import json
from pathlib import Path
import re

root = Path(__file__).resolve().parents[1]
source = root.parent / "decompiled" / "ThybMeterManager" / "ThybMeterManager"
main_map = {
    "AddHardMenuItem_Click": "meter_hardware_save", "ToolAddHard_Click": "meter_hardware_save",
    "ManagerHardMenuItem_Click": "meter_view_open", "ToolManagerHard_Click": "meter_view_open",
    "HardGuideMenuItem_Click": "meter_view_open", "ToolGuide_Click": "meter_view_open",
    "ClearHard_Click": "meter_hardware_clear", "ToolStart_Click": "meter_acquisition", "StartMenuItem_Click": "meter_acquisition",
    "ToolStop_Click": "meter_acquisition", "StopMenuItem_Click": "meter_acquisition",
    "SysSetMenuItem_Click": "meter_settings_update", "DataRestoreMenuItem_Click": "meter_records_delete",
    "ComMenuItem_Click": "meter_serial_monitor", "SetAlrmMenuItem_Click": "meter_alarms",
    "AlarmSetMenuItem_Click": "meter_sms_settings_get / meter_sms_test", "启动WebToolStripMenuItem_Click": "meter_mobile",
    "ChinesMenuItem_Click": "meter_settings_update", "Bg5MenuItem_Click": "meter_settings_update", "englishToolStripMenuItem_Click": "meter_settings_update",
    "F5Button_Click": "meter_view_action", "HistoryReportMenuItem_Click": "meter_view_open", "HistoryChartMenuItem_Click": "meter_view_open",
    "TrendMenuItem_Click": "meter_view_open", "MeterMenuItem_Click": "meter_view_open", "ToolConfig_Click": "meter_view_open",
    "ToolHistoryReport_Click": "meter_view_open", "ToolTrend_Click": "meter_view_open", "ToolMeter_Click": "meter_view_open",
    "ToolPrintReport_Click": "meter_view_open(bar)", "ToolPrintGrid_Click": "meter_view_open(table)",
}


def body(text, name):
    matches = list(re.finditer(r"\bvoid\s+" + re.escape(name) + r"\([^)]*\)\s*\{", text))
    if not matches:
        return None
    bodies = []
    for match in matches:
        offset = match.end()
        depth = 1
        index = offset
        while index < len(text) and depth:
            depth += (text[index] == "{") - (text[index] == "}")
            index += 1
        bodies.append(text[offset:index-1].strip())
    return next((code for code in bodies if code), "")


records = []
for path in sorted(source.glob("*.cs")):
    text = path.read_text(encoding="utf-8-sig")
    labels = dict(re.findall(r'this\.(\w+)\.Text = "([^"\n]*)";', text))
    events = re.findall(r'this\.(\w+)\.(Click|MouseUp|CellEndEdit|SelectedIndexChanged|CheckedChanged|AfterSelect|DoubleClick|DragDrop) \+= [^;]*?\((\w+)\);', text)
    events += re.findall(r'^\s*(\w+\[[^\]]+\])\.(MouseDown|MouseUp|MouseWheel|DragEnter|DragDrop)\s*\+=\s*(\w+);', text, re.M)
    for control, event, handler in events:
        code = body(text, handler)
        status = "original_empty" if code == "" else "mapped"
        if path.stem == "MainFrame":
            tool = main_map.get(handler, "meter_ui_action")
        elif path.stem in {"WndList", "AddHard"}:
            tool = "meter_channel_update / meter_parameter_write" if control == "GridViewParm" else "meter_serial_ports" if "CheckHard" in control else "meter_hardware_save / meter_hardware_delete / meter_ui_action"
        elif path.stem in {"SetChart", "ToolConfigSet", "WndSet", "SizeWnd", "MeterSize"}:
            tool = "meter_settings_update / meter_ui_action"
        elif path.stem == "ClearDataWnd":
            tool = "meter_records_delete"
        elif path.stem == "AlarmSet":
            tool = "meter_sms_test" if control == "button1" else "meter_sms_settings_update"
        else:
            tool = "meter_history_export" if "Export" in control else "meter_print" if "Print" in control else "meter_view_action / meter_ui_action"
        records.append({"form": path.stem, "control": control, "label": labels.get(control, ""), "event": event, "handler": handler, "interface": tool if status == "mapped" else None, "status": status, "validation": "window and API tested; see acceptance report for individual action coverage" if status == "mapped" else "original handler has no behavior"})
    for control, label in labels.items():
        if (control.endswith("Button") or control in {"StartButton", "ToolHistoryChart", "ExitMenuItem"}) and not any(e[0] == control for e in events):
            records.append({"form": path.stem, "control": control, "label": label, "status": "original_unwired", "interface": None})
counts = dict(Counter(row["status"] for row in records))
report = {"version": "1.0.0", "source_executable_sha256": json.loads((root / "settings.json").read_text())["original_sha256"], "summary": counts, "notes": ["Mappings are not a claim that every external action was physically executed.", "Current THTE driver has only eight read-only measurements.", "SMS modem delivery and physical printing require explicit requested targets; not sent during acceptance.", "Original xls is GB2312 tab-separated text.", "Original empty and unwired handlers are listed separately."], "controls": records}
(root / "coverage.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
lines = ["# GUI 功能覆盖表", "", "逐控件映射来自匹配原 EXE 的反编译代码。mapped 表示接口覆盖；具体实测范围见 acceptance/验收报告.md。original_empty / original_unwired 为原版本身没有实际处理逻辑的入口。", "", "| 窗体 | 控件 | 原处理器 | MCP | 状态 |", "|---|---|---|---|---|"]
for r in records:
    lines.append("| " + " | ".join(str(r.get(k, "") or "").replace("|", "/") for k in ["form", "control", "handler", "interface", "status"]) + " |")
(root / "功能覆盖表.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
print(json.dumps(counts))
