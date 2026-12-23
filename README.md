# Playground

ShiroBot 沙盒插件，支持 Bash、Python、Node.js、代码编译和媒体处理，可通过 AIChat 接收附件并返回文件、图片或音频。

## 运行环境

支持 Windows、Linux 及其他提供 Docker CLI 的宿主，使用 Docker、Docker Desktop、OrbStack 等兼容环境运行 Linux 容器。需支持 Docker Engine 28+ 的 `isolated` gateway mode，并允许挂载插件存储目录。镜像支持 `linux/amd64` 和 `linux/arm64`。

默认使用 `latest`，插件加载或重载时后台拉取一次，之后每 24 小时检查更新。普通命令直接使用缓存；更新失败时继续使用兼容的本地镜像。有更新时下次执行重建容器，不中断正在运行的命令。也可手动拉取：

```sh
docker pull ghcr.io/shirokaproject/playground-python:latest
```

镜像预装 Python 3.12、Bash、Node.js/npm、FFmpeg、C/C++ 构建工具及 curl、git、jq、zip/unzip。Docker 路径留空时自动定位，优先 OrbStack；也可手动指定路径。其他版本标签或摘要可固定镜像。

## 使用

安装插件后，在 AIChat 管理页的「插件工具」中接入所需接口，并开启插件工具总开关。工具名、说明和权限可自行配置。

| 接口 | 用途 |
| --- | --- |
| `playground.exec` | 执行 Bash、查询或取消命令 |
| `playground.run` | 执行 Python |
| `playground.install` | 安装临时 pip 包 |
| `playground.status` | 查询沙盒或命令状态 |
| `playground.reset` | 中止命令并清空当前工作区的临时文件和依赖 |

`playground.exec` 调用示例，每行是一次独立请求：

```jsonl
{"command":"python --version","wait_ms":0}
{"operation":"status","command_id":"上次返回的ID","wait_ms":10000}
{"operation":"cancel","command_id":"上次返回的ID"}
{"operation":"list"}
```

长命令返回 `command_id`，可在后续消息中查询或取消；取消和超时保留工作区文件。`working_directory` 指定任务内已有目录，默认 `.`；每次命令独立启动 Bash，`cd` 和 `export` 不跨命令保留。

附件通过 `file_ids` 导入，`output_files` 指定相对任务根目录的输出路径，再由 AIChat 的 `send_file` 发送；音频可使用 `as_audio=true`。

## 直接执行命令

管理员可在设置中启用 `bare_commands_enabled`，或发送 `#pl on` / `#pl off` 切换，默认关闭。

- `#pl <Bash 命令>`：直接执行，例如 `#pl python --version`。
- `#pl status [命令ID]`：查看状态和输出。
- `#pl cancel <命令ID>`：取消指定命令，保留文件。
- `#pl reset`：中止命令并清空自己的临时工作区。

## 工作区和资源

同一用户在同一会话中跨消息复用文件和临时依赖，默认从最后一次使用起保留 24 小时。不同用户和会话隔离，同一工作区的并发命令共享容器和文件，请避免同时修改同一文件。CPU 和内存按活跃工作区均分，每个工作区的网关占用 0.25 核和 192 MiB；直接命令与 AI 工具使用各自的工作区。

默认总预算为 2 核 CPU、1536 MiB 内存、20 GiB 存储，支持 2 个任务并行；单文件上限为 80 MiB，均可在 Dashboard 调整。容器默认空闲 300 秒后回收，工作区文件继续保留。

Dashboard 的 **Playground** 页面可执行命令、创建永久 Python 环境、安装永久 pip 包和上传文件：

- 永久环境：`<storage_path>/permanent/envs/<名称>`，通过 `environment` 选择。
- 永久文件：`<storage_path>/permanent/files`，容器内通过 `/permanent/files` 读取。
- 共享永久包：`<storage_path>/permanent/packages`。

永久环境通过管理页在容器内创建，自动清理和 `reset` 不删除永久区。Linux root 运行时，维护已有永久环境前会通过 `lchown`（不跟随符号链接）迁移旧版本遗留的属主和权限，管理容器仅可写挂载单个环境并将 `/tmp` 提升至 512 MiB。默认仅允许管理员调用聊天工具；在设置中开启「所有人可用」后普通用户也可调用。

pip 默认通过清华大学镜像下载，可在配置 `pip_index_url` 修改或留空使用 PyPI 官方源。

## 网络

容器以普通用户运行：宿主以非 root 运行时沿用宿主 UID/GID；Linux 宿主以 root 运行时自动改用 `65532:65532`，仅将当前任务目录、导入附件和可写永久环境的属主交给该身份，永久区和根目录对其只读，不挂载 Docker socket。联网统一经过隔离代理，仅允许公网 HTTP(S) 的 80/443 端口，阻断宿主、内网和云元数据地址，不支持直连 TCP/UDP 或 SSH。

`upstream_proxy` 默认为空：沙盒 → 隔离网关 → 公网；填写 HTTP、HTTPS 或 SOCKS5 代理后：沙盒 → 隔离网关 → 上游代理 → 公网。宿主代理可用 `http://host.docker.internal:7890`，需允许容器访问；`127.0.0.1` 指容器自身。镜像拉取使用 Docker 引擎自身的网络配置。

## 开发

```sh
dotnet build ShiroBot.Plugin.Playground.csproj
dotnet run --project Tests/Verification/Verification.csproj
python3 Tests/Runtime/proxy_checks.py
python3 Tests/Runtime/runner_checks.py
python3 Tests/Runtime/smoke.py ghcr.io/shirokaproject/playground-python:latest
```

自定义镜像可执行 `docker build -t playground-dev:dev Runtime`，将 `sandbox_image` 改为 `playground-dev:dev` 后重载插件。
