# n8n 一键启动（v1.1）

双击 **`启动n8n.exe`** 后：

1. 检查 Docker Desktop；未运行则在**后台启动**（前端窗口先最小化，随后隐藏，不弹到桌面）。
2. 自动弹出 UAC 请求管理员权限；允许后由管理员后台进程操作 Docker。
3. 检查名为 `n8n` 的容器：
   - 已在运行：直接继续；
   - 已停止：执行 `docker start n8n`；
   - 容器不存在：在 `D:\n8n` 执行 `docker compose -p n8n up -d`。
4. 等待 n8n 的 `/healthz` 和首页都返回 200。
5. **不依赖 `Workflows - n8n.lnk`**，直接调用 `msedge_proxy.exe --app-id=ccddblaphiekmnpepigegcjklfagmbmf --app-url=http://localhost:5678/` 打开 Edge 已安装应用。
6. 应用窗口打开后，启动器隐藏到任务栏托盘，保持后台运行。
7. 关闭 n8n 应用窗口后，自动执行 `docker stop n8n`，然后退出启动器。

> 停止使用 `stop` 而不是删除容器，`D:\n8n\data`、`D:\n8n\files` 和工作流数据都会保留。

## 权限设计

为了同时满足“管理员操作 Docker”和“Edge 不被提权”：

- 双击后显示的启动器界面进程保持普通权限，由它后台启动 Docker Desktop；
- 通过 `runas` 自动拉起一个**管理员后台工作进程**，只负责 Docker 启停；
- Edge 应用由普通权限的界面进程打开，不会以管理员身份运行浏览器。

任务管理器里会看到两个 `启动n8n.exe`：界面/托盘进程 + 管理员后台进程。关闭 n8n 应用后两者都会退出。

## 交付文件

| 文件 | 用途 |
| --- | --- |
| `启动n8n.exe` | 单文件启动器 |
| `N8nLauncher.cs` | 完整源码 |
| `app.manifest` | 权限、DPI、系统兼容性清单 |
| `build.ps1` | 重新编译 exe |
| `n8n.ico` | 启动器 exe / 窗口 / 托盘图标 |
| `Workflows - n8n.lnk` | Edge 已安装应用快捷方式，仅用于手动打开；启动器不依赖它 |

## 当前机器适配

- n8n 容器：`n8n`，镜像 `n8nio/n8n:latest`
- Compose 目录：`D:\n8n`，项目名 `n8n`
- 数据目录：`D:\n8n\data`、`D:\n8n\files`
- 端口：`5678`
- 健康检查：`http://localhost:5678/healthz`
- Edge 应用：`Workflows - n8n`
- Edge app-id：`ccddblaphiekmnpepigegcjklfagmbmf`
- Edge 应用图标：`...\Web Applications\_crx__ccddblaphiekmnpepigegcjklfagmbmf\Workflows - n8n.ico`（16/20/24/32/40/48/64/256）

## 图标

- exe 图标、启动器窗口图标、托盘图标统一使用 `n8n.ico`，编译时内嵌。
- n8n 应用使用 Edge PWA `Workflows - n8n` 的 app-id 启动，任务栏和 Alt+Tab 使用 Edge 已安装应用的多分辨率图标（16/20/24/32/40/48/64/256）。
- 启动器不再用 `WM_SETICON` 覆盖 n8n 应用窗口图标，避免破坏 PWA 自身图标。
- 托盘图标按系统 DPI 从 `n8n.ico` 选择 16/20/24 像素。

## 托盘菜单

- **显示状态**：重新显示启动器窗口。
- **停止 n8n 并退出**：即使 n8n 应用还开着，也立即停止容器并退出。

从托盘重新显示窗口后按 `Alt+F4`，也会询问是否停止容器并退出。

## 日志

`%LOCALAPPDATA%\N8nLauncher\launcher.log`

启动/停止失败时会弹窗并给日志路径。日志超过 1 MB 自动轮转为 `.old`。

## 可选配置

在 exe 同目录新建 `N8nLauncher.ini`（不是必需）：

```ini
# 注释使用 # 或 ;
ComposeDir=D:\n8n
Url=http://localhost:5678/
AppId=ccddblaphiekmnpepigegcjklfagmbmf
Profile=Default
DockerDesktop=C:\Users\XUAN\AppData\Local\Programs\DockerDesktop\Docker Desktop.exe
DockerCli=C:\Users\XUAN\AppData\Local\Programs\DockerDesktop\resources\bin\docker.exe
EdgeProxy=C:\Program Files (x86)\Microsoft\Edge\Application\msedge_proxy.exe
EdgeExe=C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe
```

也支持环境变量：`N8N_COMPOSE_DIR`、`N8N_URL`、`N8N_APP_ID`、`N8N_DOCKER_CLI`、`N8N_LAUNCHER_LOG`。

## 重新编译

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

产物为 `n8n_apps\启动n8n.exe`，源码使用 UTF-8，编译参数已指定 `/codepage:65001`。

## 常见问题

- **必须允许 UAC**：取消管理员授权会提示“已取消管理员授权”，不会启动 n8n。
- **Docker Desktop 未运行**：启动器会自动后台启动它，前端窗口会最小化后隐藏。
- **找不到 n8n 容器**：确认 `docker ps -a` 中存在名为 `n8n` 的容器，或检查 `D:\n8n\docker-compose.yaml`。
- **n8n 启动慢**：首次启动需要初始化数据库，启动器最多等待 6 分钟。
- **图标被 Edge 重置**：现在启动器使用 PWA app-id，正常不会再走通用 `--app` 的低分辨率图标；如果 Edge 中应用被卸载或 app-id 变化，才会退回通用模式。
- **停止失败**：可在 `D:\n8n` 手动执行 `docker stop n8n`，或查看日志里的 Docker 输出。
