# Playground

ShiroBot 的通用 Linux 沙盒插件，可执行 Bash、Python、Node.js、编译代码和处理媒体，通过 AIChat 接收附件并返回文件、图片或音频。

默认任务预算为 2 核 CPU、1536 MiB 内存和 20 GiB 存储，同时只运行一个任务容器。容器以普通用户执行：宿主以非 root 运行时沿用宿主 UID/GID；Linux 宿主以 root 运行时自动改用宿主机未占用的 `65532:65532`，仅将当前任务目录、导入附件和可写永久环境的属主交给该身份，永久区和根目录对其只读。根目录只读，无 Docker socket，每次仅挂载当前任务和只读永久区。执行期间有一个无挂载的联网代理，上限 0.1 核 CPU / 64 MiB 内存；调用结束后与任务容器一起移除。macOS 使用独立 APFS sparsebundle 限制磁盘容量。

## 专用容器镜像

镜像由本仓库的 `Runtime/Dockerfile`、`Runtime/runner.py` 和 GitHub Actions 独立维护：

```sh
docker pull ghcr.io/shirokaproject/playground-python:0.2.1
```

支持 `linux/amd64` 和 `linux/arm64`。镜像预装 Bash、curl、git、jq、zip/unzip、ffmpeg、Node.js/npm、C/C++ 构建工具及 Python 3.12。为兼容已有部署，镜像名称保留 `playground-python`。`sandbox_image` 默认固定版本标签，也可填写 `ghcr.io/shirokaproject/playground-python@sha256:<摘要>`。插件仅在本机缺少镜像时拉取，不在宿主构建镜像。0.2.x 镜像必须声明 `io.shiroka.playground.protocol=2`，旧版镜像会在执行前被拒绝。

推送 `main` 中的运行时改动会在两个架构分别验证后发布 `edge` 和完整提交 SHA 标签；推送 `runtime-v0.2.1` 这样的标签会发布 `0.2.1` 和 `latest`。发布使用仓库的 `GITHUB_TOKEN`，不需要另存 Docker 密码。Dependabot 每周检查 Python 基础镜像摘要和 Actions 更新。基础 Python 保持 3.12，避免现有永久 venv 因 Python 小版本变化失效；更换 Python 小版本时应先迁移永久环境。

正式镜像支持匿名拉取。Fork 后首次发布的 GHCR 包可能默认为私有；需要匿名拉取时，在对应镜像设置中将可见性设为 Public。私有镜像需先在运行 Docker 的同一账户下登录 GHCR。

本地修改镜像可使用 `docker build -t playground-dev Runtime`，然后把 `sandbox_image` 设置为 `playground-dev` 并重载插件。

## 使用

Playground 仅依赖 ShiroBot SDK，发布 `playground.exec`、`playground.run`、`playground.install`、`playground.status` 和 `playground.reset` 通用 JSON 服务。AIChat 管理页的「插件工具」需要手动接入所需接口，并开启插件工具总开关；发现新接口不会自动启用。工具名、说明、参数 Schema、提示词、每轮调用次数和权限均由 AIChat 的接入配置控制。可将上述接口分别命名为 `sandbox_exec`、`python_run`、`python_install`、`sandbox_status` 和 `sandbox_reset`。

`sandbox_exec.command` 接收 Bash 脚本，管道中的失败会反映到退出码。`working_directory` 是任务内已有目录，默认 `.`；每次调用启动独立进程，`cd`、`export` 和后台进程不跨调用保留。

`get_input_files` 得到的 `file_id` 可直接传给 `sandbox_exec.file_ids` 或 `python_run.file_ids`；`output_files` 指定相对任务根目录的文件，模型再调用 `send_file` 发送。音频可使用 `as_audio=true`。`working_directory` 不改变附件导入和输出路径的基准。

请求的输出文件未生成时，结果会在 `missing_output_files` 中列出路径，仍保留脚本退出码、标准输出、错误信息及已生成的附件。

同一轮回复共用任务、文件和临时 `.packages`；下一轮创建新任务。临时任务从创建起保留 24 小时，后台每 30 秒检查。空间不足时优先回收最久未用的已结束任务；永久内容不足以腾出空间时会拒绝执行。

临时工具可放入 `$HOME/.local/bin`（已加入 PATH），npm 包可安装到任务目录，`python_install` 的包也可在 Shell 的 Python 中使用。pip 默认通过清华大学国内镜像下载，可在配置 `pip_index_url` 修改或留空使用 PyPI 官方源。系统目录只读，永久系统软件通过管理员维护镜像添加。

## 网络隔离

任务位于独立的 Docker internal 网络，采用 `isolated` gateway mode，没有通往宿主或公网的直接路由。联网仅通过预配置 HTTP(S) 代理；代理只允许公网地址的 80/443 端口，阻断内网、回环、宿主名称、链路本地和云元数据地址。代理校验全部 DNS 答案并连接固定数值 IP，避免 DNS 重绑定绕过。遇到开发机的 benchmark-range fake-IP 映射时，通过 TLS 验证的 Cloudflare `1.1.1.1` 查询真实公网 IPv4 地址；其他非公网地址仍直接拒绝。更改代理环境变量不会解除任务网络限制。

curl、git、pip、npm 可通过代理使用公网 HTTP(S)。原始 TCP/UDP、SSH、局域网服务不可用。需要支持 isolated gateway mode 的 Docker Engine 28+；创建隔离网络失败时拒绝执行。Docker 共享内核，隔离仍依赖 Docker、宿主和内核的安全更新。

## 永久环境和文件

Dashboard 的 **Playground** 页面可执行 Shell、试运行 Python、创建永久 venv、安装永久 pip 包及上传永久文件。聊天中的 `python_install` 只修改当前任务的临时包。

- 永久 venv：`<storage_path>/permanent/envs/<名称>`，用 `environment` 选择，例如 `main`。
- 永久文件：`<storage_path>/permanent/files`，脚本中通过 `/permanent/files` 读取。
- 共享永久包：`<storage_path>/permanent/packages`。

永久环境应在容器内通过管理页建立，宿主 macOS 的 venv 不能直接用于 Linux 容器。Linux root 运行时，维护已有永久环境前会修正旧版本遗留的属主和权限；永久环境仍仅由管理页容器按需挂载可写。自动清理和 `python_reset` 都不会删除永久区。路径、镜像修改后需重载插件；已有磁盘映像保持原物理容量。

默认仅允许管理员调用聊天工具；在设置中开启「所有人可用」后普通用户也可调用。永久区维护由宿主 Dashboard 鉴权；主动插话不能调用沙盒。

其他插件也可直接调用 `playground.*`，或从最终 DLL 导入 `PlaygroundServices` 契约。接口元数据声明 `protocol=context-v1`；请求为 `{ "arguments": { ... }, "context": { ... } }`。调用方负责提供可信会话信息、32 位任务 ID `task_id` 和附件 `files`；响应为 `{ "content": "...", "files": [...] }`，文件条目包含 `local_path`、`file_name` 和 `mime`。AIChat 自动把模型选择的 `file_ids` 转成可信文件快照，宿主路径不会交给模型。

## 从旧 Python MCP 迁移

`deploy/deploy_macos.py` 适用于 `/opt/shirobot/python-sandbox` 的既有部署。它校验传入 DLL 的 SHA-256，备份 AIChat DLL、配置和任务状态，复用原磁盘、永久内容及任务元数据，启用 AIChat 插件工具，并停用旧 Python MCP 和 LaunchAgent。其他 MCP 配置保留。部署失败会恢复 AIChat 和旧服务。

已安装的 Playground 可通过 `deploy/use_ghcr.py <镜像@sha256:摘要> <DLL的SHA256>` 切换到 GHCR。脚本需要与 `deploy_macos.py`、待部署 DLL 放在同一目录，会先拉取镜像、备份插件、保留存储配置，再验证原 `main` 环境及全部永久文件哈希。

升级到通用服务接入方式可使用 `deploy/upgrade_services.py <Playground DLL的SHA256> <AIChat DLL的SHA256>`，脚本与两个 DLL、`deploy_macos.py` 放在同一目录。升级会备份两个插件及配置，校验永久文件、服务发现和手动接入页；不会自动登记模型工具。升级后在 AIChat 的「插件工具」页选择需要的接口。

## 验证

```sh
dotnet build ShiroBot.Plugin.Playground.csproj
dotnet run --project Tests/Verification/Verification.csproj
dotnet run --project Tests/Verification/Verification.csproj -- --live /path/to/storage /path/to/storage.sparsebundle
python3 Tests/Runtime/proxy_checks.py
python3 Tests/Runtime/smoke.py ghcr.io/shirokaproject/playground-python:0.2.1
```

真实容器验证需要 macOS、Docker 和现有 `main` 永久环境，会创建并清理自己的任务和测试 venv。它检查 cgroup 限制、只读永久区、Shell/Node/ffmpeg、工作目录、文件往返、临时 pip/npm、永久环境、网络隔离、超时和 reset。

远端长时间验收可用 `deploy/verify_release_macos.py <镜像>` 和 `deploy/verify_installed_macos.py <镜像>` 保存日志及退出码，避免 SSH 会话超时中断测试。脚本与验证程序集目录放在同一部署暂存目录；安装后验收还需 AIChat 的验证程序，检查真实 Docker 输出经文件桥接成为文件 ID 并进入发送回调。验收不会向聊天发送消息。
