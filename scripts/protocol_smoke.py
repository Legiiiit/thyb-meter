"""Read-only production MCP handshake and tool call evidence."""
import asyncio
from datetime import datetime
import json
from pathlib import Path
import sys

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

root = Path(__file__).resolve().parents[1]


async def main():
    params = StdioServerParameters(command=sys.executable, args=[str(root / "run.py")])
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            init = await session.initialize()
            tools = await session.list_tools()
            status = await session.call_tool("meter_status", {})
            channels = await session.call_tool("meter_channels", {"hardware_id": 1})
            parsed = json.loads(status.content[0].text)
            assert parsed["connected"] and not parsed["sandbox"]
            assert not channels.isError
            report = {"at": datetime.now().astimezone().isoformat(), "protocol": init.protocolVersion, "tool_count": len(tools.tools), "tools": [t.name for t in tools.tools], "status": parsed, "channels": channels.structuredContent or [block.text for block in channels.content if block.type == "text"], "passed": True}
            target = root / "acceptance" / "production-mcp.json"
            target.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
            print(json.dumps({"passed": True, "tool_count": len(tools.tools), "report": str(target)}, ensure_ascii=True))


asyncio.run(main())
