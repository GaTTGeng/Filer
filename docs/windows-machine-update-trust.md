# Filer 1.4.0 起：Windows 系统级更新的离线签名和 R2 分发

**仅发布普通 Release 不会授权系统级安装。** 先发布常规安装包，再由维护者离线签名并单独提升。公钥缺失时不启用签名通道，普通三件套、R2 镜像和 SSH 回退照旧。签名通道没有 SSH 降级路径，不向旧版客户端补发授权。

| 路径 | 正式通道 | 预览通道 |
| --- | --- | --- |
| 独立签名索引，相对于 `https://124.222.25.118:8443/filer/updates` | `/machine/latest.json` | `/preview/machine/latest.json` |
| 安装包，相对于同一基址 | `/releases/download/v{version}/{installer}` | `/preview/releases/download/v{version}/{installer}` |
| R2 私有桶 | `filer-stable` | `filer-preview` |

GitHub Release 仍然只含安装包、便携包和 `SHA256SUMS.txt`。**不要**把签名文件附加到 Release，也不要修改已发布的包。R2 通知的 HMAC 只证明传输请求来自拥有通知密钥的一方，不是软件发布者签名。普通镜像处理完成后，签名事件才可晋级。签名服务不依赖未入库的正式版接收器修改。

## 1. 首次准备：在合入首个预览前完成

**仅在可信、离线的签名机**上操作。使用 OpenSSL 3，准备独立受控目录；已有发布密钥时，跳过生成步骤，不要覆盖。示例为 Bash，命令须逐步检查返回值：

```bash
umask 077
mkdir filer-release-signing && cd filer-release-signing || exit 1
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:4096 -aes-256-cbc -out release-private.pem
openssl pkey -in release-private.pem -pubout -out machine-update-public.pem
openssl pkey -pubin -in machine-update-public.pem -outform DER | openssl dgst -sha256
```

密码仅在 OpenSSL 的本机交互提示中输入；加密私钥和密码分开备份。**私钥不得进入代码仓库、Actions、R2、腾讯云、客户端或聊天；只有公钥可以离开签名机。** 公钥是 Filer 应用自己的信任锚，不是 Windows 受信任根证书或 Authenticode 代码签名证书；首次管理员安装仍可能显示未知发布者。

把公钥文件经可信渠道交给发布机和腾讯云管理员，在各自机器上用最后一条命令逐一核对指纹。核对过的公钥也要随受信任的首次安装包提供给 Windows，不能让更新请求指定或从镜像临时取信。在线发布机上设置仓库 **Actions variable**（不是私钥）：

```bash
gh variable set FILER_MACHINE_PUBLIC_KEY_PEM --repo GaTTGeng/Filer < machine-update-public.pem
```

确认 [R2 既有配置](../services/r2-mirror/README.md) 生效：`FILER_R2_ENABLED=true`、`R2_ACCOUNT_ID`、`MIRROR_CA_PEM` 和两组分开的 R2 / HMAC 凭据。签名任务和 Windows 端分别使用预置公钥核对，不通过环境传递任何私钥密码。变更密钥须另行制定受控轮换方案，不得用新公钥直接覆盖已部署的信任锚。

## 2. 腾讯云：只更新接收脚本和两条只读路由

在装有现行 R2 服务的服务器上，从审查过的同一版仓库根目录执行，先备份原有脚本与 8443 站点配置。公钥置于仓库外，按实际位置设置 `PUB`。要求现有 Python 3.12 环境和系统 OpenSSL 3。先装校验模块和拉取端，最后更新通知端；保持两条通道原有用户、凭据、队列与定时器不变。

```bash
set -e
PUB=/path/to/verified/machine-update-public.pem
openssl pkey -pubin -in "$PUB" -outform DER | openssl dgst -sha256
sudo install -o root -g root -m 0644 "$PUB" /opt/filer-r2/machine-update-public.pem
sudo install -o root -g root -m 0644 scripts/r2_machine.py /opt/filer-r2/r2_machine.py
sudo install -o root -g root -m 0644 scripts/r2_pull.py /opt/filer-r2/r2_pull.py
sudo install -o root -g root -m 0644 scripts/r2_notify.py /opt/filer-r2/r2_notify.py
sudo install -o root -g root -m 0644 services/r2-mirror/machine-update.nginx.conf /etc/nginx/snippets/filer-machine-update.conf
sudo systemctl restart filer-r2-notify.service
sudo systemctl is-active filer-r2-notify.service filer-r2-pull-{preview,stable}.{path,timer}
```

`/opt/filer-r2` 和公钥必须由 root 管理、对服务账号不可写。拉取进程以 `-I` 运行，从自身所在的已受保护目录读取配套验证模块；**不用**在 `/etc/filer-r2` 下放公钥，该目录由 systemd 隔离。现行拉取单元已可写各自发布根，未新增服务和写入权限，无需重启正在工作的拉取任务。不存在的两个旧反馈目录不应妨碍启动，勿恢复旧服务单元。

在 **现有** 8443 HTTPS `server` 内加一次 `include /etc/nginx/snippets/filer-machine-update.conf;`，不要替换原有站点、通知或更新配置。执行 `sudo nginx -t && sudo systemctl reload nginx`。两个索引首次发布前应为 404；只允许 GET/HEAD，目录、临时文件和其他路径不对外开放。若在更外层已有通配符代理，先核实精确匹配确实生效。

## 3. 每一版：先核对发布的精确字节

以预览为例。只允许已经发布、未废弃、与通道相符的最新版本，最低版本基线为 `1.4.0`。`tag` 使用实际的完整标签，`version` 不含前导 `v`。先核对 main 对应的提交、测试结果和打包来源，在受信任的在线发布机选一个全新的工作目录：

```bash
set -euo pipefail
channel=preview
tag=v1.4.0-release.g0123456789ab   # 改为实际标签
version=${tag#v}
name="Filer-$version-win-x64-setup.exe"
gh release download "$tag" --repo GaTTGeng/Filer --pattern "$name" --dir .
digest=$(gh api "repos/GaTTGeng/Filer/releases/tags/$tag" | jq -er --arg n "$name" '.assets[] | select(.name==$n) | .digest | select(test("^sha256:[a-f0-9]{64}$"))')
printf '%s  %s\n' "${digest#sha256:}" "$name" | sha256sum -c -
```

另用已核实的镜像证书和固定公钥下载腾讯云对应版本的完整安装包，计算 SHA-256 并与独立的 GitHub 结果比对。不要只检查 HEAD、同源哈希、Actions 成功或通知 202。如标签被下一次预览淘汰或任一结果不符，停止操作。仅将已核实的安装包字节和经审查的 `scripts/sign-machine-update.py` 转到离线签名机，再次比对哈希。不要在签名机上运行安装包。

## 4. 离线授权、在线提升

**仅在签名机**使用 Python 3.11+ 和 OpenSSL 3。维护本地审批记录（通道、序号、提交、版本、SHA-256、UTC 有效期）。示例序号仅适用于首次使用的预览通道：

```bash
python3 scripts/sign-machine-update.py \
  --installer Filer-1.4.0-release.g0123456789ab-win-x64-setup.exe \
  --version 1.4.0-release.g0123456789ab --sequence 1 --days 7 \
  --private-key /path/to/offline/release-private.pem --output signed-preview-1
```

签名为 RSA-PSS/SHA-256，盐长 32，RSA 3072–8192 位。仅移出新目录内的 **两个公开文件**：`machine-update.json` 和 `machine-update.sig`。签名覆盖 JSON 原始字节及结尾换行，不要重排、重写、转码或复制粘贴内容。有效期 1–30 天，维护各机器时钟。正式与预览的序号单独严格递增，预览的提交哈希不是排序依据。为同一版同一字节续签也须使用更高的序号，过期不重置序号。

**回到在线发布机**，在含有两个公开文件的目录中重新确认 `channel` 和 `tag`，并核对签名后手动触发 `main` 上的独立任务：

```bash
set -euo pipefail
channel=preview
tag=v1.4.0-release.g0123456789ab   # 改为实际标签
openssl dgst -sha256 -verify /path/to/verified/machine-update-public.pem \
  -signature machine-update.sig -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:digest \
  -sigopt rsa_mgf1_md:sha256 machine-update.json
gh workflow run promote-machine-update.yml --repo GaTTGeng/Filer --ref main \
  -f channel="$channel" -f tag="$tag" \
  -f manifest="$(openssl base64 -A -in machine-update.json)" \
  -f signature="$(openssl base64 -A -in machine-update.sig)"
```

工作流校验签名、版本、通道、有效期及 GitHub 安装包字节数和 SHA-256。它仅上传一个不超过 32 KiB 的公开授权封套到对应私有桶的 `machine/<tag>/<sha256>.json`，通过现有 HMAC 通知链发送 `kind=machine` 的独立事件，**不**创建新的 Release、改标签或重新上传安装包。

## 5. 验收与停用

- 腾讯云：查看 `sudo journalctl -u filer-r2-pull-preview.service -n 50 --no-pager`，核对 `preview machine <tag>: published`。普通安装包若暂未落地，队列按现行定时器重试，最多 8 次；排查先核对普通索引、安装包和公钥。过期、错签、错通道、字节冲突、序号倒退均不得推进索引。不可直接篡改已处理记录；恢复前置条件后，用更高序号重新签发。
- 外部：使用既有证书与公钥校验读取所属通道的签名索引（不是普通的 `releases/latest`）。响应必须是精确、紧凑的 `{"manifest":"<Base64>","signature":"<Base64>"}` 加 LF。将两字段分别解码，与离线文件逐字节比对，再核对签名和完整安装包哈希。Windows 必须自行用受保护的公钥、上次接受的序号、获准通道及实际安装包重新验证，不能信任服务端单独给出的结论。
- 预览 A：先对首次包含完整组件的 1.4.0 预览签发并验收，再由用户手动安装一次，确认 Windows 记录了**匹配当前安装版本**的已签名基线。确认前不要合入作为下一轮验收的 #114 或其他新改动。预览 B：获准合入后对新版本重复上述流程，序号高于 A，验证自动更新、重启和故障恢复。正式版需另行明确批准；不得用预览授权发布正式版。
- 回滚：暂停签名任务，在 Nginx 对两个签名索引精确返回 404（保留目录拒绝规则），测试后 reload。不要删除已存在的受信任序号、签名索引或普通安装包，也不要允许 Windows 回退到无签名安装。若怀疑私钥失陷，停止签发并经独立受信任方式更新客户端信任锚，不能仅替换镜像公钥。

## 6. Windows：一次首装与下一版验收

- 打包任务会把 `FILER_MACHINE_PUBLIC_KEY_PEM` 的公开内容连同更新服务放进安装包。正式打包从 1.4.0 起缺少公钥会失败，请**在合并前**配置变量。便携包不装服务；选择“仅当前用户”也不会注册机器服务。
- 在腾讯云完成第 2 节配置，并签发、提升、验包首装预览（A）之后，才用管理员批准的方式打开从 GitHub 核对过 SHA-256 的安装包。选择“为所有用户安装”，目录保留默认 `C:\Program Files\Filer`，不要选择自定义目录或临时复制目录。首装可能出现 Windows 未知发布者提示；这是应用自有签名和 Authenticode 的区别。
- 安装应自动注册并启动 `FilerMachineUpdate`。打开 Filer，在更新界面检查一次；首装登记只接受签名索引中与当前版本完全相同的 A。也可在 PowerShell 核对：

  ```powershell
  Get-Service FilerMachineUpdate
  & "$env:ProgramFiles\Filer\machine-updater\Filer.MachineUpdater.exe" --status
  ```

  `Running` 和 `ready` 都确认后，才安排合并 #114。若报 `unenrolled`，先查 A 签名索引和版本，**不要**把签名索引切成 B，也不要为此再装一次。
- #114 的 B 预览仍需独立验包、签名、提升。然后在 A 上检查更新：有传输时等待传输结束，保留标签页和会话；退出后由服务复验签名、序号和安装包，安装到新目录，桌面以原用户身份重开。服务不会以 SYSTEM 打开交互窗口，不接收调用方指定的路径、URL、命令或安装参数。
- 不打断使用的验收必须从已包含此修复的版本开始。用 A 升到首个包含修复的 B 时，A 仍可能走旧的重启逻辑；从 B 接收更高签名序号的 C 才能验证新行为。
- 下载并校验 C 后，留在工作区继续操作：只出现设置提示，窗口不得自行关闭。测试两条路径：主动点“重启更新”应重新打开 Filer；不点击而正常关闭，后台验证并应用，期间不得弹出或自动重新打开 Filer。随后从原快捷方式打开应直接进入 C（可以在后台阶段立即点快捷方式，等待完成后进入 C）。
- 检查 B 重启后版本、工作区和标签页；做一次正在传输的测试，确认不被强关。若试启动失败，原快捷方式继续使用上一有效版本。安装成功和退出失败不等于通过：必须看到 B 正常恢复 UI 并确认激活。机器槽不自动删除仍可能被别的会话占用的旧目录，卸载时一并清理；系统级自动更新可由管理员停止和禁用 `FilerMachineUpdate`，不会改动用户数据。
