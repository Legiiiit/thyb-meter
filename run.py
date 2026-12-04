"""Stable absolute stdio entry point. No app launch or acquisition on import."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent / "src"))
if __name__ == "__main__":
    from meter_mcp.server import mcp
    mcp.run(transport="stdio")
