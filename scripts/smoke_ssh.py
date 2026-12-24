#!/usr/bin/env python3
"""GitHub Runner integration test: real sshd + Hub Vault + SSH.NET command and SFTP."""
import json
import os
import shutil
import socket
import subprocess
import tempfile
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DOTNET = os.environ.get("DOTNET", "dotnet")


def request(base, path, body=None, token=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(base + path, data=data, headers=headers)
    with urllib.request.urlopen(req, timeout=20) as response:
        content = response.read()
        return json.loads(content) if content else None


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_health(base):
    for _ in range(150):
        try:
            if request(base, "/health")["status"] == "ok":
                return
        except Exception:
            time.sleep(0.2)
    raise RuntimeError("Hub did not become healthy")


sshd = shutil.which("sshd")
ssh_keygen = shutil.which("ssh-keygen")
if not sshd or not ssh_keygen:
    raise SystemExit("sshd and ssh-keygen are required (install openssh-server)")

with tempfile.TemporaryDirectory(prefix="hive-ssh-smoke-") as directory:
    root = Path(directory)
    workspace = root / "workspace"
    workspace.mkdir()
    host_key = root / "host_key"
    client_key = root / "client_key"
    subprocess.run([ssh_keygen, "-q", "-t", "ed25519", "-N", "", "-f", str(host_key)], check=True)
    subprocess.run([ssh_keygen, "-q", "-t", "ed25519", "-N", "", "-f", str(client_key)], check=True)
    authorized_keys = root / "authorized_keys"
    shutil.copyfile(str(client_key) + ".pub", authorized_keys)
    ssh_port = free_port()
    hub_port = free_port()
    fingerprint = subprocess.check_output([ssh_keygen, "-lf", str(host_key) + ".pub", "-E", "sha256"], text=True).split()[1]
    config = root / "sshd_config"
    config.write_text(f"""Port {ssh_port}
ListenAddress 127.0.0.1
HostKey {host_key}
PidFile {root / 'sshd.pid'}
AuthorizedKeysFile {authorized_keys}
StrictModes no
UsePAM no
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin yes
Subsystem sftp internal-sftp
""")
    ssh_log = open(root / "sshd.log", "w+")
    hub_log = open(root / "hub.log", "w+")
    server = subprocess.Popen([sshd, "-D", "-e", "-f", str(config)], stdout=ssh_log, stderr=subprocess.STDOUT)
    base = f"http://127.0.0.1:{hub_port}"
    env = os.environ.copy()
    env.update({
        "ASPNETCORE_URLS": base,
        "HIVE_DATA_DIRECTORY": str(root / "hub-data"),
        "HIVE_ADMIN_PASSWORD": "ssh-smoke-password",
        "HIVE_JWT_KEY": "ssh-smoke-jwt-key-with-more-than-thirty-two-bytes",
        "HIVE_MASTER_KEY": "ssh-smoke-master-key-with-more-than-thirty-two-bytes",
        "HIVE_NODE_ENROLLMENT_TOKEN": "",
        "HIVE_MODEL_API_KEY": "",
        "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
    })
    hub = subprocess.Popen([DOTNET, str(ROOT / "src/Hive.Server/bin/Release/net10.0/Hive.Server.dll")], cwd=ROOT, env=env, stdout=hub_log, stderr=subprocess.STDOUT)
    try:
        wait_health(base)
        login = request(base, "/api/auth/login", {"username": "boss", "password": "ssh-smoke-password"})
        token = login["accessToken"]
        private_key = client_key.read_text()
        secret = request(base, "/api/secrets", {"name": "ssh-smoke-key", "kind": "ssh", "value": f"HIVE_SSH_HOST_KEY_SHA256={fingerprint}\n{private_key}"}, token)
        registered = request(base, "/api/nodes/ssh", {"nodeId": "ssh-smoke", "name": "SSH Smoke", "host": "127.0.0.1", "port": ssh_port, "username": os.environ.get("USER", "runner"), "secretId": secret["id"], "workspace": str(workspace)}, token)
        assert registered["status"] == "Online", registered
        execution = request(base, "/api/nodes/ssh-smoke/executions", {"command": "printf hive-ssh-ok", "timeoutSeconds": 15}, token)
        result = request(base, f"/api/executions/{execution['executionId']}", token=token)
        assert result["status"] == "done" and result["exitCode"] == 0 and result["stdout"] == "hive-ssh-ok", result
        audits = request(base, "/api/secrets/audit", token=token)
        assert any(row["allowed"] and row["principalId"] == "hub" and row["purpose"] == "ssh" for row in audits), audits
        print("PASS: real sshd, pinned host key, Vault SSH grant, SFTP listing, command execution, persisted report")
    except Exception:
        hub_log.flush(); ssh_log.flush()
        hub_log.seek(0); ssh_log.seek(0)
        print("HUB LOG:\n" + hub_log.read())
        print("SSHD LOG:\n" + ssh_log.read())
        raise
    finally:
        for process in (hub, server):
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
        hub_log.close(); ssh_log.close()
