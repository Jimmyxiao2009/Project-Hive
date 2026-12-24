#!/usr/bin/env python3
"""Consistent SQLite backup using the online backup API."""
import argparse
import sqlite3
from datetime import datetime, timezone
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("database", nargs="?", default="data/hive.db")
parser.add_argument("--output-dir", default="backups")
args = parser.parse_args()

source = Path(args.database)
if not source.is_file():
    raise SystemExit(f"Database not found: {source}")
output_dir = Path(args.output_dir)
output_dir.mkdir(parents=True, exist_ok=True)
destination = output_dir / f"hive-{datetime.now(timezone.utc):%Y%m%dT%H%M%SZ}.db"
with sqlite3.connect(source) as src, sqlite3.connect(destination) as dst:
    src.backup(dst)
print(destination)
