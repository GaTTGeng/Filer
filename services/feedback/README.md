# Filer 反馈服务（Cloudflare）

桌面端「反馈与支持 → 意见反馈」经 `diagnostics.submitFeedback` 发送至 **`POST https://api.filer.dpdns.org/filer/feedback`**。服务基于 Cloudflare Workers + D1 + R2 + Pages 构建，完成加密写入后返回 `201 {"id":"<UUID>"}`。测试或自托管时可在桌面进程配置 `FILER_FEEDBACK_URL=https://<主机>/filer/feedback`。

## 资源与域名

- Worker (`filer-feedback-api`): `https://api.filer.dpdns.org`（默认子域 `https://filer-feedback-api.gatt-filer.workers.dev`）
  - 客户端提交接口：`POST /filer/feedback`
  - Agent API 接口（`Authorization: Bearer <token>`，同样适用于管理员网页会话）：
    - 读取：`GET /filer/inbox/api/recent`、`GET /filer/inbox/api/recent/<UUID>`、`GET /filer/inbox/api/recent/<UUID>/attachments/<序号>`（与管理后台视图一致）
    - 删除：`DELETE /filer/inbox/api/recent/<UUID>`（删除反馈及全部关联 R2 附件）、`DELETE /filer/inbox/api/recent/<UUID>/attachments/<序号>`（仅删除单个 R2 附件并更新附件计数）
  - 健康检查：`GET /health`
- D1 (`filer-feedback-db`): 加密存储反馈正文、联系方式、诊断摘要、管理员备注、附件索引、管理员认证与 Agent 凭据摘要。
- R2 (`filer-feedback-storage`): 私有存储桶，AES-256-GCM 加密存放 PNG 截图与 TXT 附件。
- Pages (`filer-feedback-admin`): `https://inbox.filer.dpdns.org`（默认域名 `https://filer-feedback-admin.pages.dev`）
  - 通过 Service Binding (`FEEDBACK_API`) 同源代理 `/api/*` 到 Worker 的 `/filer/inbox/api/*`，保持 `HttpOnly; Secure; SameSite=Strict` 会话 Cookie。

## 数据与权限边界

- 仅接受类型、正文（最多 2,000 字符）、可选联系方式、最多 5 个合计 2 MiB 的附件（UTF-8 TXT 单个 ≤ 64 KiB；PNG 截图单个 ≤ 1 MiB、≤ 1,600 万像素）以及用户填写的可选错误提示。新版客户端主动提交时另附基础环境、近 30 分钟最多 64 条脱敏事件（可含一条此前运行的严重故障）、近 3 天按模块的告警和错误计数以及采集状态。旧版诊断格式仍可用。事件摘要不含原始日志正文、堆栈或任意属性。不接收原始文件名或图片元数据。桌面端只在发送副本中遮盖检测到的敏感文本，原文和原文件不改动；截图仍需提交人自行打码。
- 反馈正文、联系方式、基础环境、错误提示、诊断摘要、管理员备注和附件均使用 Workers Secret `FEEDBACK_ENC_KEY`（32 字节随机密钥）通过 AES-256-GCM 加密存储，并用记录 UUID 及附件序号作为 AAD。
- 管理员密码采用随机盐 + PBKDF2-HMAC-SHA256（100,000 次迭代）；修改密码会立即清除全部登录会话。
- API 凭据（`fi_...`）可读取与线上管理后台一致的完整反馈内容（含正文、联系方式、基础环境、错误提示、诊断摘要、管理员备注、附件元数据及附件文件下载），并可调用 `DELETE` 删除反馈或单个附件（同步清理 R2 存储）；但不可修改管理员密码、管理 API 凭据或触发其他仅限后台的管理接口。

## 域名自动续期（Cron Trigger）

- Worker 配置了每周定时触发器 `17 4 * * 1`（每周一 UTC 04:17 / 北京时间 12:17），使用 Workers Secret `DIGITALPLAT_API_TOKEN` 调用 DigitalPlat API 检查到期时间。
- 仅当免费域名剩余有效期 `<= 115` 天（安全落在 120 天免费续期窗口内）时才调用 `POST /domains/{domain}/renew`（`renewal_type: "free"`, `years: 1`），不会提前消耗积分；检查与续期记录写入 D1 `domain_renewals` 表，管理员可通过 `GET /api/domains` 查看或 `POST /api/domains/check` 手动触发一次检查。

## 测试与部署

在仓库根目录运行回归测试（无需外部网络）：

```bash
node --test services/feedback/worker/test/worker.test.mjs
dotnet test backend/tests/Filer.Host.Tests --filter FullyQualifiedName~FeedbackSubmission
```

### 首次初始化管理员

已有管理员且可以登录的部署跳过此步骤。新部署先为 Worker 配置自己的 D1、R2、域名与 `FEEDBACK_ENC_KEY`，再执行迁移。在可信设备的 Bash 终端（Windows 可用 Git Bash 或 WSL）运行，先在密码管理器中生成并保存一个独立的 16–128 字符随机密码：

```bash
cd services/feedback/worker
npx wrangler d1 migrations apply filer-feedback-db --remote
(
  set +x
  set -eo pipefail
  umask 077
  sql="$(mktemp -t filer-feedback-admin.XXXXXXXX)"
  trap 'rm -f -- "$sql"' EXIT
  IFS= read -r -s -p 'Initial admin password: ' password
  printf '\n' >&2
  printf '%s' "$password" | node scripts/bootstrap-admin.mjs > "$sql"
  unset password
  npx wrangler d1 execute filer-feedback-db --remote --file "$sql"
)
```

使用自定义数据库名时，两条 Wrangler 命令都替换为你的数据库名，并确认当前 Wrangler 账户正确。脚本复用 Worker 的密码派生函数，只生成含随机盐和密码哈希的 SQL，不把明文传给 Wrangler。不要把密码或生成的 SQL 放进仓库、工单或日志。初始化是一次性的；若管理员已存在，插入会失败并保留原密码。需要改密时请先登录管理后台。

### 部署 Worker 和 Pages

仓库使用 `.github/workflows/deploy-cloudflare.yml` 和仅限 `main` 分支的 `cloudflare-deploy` Environment 自动部署。部署令牌仍不需要 D1/R2 数据权限。自动推送和手动触发都会在部署前校验该服务整套已提交 D1 迁移的指纹，而不是只看本次改动；未登记或指纹不匹配时始终阻止部署。

首次启用或迁移变化时：

1. 按上文的数据库迁移命令处理生产库；在对应 Wrangler 配置目录执行 `npx wrangler d1 migrations list filer-feedback-db --remote`，确认没有未应用的迁移。已应用的迁移文件不要就地改写，需要变更时添加新的迁移文件。
2. 在要部署的 **main 提交** 的仓库根目录运行 `python3 scripts/cloudflare_migration_gate.py feedback`。确认远端迁移完成后，将输出登记为 GitHub `cloudflare-deploy` Environment 的变量 `FILER_FEEDBACK_D1_MIGRATIONS_SHA256`。不要提前登记待迁移版本。
3. 在 Actions 手动触发该服务的部署，或等待下一次相关代码合入。工作流不会自动执行 D1 迁移。

升级现有服务以接收新版诊断时，请先看[诊断上下文部署与验收](deploy-diagnostic-context.md)。

如需手动在本地 `services/feedback/worker` 中执行：

```bash
npx wrangler deploy

cd ../pages
npx wrangler pages deploy public --project-name filer-feedback-admin --branch main
```

部署完成后，用用户名 `admin` 和保存的密码登录你配置的 Pages 管理地址。
