# Dify 应用制作方案（v1 — 待确认，未执行任何改动）

> 状态：**仅方案，系统未被改动**。Docker 引擎与 Dify 容器均保持停止状态。
> 核实方式：本地源码 `D:\dify`（v1.9.2）逐条确认接口路径 + 实测 Docker 容器状态。

---

## 一、环境现状（2026-10-23 实测）

| 项目 | 现状 |
| --- | --- |
| 部署目录 | `D:\dify\docker`（官方 Compose 部署，非 K8s） |
| 版本 | 镜像 `langgenius/dify-api:1.9.2`、`dify-web:1.9.2` |
| 向量库 | `VECTOR_STORE=weaviate`（`dify-weaviate-1`，1.27.0） |
| 对外端口 | nginx → `EXPOSE_NGINX_PORT=8080`，即 `http://localhost:8080` |
| 容器数 | 11 个，全部 `Exited`（约 5 分钟前随 Docker 引擎一起停止） |
| Docker 引擎 | Docker Desktop 29.8.2，当前 state = **stopped** |
| Compose 改动 | 所有服务 `restart: always` 被改成 `restart: "no"`（2026-10-19），所以**重启电脑不会自动拉起 Dify** |
| 登录方式 | `.env` 中存在 `INIT_PASSWORD` → 邮箱+密码登录可用（未启用仅验证码登录） |
| 应用市场 | `MARKETPLACE_ENABLED=true`（装插件需外网） |

已知风险点：
- 磁盘：C 盘剩 42 GB，D 盘 176 GB，够用。
- `dify-sandbox-1` 上次退出码是 `2`（不是 0），重启后需重点看它的日志。
- Weaviate 为单节点，无副本；数据库 `dify-db-1`（postgres:15）是唯一数据源。

---

## 二、能力边界（先说不能做的）

| 能做 | 不能做 |
| --- | --- |
| `docker compose` 启停、看日志、改 `.env`、升级镜像 | 像人一样点击你的浏览器界面（本会话无浏览器自动化） |
| 调 Dify Console API：建应用、写 Prompt/工作流、发布、发 API Key、建知识库、导入 DSL | 绕过登录（必须你给凭据或 Token） |
| 写 DSL YAML 文件供导入 | 修改 Dify 前端代码来"造"界面（可以用 API 代替） |
| 备份 `db` 卷、`.env`、`docker-compose.yaml` 后回滚 | 直接操作你未授权的其他项目 |

**权限提示**：我默认的沙箱（workspace-write）打不开 Docker 的命名管道，跑 `docker` 命令时会被系统拦。每次需要你点一次"允许提权"。替代方案：你自己点 Docker Desktop 的 Start 并 `compose up -d`，之后我全程走 HTTP API，就不再需要提权。

---

## 三、执行路线（分 5 步，每步可停）

### 步骤 0 — 备份（我执行，只读盘内拷贝）
1. `docker\docker-compose.yaml` → `docker-compose.yaml.bak-<时间戳>`
2. `docker\.env` → `.env.bak-<时间戳>`
3. 备份数据库卷：`docker run --rm -v dify_db_data:/data ...` 打包 `volumes/db`（或直接复制 `D:\dify\docker\volumes\db`，容器停止时是安全的）

### 步骤 1 — 启动
```
docker compose -f D:\dify\docker\docker-compose.yaml --profile weaviate up -d
```
健康检查：`http://localhost:8080/console/api/version`，直到返回 200。

### 步骤 2 — 拿控制台会话
```
POST /console/api/login
{"email":"<你的邮箱>","password":"<你的密码>","language":"zh-Hans"}
→ {"access_token": "..."}
```
之后所有请求带 `Authorization: Bearer <token>`。

### 步骤 3 — 建应用
```
POST /console/api/apps
{"name":"...","mode":"chat|agent-chat|advanced-chat|workflow|completion","description":"...","icon":"🤖","icon_background":"#FFEAD5"}
```
（`mode` 取值已从 `app.py:28` 的 `ALLOW_CREATE_APP_MODES` 核实）

### 步骤 4 — 填内容 → 发布 → 发 Key
| 目的 | 接口 |
| --- | --- |
| 写工作流草稿 | `POST /console/api/apps/<app_id>/workflows/draft` |
| 发布 | `POST /console/api/apps/<app_id>/workflows/publish` |
| 建 API Key | `POST /console/api/apps/<app_id>/api-keys` |
| 导入整包 DSL | `POST /console/api/apps/imports` `{"mode":"yaml-content","yaml_content":"..."}` |
| 导出（留档/复制） | `GET /console/api/apps/<app_id>/export` |

### 步骤 5 — 验收
- 用新 Key 打一次真实请求：`POST /v1/chat-messages`（`Authorization: Bearer app-xxx`）
- 确认返回内容、延迟、token 消耗正常
- 把应用 URL、Key、DSL 备份路径写进交付说明

---

## 四、需要你提供的三样东西

1. **Dify 登录邮箱 + 密码**（步骤 2 用；或你自己从浏览器 devtools 复制 `access_token` 给我，效果相同、不用给密码）
2. **应用到底要干什么** —— 一句话业务描述即可，例如"把客服话术按产品线分类回答"、"读本地 PDF 做问答"、"每天抓 RSS 做摘要"
3. **模型**：用哪个供应商的模型？（本地 Ollama / 已配置的 OpenAI 兼容端点 / 其他）—— 决定我写 Prompt 时的上下文长度和 function calling 支持

---

## 五、建议的第一个应用（等你确认）

如果暂时没想好，建议先做**"知识库问答助手"**跑通全链路：
- 它能一次性验证：建应用 → 建知识库 → 上传文档 → 检索召回 → 发布 → API 调用
- 失败点最集中（embedding 模型、向量库连接、分段策略），先踩完后面做工作流就顺
- 产物可复用到后续所有应用

备选：**"工作流自动化"**（适合你已经明确有输入→处理→输出的固定流程，但调试成本更高）。

---

## 六、回滚预案

| 故障 | 处置 |
| --- | --- |
| 应用建错了 | `DELETE /console/api/apps/<app_id>`，或直接删容器数据卷前先备份 |
| 容器起不来 | `docker compose logs <service>`，重点看 `sandbox`、`plugin_daemon` |
| 数据损坏 | 用步骤 0 的 `db` 备份覆盖回 `volumes/db` 后重启 |
| 想彻底回退 | 恢复 `.env` 与 `docker-compose.yaml` 备份，`docker compose down` |
