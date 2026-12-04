"""Register/remove only this MCP table; preserve all other Codex settings."""
from datetime import datetime
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tomllib

root = Path(__file__).resolve().parents[1]
config = Path(os.environ.get("CODEX_HOME", str(Path.home() / ".codex"))) / "config.toml"
remove = "--remove" in sys.argv
text = config.read_text(encoding="utf-8-sig") if config.exists() else ""
tomllib.loads(text)
backups = root / "config-backups"
backups.mkdir(exist_ok=True)
backup = backups / (datetime.now().strftime("%Y%m%d-%H%M%S-%f") + "-config.toml")
if config.exists():
    shutil.copy2(config, backup)
pattern = r"(?ms)^\[mcp_servers\.thyb-meter\]\s*\n.*?(?=^\[|\Z)"
updated = re.sub(pattern, "", text).rstrip() + "\n"
if not remove:
    quote = lambda s: json.dumps(str(s), ensure_ascii=False)
    updated += "\n[mcp_servers.thyb-meter]\ncommand = " + quote(root / ".venv" / "Scripts" / "python.exe") + "\nargs = [" + quote(root / "run.py") + "]\ncwd = " + quote(root) + "\nstartup_timeout_sec = 20\ntool_timeout_sec = 60\nenabled = true\n"
tomllib.loads(updated)
config.parent.mkdir(parents=True, exist_ok=True)
temp = config.with_suffix(".meter-tmp")
temp.write_text(updated, encoding="utf-8", newline="\n")
os.replace(temp, config)
print(json.dumps({"registered": not remove, "server": "thyb-meter", "backup": str(backup)}, ensure_ascii=True))
