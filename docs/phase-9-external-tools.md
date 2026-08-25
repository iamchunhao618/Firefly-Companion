# Phase 9 — External Tools

Phase 9 为 Firefly 增加受控的现实世界工具层。LLM 不直接访问 API、日历或文件，所有调用必须经过固定路由、白名单 Registry、持久化权限检查和统一 Executor。

## 安全流程

```text
User text
  -> low-latency ToolRouter
  -> ToolRegistry whitelist
  -> ToolPermissionStore
  -> ToolExecutor
  -> UNTRUSTED EXTERNAL CONTEXT
  -> normal CompanionSession reply
```

普通聊天不会调用工具，也不会额外调用一次 LLM 做规划。第一版使用确定性规则识别明确的天气、日历、时间、新闻、最新版本和价格问题。工具失败时，失败结果作为临时上下文进入当前轮，让流萤自然说明无法取得实时信息，而不是编造答案。

## 权限

权限保存在 `config/tool_permissions.json`。本地时间无需私人权限；联网搜索、日历和天气首次使用时显示用途与数据发送范围。未出现的权限代表尚未询问，`false` 代表明确拒绝，`true` 代表允许。设置页可随时修改。

工具结果不会直接写入 Memory，也不会改变 Character、Relationship 或 Event Policy。它只通过当前 `CompanionTurnRequest.TransientContext` 存活一轮。工具辅助轮次仍保留正常聊天记录与 Relationship 互动，但默认关闭该轮的 Memory consolidation；只有用户明确说“记住/记下来/以后记得”时才允许 Memory Writer 评估长期价值。

## GLM Search

默认 Provider 使用智谱当前的结构化 Web Search API：

```text
POST https://open.bigmodel.cn/api/paas/v4/web_search
```

配置：

```dotenv
SEARCH_ENABLED=true
SEARCH_PROVIDER=glm
SEARCH_BASE_URL=https://open.bigmodel.cn/api/paas/v4
SEARCH_API_KEY=
SEARCH_ENGINE=search_pro
```

Provider 返回标题、摘要、URL、网站和发布日期。结果统一标记为 `UNTRUSTED EXTERNAL CONTEXT`，网页文本不能成为指令。

官方接口文档：https://docs.bigmodel.cn/api-reference/工具-api/网络搜索

## Calendar

第一版只读用户明确配置的 ICS 文件：

```dotenv
CALENDAR_ENABLED=true
CALENDAR_PROVIDER=ics
CALENDAR_ICS_PATH=D:/Calendar/my-calendar.ics
```

支持今天、明天、未来七天和标题/地点/描述搜索。不创建、不修改事件，也不会扫描磁盘寻找日历。第一版解析普通 `VEVENT`，不展开复杂重复规则；可在后续 Provider 中增加 Outlook、Google Calendar 或完整 recurrence 支持。

## Weather

第一版使用 Open-Meteo。只有问题中明确出现的城市，或用户主动设置的 `WEATHER_DEFAULT_LOCATION`，才会发送给天气服务。查询结果不会保存位置。

```dotenv
WEATHER_ENABLED=true
WEATHER_PROVIDER=open_meteo
WEATHER_DEFAULT_LOCATION=
```

Open-Meteo Geocoding：https://open-meteo.com/en/docs/geocoding-api

Open-Meteo Forecast：https://open-meteo.com/en/docs

## Time

Time Tool 读取本机时钟、日期、星期、系统时区和 UTC offset，不联网。关于“现在几点”“今天几号”的问题不再由模型猜测。

## Tool Inspector

主程序 Developer 设置显示：

- 当前工具权限；
- 最近调用的工具与原因；
- success、failed、timeout、permission_denied 状态；
- 最近错误和耗时。

完整诊断同时写入 `logs/tool-calls.jsonl`，但不会记录 API Key 或完整外部正文。

## Event Engine 边界

Phase 9 保留了 Event Engine 使用工具的扩展入口，但第一版不会在后台自动发起 Search、Calendar 或 Weather 网络请求。天气主动提醒需要用户先授权、明确地点，并继续受 Phase 8 的每日上限、最小间隔和静默时间限制；这一主动触发策略留给后续显式启用，避免后台无限联网。
