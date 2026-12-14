# 反馈诊断上下文：部署与验收

先审阅并合并对应 PR，**在发布包含此改动的 Windows 版本前**，先部署 Cloudflare Worker，再部署管理后台 Pages。腾讯云、Nginx、更新镜像、D1 表结构、R2 桶、加密密钥和现有令牌都不需要修改。不要重跑初始化或执行数据库迁移。

## 1. 从合并后的提交部署

在有 Cloudflare 发布权限的终端执行。工作树须干净，确认 `main` 已包含这份文档和本次代码：

```bash
git switch main
git pull --ff-only
git status --short
git log -1 --oneline

(cd services/feedback/worker && npx wrangler whoami && npx wrangler deploy) &&
(cd services/feedback/pages && npx wrangler pages deploy public --project-name filer-feedback-admin --branch main)
```

现有 Worker 名为 `filer-feedback-api`，Pages 项目名为 `filer-feedback-admin`。检查命令输出确实指向现有账号与项目；不要另建 D1、R2 或新站点。只部署 Worker 也能让新客户端写入；后台要部署 Pages 后才显示新增字段。

## 2. 验收

1. 打开 `https://api.filer.dpdns.org/health` 应返回 `{"ok":true}`；登录 `https://inbox.filer.dpdns.org` 后，旧反馈应继续可读，且不会凭空补出新字段。
2. 用新预览版在 **测试机** 复现一次安全、可控的错误。紧接着提交带「验收」标记的反馈，错误提示填不含账号、路径或令牌的示例文本。核对客户端确实返回回执。
3. 打开这条反馈：应看到 Filer 完整版本、Windows 版本与架构、安装范围，以及主动填写的错误提示。若当前会话近 30 分钟有告警或异常，详情应标记定位事件，上下各最多 10 条且总计不超过 21 条。没有异常时没有事件表是正常结果。
4. 另提交一条含虚构网址的测试反馈，确认提交成功、回执说明已遮盖，后台只显示遮盖后的文本。不要用真实凭据测试。
5. 用现有只读凭据查 `GET /filer/inbox/api/recent/<回执 UUID>`，应读取新增的环境、错误提示和事件摘要，但仍看不到联系方式、后台备注、附件内容。不要将凭据贴到命令历史、工单或聊天。

## 数据范围和回退

- 事件来自桌面进程的内存缓冲，不读取或上传日志文件。只发送 UTC 时间、模块、级别、已知事件及允许的错误类型；不发送任意日志正文、堆栈、文件路径、主机名、账号或令牌。已知 Google Drive 阶段可区分授权、登记、挂载验证。新字段与正文一起加密，既有保留策略不变。
- 若只有显示问题，可只回退 Pages，同时保留新 Worker 兼容。新 Windows 版已发布后，**不要直接回退到只认识旧字段的 Worker**，否则新客户端提交会收到 400。先保留兼容的 Worker，或先停止投放新客户端再决定完整回退。已写入的 D1/R2 数据无需清理或迁移。
