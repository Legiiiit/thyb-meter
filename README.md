# 巡检仪 MCP · ThybMeterManager V1.07

本项目通过独立 x86 宿主加载原 EXE，复用原 WinForms 窗体、仪表驱动和采集逻辑。原 EXE 不修改，正式运行沿用相邻 `1.07` 目录的数据。

## 启动和接入

1. 初次安装：执行 `install.ps1`。已有 Python 3.12 时可传 `-Python <路径>`。脚本创建独立环境、安装锁定依赖、编译宿主，并注册本机 Codex 的 `thyb-meter` MCP。
2. 正常关闭原软件后，双击 `启动巡检仪桥接.lnk` 或执行 `launch.ps1`。不能让原版和桥接版同时操作同一数据目录。
3. 在 Codex 使用 `meter_status` 查看状态；明确要求采集时才调用 `meter_acquisition(action="start")`。安装、MCP 启动和状态检查均不会启动采集。
4. 如果当前聊天未刷新工具列表，可新建聊天或重新连接 MCP。配置使用官方支持的 `[mcp_servers.thyb-meter]` stdio 表。

`diagnose.ps1` 只读输出桥接状态、当前串口与原 EXE 指纹。`uninstall.ps1` 只移除本 MCP 注册，保留程序、原始数据、备份及正在运行的采集。要恢复旧启动方式，先正常退出桥接窗口，再直接运行原 EXE。

## USB 端口自动跟随与 THTE 持续连接（宿主 1.2.0）

已为当前 Hard0（ID 1）的 CH340 适配器配置自动跟随，设置独立保存在 `state/serial-binding.json`。使用“启动巡检仪桥接.lnk”或桌面“巡检仪（自动重连）.lnk”启动；原 EXE 自身不具备此功能。

- 启动和运行中每 2 秒枚举当前存在的 USB 串口，按绑定的 VID/PID 和可用的唯一序列号识别设备，端口变化时备份并同时更新数据库及内存。蓝牙串口不参加匹配。
- 采集中拔出 USB 会暂停采集；重新识别适配器后恢复此前明确启动的采集，失败时每 10 秒重试。瞬间拔插但 COM 号不变时，通信持续失败也会重新打开串口。
- 每次恢复完整重建串口对象、清空接收缓冲并重置硬件/参数轮询位置，避免沿用被拔出句柄的状态；等待有效响应显示“等待仪表响应”。`serial_generation` 记录重建次数供诊断。
- 对单台 THTE 八通道只读配置，使用专用持续连接：保持一个串口句柄、每次只发送一个 FC04 读请求，按地址、功能码、长度和 CRC 校验完整响应；接收后仍调用原版解码、GUI、报警和记录逻辑。关闭原版串口轮询计时器，避免原版在每轮采集中关开串口。采样间隔为至少 1 秒，`sample_seconds>1` 时跟随该间隔。
- `meter_status.serial_transport` 显示请求、响应、超时、CRC 拒绝次数、串口打开次数和最近响应。该路径仅适用于单台且参数映射符合原 THTE 驱动的只读八通道配置；其他驱动仍使用原版轮询，不将其视为已解决通信问题。
- 手动点击“停止采集”或调用 MCP 停止会取消待恢复状态；关闭程序后重新启动也不会擅自开始采集。安装、工具连接和状态查询均不启动采集。
- 当前 CH340 不报告唯一序列号，因此仅在同 VID/PID 的适配器只有一只时自动跟随。多只同型号适配器同时连接会暂停并提示歧义；换为具有唯一序列号的适配器后，可重新绑定该身份。
- 自动恢复仅支持只读测量驱动；当前 THTE 八通道满足此条件。使用可写驱动前应停止采集并禁用自动绑定。发现未决设备写入时暂停自动恢复，不重发写操作。
- `meter_status.serial_binding` 提供绑定、解析端口、待恢复意图、错误及状态；`meter_serial_binding(action="status")` 只读枚举。绑定使用 `meter_serial_binding(action="bind",hardware_id=1,port="当前USB端口")`，禁用使用 `action="disable"`，修改前须手动停止采集。
- 当前聊天的 MCP 工具列表未刷新时，可运行 `.venv/Scripts/python.exe manage.py call --name serial_binding --params '{"action":"status"}'` 查询。新工具在 MCP 重新加载后出现。

USB 枚举采用 Windows [SetupAPI 的 DIGCF_PRESENT](https://learn.microsoft.com/en-us/windows/desktop/api/setupapi/nf-setupapi-setupdigetclassdevsw)，不修改系统 COM 号分配、驱动或注册表。

## 日常操作示例

- “查看巡检仪状态和八通道实时温度。” → `meter_status`、`meter_channels(hardware_id=1)`。
- “把记录间隔改为1秒。” → `meter_settings_update(changes={"record_seconds":1})`。
- “打开实时曲线，只显示CH01和CH02。” → 查询通道ID，`meter_view_open("trend")`，再用 `meter_view_action` 的 `select`。
- “导出今天的八通道数据到CSV。” → `meter_history_export`，随后用返回的操作ID调用 `meter_operation`。
- “查看昨天到今天的历史曲线。” → `meter_view_action(view="history",action="query",parameters={"hardware_id":1,"start":"2026-10-22T00:00:00+08:00","end":"2026-10-23T23:59:59+08:00"})`。
- “调整显示顺序。” → `meter_layout_get`、`meter_layout_update`；每项用 `hardware_id` 和 `parameter_id` 定位。

硬件配置字段：`HardName, Comport, Baud, Bit, StopBit, CrcBit, Addr, DiverId, HardMaxChannel`。新增硬件传 `hardware_id=0`，必须提供驱动、串口、地址、通道数等完整配置；编辑前停止采集。

通道配置字段：`CSName, CSUnit, CSDescription, DataPoint, IsUse, MaxValue, MinValue, ALMH, ALML, ods`。`DataPoint=-1` 为自动小数位。配置修改与设备寄存器写入是两个独立工具。

## 功能覆盖与结果含义

- 接口包含硬件管理、通道设置、采集、实时表格/棒图/仪表/曲线、历史查询、显示布局、输出、报警、短信、手机网页、备份和恢复。
- `meter_ui_catalog` 返回当前打开窗体的控件路径、树节点、表格和工具栏；`meter_ui_action` 可设置控件属性、选择节点和调用原按钮。优先使用带稳定ID的业务接口。原版同名窗体通过类型名区分。
- GUI 全部已发现事件入口的逐项对应见 `功能覆盖表.md` 和 `coverage.json`。原版空处理及未接线按钮明确标记；映射记录不等于每项都完成了实物操作。
- 实时 `value` 仅在通信正常、采集运行且时间新鲜时返回数值。`quality=error/stale` 时返回 `null`，同时保留原始 `CSValue`、`UpdateTime` 和错误计数用于诊断。
- 当前 THTE 驱动只有八个只读测量点，拒绝写入这些点。其他驱动中可写参数可提交写入；`submitted` 仅表示进入原版发送队列，必须用返回的 `baseline_update` 查询读回，才能获得 `verified`。超时和 `unknown` 不自动重发。
- 导出、打印、备份及实际删除是长任务，返回操作ID。操作记录保存在 `state/op-*.json`，MCP 断开后仍可查询完成结果。宿主进程独立于 MCP，断开聊天不停止采集。

## 数据格式与备份

历史数据按原版 UTC epoch 整日编号保存为 `Record<编号>.bda`；查询返回的时间带 `+08:00`，接口也接受其他明确时区。起止时间均包含；缺失日期文件会明确列出。分页使用 `next_cursor`。

CSV 为 UTF-8 BOM；`xls_legacy` 是原版兼容的 GB2312 制表文本，扩展名为 `.xls`，并非二进制 Excel 工作簿。图片为 PNG。导出不覆盖已有文件。

配置修改先备份 `Meters.bda`，历史删除备份涉及的每日数据文件，手动完整备份包含全部 `.bda`。备份位于 `state/backups`。恢复会先备份当前状态，再恢复指定备份内的同名 `.bda`；不会删除备份之外的其他日期文件。

## 外部操作和原版兼容性

- 短信测试必须给出明确串口和号码；采用原版115200/8N1及AT文本测试流程，报告调制解调器接受状态，不伪称已送达。安装和验收不会发送短信。
- 打印必须明确指定已安装的打印机，图像打印返回进入打印队列的状态。安装和验收不会实体打印。
- 手机网页通过 `meter_mobile` 显式开启8080监听，使用原版网页逻辑。桥接启动时默认不监听，不重复执行原版自动修改目录ACL和防火墙的逻辑。通过MCP打开硬件、添加硬件及短信配置窗体时使用端口枚举；显式串口探测才尝试打开端口。
- 正式数据目录不带沙箱标记。验收副本有 `.meter-sandbox` 标记，禁用真实采集、短信和手机监听，支持内存数值回放。回放接口不向 MCP 暴露。
- 原程序保存时间使用32位epoch，因此日期范围受其格式限制。原驱动的协议行为继续复用；未对每种型号做实机认证。

## 维护与测试

源码分别位于 `bridge/MeterBridge.cs` 与 `src/meter_mcp`。`bridge/build.ps1` 使用系统自带 x86 .NET Framework 编译器，无需重建反编译工程。重编译前正常关闭桥接窗口。

运行 `.venv/Scripts/python.exe -m pytest -q` 执行独立副本测试；不会修改正式数据库。`scripts/live_acceptance.py` 是显式实机采集验收，会启动真实采集，应只在确认目标后运行。其 `--restore-running` 用于恢复切换前正在运行的状态。

验收报告与原始证据位于 `acceptance`。依赖完整锁定在 `requirements.lock`。安装脚本不会改变其他 Codex MCP 连接或工具审批设置。

2026-10-26 的 1.1.1 版本在 60 秒短窗通过后于 17:54 再次掉读，该结果不能证明长期稳定；当日复发证据和 1.2.0 持续连接验收单独记录在 `acceptance/recurrence-20261026-1758`。

官方配置参考：[Codex MCP](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)。
