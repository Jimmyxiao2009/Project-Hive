#!/usr/bin/env python3
"""Real local smoke test: Hub + Node Daemon + authenticated command execution."""
import json
import os
import socket
import subprocess
import tempfile
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DOTNET = os.environ.get("DOTNET", "dotnet")


def request(base, path, body=None, token=None, node_token=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if node_token:
        headers["X-Hive-Node-Token"] = node_token
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(base + path, data=data, headers=headers)
    with urllib.request.urlopen(req, timeout=10) as response:
        content = response.read()
        return json.loads(content) if content else None


with tempfile.TemporaryDirectory(prefix="hive-smoke-") as directory:
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    data = Path(directory) / "hub-data"
    node_data = Path(directory) / "node-data"
    workspace = Path(directory) / "workspace"
    workspace.mkdir()
    env = os.environ.copy()
    env.update({
        "ASPNETCORE_URLS": base,
        "HIVE_DATA_DIRECTORY": str(data),
        "HIVE_ADMIN_PASSWORD": "smoke-password",
        "HIVE_JWT_KEY": "smoke-jwt-key-with-more-than-thirty-two-bytes",
        "HIVE_MASTER_KEY": "smoke-master-key-with-more-than-thirty-two-bytes",
        "HIVE_NODE_ENROLLMENT_TOKEN": "smoke-enrollment-token",
        "HIVE_MODEL_API_KEY": "",
        "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
    })
    hub_log = open(Path(directory) / "hub.log", "w+")
    node_log = open(Path(directory) / "node.log", "w+")
    hub = subprocess.Popen([DOTNET, str(ROOT / "src/Hive.Server/bin/Release/net10.0/Hive.Server.dll")], cwd=ROOT, env=env, stdout=hub_log, stderr=subprocess.STDOUT)
    node = None
    try:
        for _ in range(100):
            try:
                if request(base, "/health")["status"] == "ok":
                    break
            except Exception:
                time.sleep(0.2)
        else:
            raise RuntimeError("Hub did not become healthy")
        login = request(base, "/api/auth/login", {"username": "boss", "password": "smoke-password"})
        token = login["accessToken"]
        node_env = env.copy()
        node_env["HIVE_NODE_ENROLLMENT_TOKEN"] = "smoke-enrollment-token"
        node = subprocess.Popen([DOTNET, str(ROOT / "src/Hive.Node/bin/Release/net10.0/hive-node.dll"),
                                 f"--hub={base}", "--id=smoke-node", f"--workspace={workspace}", f"--data={node_data}"],
                                cwd=ROOT, env=node_env, stdout=node_log, stderr=subprocess.STDOUT)
        for _ in range(100):
            nodes = request(base, "/api/nodes", token=token)
            if any(n["nodeId"] == "smoke-node" and n["status"] != "Offline" for n in nodes):
                break
            time.sleep(0.2)
        else:
            raise RuntimeError("Node did not register")
        execution = request(base, "/api/nodes/smoke-node/executions", {"command": "printf hive-smoke-ok", "timeoutSeconds": 10}, token)
        for _ in range(100):
            result = request(base, f"/api/executions/{execution['executionId']}", token=token)
            if result and result["status"] == "done":
                break
            time.sleep(0.2)
        else:
            raise RuntimeError("Execution did not complete")
        assert result["exitCode"] == 0, result
        assert result["stdout"] == "hive-smoke-ok", result
        print("PASS: Hub authentication, native Node registration, lease claim, shell execution, and persisted report")
    except Exception:
        hub_log.flush(); node_log.flush()
        hub_log.seek(0); node_log.seek(0)
        print("HUB LOG:\n" + hub_log.read())
        print("NODE LOG:\n" + node_log.read())
        raise
    finally:
        for process in (node, hub):
            if process and process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
        hub_log.close(); node_log.close()
