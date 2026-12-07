# Dify 一键启动（v1.4）

双击 **`启动Dify.exe`** 后：

1. 检查 Docker Desktop；未运行则在**后台启动**（前端窗口会立即最小化，随后隐藏，不弹到桌面）。
2. 自动弹出 UAC 请求管理员权限；允许后由管理员后台进程操作 Docker。
3. 检查 Compose 项目 `dify` 的容器；有容器未运行就在 `D:\dify\docker` 执行
   `docker compose -p dify up -d`。
4. 等待 Dify 的网页和 API 真正就绪（`/` 与 `/console/api/ping`）。
5. **不依赖 `Dify.lnk`**，直接调用 `msedge_proxy.exe --app-id=... --app-url=...` 以 Edge 已安装应用的身份打开 Dify。
6. 应用窗口打开后，启动器隐藏到任务栏托盘，保持后台运行。
7. 用户关闭 Dify 应用窗口后，自动执行 `docker compose -p dify stop` 停止全部 Dify 容器，然后退出。

> 停止使用 `stop` 而不是 `down`，数据库、上传文件等数据都会保留，下次启动继续使用。

## 权限设计

为了同时满足“管理员操作 Docker”和“Edge 不被提权”：

- 双击后显示的启动器界面进程保持普通权限，由它后台启动 Docker Desktop；
- 通过 `runas` 自动拉起一个**管理员后台工作进程**，只负责 Docker 启停；
- Edge 应用由普通权限的界面进程打开，不会以管理员身份运行浏览器。

任务管理器里会看到两个 `启动Dify.exe`：一个是界面/托盘进程，一个是带管理员权限的后台工作进程。关闭 Dify 应用后两者都会退出。

## 交付文件

| 文件 | 用途 |
| --- | --- |
| `启动Dify.exe` | 单文件启动器，带 Dify 图标 |
| `Dify.lnk` | 仅用于手动打开 Dify；启动器不依赖它 |
| `DifyLauncher.cs` | 完整源码 |
| `app.manifest` | 权限、DPI、系统兼容性清单 |
| `build.ps1` | 重新编译 exe |
| `Dify.ico` | 统一图标源；编译时同时作为 exe 图标和内嵌资源 |

## 当前机器适配

- Docker Desktop：`C:\Users\XUAN\AppData\Local\Programs\DockerDesktop\Docker Desktop.exe`
- Dify Compose 目录：`D:\dify\docker`，项目名 `dify`
- Dify 端口：`8080`（自动读取 `.env` 中的 `EXPOSE_NGINX_PORT`）
- Edge 应用 ID：`cpdpbfelifklonephgpieimdpcecgoen`

## 托盘菜单

- **显示状态**：重新显示启动器窗口。
- **停止 Dify 并退出**：即使 Dify 应用还开着，也立即停止全部 Dify 容器并退出。

如果从托盘重新显示窗口后按 `Alt+F4`，也会询问是否停止容器并退出。

## 图标

### 启动器图标

exe 文件图标、启动器窗口图标和托盘图标统一使用 `Dify.ico`：

- 编译时 `Dify.ico` 会同时写入 exe 图标并作为资源内嵌；
- 托盘图标按 Windows 的 `SmallIconSize` 从多分辨率 ico 中选择 16/20/24 像素版本，避免模糊；
- exe 已内嵌图标，删除外部的 `Dify.ico` 不会影响运行；但重新编译时仍需要它。

### Dify 应用的任务栏 / Alt+Tab 图标

Dify 应用是 Edge PWA 窗口，图标由 Edge 的应用身份决定，不是启动器 exe 的图标。

启动器现在直接使用 `msedge_proxy.exe` + `--app-id` 启动，不再走 `msedge.exe --app=URL` 的通用窗口路径：

- 与 `Dify.lnk` 存在时的启动方式一致；
- 任务栏和 Alt+Tab 使用 Edge 已安装应用的多分辨率图标；
- 实测在 125% 缩放下取到 **40×40** 图标、**20×20** 小图标，不再从 32×32 放大；
- 不再依赖 `Dify.lnk` 是否存在。

## 日志

`%LOCALAPPDATA%\DifyLauncher\launcher.log`

日志包含界面进程和管理员工作进程的步骤；启动/停止失败时会弹窗并给日志路径。日志超过 1 MB 自动轮转为 `.old`。

## 可选配置

在 exe 同目录新建 `DifyLauncher.ini`（不是必需）：

```ini
# 注释使用 # 或 ;
ComposeDir=D:\dify\docker
Url=http://localhost:8080/
AppId=cpdpbfelifklonephgpieimdpcecgoen
Profile=Default
DockerDesktop=C:\Users\XUAN\AppData\Local\Programs\DockerDesktop\Docker Desktop.exe
DockerCli=C:\Users\XUAN\AppData\Local\Programs\DockerDesktop\resources\bin\docker.exe
EdgeProxy=C:\Program Files (x86)\Microsoft\Edge\Application\msedge_proxy.exe
```

也支持环境变量：`DIFY_COMPOSE_DIR`、`DIFY_URL`、`DIFY_DOCKER_CLI`、`DIFY_LAUNCHER_LOG`。

## 重新编译

需要 Windows 自带的 .NET Framework 4.x：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

产物会覆盖 `dify_apps\启动Dify.exe`。源码为 UTF-8，编译参数已指定 `/codepage:65001`。

## 常见问题

- **必须允许 UAC**：取消管理员授权会提示“已取消管理员授权”，不会启动 Dify。UAC 提示可能显示“未知发布者”，因为 exe 未做代码签名，这是本地编译的程序。
- **Docker Desktop 未运行**：启动器会自动后台启动它；前端窗口会先最小化再隐藏，不会停留在桌面上。Docker Desktop 仍可从系统托盘手动打开。
- **首次启动慢**：Dify 的数据库、API 启动需要时间；启动器最多等待 Docker 引擎 90 秒、Dify 6 分钟。
- **提示找不到 Dify 应用窗口**：确认 Edge 中已经安装 Dify 应用（app-id 为 `cpdpbfelifklonephgpieimdpcecgoen`）；启动器会先走 PWA app-id，失败后才退回 Edge `--app=URL` 通用模式。
- **停止失败**：日志中会有 `docker compose stop` 的退出码和错误；可手动在 `D:\dify\docker` 执行 `docker compose -p dify stop`。
- **启动时 nginx 可能自动退出**：这是 `plugin_daemon` 容器还未就绪导致的 Compose 启动顺序问题；启动器检测到 `dify-nginx-1` 退出后会自动先启动 `plugin_daemon`，再重启 nginx。
- **再次启动**：如果容器已停止，启动器会重新 `docker compose -p dify up -d`，数据不会丢。
- **不要右键“以管理员身份运行”**：双击即可自动提权；右键提权会让界面进程本身变成管理员，Edge 也可能继承管理员权限。正常双击时 Edge 保持普通权限。
