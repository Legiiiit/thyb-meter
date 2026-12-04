from __future__ import annotations

from typing import Literal
from mcp.server.fastmcp import FastMCP
from mcp.types import ToolAnnotations

from .service import Service

service = Service()
mcp = FastMCP("thyb-meter", instructions="控制本机智能仪表在线监控系统V1.07。先调用meter_status，再按数据库ID定位设备与通道。安装和状态检查不会启动采集。写入超时或unknown时先查操作状态，不自动重发。短信及实体打印只在用户明确要求并给出目标时调用。", log_level="WARNING")
READ = ToolAnnotations(readOnlyHint=True, destructiveHint=False, openWorldHint=False)
WRITE = ToolAnnotations(readOnlyHint=False, destructiveHint=False, openWorldHint=False)
DELETE = ToolAnnotations(readOnlyHint=False, destructiveHint=True, openWorldHint=False)
EXTERNAL = ToolAnnotations(readOnlyHint=False, destructiveHint=False, openWorldHint=True)


@mcp.tool(annotations=READ)
def meter_status() -> dict:
    """查询桥接、采集、串口、间隔和硬件状态；不启动任何程序或采集。"""
    return service.status()


@mcp.tool(annotations=WRITE)
def meter_app_control(action: Literal["launch", "close"]) -> dict:
    """通过桥接启动原软件或正常关闭。原版仍运行时需先正常退出它；launch不会启动采集。"""
    return service.bridge.launch() if action == "launch" else service.bridge.call("close")


@mcp.tool(annotations=READ)
def meter_capabilities() -> dict:
    """返回GUI控件到MCP接口的覆盖清单，含原版空处理入口与验收边界。"""
    return service.coverage()


@mcp.tool(annotations=READ)
def meter_drivers() -> list[dict]:
    """列出原程序全部启用驱动及最大通道数。"""
    return service.bridge.call("drivers")


@mcp.tool(annotations=READ)
def meter_hardware_list() -> list[dict]:
    """读取启用硬件，以ID定位，包含当前串口配置。"""
    return service.bridge.call("hardware")


@mcp.tool(annotations=WRITE)
def meter_serial_ports(probe: bool = False) -> list[dict]:
    """列出串口；默认仅枚举。probe=true时尝试打开并立即关闭以检查可用性，需停止采集；不发送数据帧。"""
    return service.bridge.call("ports", {"probe": probe})


@mcp.tool(annotations=WRITE)
def meter_serial_binding(action: Literal["status", "bind", "disable"] = "status", hardware_id: int = 0, port: str = "") -> dict:
    """USB串口自动跟随与拔插恢复。status只读枚举；bind需停止采集并给出硬件ID和当前USB端口；同型号多适配器且无唯一序列号时拒绝猜测。disable取消自动跟随，需停止采集。"""
    return service.bridge.call("serial_binding", {"action": action, "hardware_id": hardware_id, "port": port})


@mcp.tool(annotations=WRITE)
def meter_hardware_save(changes: dict, hardware_id: int = 0) -> dict:
    """添加或编辑硬件并备份配置；需停止采集。ID=0添加。字段HardName,Comport,Baud,Bit,StopBit,CrcBit,Addr,DiverId,HardMaxChannel。"""
    return service.bridge.call("hardware_save", {"hardware_id": hardware_id, "changes": changes})


@mcp.tool(annotations=DELETE)
def meter_hardware_delete(hardware_id: int) -> dict:
    """备份后删除指定硬件与其参数配置，需停止采集。"""
    return service.bridge.call("hardware_delete", {"hardware_id": hardware_id})


@mcp.tool(annotations=DELETE)
def meter_hardware_clear() -> dict:
    """备份后清空所有硬件配置，需停止采集。仅在明确要求清空时使用。"""
    return service.bridge.call("hardware_clear")


@mcp.tool(annotations=READ)
def meter_channels(hardware_id: int = 0) -> list[dict]:
    """读取通道与内部参数。ID=0全部。value仅为新鲜有效值；quality、UpdateTime和错误计数同时返回。"""
    return service.bridge.call("channels", {"hardware_id": hardware_id})


@mcp.tool(annotations=WRITE)
def meter_channel_update(hardware_id: int, parameter_id: int, changes: dict) -> dict:
    """备份并同步内存/数据库。字段CSName,CSUnit,CSDescription,DataPoint,IsUse,MaxValue,MinValue,ALMH,ALML,ods；不会写设备寄存器。"""
    return service.bridge.call("channel_save", {"hardware_id": hardware_id, "parameter_id": parameter_id, "changes": changes})


@mcp.tool(annotations=EXTERNAL)
def meter_parameter_write(hardware_id: int, parameter_id: int, value: float) -> dict:
    """提交驱动支持的设备参数写入；只读测量点拒绝。submitted不等于verified，保留baseline_update供查询读回验证。"""
    return service.bridge.call("parameter_write", {"hardware_id": hardware_id, "parameter_id": parameter_id, "value": value})


@mcp.tool(annotations=READ)
def meter_parameter_write_status(hardware_id: int, parameter_id: int, value: float, baseline_update: int) -> dict:
    """查询原提交值的读回验证状态；unknown时不可认定失败并重复写入。"""
    return service.bridge.call("write_status", {"hardware_id": hardware_id, "parameter_id": parameter_id, "value": value, "baseline_update": baseline_update})


@mcp.tool(annotations=EXTERNAL)
def meter_acquisition(action: Literal["start", "stop"]) -> dict:
    """明确启动或停止采集；启动前检查配置端口存在。关闭MCP连接不会停止采集。"""
    return service.bridge.call("acquisition", {"action": action})


@mcp.tool(annotations=READ)
def meter_settings_get() -> dict:
    """读取保存/采样间隔、语言、仪表尺寸、字体、颜色、量程及曲线设置。"""
    return service.bridge.call("settings")


@mcp.tool(annotations=WRITE)
def meter_settings_update(changes: dict) -> dict:
    """更新meter_settings_get返回的设置键，自动备份并持久化。record_seconds>=1，sample_seconds为0..60。"""
    return service.bridge.call("settings", {"changes": changes})


@mcp.tool(annotations=WRITE)
def meter_view_open(view: Literal["hardware", "trend", "waveform", "meters", "table", "report", "history", "bar", "system", "sms", "chart_settings", "waveform_settings", "add_hardware", "hardware_wizard", "delete_records"]) -> dict:
    """打开原版窗体。sms窗体可能按原版逻辑扫描串口；查看短信配置优先meter_sms_settings_get。"""
    return service.bridge.call("view_open", {"view": view})


@mcp.tool(annotations=WRITE)
def meter_view_action(view: str, action: Literal["zoom_in", "zoom_out", "refresh", "next", "previous", "first", "last", "play", "stop_play", "list_edit", "list_clear", "list_default", "list_save", "close", "fullscreen", "select", "line_color", "query"], parameters: dict | None = None) -> dict:
    """操作原视图。select参数hardware_id/channel_ids；line_color参数channel_index/argb；排序布局也可用ui目录的控件属性。"""
    return service.bridge.call("view_action", {"view": view, "action": action, **(parameters or {})})


@mcp.tool(annotations=READ)
def meter_layout_get() -> list[dict]:
    """读取仪表/波形的持久化显示列表和排序，以硬件及参数ID表示。"""
    return service.bridge.call("layout")


@mcp.tool(annotations=WRITE)
def meter_layout_update(channels: list[dict]) -> list[dict]:
    """备份并保存显示通道顺序。每项包含hardware_id和parameter_id；空列表清空显示列表，不删除测量记录。"""
    return service.bridge.call("layout", {"channels": channels})


@mcp.tool(annotations=READ)
def meter_ui_catalog() -> list[dict]:
    """读取所有已打开原版窗体的控件路径、值、树节点、表格及工具栏。最多返回各表前100行。"""
    return service.bridge.call("ui_catalog")


@mcp.tool(annotations=EXTERNAL)
def meter_ui_action(path: str, action: Literal["invoke", "set", "node", "close"], parameters: dict | None = None) -> dict:
    """对最新ui目录中的路径操作。set参数properties；node参数key/checked/selected。invoke点击原按钮，可能修改数据或发送短信，必须符合用户明确意图。设备参数修改应使用ID业务接口。"""
    return service.bridge.call("ui_action", {"path": path, "action": action, **(parameters or {})})


@mcp.tool(annotations=READ)
def meter_history(hardware_id: int, start: str, end: str, limit: int = 1000, cursor: dict | None = None, channel_ids: list[int] | None = None) -> dict:
    """跨日查询历史。时间为ISO8601，无时区按+08:00；起止均包含；next_cursor用于分页，missing_files明确缺档。"""
    return service.history(hardware_id, start, end, limit, cursor, channel_ids)


@mcp.tool(annotations=WRITE)
def meter_history_export(hardware_id: int, start: str, end: str, format: Literal["csv", "xls_legacy"] = "csv", path: str | None = None, channel_ids: list[int] | None = None) -> dict:
    """异步导出，返回operation_id。xls_legacy为原版GB2312制表文本；CSV为UTF8。文件不覆盖。"""
    return service.start_job(service.export_history, hardware_id=hardware_id, start=start, end=end, format=format, path=path, channel_ids=channel_ids)


@mcp.tool(annotations=DELETE)
def meter_records_delete(cutoff: str, dry_run: bool = True) -> dict:
    """删除截止时间及以前的历史记录。默认预览计数；dry_run=false时异步备份涉及文件并删除，要求采集已停止。"""
    return service.delete_history(cutoff, True) if dry_run else service.start_job(service.delete_history, cutoff=cutoff, dry_run=False)


@mcp.tool(annotations=READ)
def meter_operation(operation_id: str) -> dict:
    """查询持久化操作结果；包含导出文件、失败原因或unknown，不自动重试。"""
    return service.bridge.operation(operation_id)


@mcp.tool(annotations=WRITE)
def meter_serial_monitor(visible: bool | None = None, max_chars: int = 20000) -> dict:
    """读取原版串口收发日志，可显示或隐藏面板；不发送任何探测帧。"""
    return service.bridge.call("serial_monitor", {"max_chars": max_chars, **({"visible": visible} if visible is not None else {})})


@mcp.tool(annotations=WRITE)
def meter_alarms(visible: bool | None = None, acknowledge: bool = False, max_chars: int = 20000) -> dict:
    """读取报警窗体并可确认当前声音报警或切换可见性。"""
    return service.bridge.call("alarms", {"acknowledge": acknowledge, "max_chars": max_chars, **({"visible": visible} if visible is not None else {})})


@mcp.tool(annotations=READ)
def meter_sms_settings_get() -> dict:
    """读取手机号码和短信串口配置，不打开串口或发送短信。"""
    return service.bridge.call("sms_settings")


@mcp.tool(annotations=WRITE)
def meter_sms_settings_update(port: str, phones: list[str]) -> dict:
    """备份并保存短信串口与最多5个号码，不发送测试短信。"""
    return service.bridge.call("sms_settings", {"port": port, "phones": phones})


@mcp.tool(annotations=EXTERNAL)
def meter_sms_test(port: str, phone: str) -> dict:
    """通过原版调制解调器逻辑向明确号码发送测试短信，仅在用户要求发送时使用。返回提交状态，不伪称送达。"""
    return service.start_job(service.bridge.call, command="sms_test", params={"port": port, "phone": phone})


@mcp.tool(annotations=EXTERNAL)
def meter_mobile(enabled: bool) -> dict:
    """启停原版8080手机网页服务；开启后可由局域网访问，不自动修改防火墙或目录权限。"""
    return service.bridge.call("mobile", {"enabled": enabled})


@mcp.tool(annotations=WRITE)
def meter_image_export(path: str | None = None, control: str | None = None) -> dict:
    """导出原窗体或指定控件为PNG，不覆盖已有文件。control来自ui目录。"""
    target = service.output_path(path, ".png")
    return service.bridge.call("screenshot", {"path": str(target), **({"control": control} if control else {})})


@mcp.tool(annotations=EXTERNAL)
def meter_print(printer: str, control: str | None = None) -> dict:
    """向明确指定的已安装打印机提交窗体/表格/曲线控件；仅在用户要求打印时调用。"""
    return service.start_job(service.bridge.call, command="print", params={"printer": printer, **({"control": control} if control else {})})


@mcp.tool(annotations=WRITE)
def meter_backup() -> dict:
    """备份全部bda文件，要求停止采集。"""
    return service.start_job(service.bridge.call, command="backup")


@mcp.tool(annotations=DELETE)
def meter_restore(backup: str) -> dict:
    """恢复指定备份中的bda文件，并先备份当前状态；要求停止采集。"""
    return service.start_job(service.bridge.call, command="restore", params={"backup": backup})
