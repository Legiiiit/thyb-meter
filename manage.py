"""Local diagnostic CLI; explicit launch/stop only."""
import argparse
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / "src"))
from meter_mcp.client import Bridge
from meter_mcp.service import Service

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["status", "launch", "close", "call", "operation", "history"])
    parser.add_argument("--data-dir")
    parser.add_argument("--state-dir")
    parser.add_argument("--name", default="status")
    parser.add_argument("--params", default="{}")
    args = parser.parse_args()
    bridge = Bridge(args.data_dir, args.state_dir)
    params = json.loads(args.params)
    if args.command == "status":
        result = Service(bridge).status()
    elif args.command == "launch":
        result = bridge.launch()
    elif args.command == "operation":
        result = bridge.operation(args.name)
    elif args.command == "history":
        result = Service(bridge).history(**params)
    else:
        result = bridge.call("close" if args.command == "close" else args.name, params)
    print(json.dumps(result, ensure_ascii=True, indent=2))
