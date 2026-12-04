# Grok Bot / 外部采集器 Webhook 接入契约（Schema v2）

## 1. 端点与鉴权

- **URL**：`POST http://<本机或Tailscale-IP>:19876/webhook/quota/{feedId}`
  - 示例（Codex 账号池）：`POST http://127.0.0.1:19876/webhook/quota/codex-pool`
- **Headers**：
  - `Content-Type: application/json`
  - `Authorization: Bearer <DESKWIDGETS_QUOTA_TOKEN>`
- **DeskWidgets 宿主环境变量**：
  - `DESKWIDGETS_QUOTA_TOKEN`（必填，未设置时不开启监听）
  - `DESKWIDGETS_QUOTA_WEBHOOK_PREFIX`（可选，默认 `http://127.0.0.1:19876/webhook/quota/`）
- **约束**：`feedId` 必须匹配 `^[a-z0-9_-]{1,48}$`，请求体不超过 256 KiB。

## 2. Codex 账号池推送示例（`codex-pool`）

```json
{
  "schemaVersion": 2,
  "feedId": "codex-pool",
  "title": "Codex 账号池 (4)",
  "provider": "codex",
  "updatedAt": "2026-12-04T09:40:00+08:00",
  "collectorStatus": "ok",
  "items": [
    {
      "id": "codex-acc-1",
      "name": "Codex #1",
      "status": "ok",
      "summary": "5h 剩 78% · 周剩 62%",
      "metrics": [
        { "label": "5h 窗口", "used": 22, "limit": 100, "unit": "%", "resetAt": "2026-12-04T13:00:00+08:00" },
        { "label": "周限额", "used": 38, "limit": 100, "unit": "%", "resetAt": "2026-12-08T00:00:00+08:00" }
      ]
    },
    {
      "id": "codex-acc-2",
      "name": "Codex #2",
      "status": "rate_limited",
      "summary": "5h 已耗尽 · 1h 12m 后恢复",
      "metrics": [
        { "label": "5h 窗口", "used": 100, "limit": 100, "unit": "%", "resetAt": "2026-12-04T10:52:00+08:00" }
      ]
    },
    {
      "id": "codex-acc-3",
      "name": "Codex #3",
      "status": "login_required",
      "summary": "会话过期，需重新登录",
      "loginUrl": "https://chatgpt.com/codex"
    }
  ]
}
```

## 3. Google AI Pro 多账号推送示例（`google-pro-1` / `google-pro-2`）

监控项（已去除 Gemini CLI）：Antigravity、Google One AI Credits、Gemini Web、AI Studio / Cloud Credits（及可选 Google One 存储空间）。

```json
{
  "schemaVersion": 2,
  "feedId": "google-pro-1",
  "title": "Google Pro #1",
  "provider": "google-pro",
  "updatedAt": "2026-12-04T09:40:00+08:00",
  "collectorStatus": "ok",
  "items": [
    {
      "id": "antigravity",
      "name": "Antigravity",
      "status": "ok",
      "summary": "剩余 68% · 2h 后重置",
      "metrics": [
        { "label": "窗口", "used": 32, "limit": 100, "unit": "%" }
      ]
    },
    {
      "id": "ai_credits",
      "name": "AI Credits",
      "status": "ok",
      "summary": "已用 420 / 1000",
      "metrics": [
        { "label": "月度", "used": 420, "limit": 1000, "unit": "credits" }
      ]
    },
    {
      "id": "gemini_web",
      "name": "Gemini Web",
      "status": "ok",
      "summary": "Pro 对话正常 · Deep Research 剩 15",
      "metrics": [
        { "label": "今日", "used": 5, "limit": 20, "unit": "次" }
      ]
    },
    {
      "id": "ai_studio",
      "name": "AI Studio",
      "status": "login_required",
      "summary": "登录态失效，点击重新登录",
      "loginUrl": "https://aistudio.google.com/"
    }
  ]
}
```

## 4. `status` 状态枚举

- `ok`：正常（蓝色进度条；`>=85%` 自动转橙红）
- `warning`：额度紧张（黄色高亮与徽标）
- `rate_limited`：触发限流（红色高亮、满条与“限流”徽标）
- `login_required`：登录态失效（黄色告警并渲染“重新登录”按钮，点击写入 `login.request`）
- `error`：采集异常（灰色提示）
