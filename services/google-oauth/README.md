# Filer Google OAuth 中转服务（Cloudflare Workers + D1）

面向受邀制（100 人以内）Google Drive 用户的最小无状态 OAuth 中转与白名单审批服务，部署于 `https://oauth.filer.dpdns.org`。

## 设计要点

1. **无需额外账号或邀请码**：用户在任意 Filer 客户端点击「登录 Google Drive」时，服务端先发起仅含非敏感权限（`openid email profile`）的身份验证（**不消耗 Google 的 100 用户敏感权限配额**）。
   - 若该 Google 账号尚未在受邀名单中，浏览器直接展示自助申请页，用户填写可选备注即可提交申请；
   - 管理员在 `https://oauth.filer.dpdns.org/admin` 一键批准（或提前手动添加邮箱）后，该 Google 账号在任意 Filer 客户端再次登录即可自动跳过申请进入 Drive 授权。
2. **不落明文令牌**：授权换取的 `refresh_token` 在内存中用客户端一次性 ECDH P-256 公钥 + HKDF-SHA256 + AES-256-GCM 加密后写入短期暂存表（TTL 120s），客户端取走即原子删除；刷新接口 `POST /oauth/google/refresh` 在内存中转发令牌，不写明文令牌或日志。数据库仅保存刷新令牌的 SHA-256 指纹，以及对应的 Google 账号和设备公钥绑定。
3. **自动设备绑定与撤销生效**：首次授权完成时，客户端自动生成的 ECDSA P-256 设备公钥会绑定到该已批准的 Google 账号，后续刷新请求须带设备签名；同一设备上的多个 Google 账号独立授权；撤销某个账号会使其所有设备的刷新失效，不影响该设备上的其他账号。

## 点击登录后提示需要私有本地数据库

使用 Windows 默认内置网关时，Filer 会在发起 Google 登录前尝试修正网关目录从上级继承的额外访问权限。它不会重置已有 OpenList 数据库，也不会修改上级 Filer 目录；自定义目录、显式共享、非预期所有者或重解析点仍不会被自动修复。权限或 SQLite 配置无法验证时，不会继续授权。

## 浏览器授权成功，但桌面端挂载超时

中转只处理登录和令牌刷新。读取目录和文件由客户端内置 OpenList 访问 Google Drive API（`www.googleapis.com`），不经过 OAuth Worker。浏览器显示授权成功不代表该 API 的网络线路可用。

Windows 上，内置网关可继承用户手动配置、且跳过规则可以完整转换的静态 HTTPS 代理。已有 `HTTPS_PROXY` 或 `ALL_PROXY` 不会被覆盖；不自动转换 PAC、自动检测或无法等价保留的跳过规则（例如 `<local>`）。若已配置 `HTTP_PROXY`，且继承 HTTPS 代理需要修改共享的 `NO_PROXY`，则不自动继承。本地回环连接仍不走代理。调整网络设置后，完全退出 Filer（包括托盘）并重新打开，使后台网关重新启动，再试挂载。

若系统使用不支持自动继承的设置，可按自己信任的网络配置，在启动 Filer 的同一终端设置 `HTTPS_PROXY`，按需保留已有的 `NO_PROXY` 规则。不要把代理凭据写入工单或日志。此客户端修改不需要重新部署 OAuth Worker、迁移 D1 或修改腾讯云。

## Google Cloud 配置参数

- 应用类型：**Web application**
- Authorized redirect URI：`https://oauth.filer.dpdns.org/oauth/google/callback`
- 首页链接：`https://oauth.filer.dpdns.org/`
- 隐私政策链接：`https://oauth.filer.dpdns.org/privacy`
- Workers Secrets：
  - `GOOGLE_CLIENT_ID`
  - `GOOGLE_CLIENT_SECRET`

## 测试与部署

```bash
node --test services/google-oauth/test/*.test.mjs

cd services/google-oauth
npx wrangler d1 migrations apply filer-google-oauth-db --remote
npx wrangler deploy
npx wrangler secret put GOOGLE_CLIENT_ID
npx wrangler secret put GOOGLE_CLIENT_SECRET
```

### 首次初始化管理员

已有管理员且可正常登录的部署跳过此步骤。新部署执行上述 D1 迁移后，在 `services/google-oauth` 目录下、用可信设备的 Bash（Windows 可用 Git Bash 或 WSL）执行以下命令。先在密码管理器中生成并保存一个独立的 16–128 字符随机密码：

```bash
(
  set +x
  set -eo pipefail
  umask 077
  sql="$(mktemp -t filer-google-oauth-admin.XXXXXXXX)"
  trap 'rm -f -- "$sql"' EXIT
  IFS= read -r -s -p 'Initial admin password: ' password
  printf '\n' >&2
  printf '%s' "$password" | node scripts/bootstrap-admin.mjs > "$sql"
  unset password
  npx wrangler d1 execute filer-google-oauth-db --remote --file "$sql"
)
```

先核对 Wrangler 账户和数据库；自托管时替换为自己的数据库名。脚本和 Worker 使用同一套随机盐与 PBKDF2 密码派生逻辑，Wrangler 不接收明文。不要把密码或临时 SQL 放进仓库、工单或日志。已存在管理员时这条插入会失败，原密码不变；改密请用已登录的管理后台。初始化后在 `/admin` 用用户名 `admin` 登录。

### 已部署服务升级

仓库使用 `.github/workflows/deploy-cloudflare.yml` 和仅限 `main` 分支的 `cloudflare-deploy` Environment 自动部署。部署令牌仍不需要 D1/R2 数据权限。自动推送和手动触发都会在部署前校验该服务整套已提交 D1 迁移的指纹，而不是只看本次改动；未登记或指纹不匹配时始终阻止部署。

首次启用或迁移变化时：

1. 按上文的数据库迁移命令处理生产库；在对应 Wrangler 配置目录执行 `npx wrangler d1 migrations list filer-google-oauth-db --remote`，确认没有未应用的迁移。已应用的迁移文件不要就地改写，需要变更时添加新的迁移文件。
2. 在要部署的 **main 提交** 的仓库根目录运行 `python3 scripts/cloudflare_migration_gate.py google-oauth`。确认远端迁移完成后，将输出登记为 GitHub `cloudflare-deploy` Environment 的变量 `FILER_GOOGLE_OAUTH_D1_MIGRATIONS_SHA256`。不要提前登记待迁移版本。
3. 在 Actions 手动触发该服务的部署，或等待下一次相关代码合入。工作流不会自动执行 D1 迁移。

先暂停旧服务处理授权和刷新，应用 D1 迁移后再部署新 Worker。旧记录不含令牌指纹，无法安全回填，已有挂载需要重新授权；已批准的账号无需重新申请。
