# Filer Google OAuth 中转服务（Cloudflare Workers + D1）

面向受邀制（100 人以内）Google Drive 用户的最小无状态 OAuth 中转与白名单审批服务，部署于 `https://oauth.filer.dpdns.org`。

## 设计要点

1. **无需额外账号或邀请码**：用户在任意 Filer 客户端点击「登录 Google Drive」时，服务端先发起仅含非敏感权限（`openid email profile`）的身份验证（**不消耗 Google 的 100 用户敏感权限配额**）。
   - 若该 Google 账号尚未在受邀名单中，浏览器直接展示自助申请页，用户填写可选备注即可提交申请；
   - 管理员在 `https://oauth.filer.dpdns.org/admin` 一键批准（或提前手动添加邮箱）后，该 Google 账号在任意 Filer 客户端再次登录即可自动跳过申请进入 Drive 授权。
2. **不落明文令牌**：授权换取的 `refresh_token` 在内存中用客户端一次性 ECDH P-256 公钥 + HKDF-SHA256 + AES-256-GCM 加密后写入短期暂存表（TTL 120s），客户端取走即原子删除；刷新接口 `POST /oauth/google/refresh` 纯内存转发，不落库、不记日志。
3. **自动设备绑定与撤销生效**：首次授权完成时，客户端自动生成的 ECDSA P-256 设备公钥会绑定到该已批准的 Google 账号，后续刷新请求须带设备签名；管理员撤销某 Google 账号后，其名下全部设备的刷新请求立即失效。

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
node --test services/google-oauth/test/worker.test.mjs

cd services/google-oauth
npx wrangler d1 migrations apply filer-google-oauth-db --remote
npx wrangler deploy
npx wrangler secret put GOOGLE_CLIENT_ID
npx wrangler secret put GOOGLE_CLIENT_SECRET
```
