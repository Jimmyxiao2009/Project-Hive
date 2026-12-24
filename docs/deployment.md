# 部署与恢复

## 资源

最低建议 1C1G；Node 执行高负载任务时建议 2C2G 或独立设备。SQLite 单写者，所有写入通过 Hub。

## Docker Compose

1. 复制 `.env.example` 为 `.env`。
2. 设置强管理员密码、32 字节以上随机 `HIVE_MASTER_KEY`、独立 `HIVE_JWT_KEY`。
3. 配置模型 API Key 或部署后在 Vault 中添加。
4. `docker compose up -d --build`。
5. 配置 Caddy/Nginx TLS，只暴露 80/443。

Hub 数据目录由 `HIVE_DATA_DIRECTORY` 指定，Docker 中默认 `/data`。Cron 使用 UTC；Observer 按本地时区显示。

Hub 数据卷为 `hive-data`，Node spool 为 `node-data`，共享工作区为 `hive-workspace`。

## 备份

使用 SQLite 在线备份 API：

```bash
python3 - <<'PY'
import sqlite3
src = sqlite3.connect('data/hive.db')
dst = sqlite3.connect('data/hive-backup.db')
src.backup(dst)
dst.close(); src.close()
PY
```

同时备份 `data/master.key`（若使用文件主密钥）与必要 artifacts。密钥和数据库应分开加密存储。

## 恢复

1. 停止 Hub。
2. 保留当前数据目录副本。
3. 恢复数据库、主密钥和 artifacts 到新数据目录。
4. 使用相同 `HIVE_DATA_DIRECTORY` 启动。
5. 中断 Agent 运行会进入 Paused，检查任务与 Node 状态后显式恢复。
6. Node 重连后自动补报 spool。

## TLS

`deploy/Caddyfile` 为模板。替换域名后由 Caddy 自动管理证书。不要把 Hub 的 5080 端口直接暴露公网。

## 已知部署限制

- 当前没有内建多 Hub 写与共识；不要运行两个 Hub 写同一数据库。
- SQLite 备份应使用 backup API，不要直接复制活动 WAL 数据库。
- 首次启动若未配置管理员密码会生成默认密码，生产必须覆盖。
