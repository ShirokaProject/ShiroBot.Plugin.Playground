# Playground

ShiroBot 的 Python 沙盒插件，通过 AIChat 插件契约接收附件并返回文件、图片或音频。

默认预算为 2 核 CPU、1536 MiB 内存和 20 GiB 存储，同时只运行一个容器。容器根目录只读，无 Docker socket，每次仅挂载当前任务和只读永久区。macOS 使用独立 APFS sparsebundle 限制磁盘容量。

## 专用容器镜像

镜像由本仓库的 `Runtime/Dockerfile`、`Runtime/runner.py` 和 GitHub Actions 独立维护：

```sh
docker pull ghcr.io/shirokaproject/playground-python:0.1.0
```

支持 `linux/amd64` 和 `linux/arm64`。`sandbox_image` 默认固定版本标签，也可填写 `ghcr.io/shirokaproject/playground-python@sha256:<摘要>` 固定镜像内容。插件仅在本机缺少镜像时拉取；已有缓存时可离线执行，不在宿主构建镜像。镜像必须声明 `io.shiroka.playground.protocol=1`。

推送 `main` 中的运行时改动会在两个架构分别验证后发布 `edge` 和完整提交 SHA 标签；推送 `runtime-v0.1.0` 这样的标签会发布 `0.1.0` 和 `latest`。发布使用仓库的 `GITHUB_TOKEN`，不需要另存 Docker 密码。Dependabot 每周检查 Python 基础镜像摘要和 Actions 更新。基础 Python 保持 3.12，避免现有永久 venv 因 Python 小版本变化失效；更换 Python 小版本时应先迁移永久环境。

正式镜像支持匿名拉取。Fork 后首次发布的 GHCR 包可能默认为私有；需要匿名拉取时，在对应镜像设置中将可见性设为 Public。私有镜像需先在运行 Docker 的同一账户下登录 GHCR。

本地修改镜像可使用 `docker build -t playground-dev Runtime`，然后把 `sandbox_image` 设置为 `playground-dev` 并重载插件。

## 使用

在 AIChat 设置中启用「插件工具」，模型即可调用 `python_run`、`python_install`、`python_status` 和 `python_reset`。`get_input_files` 得到的 `file_id` 可直接传给 `python_run.file_ids`；`output_files` 指定返回文件，模型再调用 `send_file` 发送。音频可使用 `as_audio=true`。

同一轮回复共用任务、文件和临时 `.packages`；下一轮创建新任务。临时任务从创建起保留 24 小时，后台每 30 秒检查。空间不足时优先回收最久未用的已结束任务；永久内容不足以腾出空间时会拒绝执行。

## 永久环境和文件

Dashboard 的 **Playground** 页面可创建永久 venv、安装永久 pip 包、上传永久文件和试运行 Python。聊天中的 `python_install` 只修改当前任务的临时包。

- 永久 venv：`<storage_path>/permanent/envs/<名称>`，用 `environment` 选择，例如 `main`。
- 永久文件：`<storage_path>/permanent/files`，脚本中通过 `/permanent/files` 读取。
- 共享永久包：`<storage_path>/permanent/packages`。

永久环境应在容器内通过管理页建立，宿主 macOS 的 venv 不能直接用于 Linux 容器。自动清理和 `python_reset` 都不会删除永久区。路径、镜像修改后需重载插件；已有磁盘映像保持原物理容量。

默认允许所有用户调用聊天工具，可在设置中关闭「所有人可用」以限制管理员。永久区维护由宿主 Dashboard 鉴权；主动插话不能调用沙盒。

## 从旧 Python MCP 迁移

`deploy/deploy_macos.py` 适用于 `/opt/shirobot/python-sandbox` 的既有部署。它校验传入 DLL 的 SHA-256，备份 AIChat DLL、配置和任务状态，复用原磁盘、永久内容及任务元数据，启用 AIChat 插件工具，并停用旧 Python MCP 和 LaunchAgent。其他 MCP 配置保留。部署失败会恢复 AIChat 和旧服务。

已安装的 Playground 可通过 `deploy/use_ghcr.py <镜像@sha256:摘要> <DLL的SHA256>` 切换到 GHCR。脚本需要与 `deploy_macos.py`、待部署 DLL 放在同一目录，会先拉取镜像、备份插件、保留存储配置，再验证原 `main` 环境及全部永久文件哈希。

## 验证

```sh
dotnet build ShiroBot.Plugin.Playground.csproj
dotnet run --project Tests/Verification/Verification.csproj
dotnet run --project Tests/Verification/Verification.csproj -- --live /path/to/storage /path/to/storage.sparsebundle
python3 Tests/Runtime/smoke.py ghcr.io/shirokaproject/playground-python:0.1.0
```

真实容器验证需要 macOS、Docker 和现有 `main` 永久环境，会创建并清理自己的任务和测试 venv。它检查 cgroup 限制、只读永久区、文件往返、临时 pip、永久环境维护、任务隔离、超时和 reset。
