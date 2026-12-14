# Filer R2 私有中转与事件触发拉取服务

GitHub Actions 将已发布的正式版与预览版校验并打包为确定性 USTAR 归档，上传至 Cloudflare R2 私有桶（`filer-stable` / `filer-preview`），再以通道独立的 HMAC-SHA256 签名调用 `POST https://124.222.25.118:8443/filer/updates/notify`。

腾讯云端按最小权限拆分三个组件：

1. `filer-r2-notify.service`（独立用户 `filer-r2-notify`）：仅监听 `127.0.0.1:9088`，通过 systemd `LoadCredential` 读取通道通知密钥，校验签名、时间窗（±300s）和字段格式后，原子写入 `/var/lib/filer-r2-queue/{stable,preview}/` 并立即返回 `202`。不持有任何 R2 或发布目录写权限。
2. `filer-r2-pull-stable.{service,path,timer}`（`ubuntu:www-data`）：监听正式事件队列目录变化，仅读取 `filer-stable` 桶只读凭据，Range 断点下载、校验完整 tar SHA-256 及内部 `SHA256SUMS.txt` 后，通过 stdin 交给 `/usr/local/bin/filer-mirror-receive.py` 原子更新正式镜像。
3. `filer-r2-pull-preview.{service,path,timer}`（`filer-preview:filer-preview`）：监听预览事件队列目录变化，仅读取 `filer-preview` 桶只读凭据，校验后交给 `/opt/filer-preview/receive` 原子更新预览镜像。

每 2 分钟的 `.timer` 仅用于对传输中断的未完成事件自动续传重试；队列中无待处理事件时立即退出，不请求 R2。

## GitHub Actions 配置

- Repository variables：
  - `FILER_R2_ENABLED=true`（设为其他值或删除即回退原有 SSH 直传通道）
  - `R2_ACCOUNT_ID`（32 位十六进制 Cloudflare 账号 ID）
  - `MIRROR_CA_PEM`（腾讯云 8443 镜像公开证书 PEM）
- Repository secrets：
  - 正式通道：`R2_STABLE_ACCESS_KEY_ID`、`R2_STABLE_SECRET_ACCESS_KEY`、`R2_STABLE_NOTIFY_KEY`
  - 预览通道：`R2_PREVIEW_ACCESS_KEY_ID`、`R2_PREVIEW_SECRET_ACCESS_KEY`、`R2_PREVIEW_NOTIFY_KEY`

## 回滚

将仓库变量 `FILER_R2_ENABLED` 设为 `false` 即可切回原 SSH 直传；如需停用腾讯云端接收，移除 Nginx `filer-r2-notify.conf` 引用并 reload，再停用 `filer-r2-notify.service` 与两组 `filer-r2-pull-*` 单元，不影响现有下载和反馈服务。
