# NFS 连接与排障指南

## NFSv4.1

在「挂载 NFS 导出」选择 **NFSv4.1 (实验)**，填写服务端、TCP 端口（默认 2049）和已获授权的 AUTH_SYS UID/GID。此模式不调用 Portmap 或 mountd，不会降级连接 NFSv3。只在可信网络使用：AUTH_SYS 不加密传输，仅声明数字身份。此版本不支持特权源端口或 Kerberos。

- 「浏览伪根目录」列出服务端伪根下可见的一级目录。单击目录填入导出路径，再点「浏览此路径」查看下一层。例如选择 `/projects` 后，可继续查找 `/projects/team`。每次只列举一层，不自动递归扫描，也不会创建挂载。列表只代表可见的候选目录，不是完整导出清单。
- 「上一级」只改变正在浏览的目录，不会改写导出路径。点「选择当前目录」可挂载当前层级（包括 `/`）。若伪根禁止列举，可直接填写管理员提供的路径，浏览该路径或直接挂载。此路径不一定等同于服务器本地路径。
- 初次切换为只读。验证浏览、QuickLook、下载、侧边栏健康状态后，可编辑配置并重新挂载以启用写入。简介面板可修改 POSIX 权限位，并按需查看服务端返回的 ACL（按顺序显示主体、权限掩码和标记，不支持编辑 ACL）。服务端返回名称而非数字时不猜测 UID/GID。修改模式位可能影响服务端 ACL。
- 简介中的 `AUTH_SYS UID:GID` 是挂载时配置的身份，`属主 UID:GID` 是项目的数字所有者和组。服务端仅返回名称时，数字字段显示 `--`，可点「查看 NFSv4 ACL」查看服务端返回的名称。权限位以四位八进制显示，`s/S` 表示 setuid 或 setgid，`t/T` 表示粘滞位；大写表示对应的执行位未设置。未返回权限位时显示「权限未知」，不会当作 `0000` 或允许修改。
- 上传先在目标目录创建独立临时文件，写入确认后再发布。禁止覆盖时依赖服务端支持硬链接（LINK），不支持时保留现有目标并报告失败；覆盖使用 RENAME 替换文件，不保留旧文件 ACL。连接中断可能遗留 `.filer-*.tmp`，请核对实际结果后再重连或重试。
- 服务端重启、会话过期或请求中断后，使用侧边栏「重新连接」建立新会话。不会自动重放写入或恢复打开的文件、锁及委派。仅支持单连接、单槽、非 pNFS 的常规文件工作流，非完整协议实现。
- Filer 将 NfsSharp.Protocol 的 XDR、RPC、位图、状态和数据模型适配到自己的存储接口。NfsSharp.Client 1.5.0 的稳定路径是 v3；实验性高层 V4Client 仅支持 v4.0，会在连接前拒绝 v4.1/v4.2。Filer 的 v4.1 继续使用自有会话实现，不经过该高层客户端。会话和属性参照 [RFC 8881](https://www.rfc-editor.org/rfc/rfc8881.html) 和 [RFC 5662](https://www.rfc-editor.org/rfc/rfc5662.html)。

### 在隔离的 Docker 测试环境验证

只在专用测试机运行，先确认本机 2049 端口空闲。测试会在回环地址的 Ganesha 内存导出中创建和删除临时测试数据，不要指向真实共享。

```bash
docker compose -f compose.integration.yml up -d --build --wait
FILER_RUN_NFSV41_INTEGRATION=1 dotnet test backend/tests/Filer.Host.Tests/Filer.Host.Tests.csproj --filter 'FullyQualifiedName~Nfs41IntegrationTests'
docker compose -f compose.integration.yml down --volumes
```

验证伪根、只读、重连、文件增删改查、POSIX/ACL 查询、QuickLook、流式上传、跨导出传输及 JSON-RPC。Linux 内核服务端和不同 NAS 的 ACL/身份映射、硬链接策略可能不同，上线前仍需在隔离共享中验证。

## NFSv3

> 本文档面向首次在 Windows 上通过 **Filer** 连接 Linux / NAS NFSv3 服务端的用户，涵盖 `/etc/exports` 配置、`rpcbind` 与端口说明、Windows/Linux 防火墙排查以及常见错误定位。

---

## 1. 快速连通性检查清单

在 Filer 中点击左下角 **「挂载 NFS 共享盘」** 之前，建议按顺序确认以下 4 项：

1. **服务端已启用 NFSv3 与 `rpcbind`**：Filer v1.0 主推成熟的 **NFSv3 (TCP)**，依赖 Portmap (`rpcbind`) 探测导出目录与 `mountd` 端口。
2. **端口可达**：Windows 客户端可以连通服务端的 TCP `111`（`rpcbind`）、TCP `2049`（`nfsd`）以及 `mountd` 端口。
3. **`/etc/exports` 允许非特权源端口或已匹配权限**：Windows 普通权限进程默认使用 `> 1024` 的高端口发起连接，Linux 导出项需要配置 `insecure`（或在 Filer 中以管理员身份勾选「使用特权源端口」）。
4. **UID / GID 匹配**：Filer 挂载面板中的 `AUTH_SYS UID` / `GID`（默认 `1000:1000`）对目标目录具备读写权限。

---

## 2. Linux 服务端 `/etc/exports` 配置

### 2.1 `insecure` 选项与特权源端口说明

Linux 内核 NFS 服务端默认启用 `secure` 选项，要求客户端 TCP 源端口 `< 1024`。在 Windows 上，普通用户进程绑定 `< 1024` 端口可能受限或被安全策略拦截，因此：

- **推荐方式（服务端配置 `insecure`）**：在 `/etc/exports` 中为导出目录显式添加 `insecure`，Filer 中保持「使用特权源端口」**不勾选**即可。
- **替代方式（保留服务端 `secure`）**：若受策略限制无法修改服务端 `/etc/exports`，可在 Filer 挂载弹窗中勾选 **「使用特权源端口」**（必要时以管理员身份运行 Filer）。

### 2.2 UID / GID 映射（`AUTH_SYS`）

NFSv3 使用 `AUTH_SYS` 传递客户端声明的 `UID` 与 `GID`：

- 在 Filer 挂载弹窗中填写的 **AUTH_SYS UID / GID**（默认 `1000` / `1000`）应与 Linux 服务端上该目录所属用户一致（可通过 `id <username>` 和 `ls -ld /srv/share` 查看）。
- 如果希望局域网内所有客户端统一映射为服务端固定用户，可使用 `all_squash,anonuid=1000,anongid=1000`。
- 注意 Linux 默认开启 `root_squash`：即使在 Filer 中填 `UID=0`，服务端也会将其降权为 `nobody/nogroup`；除非确有需要且处于受信任内网，不建议开启 `no_root_squash`。

### 2.3 推荐的 `/etc/exports` 示例

```text
# 允许 192.168.10.0/24 网段以读写方式访问，兼容 Windows 非特权源端口，并统一映射为 UID/GID 1000
/srv/datasets 192.168.10.0/24(rw,sync,no_subtree_check,insecure,all_squash,anonuid=1000,anongid=1000)

# 若仅需只读共享：
/srv/archive  192.168.10.0/24(ro,sync,no_subtree_check,insecure)
```

修改后在服务端执行以下命令使配置生效并自检：

```bash
# 重新加载导出表
sudo exportfs -ra

# 查看当前生效的导出条目及选项
sudo exportfs -v

# 验证 rpcbind 与 mountd 是否正常返回导出列表
showmount -e 127.0.0.1
```

---

## 3. `rpcbind`、NFSv3 与 `mountd` 端口说明

NFSv3 涉及三个核心 RPC 服务：

| 服务 | 默认端口 | 协议 | 用途 |
| --- | --- | --- | --- |
| `rpcbind` / Portmap | `111` | TCP（推荐）/ UDP | 服务端口映射；Filer 点击 **「探测导出目录」** 时必须访问此端口 |
| `nfsd` | `2049` | TCP | NFSv3 核心文件读写、目录列举、属性查询 |
| `mountd` | 动态端口（建议固定，如 `20048`） | TCP | 处理导出列表查询与 `MOUNT` / `UMOUNT` 句柄获取 |

### 在 Linux 上固定 `mountd` 端口（跨越防火墙时必做）

如果服务端启用了防火墙，`mountd` 每次重启分配随机端口会导致「能探测到 111/2049，但挂载超时」。建议固定为 `20048`：

**Ubuntu / Debian / RHEL / Fedora（systemd 新版 `/etc/nfs.conf`）：**

```ini
[mountd]
port = 20048
```

修改后重启 NFS 服务并验证注册端口：

```bash
sudo systemctl restart rpcbind nfs-server
rpcinfo -p localhost | grep -E "portmapper|nfs|mountd"
```

确认输出中 `portmapper` 为 `111`、`nfs` 为 `2049`、`mountd` 为 `20048`。

---

## 4. 防火墙配置与连通性测试

### 4.1 Windows 防火墙排查

在 Windows 上打开 PowerShell，测试到 NFS 服务端的 TCP 端口连通性（将 `192.168.10.88` 替换为你的服务端 IP）：

```powershell
Test-NetConnection -ComputerName 192.168.10.88 -Port 111
Test-NetConnection -ComputerName 192.168.10.88 -Port 2049
Test-NetConnection -ComputerName 192.168.10.88 -Port 20048
```

- 若 `TcpTestSucceeded : False`，请检查：
  1. Windows 当前网络配置文件是否为 **专用网络（Private）**，以及 Windows Defender 防火墙或第三方安全软件是否拦截了 `Filer.Desktop.exe` 的出站 TCP 连接。
  2. 服务端主机防火墙或路由器/VLAN ACL 是否放行了上述端口。

### 4.2 Linux 服务端防火墙放行示例

**Ubuntu / Debian (`ufw`)：**

```bash
sudo ufw allow from 192.168.10.0/24 to any port 111 proto tcp
sudo ufw allow from 192.168.10.0/24 to any port 2049 proto tcp
sudo ufw allow from 192.168.10.0/24 to any port 20048 proto tcp
```

**RHEL / Rocky / CentOS / Fedora (`firewalld`)：**

```bash
sudo firewall-cmd --permanent --add-service=nfs
sudo firewall-cmd --permanent --add-service=rpc-bind
sudo firewall-cmd --permanent --add-service=mountd
sudo firewall-cmd --reload
```

---

## 5. 常见错误与解决方法

| 现象 / 错误提示 | 常见原因 | 排查与解决方法 |
| --- | --- | --- |
| **探测导出目录失败 / 连接超时** | 服务端 `rpcbind` 未启动，或 `111` / `mountd` 端口被防火墙拦截 | 在服务端执行 `sudo systemctl status rpcbind nfs-server`；按第 3、4 节固定 `mountd` 端口并放行防火墙 |
| **已连接但返回 0 个导出目录** | `/etc/exports` 未配置当前网段，或未执行 `exportfs -ra` | 检查 `/etc/exports` 中的客户端 IP/CIDR 是否包含当前 Windows 主机，执行 `sudo exportfs -ra && showmount -e localhost` |
| **挂载被拒绝（`MOUNT` 失败 / `ACCESS`）** | 服务端启用了 `secure`（默认）且 Filer 使用了非特权端口 | 在服务端 `/etc/exports` 中添加 `insecure` 并执行 `sudo exportfs -ra`，或在 Filer 中勾选「使用特权源端口」 |
| **可浏览目录但无法新建 / 写入 / 修改 POSIX 权限（`NFS3ERR_ACCES`）** | `AUTH_SYS UID/GID` 与服务端目录属主不匹配，或目录权限不足 | 确认服务端目录权限 `ls -ld <export>`，在 Filer 中填入对应 `UID`/`GID`，或在 `/etc/exports` 中配置 `all_squash,anonuid=...,anongid=...` |
| **提示只读文件系统（`NFS3ERR_ROFS`）** | 服务端导出为 `ro`，或 Filer 中勾选了「只读挂载」 | 检查 `/etc/exports` 是否为 `rw`，并确认 Filer 挂载表单未勾选「只读挂载」 |
| **侧边栏显示「已断开」红色状态** | 网络波动、休眠唤醒或服务端重启导致 TCP 会话中断 | 点击侧边栏该卷右侧的 **一键重连** 按钮，或在主视图错误页点击 **一键重连**；Filer 会保留原配置重新建立会话 |

---

## 6. 收集诊断日志

如果上述步骤仍无法定位问题，可在 Filer 中导出结构化日志以便反馈：

1. 点击窗口右上角 **⚙️（偏好设置与诊断）→ 打开日志目录**；
2. 或直接在 Windows 资源管理器中访问 `%LOCALAPPDATA%\Filer\logs`；
3. 日志按天滚动记录（`filer-YYYYMMDD.log`，默认保留 7 天，已自动脱敏凭据信息），提交 Issue 时可附上对应时间段的错误片段与服务端 `exportfs -v` 输出（注意隐去敏感 IP/路径）。
