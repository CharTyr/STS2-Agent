# STS2 AI Agent Mod — HTTP API

状态：可实现
协议版本：`2026-03-11-v1`

---

## 约束

- 协议基于 `HTTP + JSON`
- 默认监听 `http://127.0.0.1:8080`
- 响应类型固定为 `application/json; charset=utf-8`
- 新增字段必须向后兼容，不删除既有字段
- 机器可读 OpenAPI 3.1 / JSON Schema：[`openapi.json`](openapi.json)。它由 `scripts/api_schema.py` 从 Router 路由、C# wire payload 记录和本页已受验证的共享词汇生成；不要手改，改动后运行 `python scripts/api_schema.py`。`python scripts/check_verification_gates.py --only api-schema` 会逐字节拒绝过期产物。

---

## 通用响应格式

**线上是紧凑 JSON**：响应体不带缩进与空格（`{"ok":true,...}`），本文档里的示例为了可读性才展开。
这一条不是风格问题——把本文档所有真实响应示例去掉缩进后，**35.6% 的字节都是排版**（嵌套最深的战斗状态
是 44%），而读这些响应的是解析器：MCP sidecar、外部 agent、验证脚本。对 agent 来说这些字节就是每个
决策都要付的 token。想人眼读就自己过一遍 `jq .`：

```bash
curl -s http://127.0.0.1:8080/state | jq .
```

字段名仍然是 PascalCase，这一点是契约（`JsonHelperTests` 钉着）。

### 成功

```json
{
  "ok": true,
  "request_id": "req_20260310_120000_1234",
  "data": { ... }
}
```

### 失败

```json
{
  "ok": false,
  "request_id": "req_20260310_120000_1234",
  "error": {
    "code": "invalid_action",
    "message": "Action is not available in the current state.",
    "details": { "action": "end_turn", "screen": "MAP" },
    "retryable": false
  }
}
```

---

## 错误码

| 错误码 | HTTP 状态码 | 含义 | 可重试 |
| --- | --- | --- | --- |
| `invalid_request` | 400 | 请求体缺少必要字段或格式非法 | 否 |
| `not_found` | 404 | 路由不存在 | 否 |
| `invalid_action` | 409 | 当前状态下不能执行该动作 | 否 |
| `invalid_target` | 409 | 目标索引超出范围 | 否 |
| `action_in_flight` | 409 | 已有动作正在执行（含它正在等待的状态转换）。本次请求**没有执行、也没有排队**：等上一个动作的响应返回、重新读一次 `/state` 再重试。详情带 `in_flight_action`，即占用中的动作名 | 是 |
| `state_unavailable` | 503 | 游戏状态暂时不可安全读取（如正在过渡） | 是 |
| `unavailable` | 503 | 双层策略面（`GET`/`POST /strategy`、MCP 工具 `get_planner_briefing`/`update_play_strategy`）所在的实例没有绑定策略存储（如离线测试环境）。正常游戏内实例不会出现 | 是 |
| `forbidden_actor` | 403 | 多人场景下试图为其它角色执行动作 | 否 |
| `mcp_disabled` | 403 | 请求 /mcp 但原生 MCP 未开启 | 否 |
| `screenshot_unavailable` | 409 | 游戏视口还不能截图 | 是 |
| `session_not_ready` | 409 | 会话尚未就绪（如组队未完成） | 是 |
| `pause_pending` | 409 | 暂停尚未完成，需稍后重试 | 是 |
| `internal_error` | 500 | 服务内部异常 | 否 |
| `listener_error` | 500 | HTTP 监听循环本身抛异常（不是某个路由处理失败）。此时连接可能已经不健康，重试之前先用 `GET /health` 确认服务还在 | 是 |
| `local_only` | 403 | 该端点只接受本机（loopback）请求 | 否 |
| `untrusted_origin` | 403 | 请求带有 `Origin` 头（来自网页）、`Sec-Fetch-Site` 为跨站（如网页内嵌的 `<img>`），或 `Host` 不是本机回环地址加本服务端口（DNS rebinding）；本机脚本和 MCP 客户端不会触发 | 否 |
| `companion_session_required` | 403 | 需要有效的 AI 队友会话令牌（见下） | 否 |
| `companion_not_ready` | 409 | 队友实例尚未就绪，无法响应控制 | 是 |
| `not_host` | 409 | 在 `companion` 实例上调用了只属于主窗口的 `POST /teammate/control` | 否 |
| `teammate_control_failed` | 409 | `POST /teammate/control` 未能确认队友的开始 / 暂停：还没有组队、队友进程已退出、上一条控制未完成，或队友没有确认。失败原因在 `error.message` 里 | 是 |
| `invite_failed` | 409 | 邀请 AI 队友失败（主菜单状态或配置不满足） | 是 |
| `continue_failed` | 409 | 读档开房流程**已经启动后**失败（读档界面没打开，或本地直连端口 33771 仍被上一局占用，重启游戏后可重试）。前置条件不满足（不是主机主菜单、当前是队友实例、本机角色正在自动游玩、没有联机存档）仍返回 `invalid_action`；双开已经进行中时改为返回 200 `pending`，与并发 `invite_ai_teammate` 一致。游玩模型未验证**不会**挡 `continue_ai_teammate`：与邀请相同，`requireVerifiedPlayModel` 跟 `ReadyToInvite` 走两条路线，未验证时照常拉起队友、只是不自动游玩 | 是 |
| `invalid_action`（`continue_ai_teammate` 的 NetId 前置检查） | 409 | 读档**之前**的只读比对不通过：本机 NetId 不在联机存档 `players[].net_id` 里（游戏会拒绝读档，并把这局存档改名成 `*.VAL.corrupt` 挪走且不还原），或本次要拉起的 AI 队友 NetId 不在存档里（加入会被 `NotInSaveGame` 拒绝）。详情带 `save_player_net_ids`，以及 `local_player_id` 或 `companion_client_id` | 否 |
| `invalid_action`（`run_console_command` 的命令抛异常） | 409 | 命令被游戏接受后实现抛异常（例如 `bestiary` 会 `NullReferenceException`）。消息为 `Console command failed: <异常类型>: <异常消息>`，详情带 `command` | 否 |
| `collection_not_found` | 404 | `GET /data/{collection}` 的集合名不存在 | 否 |
| `export_error` | 500 | 游戏元数据导出失败 | 是 |
| `origin_not_allowed` | 403 | 原生 MCP 请求的 `Origin` 不受信任 | 否 |
| `method_not_allowed` | 405 | 用 POST 以外的方法请求 `/mcp`。原生 MCP 走 Streamable HTTP，只接受 POST 的 JSON-RPC | 否 |
| `payload_too_large` | 413 | `/mcp` 请求体超过 1 MB | 否 |
| `unknown_tool` | 404 | 原生 MCP `tools/call` 的 `name` 不是这面注册的工具名（Python sidecar 与原生面共用同一份工具名）。消息里带工具名，`tools/list` 给出当前列表；这是调用方的笔误，不是可以重试的失败 | 否 |

---

## Screen 枚举

| 值 | 含义 |
| --- | --- |
| `MAIN_MENU` | 主菜单、补丁说明、子菜单、Logo 动画 |
| `CHARACTER_SELECT` | 角色选择界面 |
| `MULTIPLAYER_LOBBY` | 多人联机房间界面（`host_multiplayer_lobby` / `join_multiplayer_lobby` / `ready_multiplayer_lobby` / `disconnect_multiplayer_lobby`） |
| `MULTIPLAYER_LOAD` | 多人读档界面（`continue_ai_teammate` 读入联机存档后、各玩家 `embark` 之前） |
| `BUNDLE_SELECTION` | 开局卡包选择界面（用 `choose_bundle` / `confirm_bundle`） |
| `CAPSTONE_SELECTION` | Capstone 选项界面（用 `choose_capstone_option`） |
| `PAUSE_MENU` | 暂停菜单叠加层（人工按下暂停；agent 在此期间没有可用动作，也拿不到 capstone 选项） |
| `SETTINGS` | 设置页（暂停菜单里的「设置」；只有 `close_main_menu_submenu` 可退回上一级） |
| `COMPENDIUM` | 百科大全 hub（暂停菜单里的「百科大全」，通向下面这些图鉴页） |
| `RELIC_COLLECTION` | 遗物收集页（「百科大全」→「遗物收集」） |
| `POTION_LAB` | 药水研究所页（「百科大全」→「药水研究所」） |
| `BESTIARY` | 怪物图鉴页（「百科大全」→ 怪物图鉴）。hub 只在 `NBestiary.CanBeShown()` 为真时才画出这块磁贴 |
| `STATS` | 角色数据页（「百科大全」→「角色数据」） |
| `RUN_HISTORY` | 历史记录页（「百科大全」→「历史记录」） |
| `MAP` | 地图界面 |
| `COMBAT` | 战斗中 |
| `EVENT` | 事件交互 |
| `CRYSTAL_SPHERE` | 水晶球占卜小游戏 |
| `SHOP` | 商店 |
| `REST` | 休息点 |
| `REWARD` | 奖励结算 / 卡牌奖励选择 |
| `CHEST` | 宝箱房 |
| `CARD_SELECTION` | 牌库选牌界面（删牌等） |
| `CARDS_VIEW` | 看牌浮层，属于可关闭的看牌屏（用 `close_cards_view` 关闭） |
| `CARD_LIBRARY` | 牌库 / 图鉴查看屏（用 `close_main_menu_submenu` 返回，主菜单侧与局内侧一致） |
| `CARD_PILE` | 战斗中打开的抽牌堆 / 弃牌堆 / 消耗堆查看屏（用 `close_cards_view` 返回） |
| `MODAL` | 阻塞中的弹窗 / FTUE |
| `GAME_OVER` | 游戏结束 |
| `UNLOCK` | 解锁弹窗界面（用 `confirm_unlock` 逐层关闭） |
| `TIMELINE` | 时间线界面（用 `choose_timeline_epoch` / `confirm_timeline_overlay`） |
| `FAKE_MERCHANT` | 假商人事件里的商店界面（`open_shop_inventory` 可用） |
| `PATCH_NOTES` | 补丁说明页（用 `close_main_menu_submenu` 关闭） |
| `CARD_INSPECT` | 卡牌查看浮层（用 `close_cards_view` 关闭） |
| `RELIC_INSPECT` | 遗物查看浮层（用 `close_cards_view` 关闭） |
| `FEEDBACK` | 反馈提交页；不提供关闭动作，仅用于诊断 |
| `UNKNOWN` | 无法识别的界面 |

人按下暂停后出现的暂停菜单，以及从它进入的设置页与百科大全各页（卡牌总览、遗物收集、药水研究所、怪物图鉴、角色数据、历史记录）都由同一个 `NCapstoneSubmenuStack` 容器承载。`screen` 报的是容器栈顶那个页面的名字——`PAUSE_MENU`、`SETTINGS`、`COMPENDIUM`、`CARD_LIBRARY`、`RELIC_COLLECTION`、`POTION_LAB`、`BESTIARY`、`STATS`、`RUN_HISTORY`——而不是被这些页面盖住的房间；容器里出现未知页面时仍落到 `CAPSTONE_SELECTION`。

这些都是人工菜单，被暂停吞掉的房间动作不再出现：`end_turn`、`play_card`、`choose_map_node`、`resolve_rewards`、`save_and_quit` 一律不广告，直接调用会得到 409 `invalid_action`；`capstone` 同样不出现——容器里的按钮是导航磁贴、筛选勾选框和控件命中区（`Hitbox`），不是 agent 的选项列表，所以 `choose_capstone_option` 既不广告也调用不了。

除暂停菜单本身以外，这些页面各留一个动作：`close_main_menu_submenu` 退回上一级（等同页面自己的返回按钮 `Stack.Pop()`），例如 `CARD_LIBRARY` → `COMPENDIUM` → `PAUSE_MENU`；退到暂停菜单为止，那一页不再提供任何动作——恢复游戏是人的事，agent 不替人点「继续」。`close_cards_view` 在这些页面上用不上：容器页不是看牌屏，而它的管辖范围只有战斗里的看牌屏、牌堆，以及 `CARD_INSPECT` / `RELIC_INSPECT` 浮层（见下面的动作表）。

## Action Status

动作执行后的 `status` 字段：

| 值 | 含义 |
| --- | --- |
| `completed` | 动作已完成，返回的 `state` 已稳定 |
| `pending` | 动作已提交，但游戏状态尚在过渡中（等待动画/队列清空） |
| `failed` | 动作已执行但失败；`mcp_server/src/sts2_mcp/client.py` 读到该值会抛 `action_failed`，不能当成功处理 |

---

## `GET /health`

返回 Mod 基础状态、本次会话的运行计数与自动游玩状态。用于确认游戏正在运行且 Mod 已加载；自动游玩是否在跑、上次为什么停下，也读这里。

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260911_121549_7955_4",
  "data": {
    "service": "sts2-ai-agent",
    "mod_version": "0.20.2",
    "protocol_version": "2026-03-11-v1",
    "game_version": "v0.113.0",
    "status": "ready",
    "api_host": "127.0.0.1",
    "api_port": 8080,
    "process_id": 50708,
    "instance_role": "human",
    "mcp_enabled": false,
    "mcp_url": null,
    "play_running": false,
    "play_phase": "paused",
    "non_combat_only": false,
    "stop_kind": null,
    "session_requests": 12,
    "companion_process_alive": false,
    "companion_process_exited": false,
    "companion": null,
    "dual_status": "尚未启动双开。",
    "dual_launch_outcome": null,
    "team_control_status": "队友控制尚未连接。"
  }
}
```

### 字段说明

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `service` | string | 固定为 `sts2-ai-agent`，用于确认应答的确实是本 Mod 而不是同端口上的别的服务 |
| `mod_version` | string | Mod 版本号，与 `STS2AIAgent/Server/Router.cs` 的 `ModVersion` 常量一致 |
| `protocol_version` | string | HTTP 协议版本 |
| `game_version` | string | 游戏版本；示例值随游戏更新变化 |
| `status` | string | `ready`：Mod 依赖的私有成员、跨分支能力绑定与运行时状态子构造器均正常。`degraded`：至少有一处反射私有成员缺失、必需/半残跨分支 API 绑定缺失，或存在活跃的 `/state` 子段构造故障——请求照常受理，但受影响的字段会降级或退回默认值，**具体原因看 `compatibility`**。该值与 `compatibility` 取自同一份原子快照 |
| `api_host` / `api_port` | string / integer | **本实例**自己的 HTTP API 地址。端口被占用时会自动递增，所以不要写死 8080——以这里为准 |
| `process_id` | integer | 游戏进程 PID，用于核对双开窗口身份 |
| `instance_role` | string | `human`（玩家窗口）或 `companion`（AI 队友实例） |
| `mcp_enabled` / `mcp_url` | boolean / string\|null | 进程内 MCP 是否开启，以及开启时的地址 |
| `play_running` | boolean | 自动游玩是否正在运行 |
| `play_phase` | string | 自动游玩阶段，常见值 `running` / `paused` / `stopping` |
| `non_combat_only` | boolean | 是否启用“仅在战斗外自动游玩”。启用后，Agent 在战斗期间不请求模型、不执行动作，并在战斗结束后自动恢复；可用于手动战斗或外部战斗控制器 |
| `stop_kind` | string\|null | 上次自动游玩停止的类别，未停止过为 `null` |
| `session_requests` | integer | 本会话已消耗的模型请求次数（可由游玩页的「清零计数」清零） |
| `session_prompt_tokens` | integer \| null | 本会话所有模型请求的输入 token 合计；服务商从未回报用量时为 `null`（不是 0） |
| `session_cached_prompt_tokens` | integer \| null | 其中由服务商前缀缓存命中的输入 token（OpenAI `prompt_tokens_details.cached_tokens` / DeepSeek `prompt_cache_hit_tokens`）；服务商不回报缓存时为 0。命中率 = 本字段 ÷ `session_prompt_tokens` |
| `companion_process_alive` / `companion_process_exited` | boolean\|null | **仅 host 有意义。** 主窗口返回 AI 队友进程是否在运行 / 是否已退出；`instance_role=companion` 时两项均为 `null`（not applicable），不会把 companion 自己描述成还应管理另一个队友进程 |
| `companion` | object\|null | **仅 host 有意义。** 主窗口且本次组队的队友进程仍在运行时存在（队友退出后回到 `null`）。`api_host` / `api_port` / `process_id` 是队友实例的 HTTP API，用来直接对队友的 `GET /state` 与 `POST /action` 编程；`auto_play` 说明这次组队走的是 AI 自走（`true`）还是外部接管（`false`）。队友会话令牌**不会**出现在任何响应里；companion 自身固定为 `null` |
| `dual_status` / `team_control_status` | string\|null | **仅 host 有意义。** 主窗口返回双开与队友控制的人类可读状态；companion 返回 `null`，不会伪造“尚未启动双开”或“尚未连接”的 host 默认状态 |
| `dual_launch_outcome` | string\|null | **仅 host 有意义。** 双开结构化结果，给外部客户端做成败分类，**不要**用 `dual_status` 文本。host 尚未尝试或 companion 角色为 `null`；否则为 `InProgress` / `Succeeded` / `Failed` / `Rejected` / `Canceled`（`DualLaunchOutcome` 枚举名，不含 `Idle`） |
| `compatibility` | object | 启动时对 Mod 依赖的游戏私有成员与跨分支公开 API 做的自检结果，加上运行时状态子构造异常记录。`reflected_members_checked` 是被检查的私有成员总数，`reflected_members_missing` 是找不到的个数，`missing_members[]` 逐条给出 `member`（`类型.成员`）与 `feature`（失效的功能）；`api_bindings[]` 逐组报告 `GameApiCompatibility` 跨版本能力绑定（`capability`、`status`: `available`/`fallback`/`not_in_branch`/`missing`、`binding`、`detail`）；`state_builder_faults[]` 列出 `/state` 子段构造器捕获并降级为 `null` 的异常（`section`、`active`、`count`、`error_type`、`message`、`last_seen_utc`）。任一私有成员缺失、必需/半残能力绑定缺失、或存在活跃子段构造异常时，顶层 `status` 变为 `degraded` |
| `state_build` | object | 构建状态载荷的耗时，只计构建本身、不含排队等游戏线程。`/state`、每个动作响应与 SSE 刷新都会构建一次，且都跑在游戏线程上——构建期间游戏不出帧。`slow_threshold_ms`（100，约等于 60 帧下 6 帧的卡顿）、`samples`、`slow_builds`、`last_ms`、`max_ms` 与其 `max_screen`、以及最近 `recent_samples`（至多 256）次的 `recent_p50_ms` / `recent_p95_ms`；尚无样本时耗时字段为 `null`。超过阈值的构建会在游戏日志里记 `WARN`，每 30 秒至多一条并注明期间压下的条数。另有三个累计计数（不计入 `samples`）：`actionable_probes`（游戏内 Agent 等待「可操作」时每帧做的轻量探针次数，不构建载荷）、`actionable_builds`（该等待真正构建状态的次数：只在判定可操作的那一帧或超时时各一次）、`event_poll_builds`（SSE 事件流轮询的构建次数，无订阅者时为 0） |
| `last_run_summary` | object \| null | 观察到真实 GAME_OVER 后的成绩单；此前为 null。字段见下表；返回菜单或暂停不产生结算记录 |
| `turbo` | object | 自动游玩时的游戏加速（游戏自带的 Fast Mode）。`mode`（设置：`off` / `fast` / `instant`）、`applied`（此刻是否由 Mod 接管了游戏速度）、`original`（接管期间记下的玩家原档位 `Normal` / `Fast` / `Instant` / `None`，未接管时 `null`）、`current`（最近一次在游戏线程上看到的档位，尚未看到时 `null`）、`prefs_guard`（写盘守卫：`installed` / `unavailable` / `not_installed`；`unavailable` 时极速自动降为快速）、`reason`（最近一次决定：`engage` / `already_fast` / `multiplayer_cap` / `off` / `released` / `idle` / `error`）、`other_speed_mod`（检测到 SpeedX 等加速 Mod 时为 `true`，二者可同时使用）。暂停、停止、失败或离开对局时恢复玩家原档位；玩家中途自己改过就保留玩家的选择；加速档永远不会写进游戏的设置文件 |

#### `last_run_summary` 字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `run_id` / `result` | string | 对局身份；结果为 victory / defeat / unknown |
| `character` / `character_name` / `ascension` | string / number / null | 结算时角色与难度，缺失不猜 |
| `floor` / `act` / `boss_id` | number / string / null | 结算楼层、幕与 Boss |
| `died_to` | object \| null | 仅失败且结算帧只有一个存活敌人时推断，含 enemy_id / enemy_name / inferred（true） |
| `hp_at_end` / `deck_size` | number \| null | 结算时血量与牌组数 |
| `key_relics` | string[] | 结算帧所列最近取得的至多五件遗物 |
| `requests` / `tokens` | number / null | 本局保留决策行中的请求/token 合计，未知 token 为 null；不是全会话账单 |
| `counts_are_lower_bounds` | boolean | 决策窗口已满时为 true，计数应理解为至少这些 |
| `finished_at` | string | UTC 观察结算时间 |
| `decisions` / `requests_per_floor` | number / null | 本局保留的决策数与每层请求；层数未知时后者为 null |

### `stop_kind` 取值

| 值 | 含义 |
| --- | --- |
| `null` | 本次自动游玩没有以停止收尾（仍在运行，或尚未开始） |
| `budget` | 命中会话预算或请求次数上限 |
| `run_end` | 已离开当前局，或对局标识发生变化 |
| `config` | 模型配置或认证问题（401/402/403/404/422、密钥无效等） |
| `network` | 网络或超时问题（408/429/5xx、连接被拒绝等） |
| `failed` | 其它原因，包括连续 3 次决策未成功 |

---

## `GET /state`

返回当前游戏状态的完整快照。这是 AI Agent 做出决策前最重要的端点。

### 顶层字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `state_version` | number | 状态模型版本（当前为 17） |
| `native_profile_id` | number | 游戏原生存档档位 id（1..3），与 `switch_profile` 的 `option_index` 同一空间 |
| `run_id` | string | 本局运行标识（种子字符串） |
| `screen` | string | 当前逻辑界面（见 Screen 枚举） |
| `session` | object | 对局归属：单人/联机、所处阶段、控制范围。**路由的第一依据**，见下 |
| `in_combat` | boolean | 是否处于战斗流程 |
| `turn` | number \| null | 当前回合数（非战斗时为 null） |
| `available_actions` | string[] | 当前可执行动作名列表 |
| `combat` | object \| null | 战斗状态（仅战斗中存在） |
| `run` | object \| null | 本局运行状态 |
| `multiplayer` | object \| null | 联机连接摘要（仅局内存在） |
| `multiplayer_lobby` | object \| null | 联机大厅状态（仅大厅界面存在） |
| `map` | object \| null | 地图状态（仅地图界面存在） |
| `reward` | object \| null | 奖励状态（仅奖励界面存在） |
| `selection` | object \| null | 选牌状态（仅选牌界面存在） |
| `chest` | object \| null | 宝箱状态（仅宝箱房存在） |
| `event` | object \| null | 事件状态（仅事件房存在） |
| `crystal_sphere` | object \| null | 水晶球棋盘状态（仅占卜小游戏存在） |
| `shop` | object \| null | 商店状态（仅商店房存在） |
| `rest` | object \| null | 休息点状态（仅休息点存在） |
| `character_select` | object \| null | 角色选择状态（仅角色选择界面存在） |
| `timeline` | object \| null | 时间线状态（仅时间线界面存在） |
| `unlock` | object \| null | 解锁覆盖层状态（仅解锁覆盖层存在） |
| `bundles` | object[] \| null | 卡包选择（仅出现卡包时存在） |
| `capstone` | object \| null | 决策型覆盖层的选项集（仅该覆盖层存在；暂停菜单与其页面**不**在此列） |
| `modal` | object \| null | 阻塞弹窗状态（仅 MODAL 界面存在） |
| `game_over` | object \| null | 游戏结束状态（仅 GAME_OVER 界面存在） |
| `agent_view` | object \| null | 同一份状态的紧凑文本化改写，仅在请求时附带；见「compact `agent_view`」一节 |

### `session` 子结构

**这是路由的第一依据**，不要从屏幕名或工具名反推单人 / 联机。`/state` 永远带 `session`，包括主菜单。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `mode` | string | `singleplayer` 或 `multiplayer` |
| `phase` | string | `menu` / `character_select` / `multiplayer_lobby` / `run` |
| `control_scope` | string | 本实例能替谁做决定。目前恒为 `local_player`：即使在联机局里，也只操作自己的角色 |

`mode` 在主菜单阶段固定报 `singleplayer`（还没有连接可言）；进入选角或局内后由该屏自己的
`NetService.Type` 决定。

### `multiplayer` 子结构

局内的联机连接摘要。单人局也会带（`is_multiplayer = false`），大厅阶段请改看 `multiplayer_lobby`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `is_multiplayer` | boolean | 本局是否为联机局 |
| `net_game_type` | string | 游戏自己的连接类型名 |
| `local_player_id` | string \| null | 本地玩家 id，与 `combat.players[].player_id` 同一空间 |
| `player_count` | number | 当前玩家数 |
| `connected_player_ids` | string[] | 已连接玩家的 id 列表 |

`combat.players[]` / `run.players[]` 与 `target_index` **共用同一个下标空间**：要对第 N 个玩家生效的
动作，`target_index` 就取该玩家在这两个数组里的位置，而不是 `player_id`。

### `multiplayer_lobby` 子结构

仅在 `MULTIPLAYER_LOBBY` 屏存在。`can_*` 是**这一刻按钮真的可点**，不是「原则上允许」——
直接用它决定下一步，不要自己推。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `net_game_type` | string | 连接类型名 |
| `join_host` | string | 加入用的主机地址 |
| `join_port` | number | 加入用的端口 |
| `local_net_id_hint` | string \| null | 本实例的 NetId 提示。本地直连路径下它来自启动参数 `--clientId`，读联机存档时游戏会拿它和存档里的 `players[].net_id` 比对 |
| `has_lobby` | boolean | 大厅是否已建立 |
| `is_host` | boolean | 本实例是否为房主 |
| `is_client` | boolean | 本实例是否为客户端 |
| `local_ready` | boolean | 本地玩家是否已准备 |
| `can_host` | boolean | 此刻可执行「建立房间」 |
| `can_join` | boolean | 此刻可执行「加入」 |
| `can_ready` | boolean | 此刻可执行「准备」 |
| `can_unready` | boolean | 此刻可执行「取消准备」 |
| `can_disconnect` | boolean | 此刻可执行「断开」 |
| `selected_character_id` | string \| null | 本地玩家已选角色 id |
| `player_count` | number | 当前玩家数 |
| `max_players` | number | 房间容量（4） |
| `players` | object[] | 各槽位玩家，字段同 `character_select.players[]` |
| `characters` | object[] | 可选角色，字段同 `character_select.characters[]` |

### `character_select` 子结构

仅在 `CHARACTER_SELECT` 屏存在。联机局里**两侧都要各自选角并 Ready** 才能开局，所以
`is_waiting_for_players` 为 true 时正确动作是等待而不是重复点 `embark`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `selected_character_id` | string \| null | 本地玩家已选角色 id；未选时为 null |
| `mode` | string \| null | 当前开局界面所属模式（v0.113.0+）：`standard` / `blitz` / `dread` / `custom` |
| `is_multiplayer` | boolean | 本次选角是否属于联机局 |
| `net_game_type` | string | 连接类型名 |
| `can_embark` | boolean | 此刻可执行 `embark`（出发） |
| `can_unready` | boolean | 此刻可执行 `unready`。本地玩家已 Ready 之后 `select_character` 不再被广告，`unready` 才是该状态下的动作 |
| `can_increase_ascension` | boolean | 此刻可提升进阶等级 |
| `can_decrease_ascension` | boolean | 此刻可降低进阶等级 |
| `local_ready` | boolean | 本地玩家是否已准备 |
| `is_waiting_for_players` | boolean | 本地已就绪、正在等其他玩家 |
| `player_count` | number | 当前玩家数 |
| `max_players` | number | 房间容量 |
| `ascension` | number | 当前进阶等级 |
| `max_ascension` | number | 本地玩家可选的最高进阶等级 |
| `seed` | string \| null | 指定的种子；未指定时为 null |
| `modifier_ids` | string[] | 已启用的对局修正 id |
| `players` | object[] | 各槽位玩家，见下 |
| `characters` | object[] | 可选角色，见下 |

#### `character_select.characters[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 下标，`select_character` 的 `option_index` 取这里 |
| `character_id` | string | 角色 id |
| `name` | string | 角色显示名 |
| `is_locked` | boolean | 未解锁；选它会被拒 |
| `is_selected` | boolean | 本地玩家当前选中的按钮。Dread 轮换按钮可为真，此时 `selected_character_id` 报告轮换解析出的实际角色 |
| `is_random` | boolean | 这一项是「随机」而不是具体角色 |

#### `character_select.players[]`

`multiplayer_lobby.players[]` 用同一组字段。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `player_id` | string | 玩家 id |
| `slot_index` | number | 槽位下标 |
| `is_local` | boolean | 是否为本实例操作的玩家 |
| `character_id` | string \| null | 该玩家已选角色 id |
| `character_name` | string \| null | 该玩家已选角色名 |
| `is_ready` | boolean | 该玩家是否已准备 |
| `max_multiplayer_ascension_unlocked` | number | 该玩家已解锁的最高联机标准模式进阶等级 |
| `max_blitz_ascension` | number | 该玩家已解锁的最高 Blitz 进阶等级（v0.113.0+） |
| `is_rotating_dread` | boolean | 该玩家是否处于 Dread 轮换角色模式（v0.113.0+） |

### `combat` 子结构

#### `combat` 顶层字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `action_readiness` | object | 执行器此刻是否接受战斗动作，不接受时卡在哪一步。见下 |
| `player` | object | 本地玩家的战斗状态 |
| `players` | object[] | 本局全部玩家的战斗血线（含本地玩家）。联机时用来判断队友是否需要救援；单人局只有一项 |
| `hand` | object[] | 本地玩家手牌 |
| `enemies` | object[] | 场上敌人 |
| `end_turn_will_kill_player` | boolean | 此刻直接结束回合是否会打死本地玩家。包含敌人意图和中毒、缠绕等持续伤害，逐条依据见 `lethal_risks`。单人标准局能确认单颗闪电球先击杀唯一敌人时，省略厄运致死项 |
| `lethal_risks` | object[] | 致命风险逐条拆解，见下 |

#### `combat.action_readiness`

一份 `/state` 响应里，`available_actions`、`combat.action_readiness` 与药水可用标记**出自同一次门禁求值**
（v0.12.4 起）。门禁带 200ms 稳定采样窗口，此前它被逐个动作重复求值，同一份响应会跨过采样窗口而自相矛盾。
因此现在：`can_use_combat_actions = true` 的快照必然同时带着 `play_card` / `end_turn`，反之亦然——**不要把这
两者当成两个独立信号去交叉验证**，它们是同一个结论的两种投影。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `can_use_combat_actions` | boolean | 执行器此刻是否接受出牌 / 结束回合 |
| `reason` | string | 门禁结论的原因码，取值见下表 |
| `actions_settled` | boolean | 动作队列已排空（无正在执行、无就绪、无执行中占用） |
| `running_action_type` | string \| null | 正在执行的 GameAction 类型名 |
| `ready_action_type` | string \| null | 队列里已就绪待执行的 GameAction 类型名 |
| `modal_open` | boolean | 是否有阻塞弹窗盖在战斗上 |
| `modal_type` | string \| null | 该弹窗的类型名 |
| `player_actions_disabled` | boolean | 战斗管理器禁用了玩家输入 |
| `is_paused` | boolean | 战斗被暂停 |
| `local_ready_to_end_turn` | boolean | 本地玩家已按下结束回合 |
| `all_players_ready_to_end_turn` | boolean | 全部玩家都已结束回合（联机） |
| `ending_turn_phase_one` | boolean | 回合结算第一阶段进行中 |
| `ending_turn_phase_two` | boolean | 回合结算第二阶段进行中 |
| `end_turn_kick` | string \| null | 结束回合被外力触发时的来源说明 |
| `combat_in_progress` | boolean | `CombatManager.IsInProgress` |
| `combat_over_or_ending` | boolean | 战斗已结束或正在收尾 |
| `combat_room_mode` | string \| null | 战斗房当前模式名 |
| `hand_in_card_play` | boolean \| null | 手牌处于出牌动画中；手牌不可读时为 null |
| `hand_in_card_selection` | boolean \| null | 手牌处于选牌模式中；手牌不可读时为 null |
| `hand_mode` | string \| null | 手牌当前模式名 |
| `local_turn_ready` | boolean | 本地玩家的回合已开始（`TurnNumber > 0`） |
| `snapshot_stable` | boolean | 连续两次采样一致，已越过 200ms 稳定窗口 |
| `player_action_phase` | boolean | 当前处于玩家行动阶段 |

`reason` 取值（按门禁的求值顺序列出，先命中先返回；只有全部不命中才是 `ready`）：

| 取值 | 含义 |
| --- | --- |
| `modal_open` | 有阻塞弹窗盖着，先 `confirm_modal` |
| `combat_screen_unavailable` | 不在战斗屏，或战斗状态为空 |
| `combat_not_in_progress` | 战斗未开始 |
| `combat_over_or_ending` | 战斗已结束或正在收尾 |
| `combat_paused` | 战斗被暂停（例如打开了暂停菜单） |
| `player_actions_disabled` | 战斗管理器暂时禁用了玩家输入 |
| `combat_room_not_active` | 战斗房不在活动模式 |
| `hand_unavailable` | 手牌节点不可读 |
| `hand_in_card_play` | 上一张牌的出牌动画还没放完 |
| `hand_in_card_selection` | 手牌处在选牌模式（例如弃牌、消耗选择） |
| `hand_mode_not_play` | 手牌模式不是「可出牌」 |
| `local_player_dead` | 本地玩家已阵亡 |
| `local_turn_not_ready` | 本地玩家的回合尚未开始 |
| `game_action_running` | 有 GameAction 正在执行 |
| `game_action_queued` | 队列里有已就绪的 GameAction |
| `action_queue_unsettled` | 队列报告仍有执行中的动作 |
| `not_player_action_phase` | 不在玩家行动阶段（敌方回合、结算中） |
| `snapshot_stabilizing` | 其余条件都满足，但还没越过 200ms 稳定窗口 |
| `ready` | 可以出牌 / 结束回合 |

以上除 `ready` 外都是**暂时**状态，正确反应是等待（`wait_until_actionable`）而不是重试或换动作；
`scripts/run_sts2_validation.py state-invariants` 也按 `can_use_combat_actions` 判断该不该要求 `play_card`。

#### `combat.lethal_risks[]`

`end_turn_will_kill_player` 的逐条依据。没有风险时为空数组。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `risk_id` | string | 风险标识 |
| `source` | string | 风险来源（敌人意图 / 自身 Power 等） |
| `will_kill_player` | boolean | 这一条是否单独就足以致死 |
| `reason` | string | 判定说明 |
| `incoming_damage` | number \| null | 来袭伤害 |
| `damage_after_block` | number \| null | 扣除格挡后的伤害 |
| `player_hp` | number \| null | 结算时的玩家生命值 |
| `player_block` | number \| null | 结算时的玩家格挡 |
| `power_id` | string \| null | 来源 Power 的 ID（来源是 Power 时） |
| `power_amount` | number \| null | 该 Power 的层数 |

目前会出现这些 `risk_id`：

| `risk_id` | 触发条件 | 关键点 |
| --- | --- | --- |
| `incoming_damage` | 敌人意图总伤害扣除当前格挡后 ≥ 当前生命 | 只看意图，不含持续伤害 |
| `poison_next_turn` | 中毒在**你下一回合开始时**的结算总量 ≥ 当前生命 | 无视格挡（`damage_after_block` 等于 `incoming_damage`），且在你能再出牌之前结算——本回合结束战斗即可避免 |
| `constrict_turn_end` | 缠绕在你**本回合结束时**造成的伤害扣格挡后 ≥ 当前生命 | 可被格挡，所以 `damage_after_block` 与 `incoming_damage` 常不同 |
| `doom_turn_end` | 厄运层数 ≥ 当前生命 | 你的回合结束时直接击杀，格挡不参与比较；`incoming_damage` 为空，因为它不是一段伤害 |
| `magic_bomb_turn_end` | 魔法炸弹在你的回合结束后造成的伤害 ≥ 当前生命 | 无视格挡。玩家自己打出的炸弹打的是敌人，不进这张表 |
| `sandpit_countdown` | 沙坑计数 ≤ 1 | 结束回合视为致命，除非先杀 Boss 或已经用 Frantic Escape 抬高计数 |

也就是说这个字段覆盖的是「结束回合之后、你还能行动之前」会落下的所有伤害，而不只是敌人意图——
中毒这条曾经是「标记为安全、然后死于结算」的主要来源。

#### `combat.player`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `current_hp` | number | 当前生命值 |
| `max_hp` | number | 最大生命值 |
| `base_max_hp` | number \| null | **联机缩放之前**掷出的基础最大生命值，与 `GET /data/monsters` 的 `min_hp` / `max_hp` 同一量纲；`max_hp` 是缩放后的实时值。玩家、宠物或该值尚未设置时为 `null` |
| `block` | number | 当前格挡值 |
| `energy` | number | 当前能量 |
| `stars` | number | 当前星星数 |
| `focus` | number | 当前集中（Defect 的球加值；无该资源的角色为 0） |
| `powers` | object[] | 玩家当前持有的 Power / Buff / Debuff 列表 |
| `base_orb_slots` | number | 角色的基础球槽数（Defect 为 3，其余角色为 0） |
| `orb_capacity` | number | 本场战斗的实际球槽容量（含增益后） |
| `empty_orb_slots` | number | 当前空余球槽数 |
| `orbs` | object[] | 当前球列表，见下 |
| `arrows` | object[] | Fool 的箭矢槽列表（v0.113.0+，其余角色为空数组），见下 |
| `melody` | object | Fool 本回合已打出的旋律标签计数（v0.113.0+，其余角色全为 0/false），见下 |
| `pets` | object[] | 玩家己方的宠物列表（亡灵契约师的奥斯提、鸟宠等），见下 |
| `pet_missing` | bool | 该角色的遗物会生成宠物、但此刻场上没有宠物时为 true（宠物已阵亡或尚未召唤）。不会凭空判断"本来就没有宠物"的角色 |
| `cards_played_this_turn` | number | 本回合已打出的牌数 |
| `attacks_played_this_turn` | number | 本回合已打出的攻击牌数 |
| `skills_played_this_turn` | number | 本回合已打出的技能牌数 |

#### `combat.player.orbs[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `slot_index` | number | 球槽序号，0 在最左 |
| `orb_id` | string | 球的模型 id（如 `LIGHTNING_ORB`） |
| `name` | string | 球的显示名 |
| `passive_value` | number | 被动数值 |
| `evoke_value` | number | 激发数值 |
| `is_front` | bool | 是否为最前面的球（会被下一个激发效果取用） |

#### `combat.player.arrows[]`

Fool 角色的第二资源：出牌消耗箭矢，箭矢射出后可回收。其余角色此数组为空。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 箭矢槽序号 |
| `status` | string | `retrieved`（已取回可射）/ `away`（已射出）/ `destroyed`（已损毁） |
| `available` | bool | `status == "retrieved"`，本回合是否可射出 |
| `destroy_after_impaled` | bool | 旧箭矢损毁标记，当前支持的游戏版本固定为 `false` |

#### `combat.player.melody`

Fool 的旋律系统（v0.113.0+）：旋律牌带 `Wah` / `Cho` / `Ki` 标签，部分效果依赖本回合已打
出的旋律组合。其余角色全部为 `false` / `0`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `wah_played` | bool | 本回合是否已打出带 `Wah` 标签的牌 |
| `cho_played` | bool | 本回合是否已打出带 `Cho` 标签的牌 |
| `ki_played` | bool | 本回合是否已打出带 `Ki` 标签的牌 |
| `melodies_this_turn` | number | 本回合已触发的不同旋律标签数（0–3） |
| `melody_cards_this_turn` | number | 本回合当前玩家已完成的旋律牌出牌次数，每次多标签出牌也只计一次 |

#### `combat.player.pets[]`

己方宠物不会出现在 `combat.enemies[]` 里，因此单独列出。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 列表序号 |
| `pet_id` | string | 宠物的模型 id（如 `OSTY`） |
| `name` | string | 宠物显示名 |
| `current_hp` | number | 当前生命值 |
| `max_hp` | number | 最大生命值 |
| `block` | number | 当前格挡值 |
| `powers` | object[] | 宠物身上的 Power（如 `DIE_FOR_YOU_POWER`） |

#### `combat.player.powers[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | Power 在当前列表中的索引 |
| `power_id` | string | Power 内部 ID |
| `name` | string | Power 显示名称 |
| `amount` | number \| null | Power 层数/数值（部分 Power 可能为空） |
| `display_amount` | integer \| null | 直接读取原生 `Power.DisplayAmount` 的 UI 计数。`0` 是有效值；无法读取时为 `null`，不回落到 `amount`。Hardened Shell 中表示本回合剩余伤害预算，不是剩余命中次数；`amount` 仍保持原生层数/数值。 |
| `is_debuff` | boolean | 是否为 Debuff |
| `description` | string \| null | 原生规则文本；沙坑包含倒计时、目标死亡和逃离方式的说明 |

#### `combat.hand[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 手牌索引（用于 `play_card` 的 `card_index`） |
| `combat_card_id` | number \| null | 这张牌在本场战斗中的稳定 ID（游戏联机同步用的 `NetCombatCardDb` 编号）：别的牌离手、手牌重排都不变，整回合规划用它指认牌（`act` 的 `card_cid`）；取不到时为 `null`。compact 里叫 `cid` |
| `card_type` | string \| null | 卡牌类型：`attack` / `skill` / `power` / `status` / `curse` / `quest`；compact 里叫 `type` |
| `card_id` | string | 卡牌内部 ID |
| `name` | string | 卡牌显示名称 |
| `upgraded` | boolean | 是否已升级 |
| `target_type` | string | 目标类型枚举（`None`, `AnyEnemy`, `AnyAlly` 等） |
| `requires_target` | boolean | 是否需要指定目标 |
| `costs_x` | boolean | 是否为能量 X 费卡 |
| `star_costs_x` | boolean | 是否为星星 X 费卡 |
| `energy_cost` | number | 能量消耗（含修正） |
| `star_cost` | number | 星星消耗（含修正） |
| `rules_text` | string | 原始兼容规则文本 |
| `resolved_rules_text` | string | 按当前实例动态变量展开后的规则文本 |
| `dynamic_values` | object[] | 当前实例的动态变量列表 |
| `playable` | boolean | 手牌快照中的可用性。带 `Shoot` 标签的牌在持有者没有可用箭矢时为 `false`。显式 `play_card` 仍可按游戏原生规则空射 |
| `unplayable_reason` | string \| null | 不可打出原因（`not_enough_energy`, `not_enough_stars`, `no_living_allies`, `blocked_by_hook`, `unplayable`, `unsupported_target_type`, `not_enough_arrows`）。有其他原生阻挡原因时优先报告已有原因 |
| `unplayable_reason_raw` | string \| null | 游戏侧 `UnplayableReason` 枚举的原始名，供排查用；稳定分支请用 `unplayable_reason` |
| `unplayable_preventer_id` | string \| null | 阻止出牌的来源 id（某个 Power 或遗物） |
| `unplayable_preventer_type` | string \| null | 该来源的游戏侧类型全名，排查用 |
| `can_play_result` | boolean | 原生 `CardModel.CanPlay` 的结果。常规出牌决策使用 `playable`，它还考虑 Mod 的目标类型支持与箭矢可用性 |
| `target_index_space` | string \| null | `target_index` 落在哪个数组的下标空间（如 `combat.enemies[].index` / `combat.players[].slot_index`）。需要目标时才有值 |
| `valid_target_indices` | number[] | 在上述空间里此刻合法的 `target_index`。传这个列表之外的值是 409 `invalid_target` |

#### `*.dynamic_values[]`（适用于 `combat.hand[]`、`run.deck[]`、`selection.cards[]`、`reward.card_options[]`、`shop.cards[]`）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `name` | string | 动态变量名（如 `Damage`、`Block`、`CalculatedDamage`、`Repeat`） |
| `base_value` | number | 该变量的基础值 |
| `current_value` | number | 当前预览值，通常对应 UI 正在显示的数值 |
| `enchanted_value` | number | 附魔/永久修正后的值，不含本次预览变化时通常与基础值相同 |
| `is_modified` | boolean | 当前值或附魔值是否相对基础值发生变化 |
| `was_just_upgraded` | boolean | 该变量是否刚因升级变化 |

#### `combat.enemies[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 敌人索引（用于 `play_card` 的 `target_index`） |
| `enemy_id` | string | 敌人内部 ID |
| `name` | string | 敌人显示名称 |
| `current_hp` | number | 当前生命值 |
| `max_hp` | number | 最大生命值 |
| `block` | number | 当前格挡值 |
| `is_alive` | boolean | 是否存活 |
| `is_hittable` | boolean | 是否可被攻击 |
| `powers` | object[] | 敌人当前持有的 Power / Buff / Debuff 列表 |
| `intent` | string \| null | 兼容旧字段，等同于怪物下一招的原始 `move_id` |
| `move_id` | string \| null | 怪物下一招的内部状态 ID，例如 `PECK_MOVE` |
| `intents` | object[] | 怪物下一招拆解出的具体意图列表，顺序与游戏 UI 一致 |

#### `combat.enemies[].powers[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | Power 在当前列表中的索引 |
| `power_id` | string | Power 内部 ID |
| `name` | string | Power 显示名称 |
| `amount` | number \| null | Power 层数/数值（部分 Power 可能为空） |
| `display_amount` | integer \| null | 直接读取原生 `Power.DisplayAmount` 的 UI 计数。`0` 是有效值；无法读取时为 `null`，不回落到 `amount`。Hardened Shell 中表示本回合剩余伤害预算，不是剩余命中次数；`amount` 仍保持原生层数/数值。 |
| `is_debuff` | boolean | 是否为 Debuff |
| `description` | string \| null | 原生规则文本；沙坑包含倒计时、目标死亡和逃离方式的说明 |

#### `combat.enemies[].intents[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 意图索引 |
| `intent_type` | string | 具体意图类型，如 `Attack`、`Buff`、`StatusCard` |
| `label` | string \| null | UI 上显示的意图文字，如 `7`、`7x2` |
| `damage` | number \| null | 单次伤害，非攻击意图时为 null |
| `hits` | number \| null | 攻击次数，非攻击意图时为 null |
| `total_damage` | number \| null | 总伤害，非攻击意图时为 null |
| `status_card_count` | number \| null | 塞入状态牌数量，仅 `StatusCard` 意图时存在 |

### `run` 子结构

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `card_rarity_odds_value` | number | 全局稀有卡保底偏移（精确读取 `Player.PlayerOdds.CardRarity.CurrentValue`）：开局 -0.05，每次卡牌奖励掷出非稀有就上涨（0.01，Scarcity 进阶下 0.005，上限 0.4），掷出稀有即重置；商店卡牌的稀有率也叠加它，但商店不改变它。游戏界面不显示该值，仅在原始 `/state` 提供 |
| `card_shop_removals_used` | number | 本局已使用的商店删牌次数（精确读取 `Player.ExtraFields.CardShopRemovalsUsed`） |
| `floor` | number | 当前楼层 |
| `current_hp` | number | 当前生命值 |
| `max_hp` | number | 最大生命值 |
| `gold` | number | 当前金币 |
| `max_energy` | number | 基础最大能量 |
| `act_id` | string \| null | 当前 Act 序号 |
| `boss_id` | string \| null | 本 Act 的 Boss id；尚未确定时为 null |
| `deck[]` | object[] | 当前牌库 |
| `relics[]` | object[] | 当前遗物 |
| `potions[]` | object[] | 当前药水槽 |
| `ascension` | number | 当前 run 的 Ascension 等级 |
| `ascension_effects[]` | object[] | 当前 Ascension 等级已生效的累计效果列表 |
| `game_mode` | string \| null | 当前 run 的游戏模式（v0.113.0+）：`standard` / `daily` / `dread` / `blitz` / `none` |
| `dominion_id` | string \| null | Dread 模式当前生效的 Dominion id；非 Dread 局为 null（v0.113.0+） |
| `is_custom_game` | boolean | 本局是否来自自定义开局界面（v0.113.0+） |
| `is_rotating_character` | boolean | 本地玩家是否处于 Dread 轮换角色模式（v0.113.0+） |
| `players[]` | object[] | 队伍摘要（含本地玩家），字段同 `combat.players[]` 另加 `gold`、`deck[]`、`relics[]`、`potions[]`，见下 |

#### `run.players[]` 的牌组、遗物与药水

每个客户端都完整模拟整局（锁步同步并做校验和比对），所以队友的 `Player.Deck` / `Relics` / `PotionSlots`
在本机与本地玩家的同样新鲜。外部 agent 用它规划整支队伍。读取某一项抛异常时该字段为 `null`（表示未知，区别于空数组），不会拖垮整个 `/state`；失败会写入日志，每 30 秒每类最多一条。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `deck[]` | object[] \| null | 该玩家的牌库：`card_id`、`name`、`upgraded`、`card_type`。读取失败时为 `null`（与空数组区分），并在日志中节流告警 |
| `relics[]` | object[] \| null | 该玩家的遗物：`relic_id`、`name`、`is_melted`（已熔炼，效果不再生效）。读取失败时为 `null` |
| `potions[]` | object[] \| null | 该玩家的药水槽：`potion_id`、`name`（空槽为 null）、`occupied`。读取失败时为 `null` |

compact `agent_view` 的 `run.players[]` 原样携带这三个数组。

#### `run.ascension_effects[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | string | Ascension 效果 ID，例如 `LEVEL_08` |
| `name` | string | Ascension 效果名称 |
| `description` | string | Ascension 效果描述 |

#### `run.deck[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 牌库中的索引 |
| `card_id` | string | 卡牌内部 ID |
| `name` | string | 卡牌名称 |
| `upgraded` | boolean | 是否已升级 |
| `card_type` | string | 类型（`Attack`, `Skill`, `Power`, `Status`, `Curse`） |
| `rarity` | string | 稀有度（`Starter`, `Common`, `Uncommon`, `Rare`） |
| `costs_x` | boolean | 是否为能量 X 费卡 |
| `star_costs_x` | boolean | 是否为星星 X 费卡 |
| `energy_cost` | number | 能量消耗 |
| `star_cost` | number | 星星消耗 |
| `rules_text` | string | 原始兼容规则文本 |
| `resolved_rules_text` | string | 按当前实例动态变量展开后的规则文本 |
| `dynamic_values` | object[] | 当前实例的动态变量列表 |

#### `run.relics[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 遗物索引 |
| `relic_id` | string | 遗物内部 ID |
| `name` | string | 遗物名称 |
| `description` | string \| null | 遗物描述（若可读取） |
| `stack` | number \| null | 遗物图标上显示的计数（游戏的 `DisplayAmount`，仅当该遗物显示计数时有值），其余为 `null`。2026-09-18 之前此字段对所有遗物恒为 `null`：它读的是游戏里不存在的 `Amount` |
| `is_melted` | boolean | 是否已熔炼 |

#### `run.potions[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 药水槽索引 |
| `potion_id` | string \| null | 药水 ID（空槽为 null） |
| `name` | string \| null | 药水名称（空槽为 null） |
| `description` | string \| null | 药水描述（空槽为 null） |
| `rarity` | string \| null | 药水稀有度（空槽为 null） |
| `occupied` | boolean | 是否有药水 |
| `usage` | string \| null | 药水使用时机（如 `CombatOnly`, `AnyTime`） |
| `target_type` | string \| null | 药水目标类型 |
| `is_queued` | boolean | 是否已入队等待生效 |
| `requires_target` | boolean | 是否需要额外目标 |
| `can_use` | boolean | 当前是否可手动使用 |
| `can_discard` | boolean | 当前是否可丢弃 |
| `target_index_space` | string \| null | `target_index` 落在哪个数组的下标空间；需要目标时才有值 |
| `valid_target_indices` | number[] | 在上述空间里此刻合法的 `target_index` |

### `map` 子结构

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `current_node` | object \| null | 当前所在坐标 `{ row, col }` |
| `is_travel_enabled` | boolean | 地图是否允许移动 |
| `is_traveling` | boolean | 是否正在移动中 |
| `map_generation_count` | number | 地图生成计数 |
| `rows` | number | 地图总行数 |
| `cols` | number | 地图总列数 |
| `starting_node` | object \| null | 起点坐标 `{ row, col }` |
| `boss_node` | object \| null | Boss 坐标 `{ row, col }` |
| `second_boss_node` | object \| null | 双 Boss Act 的第二个 Boss |
| `available_nodes[]` | object[] | 当前可前往的节点 |
| `nodes[]` | object[] | 完整地图图结构 |
| `local_vote` | object \| null | 本地玩家已投的坐标 `{ row, col }`；**非 null 就表示已投票，此时应等待而不是再投一次** |
| `player_votes[]` | object[] | 联机局各玩家的投票，见下 |

#### `map.available_nodes[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `choose_map_node` 的 `option_index` |
| `row` | number | 行坐标 |
| `col` | number | 列坐标 |
| `node_type` | string | 节点类型（`Monster`, `Elite`, `Boss`, `Rest`, `Shop`, `Event`, `Treasure` 等） |
| `state` | string | 节点状态（`Travelable`, `Traveled` 等） |
| `vote_count` | number | 投给该节点的玩家数（联机局） |
| `has_local_vote` | boolean | 本地玩家投的就是这个节点 |
| `voted_player_ids` | string[] | 投给该节点的玩家 id 列表 |

#### `map.nodes[]`

完整图结构，用于路线规划。`available_nodes` 仅用于执行当前一步。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `row` | number | 行坐标 |
| `col` | number | 列坐标 |
| `node_type` | string | 节点类型 |
| `state` | string | 节点状态 |
| `visited` | boolean | 是否已访问 |
| `is_current` | boolean | 是否为当前节点 |
| `is_available` | boolean | 是否为当前可前往节点 |
| `is_start` | boolean | 是否为起点 |
| `is_boss` | boolean | 是否为 Boss 节点 |
| `is_second_boss` | boolean | 是否为第二 Boss 节点 |
| `parents[]` | object[] | 父节点坐标列表 `[{ row, col }]` |
| `children[]` | object[] | 子节点坐标列表 `[{ row, col }]` |

#### `map.player_votes[]`

仅联机局非空。地图推进需要**全员投票**，所以本地投完之后要等其他人，不要重复 `choose_map_node`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `player_id` | string | 玩家 id |
| `slot_index` | number | 槽位下标 |
| `is_local` | boolean | 是否为本地玩家 |
| `coord` | object \| null | 该玩家投的坐标 `{ row, col }`；尚未投票为 null |

### `reward` 子结构

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `pending_card_choice` | boolean | 是否正在卡牌奖励选择子界面 |
| `can_proceed` | boolean | 是否可点击继续 |
| `rewards[]` | object[] | 奖励按钮列表（主奖励界面） |
| `card_options[]` | object[] | 卡牌奖励候选（卡牌选择子界面） |
| `alternatives[]` | object[] | 替代按钮（如"跳过"） |

#### `reward.rewards[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `claim_reward` 的 `option_index` |
| `reward_type` | string | 奖励类型（`Gold`, `Card`, `Potion`, `Relic`, `RemoveCard`, `SpecialCard`, `LinkedRewardSet`） |
| `description` | string | 奖励描述文本 |
| `claimable` | boolean | 是否可领取。药水奖励在药水栏全满时为 `false`（游戏会吞掉这次点击） |

#### `reward.card_options[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `choose_reward_card` 的 `option_index` |
| `card_id` | string | 卡牌 ID |
| `name` | string | 卡牌名称 |
| `upgraded` | boolean | 是否已升级 |
| `rules_text` | string | 原始兼容规则文本 |
| `resolved_rules_text` | string | 按当前实例动态变量展开后的规则文本 |
| `dynamic_values` | object[] | 当前实例的动态变量列表 |

#### `reward.alternatives[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 替代按钮索引 |
| `enabled` | boolean | 当前是否可点击，禁用项仍占用原索引 |
| `label` | string | 按钮文字（如"跳过"） |

### `selection` 子结构

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `kind` | string | 选牌类型（`"deck_card_select"`、`"deck_upgrade_select"`、`"deck_transform_select"`、`"deck_enchant_select"`） |
| `prompt` | string | 提示文字（如"选择一张牌移除"） |
| `cards[]` | object[] | 可选卡牌列表。牌库网格给出完整列表，包括需要滚动才能看到的牌 |

#### `selection.cards[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `select_deck_card` 的 `option_index` |
| `selected` | boolean | 该卡当前是否已被选中（多选屏用它对照 `selection.selected_count`） |
| `card_id` | string | 卡牌 ID |
| `name` | string | 卡牌名称 |
| `upgraded` | boolean | 是否已升级 |
| `card_type` | string | 卡牌类型 |
| `rarity` | string | 稀有度 |
| `costs_x` | boolean | 是否为能量 X 费卡 |
| `star_costs_x` | boolean | 是否为星星 X 费卡 |
| `energy_cost` | number | 能量消耗（含修正） |
| `star_cost` | number | 星星消耗（含修正） |
| `rules_text` | string | 原始兼容规则文本 |
| `resolved_rules_text` | string | 按当前实例动态变量展开后的规则文本 |
| `dynamic_values` | object[] | 当前实例的动态变量列表 |

### `chest` 子结构

当 `screen` 为 `CHEST` 时存在。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `is_opened` | boolean | 宝箱是否已打开 |
| `has_relic_been_claimed` | boolean | 是否已选择遗物 |
| `relic_options[]` | object[] | 可选遗物列表（宝箱打开后才有内容） |

#### `chest.relic_options[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `choose_treasure_relic` 的 `option_index` |
| `relic_id` | string | 遗物内部 ID |
| `name` | string | 遗物名称 |
| `rarity` | string | 稀有度（`Common`, `Uncommon`, `Rare` 等） |

### `event` 子结构

当 `screen` 为 `EVENT` 时存在。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `event_id` | string | 事件内部 ID，即模型 `Id.Entry` 的大写形式（如 `NEOW`） |
| `title` | string | 事件标题 |
| `description` | string | 事件描述文本 |
| `is_finished` | boolean | 事件是否已完成（完成时仅剩 proceed 选项） |
| `options[]` | object[] | 当前可选选项列表 |

#### `event.options[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `choose_event_option` 的 `option_index` |
| `text_key` | string | 选项的完整本地化键（如 `NEOW.pages.INITIAL.options.ARCANE_SCROLL`） |
| `title` | string | 选项标题 |
| `description` | string | 选项描述 |
| `is_locked` | boolean | 选项是否被锁定（锁定选项不可选） |
| `is_proceed` | boolean | 是否为继续/离开选项 |
| `will_kill_player` | boolean | 该选项是否会导致玩家死亡（若模型提供） |
| `has_relic_preview` | boolean | 该选项是否包含遗物预览（若模型提供） |

`text_key` 由游戏按 `Slugify(事件类名).pages.<PAGE>.options.<OPTION>` 拼出，因此它与离线事件风险表
的连接方式是**确定的**：`docs/game-knowledge/events.md` 的 `Option Risk Details` 表以 `event_id`
（`NEOW`）为第一列、以上面这个键去掉 `<EVENT>.pages.` 前缀后的部分
（`INITIAL.options.ARCANE_SCROLL`）为第二列。也就是说 `text_key` 去掉前缀就是表里的 `Option`；
不要再按 `i` 去对行。

### `crystal_sphere` 子结构

当 `screen` 为 `CRYSTAL_SPHERE` 时存在。完整 `/state` 与 compact
`agent_view` 都包含同一棋盘信息，因此默认 MCP `get_game_state` 可以直接规划点击。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `divinations_left` | number | 剩余占卜次数；必须用完才会出现 `proceed` |
| `tool` | string | 当前工具：`big`（3×3）或 `small`（单格） |
| `is_finished` | boolean | 是否已用完占卜次数 |
| `grid_width` / `grid_height` | number | 棋盘尺寸 |
| `hidden_cells` | number[][] | 尚未清开的 `[x,y]` 坐标 |
| `items[]` | object[] | 已成功放置的奖励/诅咒及其占格信息 |

#### `crystal_sphere.items[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `kind` | string \| null | 物品类型；物品揭示前为 `null` |
| `is_good` | boolean \| null | 是否为好物品（诅咒为 `false`）；物品揭示前为 `null` |
| `x` / `y` | number | 物品占格的最小 `[x,y]` 坐标 |
| `width` / `height` | number | 物品占格尺寸 |
| `revealed` | boolean | 物品的全部占格是否都已清开 |
| `cells` | number[][] | 物品占用的全部 `[x,y]` 坐标 |
| `hidden_cells` | number[][] | 其中尚未清开的 `[x,y]` 坐标 |

物品的全部占格被清开后才会揭示：在 `revealed` 变为 `true` 之前，`kind` 与 `is_good`
始终是 `null`，键仍在，值不泄露身份——占卜买的是物品身份，不是棋盘坐标。`x`、`y`、
`width`、`height`、`cells` 与 `hidden_cells` 表示棋盘占用，任何时刻都可读，因此客户端永远
可以按占格规划点击。结束时所有已揭示物品都会发放，包括诅咒。

### `rest` 子结构

当 `screen` 为 `REST` 时存在。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `options[]` | object[] | 可选休息点操作列表 |

#### `rest.options[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 用于 `choose_rest_option` 的 `option_index` |
| `option_id` | string | 操作类型（`HEAL`, `SMITH`, `MEND`, `LIFT`, `COOK`, `DIG`, `HATCH`, `CLONE` 等） |
| `title` | string | 操作标题 |
| `description` | string | 操作描述 |
| `is_enabled` | boolean | 操作是否可用（如 `SMITH` 需要有可升级卡牌） |
| `requires_target` | boolean | 该操作是否需要指定目标（联机局的部分休息点操作要选队友） |
| `target_index_space` | string \| null | `target_index` 落在哪个数组的下标空间；需要目标时才有值 |
| `valid_target_indices` | number[] | 在上述空间里此刻合法的 `target_index` |
| `valid_target_player_ids` | string[] | 与上一行同序的玩家 id，便于核对选中的是谁 |

### `shop` 子结构

当 `screen` 为 `SHOP` 时存在。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `is_open` | boolean | 商店库存面板是否已打开 |
| `can_open` | boolean | 当前是否可以打开库存面板 |
| `can_close` | boolean | 当前是否可以关闭库存面板 |
| `cards[]` | object[] | 可购买卡牌列表 |
| `relics[]` | object[] | 可购买遗物列表 |
| `potions[]` | object[] | 可购买药水列表 |
| `card_removal` | object \| null | 删牌服务状态 |
| `is_blitz` | boolean | 是否为 Blitz 模式的「选择制」商店（v0.113.0+）；为 true 时上面的金币货架为空 |
| `blitz_choices_remaining` | number \| null | 本次 Blitz 商店还可选择几项（v0.113.0+，非 Blitz 为 null） |
| `blitz_entries[]` | object[] | Blitz 商店的选择项列表（v0.113.0+，普通商店为空数组） |

#### `shop.blitz_entries[]`

Blitz 商店不花金币：玩家在若干「选择项」中挑 `blitz_choices_remaining` 项（通常 3 选 3 类）。
`buy_blitz_entry` 的 `option_index` 取这里的 `index`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 对应 `buy_blitz_entry` 的 `option_index` |
| `entry_type` | string | 选项类型（`CardUpgrade` / `TwoRelics` / `Glam` 等 20 种） |
| `name` | string | 选项名称 |
| `description` | string | 选项描述 |
| `status` | string | `available` / `used` / `disabled`；只有 `available` 可选 |
| `is_stocked` | boolean | 当前是否可选（等价 `status == "available"`） |
| `is_cursed` | boolean | 是否为诅咒选项（`Glam` 及之后的类型） |
| `is_rare` | boolean | 是否为稀有选项 |

#### `shop.cards[]` / `shop.relics[]` / `shop.potions[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 对应 `buy_card` / `buy_relic` / `buy_potion` 的 `option_index` |
| `name` | string | 商品名称 |
| `price` | number | 当前价格 |
| `is_stocked` | boolean | 该货位还有货（买走之后为 false） |
| `enough_gold` | boolean | 还有货**且**金币够。**这一项才是「现在能不能买」**；单看 `is_stocked` 会在钱不够时报 409 |

> 这三张表此前写的是一个 `available` 字段。`shop.cards[]` / `shop.relics[]` / `shop.potions[]`
> 从来没有过这个字段——只有 `shop.card_removal` 有。按旧文档分支会读到 `undefined`，
> 请改用 `enough_gold`。

#### `shop.cards[]` 附加字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `category` | string | 该卡所在的货架分类 |
| `on_sale` | boolean | 该卡正在打折 |
| `card_id` | string | 卡牌内部 ID |
| `upgraded` | boolean | 是否已升级 |
| `card_type` | string | 卡牌类型 |
| `rarity` | string | 稀有度 |
| `costs_x` | boolean | 是否为能量 X 费卡 |
| `star_costs_x` | boolean | 是否为星星 X 费卡 |
| `energy_cost` | number | 能量消耗（含修正） |
| `star_cost` | number | 星星消耗（含修正） |
| `rules_text` | string | 原始兼容规则文本 |
| `resolved_rules_text` | string | 按当前实例动态变量展开后的规则文本 |
| `dynamic_values` | object[] | 当前实例的动态变量列表 |

#### `shop.card_removal`

`available` 在这里**是**真实字段（上面三张商品表没有它）。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `price` | number | 当前删牌服务价格 |
| `available` | boolean | 当前是否可购买删牌服务 |
| `used` | boolean | 本次商店的删牌服务已用掉（每家商店一次） |
| `enough_gold` | boolean | 还可用**且**金币够 |

### `timeline` 子结构

仅在时间线界面存在。角色解锁走时间线，不走 `GAME_OVER`。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `back_enabled` | boolean | 返回按钮可用 |
| `inspect_open` | boolean | 详情覆盖层打开中 |
| `unlock_screen_open` | boolean | 解锁界面打开中 |
| `tutorial_open` | boolean | 教学覆盖层打开中 |
| `can_choose_epoch` | boolean | 此刻可执行 `choose_timeline_epoch` |
| `can_confirm_overlay` | boolean | 此刻可执行 `confirm_timeline_overlay` |
| `slots` | object[] | 时间线槽位，见下 |

#### `timeline.slots[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 槽位下标。**`choose_timeline_epoch` 的 `option_index` 取的就是这个值**，不是数组位置；越界返回 409 `invalid_target` 并带 `option_index_space = "timeline.slots[].index"` |
| `epoch_id` | string | 该槽位的纪元 id |
| `title` | string | 槽位标题 |
| `state` | string | 槽位状态（游戏自身枚举的小写形式） |
| `is_actionable` | boolean | 该槽位此刻可选；不可选的槽位传进去是 409 `invalid_target` |

### `unlock` 子结构

解锁覆盖层。死亡后回主菜单的路径上会连续出现多层，逐层 `confirm_unlock` 直到它变回 null。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `unlock_type` | string | 解锁类型 |
| `items` | string[] | 本层展示的解锁条目 |
| `can_confirm` | boolean | 此刻可执行 `confirm_unlock` |

### `bundles` 子结构

卡包选择。存在时为数组，每个元素是一个卡包。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `index` | number | 卡包下标，`confirm_bundle` 的 `option_index` 取这里 |
| `cards` | object[] | 包内卡牌，字段同 `reward.card_options[]` |

### `capstone` 子结构

决策型覆盖层（设置 / 图鉴 / 反馈这类容器页）的选项集，`choose_capstone_option` 的 `option_index`
取选项在数组里的位置。

**暂停菜单与它的各个页面不属于这里**：它们各自有自己的屏幕名（`PAUSE_MENU` / `SETTINGS` /
`COMPENDIUM` / `CARD_LIBRARY` / `RELIC_COLLECTION` / `POTION_LAB` / `BESTIARY` / `STATS` /
`RUN_HISTORY`），`capstone` 在这些屏上是 `null`，`choose_capstone_option` 返回 409 `invalid_action`。
曾经不是这样——暂停菜单一度被报成 `capstone`，把「放弃本局」当成一个可选项交给模型。

### `modal` 子结构

阻塞弹窗。它盖住的房间仍在下面，所以**先解弹窗再规划房间**。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `type_name` | string | 弹窗类型名（游戏侧类名） |
| `underlying_screen` | string \| null | 弹窗底下的逻辑界面名，用于「先解覆盖层再规划房间」 |
| `can_confirm` | boolean | 此刻可执行 `confirm_modal` |
| `can_dismiss` | boolean | 此刻可执行 `dismiss_modal` |
| `confirm_label` | string \| null | 确认按钮文案 |
| `dismiss_label` | string \| null | 取消按钮文案 |

分页教学弹窗（`NCombatRulesFtue` 共三页）需要**三次** `confirm_modal`：前两次返回 200 `pending`
并附文案 `Tutorial page advanced; the modal is still open. Call confirm_modal again.`，第三次才
`completed`。把第一个 `pending` 当失败会卡在这里。

### `game_over` 子结构

仅在 `GAME_OVER` 屏存在。这一屏分三个阶段，`phase` 说的就是现在在哪个阶段。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `is_victory` | boolean | 本局是否通关 |
| `floor` | number \| null | 结束时的总层数 |
| `character_id` | string \| null | 本局角色 id |
| `phase` | string | `intro`（结算动画尚未播完，可 `continue_game_over` 推进）/ `summary_animating`（两个按钮都不可点，只能等）/ `summary_ready`（结算已写盘，可回主菜单） |
| `can_continue` | boolean | 此刻可执行 `continue_game_over` |
| `can_return_to_main_menu` | boolean | 此刻可执行回主菜单 |
| `showing_summary` | boolean | 结算摘要已显示 |
| `waiting_for_other_players` | boolean | 联机局里在等其他玩家推进 |
| `save_status` | string | 存档写入核对结果：`pending`（尚未到核对时机）/ `verified`（已确认落盘）/ `error`（核对失败，原因见 `save_error`） |
| `save_verified` | boolean | `save_status == "verified"` 的布尔投影 |
| `save_error` | string \| null | 核对失败原因，例如 `progress_profile_not_initialized` / `progress_save_missing` |

`continue_game_over` 会**等到原生结算真的写进 progress 存档**才返回，所以它比其它动作慢；
不要因为一次超时就重复点。判断是否真的收尾完成看 `save_verified`，不要只看屏幕变化。

### Sandpit safety and card-value context

`sandpit_countdown` in `combat.lethal_risks[]` reads live enemy-owned `SandpitPower` instances targeting the local player, excluding dead enemies. A countdown at or below 1 can kill that player at the start of the enemy turn regardless of HP, block or Buffer; it is not damage to the enemy that owns the power.

Built-in autoplay conservatively plays a natively playable `FRANTIC_ESCAPE` before asking the model when this risk is present. Its final safety check reads fresh state on the game thread inside the shared action execution lease, immediately before dispatch. An automatic escape is canceled if the risk disappeared or the selected position no longer identifies a natively playable escape. With no playable escape, other actions remain possible, but a known-lethal `end_turn` stops autoplay. This guard applies to built-in `AgentLoop`; external clients and manual input still need to handle the exposed risk. It does not prove whether killing the boss would be a better alternative. Sandpit rules and rejection messages follow the selected mod language.

Compact `combat.card_value_note` explains that hand text and `combat.hand[].values[].preview` already reflect live player modifiers. Each value includes `name`, `base_value` and `preview`; target-specific Vulnerable, damage caps and block still need evaluation. Compact power lines retain `description`, while raw `amount` keeps its existing native meaning.

`/data/cards` metadata `upgrade` is computed by upgrading a detached canonical card copy to the next level. A successful preview has `status: "available"` plus `description`, `cost`, `star_cost`, `upgrade_level` and `vars`. Its dynamic values refresh the detached copy's own variables before the description reads them. Only a fully upgraded card returns `null`; a lookup, upgrade or preview failure returns `{ "status": "unavailable", "reason": "upgrade_preview_failed" }`, without pretending the card is maxed or exposing exception details. Check `status` before using costs or values; unavailable data must not be guessed. The export never mutates a card in the player's deck. This is canonical card metadata, not a prediction of every in-run enchantment or modifier.

### compact `agent_view` 的增补字段

默认 MCP `get_game_state` 返回 compact `agent_view`。它不是 `/state` 的字段子集，而是同一份状态
的文本化重写（例如 `combat.player.hp` 是 `"12/70"`、`run.relics` 只有名字），因此下表字段在
compact 里的位置与 `/state` 不同，但同名同源、同为新增键；`/state` 既有字段与 compact 既有键
的形状都没有变化。

compact 的 `combat` 原样携带 `/state` 的 `action_readiness`、`end_turn_will_kill_player` 与
`lethal_risks[]`（这三处不做文本化改写，字段名与类型逐一相同），因此上面 [`combat.action_readiness`](#combataction_readiness)
一节对 MCP `get_game_state` 的返回同样适用——**这是 agent 判断「该等还是该动」的首选字段**。

射击牌获得附魔重放时，只有一支可用箭的伤害预览只计首发。多支箭的后续射击可能受到瞄准消耗等效果影响，`hits`、`damage`、`after_block` 和 `kills` 留为 `null`。

| compact 位置 | 字段 | 说明 |
| --- | --- | --- |
| `run` | `deck_stats` | 仅奖励/商店/休息/牌组选择屏：count、attacks、skills、powers、curses、statuses、upgraded、avg_cost、zero_cost、starter_strikes、starter_defends；数字费用平均保留两位，X 费不计。其余屏为 null |
| `map` | `route_advice` | 仅 MAP 且可走节点至少两个：options[] 含 i、elites/rests/shops/unknowns/combats/treasures 的 [min,max]、score、why；recommended_i 并列时为 null，note=advisory。遍历有路径/深度上限，建议不保证结果 |
| `reward.cards[]` / `selection.cards[]` / `bundles[].cards[]` | `type` / `rarity` | 当前卡牌类型与稀有度 |
| `shop.cards[]` | `type` / `rarity` / `price` | 卡牌类型、稀有度与数字价格 |
| `shop.relics[]` / `shop.potions[]` | `rarity` / `price` | 稀有度与数字价格 |
| `combat.player` | `powers` | 己方 Power 短行：`power_id` + 层数，Debuff 追加 `[debuff]` |
| `combat.player` | `arrows` / `available_arrows` / `melody` | v14 起：Fool 的箭矢槽状态数组与可用数、本回合旋律标签状态（其余角色 arrows 为空数组、melody 为 null） |
| `combat.enemies[]` | `powers` | 敌方 Power 短行，同上 |
| `combat.enemies[]` | `intents[]` | 怪物下一招的数值拆解：`i`（意图序号）、`intent_type`、`label`、`damage`、`hits`、`total_damage`、`status_card_count` |
| `combat.enemies[]` | `base_max_hp` | 联机缩放前的基础血量；元数据的 `min_hp` / `max_hp` 与它同量纲，实况 `max_hp` 是缩放后的值 |
| `combat.players[]` | `player_id` / `slot_index` / `is_local` / `is_connected` / `character_id` / `character_name` / `current_hp` / `max_hp` / `block` / `energy` / `stars` / `focus` / `is_alive` | 队伍血线（含本地玩家），用于判断队友是否需要救援 |
| `combat.hand[]` | `card_id` | 手牌内部 ID，用于 `get_game_data_item` 精确查询 |
| `combat.hand[]` | `playable` / `can_play_result` / `why` | 可用性和原生判定沿用原始手牌快照。手牌不可用时 `why` 为其 `unplayable_reason` |
| `combat.hand[]` | `upgraded` / `energy_cost` / `star_cost` | 结构化数值，与 `line` 里文本化的费用同源；判断「这手还能打什么」不必解析本地化字符串 |
| `combat.hand[]` | `cid` / `type` | v13 起：`/state` 的 `combat_card_id`（本场战斗内稳定的卡牌编号，整回合规划用 `card_cid` 指认）与 `card_type` |
| `combat.hand[]` | `vs` | v13 起：这张牌对**每个能打到的敌人**的精确伤害，来自游戏自己的伤害预览（力量、虚弱、**目标的易伤**、上限都已计入，`values[].preview` 不含目标易伤）。每项 `{enemy, per_hit, hits, damage, after_block, kills}`：`damage = per_hit × hits`（含附魔重放），`after_block` = 扣掉该敌人当前格挡后的掉血，`kills` = 单靠这张牌能否打死。段数只在可确定时给出（`CalculatedHits`、`HitCount`（v0.114+）、旧分支 `Repeat` 变量或游戏代码写死的两段）；段数在出牌时才计算的牌 `hits`/`damage`/`after_block`/`kills` 为 `null`，绝不猜数。随机目标/自身目标的牌不声称对每个敌人有确定总伤，`vs` 为 `null`；未确认段数的普通攻击也保留未知，不默认一段。没有伤害的牌、不可打出的牌、`combatMathEnabled` 关闭时为 `null` |
| `combat` | `threat` | v13 起：本回合结束后的威胁汇总（`combatMathEnabled` 关闭时为 `null`）。`incoming`（存活敌人意图总伤）、`incoming_unblockable`（无法得知时为 `null`）、`block`（当前格挡）、`block_needed`（扣除当前格挡与冰球被动格挡后还需多少格挡才不掉血）、`unblocked`（现在结束回合会掉的血）、`hp_after`（结束回合后的 HP，可为负）、`lethal`（会死；与 `end_turn_will_kill_player` 一致并取并集，二者均已计入冰球被动格挡）、`end_of_turn_self_damage`（自身中毒 / 缠绕 / 魔法炸弹的伤害合计）、`end_of_turn_orb_block`（回合末冰霜充能球被动格挡合计，含 `GoldPlatedCables` 多次触发与 `ShadowmeldPower` 等被动格挡修正，已计入 `block_needed`/`hp_after`）、`end_of_turn_orb_damage`（回合末闪电随机单体 + 琉璃全敌充能球被动总伤合计，含 `GoldPlatedCables` 多次触发与琉璃递减）、`per_enemy[]`（`i`、`incoming`、`hits`）、`max_block`（`block`、`energy`、`stars`、`arrows`、`cids`、`cards`：当前能量 / 星能 / 箭矢能叠出的最多格挡）、`kill_options[]`（每个可攻击敌人：`enemy`、`killable`、`cids`、`cards`、`energy`、`stars`、`arrows`、`damage`、`overkill`——本回合在当前能量 / 星能 / 箭矢约束下最省消耗的击杀组合；打不死时 `damage` 是能打出的最高伤害）、`estimate`（恒为 `true`：`max_block` 与 `kill_options` 忽略抽牌与出牌中途的增益，是估算）。意图伤害按本地玩家计算 |
| `run.potions[]` | `description` | 药水效果原文；配合 `usable` / `discard` / `target` / `targets` 一起决定是否用掉 |
| `combat.draw[]` / `combat.discard[]` / `combat.exhaust[]` / `run.deck[]` / `run.piles.*` | `card_ids` | 合并组代表的卡牌 ID（去重、升序）；组内若含不同 ID 会全部列出，`line` 仍带 `*N` 数量后缀 |
| `selection.cards[]` / `reward.cards[]` / `shop.cards[]` / `bundles[].cards[]` | `card_id` | 选择屏 / 奖励 / 商店 / 卡包的卡牌 ID |
| `shop.relics[]` / `shop.potions[]` | `relic_id` / `potion_id` | 商店在售遗物与药水的 ID。`line` 只有名字和价格，查 `get_game_data_item` 用这两列，不必为此回退到完整 `/state` |
| `run` | `relic_ids` | 与 `run.relics` 同序、等长的遗物 ID 列表（`relics` 保持原有名字数组不变） |
| `run` | `relic_stacks` / `relic_descriptions` | 与 `run.relics` 同序、等长的计数与效果原文。计数遗物（笔尖 `AttacksPlayed % 10`、念珠、五轮书等）的层数只在这里，`relics` 里只有名字——**不读这两列就看不到「笔尖 9/10」这类时机** |
| `map` | `open` | 原始 `map.is_open`；关闭时图结构仍可读，不能据此发起移动 |
| `map` | `nodes[]` | 全图节点：`coord`（`"row,col"`）、`node_type`、`visited`、`children[]`（同样 `"row,col"`）。`options[]` 只给当前可走的 1–3 个，**只有 `nodes[]` 能用来做跨楼层路线规划** |
| `map` | `boss_node` / `second_boss_node` | 一 / 二 号 Boss 坐标（`"row,col"`）；`/state` 的 `boss_node` 对象在这里压成字符串 |
| `run` | `players[]` | 队伍摘要，字段同 `combat.players[]`，另有 `gold` 以及每位玩家的 `deck[]` / `relics[]` / `potions[]`（与 `/state` 同形） |
| `chest.relics[]` | `relic_id` | 宝箱遗物 ID，配合 `i` 供 `choose_treasure_relic` 使用 |
| `modal` | `underlying_screen` | 覆盖层底下的逻辑界面名，用于「先解覆盖层再规划房间」 |
| `rest.options[]` | `option_id` | 休息点选项的稳定标识（`HEAL` / `SMITH` …）。`line` 是给人读的本地化文本，**按 id 分支才不会随语言漂移** |
| `event.options[]` | `text_key` | 事件选项的**完整**本地化键（如 `NEOW.pages.INITIAL.options.ARCANE_SCROLL`，而**不是** `INITIAL.options.IMMERSE`）。离线事件风险表 `docs/game-knowledge/events.md` 的两张表分别按 `event_id`（`NEOW`）和去掉 `<EVENT>.pages.` 前缀的选项键（`INITIAL.options.ARCANE_SCROLL`）索引，靠 `i` 对不上。`screen_guidance` 内部的 `canonical_option_key` 就是做这个前缀剥离的，契约测试 `mcp_server/tests/test_scene_guidance.py` 用真实取值钉住它 |
| `shop.cards[]` | `on_sale` | 该商品是否在打折；`line` 里的价格已是折后价，`on_sale` 用于判断「值得现在买」 |
| 顶层 | `unlock` | 解锁覆盖层快照（`unlock_type` / `items` / `can_confirm`）；无解锁覆盖层时为 `null` |

#### compact 在 v11 移除的冗余键

`agent_view.version` 升到 **11** 时删掉了三处「同一份数据的第二种写法」。它们都只是冗余，
不承载任何独有信息，删除后每次 `get_game_state` 少传一大截 token：

| 已移除 | 原内容 | 改用什么 |
| --- | --- | --- |
| 顶层 `actions` | 与 `available_actions` **逐字相同**的重复数组 | `available_actions` |
| 顶层 `profiles` | 恒为 `[{id:1},{id:2},{id:3}]` 的静态表 | `native_profile_id`（`switch_profile` 用它） |
| `combat.draw_cards[]` / `discard_cards[]` / `exhaust_cards[]`、`run.piles.*_cards[]` | 与 `draw[]` / `discard[]` / `exhaust[]` 同源的**第二份堆叠视图**（每张牌一个对象） | `combat.draw[]` / `combat.discard[]` / `combat.exhaust[]` / `run.piles.*` 的分组行（`line` + `card_ids`） |

`/state` 的字段**一个都没动**——以上只发生在这份派生的 compact 视图里，而它本来就有版本号。

#### compact 的字段改名对照表

compact 不是 `/state` 的子集，**很多键换了名字**。MCP `get_game_state` 默认返回的就是 compact，
所以按本文档其余部分的 `/state` 名去取 compact 的值会取到 `undefined`。下表是全部改名；
未列出的键与 `/state` 同名。

| compact 位置 | `/state` 字段 | compact 键 |
| --- | --- | --- |
| 所有带下标的数组元素 | `index` | `i` |
| `combat.enemies[]` | `is_alive` / `is_hittable` | `alive` / `hittable` |
| `run` | `character_name` | `character` |
| `run.potions[]` | `can_use` / `can_discard` / `valid_target_indices` | `usable` / `discard` / `targets` |
| `run.piles.*` / `run.deck[]` | 合并组 | `card_ids`（组代表的卡牌 ID，去重升序） |
| `map` | `player_votes` | `votes` |
| `map.votes[]` | `is_local` | `local` |
| `selection` | `min_select` / `max_select` / `selected_count` / `can_confirm` | `min` / `max` / `selected` / `confirm` |
| `shop` | `is_open` / `is_blitz` / `blitz_choices_remaining` | `open` / `blitz` / `choices_remaining` |
| `shop.cards[]` / `relics[]` / `potions[]` | `is_stocked` / `enough_gold` | `stocked` / `affordable` |
| `shop.blitz_entries[]` | `is_stocked` / `is_cursed` / `is_rare` | `available` / `cursed` / `rare` |
| `rest.options[]` | `is_enabled` | `enabled` |
| `chest` | `is_opened` / `has_relic_been_claimed` | `opened` / `claimed` |
| `event` | `event_id` / `is_finished` | `id` / `finished` |
| `event.options[]` | `is_locked` / `is_proceed` / `will_kill_player` | `locked` / `proceed` / `kill` |
| `reward.alternatives[]` | `label` | `line` |
| `character_select` | `can_embark` / `selected_character_id` | `embark` / `selected` |
| `character_select.characters[]` | `is_locked` / `is_selected` | `locked` / `selected` |
| `multiplayer_lobby.*[]` | `name` / `is_locked` / `is_ready` / `is_selected` | `line` / `locked` / `ready` / `selected` |
| `timeline` | `back_enabled` / `tutorial_open` / `can_confirm_overlay` | `back` / `tutorial` / `confirm` |
| `timeline.slots[]` | `is_actionable` | `actionable` |
| `modal` | `type_name` / `can_confirm` / `can_dismiss` | `type` / `confirm` / `dismiss` |
| `game_over` | `is_victory` / `character_id` / `can_return_to_main_menu` | `victory` / `character` / `can_return` |

`timeline.slots[].i` 仍然是 `/state` 里 `timeline.slots[].index` 的那个值——
**`choose_timeline_epoch` 取的就是它，不是数组位置**。同理 `map.options[].i` 是
`map.available_nodes[].index`。

### 状态示例：战斗中

```json
{
  "ok": true,
  "request_id": "req_20260310_120000_1234",
  "data": {
    "state_version": 17,
    "run_id": "WXJVZBQFK2",
    "screen": "COMBAT",
    "in_combat": true,
    "turn": 1,
    "available_actions": ["end_turn", "play_card"],
    "combat": {
      "player": {
        "current_hp": 72,
        "max_hp": 80,
        "block": 0,
        "energy": 3,
        "stars": 0
      },
      "hand": [
        {
          "index": 0,
          "card_id": "STRIKE_IRONCLAD",
          "name": "打击",
          "upgraded": false,
          "target_type": "AnyEnemy",
          "requires_target": true,
          "costs_x": false,
          "energy_cost": 1,
          "star_cost": 0,
          "playable": true,
          "unplayable_reason": null
        },
        {
          "index": 1,
          "card_id": "DEFEND_IRONCLAD",
          "name": "防御",
          "upgraded": false,
          "target_type": "None",
          "requires_target": false,
          "costs_x": false,
          "energy_cost": 1,
          "star_cost": 0,
          "playable": true,
          "unplayable_reason": null
        }
      ],
      "enemies": [
        {
          "index": 0,
          "enemy_id": "CULTIST",
          "name": "邪教徒",
          "current_hp": 50,
          "max_hp": 50,
          "block": 0,
          "is_alive": true,
          "is_hittable": true,
          "intent": "PECK_MOVE",
          "move_id": "PECK_MOVE",
          "intents": [
            {
              "index": 0,
              "intent_type": "Attack",
              "label": "7",
              "damage": 7,
              "hits": 1,
              "total_damage": 7,
              "status_card_count": null
            }
          ]
        }
      ]
    },
    "run": {
      "current_hp": 72,
      "max_hp": 80,
      "gold": 99,
      "max_energy": 3,
      "deck": [
        {
          "index": 0,
          "card_id": "STRIKE_IRONCLAD",
          "name": "打击",
          "upgraded": false,
          "card_type": "Attack",
          "rarity": "Starter",
          "energy_cost": 1,
          "star_cost": 0
        }
      ],
      "relics": [
        {
          "index": 0,
          "relic_id": "BURNING_BLOOD",
          "name": "燃烧之血",
          "is_melted": false
        }
      ],
      "potions": [
        {
          "index": 0,
          "potion_id": "FIRE_POTION",
          "name": "火焰药水",
          "occupied": true
        },
        {
          "index": 1,
          "potion_id": null,
          "name": null,
          "occupied": false
        }
      ]
    },
    "map": null,
    "selection": null,
    "character_select": null,
    "event": null,
    "shop": null,
    "rest": null,
    "reward": null,
    "modal": null,
    "game_over": null
  }
}
```

### 状态示例：地图界面

```json
{
  "ok": true,
  "request_id": "req_20260310_120001_5678",
  "data": {
    "screen": "MAP",
    "available_actions": ["choose_map_node"],
    "map": {
      "current_node": { "row": 1, "col": 3 },
      "starting_node": { "row": 0, "col": 3 },
      "boss_node": { "row": 14, "col": 3 },
      "second_boss_node": null,
      "rows": 15,
      "cols": 7,
      "is_travel_enabled": true,
      "is_traveling": false,
      "map_generation_count": 1,
      "available_nodes": [
        {
          "index": 0,
          "row": 2,
          "col": 2,
          "node_type": "Monster",
          "state": "Travelable"
        },
        {
          "index": 1,
          "row": 2,
          "col": 4,
          "node_type": "Event",
          "state": "Travelable"
        }
      ],
      "nodes": [
        {
          "row": 1,
          "col": 3,
          "node_type": "Monster",
          "state": "Traveled",
          "visited": true,
          "is_current": true,
          "is_available": false,
          "is_start": false,
          "is_boss": false,
          "is_second_boss": false,
          "parents": [{ "row": 0, "col": 3 }],
          "children": [{ "row": 2, "col": 2 }, { "row": 2, "col": 4 }]
        }
      ]
    }
  }
}
```

### 状态示例：奖励主界面

```json
{
  "ok": true,
  "request_id": "req_20260310_120002_9012",
  "data": {
    "screen": "REWARD",
    "available_actions": ["claim_reward", "collect_rewards_and_proceed"],
    "reward": {
      "pending_card_choice": false,
      "can_proceed": true,
      "rewards": [
        {
          "index": 0,
          "reward_type": "Gold",
          "description": "获得 25 金币",
          "claimable": true
        },
        {
          "index": 1,
          "reward_type": "Card",
          "description": "选择一张卡牌",
          "claimable": true
        },
        {
          "index": 2,
          "reward_type": "Potion",
          "description": "获得火焰药水",
          "claimable": true
        }
      ],
      "card_options": [],
      "alternatives": []
    }
  }
}
```

### 状态示例：卡牌奖励选择

```json
{
  "ok": true,
  "request_id": "req_20260310_120003_3456",
  "data": {
    "screen": "REWARD",
    "available_actions": ["choose_reward_card", "skip_reward_cards"],
    "reward": {
      "pending_card_choice": true,
      "can_proceed": false,
      "rewards": [],
      "card_options": [
        {
          "index": 0,
          "card_id": "POMMEL_STRIKE",
          "name": "剑柄打击",
          "upgraded": false
        },
        {
          "index": 1,
          "card_id": "SHRUG_IT_OFF",
          "name": "耸肩",
          "upgraded": false
        },
        {
          "index": 2,
          "card_id": "CARNAGE",
          "name": "大屠杀",
          "upgraded": false
        }
      ],
      "alternatives": [
        {
          "index": 0,
          "label": "跳过"
        }
      ]
    }
  }
}
```

### 状态示例：删牌界面

```json
{
  "ok": true,
  "request_id": "req_20260310_120004_7890",
  "data": {
    "screen": "CARD_SELECTION",
    "available_actions": ["select_deck_card"],
    "selection": {
      "kind": "deck_card_select",
      "prompt": "选择一张牌移除",
      "cards": [
        {
          "index": 0,
          "card_id": "STRIKE_IRONCLAD",
          "name": "打击",
          "upgraded": false,
          "card_type": "Attack",
          "rarity": "Starter"
        },
        {
          "index": 1,
          "card_id": "DEFEND_IRONCLAD",
          "name": "防御",
          "upgraded": false,
          "card_type": "Skill",
          "rarity": "Starter"
        }
      ]
    }
  }
}
```

---

## `GET /decision-snapshot`

一次决策所需的读数，来自**同一次** game-thread 状态构建：紧凑状态与动作描述符是同一次动作面遍历的两个投影。

`GET /state` 与 `GET /actions/available` 是两次请求，也就是两帧：两次请求之间游戏会推进，于是调用方刚读到的状态与紧接着
读到的动作下标可能描述不同时刻——索引校验会拿一副它没见过的牌面去校验动作。本路由在一个状态构建里同时给出两半，读它
就不存在这条缝隙；上面两个端点原样保留，只需要其中一半时仍可单独调用。

### 响应字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `state` | object | compact `agent_view`（与 `GET /state` 的 `agent_view` 同形）；该次构建没有产出 `agent_view` 时回退为完整载荷 |
| `available_actions[]` | object[] | 同一次遍历产出的动作描述符，字段与 `GET /actions/available` 的 `actions[]` 完全一致 |

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260310_120010_2222",
  "data": {
    "state": {
      "version": 11,
      "screen": "COMBAT",
      "available_actions": ["end_turn"]
    },
    "available_actions": [
      {
        "name": "end_turn",
        "requires_target": false,
        "requires_index": false,
        "requires_coordinates": false,
        "requires_tool": false
      }
    ]
  }
}
```

> **注意**：`state` 不是完整 `/state`——字段名与 compact 改名表一致（见下文「compact 的字段改名对照表」），需要完整载荷时改读
> `GET /state`。`available_actions` 是描述符而不是名字数组，字段定义与 `GET /actions/available` 的 `actions[]` 完全相同。

---

## `GET /actions/available`

返回当前状态下允许执行的动作及其参数需求。

### 响应字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `screen` | string | 当前界面 |
| `actions[]` | object[] | 动作描述列表 |

#### `actions[]`

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `name` | string | 动作名称 |
| `requires_target` | boolean | 该动作是否**无条件**需要 `target_index`（目前所有动作恒为 `false`，见下方注记） |
| `requires_index` | boolean | 是否需要 `card_index` 或 `option_index` |
| `requires_coordinates` | boolean | 是否需要 `x` / `y`（目前只有 `crystal_clear_cell` 为 true） |
| `requires_tool` | boolean | 是否需要 `tool`（目前只有 `crystal_set_tool` 为 true） |

每个 descriptor 都会带上全部五个字段，缺省一律为 `false`。

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260310_120005_1111",
  "data": {
    "screen": "COMBAT",
    "actions": [
      {
        "name": "end_turn",
        "requires_target": false,
        "requires_index": false,
        "requires_coordinates": false,
        "requires_tool": false
      },
      {
        "name": "play_card",
        "requires_target": false,
        "requires_index": true,
        "requires_coordinates": false,
        "requires_tool": false
      }
    ]
  }
}
```

> **注意**：`requires_target` 描述的是**调用形状**，目前所有动作恒为 `false`——没有任何动作在每次调用时都无条件需要目标。三个动作**有条件地**需要 `target_index`，且都在逐项字段上告知：
> - `play_card`：看 `combat.hand[].requires_target`（compact 视图另有 `targets` / `valid_target_indices`）
> - `use_potion`：看 `run.potions[].requires_target` 与 `valid_target_indices`
> - `choose_rest_option`：联机局部分休息点选项要看该选项自身的 `requires_target`（目标空间为 `run.players`）

---

## `POST /action`

执行单个游戏动作。

同一时刻只允许一个动作在跑。所有入口（HTTP、原生 MCP、游戏内 Agent、队友协调器）都汇聚到
`GameActionService.ExecuteAsync` 上的同一把 lease，它覆盖整个动作——包括动作内部每一次等待状态转换。
拿不到 lease 的请求**立刻**返回 409 `action_in_flight`（可重试），**不会排队**：排队会让它拿着读过的旧
快照去点按钮。等上一个动作的响应返回后，重新读一次 `/state` 再发下一个。

### 动作总表（与代码强一致）

<!-- BEGIN ACTION CONTRACT -->
本区块由 `scripts/check_verification_gates.py` 与 `GameActionService.ExecuteAsync` 的 action switch 做集合比对：代码新增动作而这里没有登记时，预检与 CI 会失败。

- `resolve_rewards` — 奖励结算界面（可带 `option_index`，或 `card_index`）
- `end_turn` — 结束当前战斗回合
- `play_card` — 打出手牌（`card_index` 必填，需要目标时再加 `target_index`）
- `switch_profile` — 切换存档位（`option_index`，1–3）
- `continue_run` — 主菜单继续当前局
- `continue_game_over` — 结算界面继续，等待原生存档写入
- `dismiss_game_over_wait` — 关闭结算等待提示
- `abandon_run` — 放弃当前局
- `save_and_quit` — 保存并退出
- `open_character_select` — 打开开局界面（v0.113.0+ 支持 `mode`：`standard` / `blitz` / `dread` / `custom`，默认 `standard`）
- `open_timeline` — 打开时间线
- `confirm_unlock` — 确认解锁弹窗
- `close_main_menu_submenu` — 关闭主菜单子菜单（也关闭补丁说明页 `PATCH_NOTES`）
- `choose_timeline_epoch` — 选择时间线纪元（`option_index` = `timeline.slots[].index`）
- `confirm_timeline_overlay` — 确认时间线浮层
- `choose_map_node` — 选择地图节点（`option_index`）
- `collect_rewards_and_proceed` — 领取后继续
- `claim_reward` — 领取单条奖励（`option_index`）
- `choose_reward_card` — 选择奖励卡（`option_index`）
- `skip_reward_cards` — 跳过或选择卡牌奖励替代项（可选 `option_index`）
- `select_deck_card` — 选择牌组中的牌（`option_index`）
- `close_cards_view` — 关闭可关闭的看牌屏 `CARDS_VIEW` / `CARD_PILE`（也关闭 `CARD_INSPECT` / `RELIC_INSPECT` 浮层）
- `confirm_selection` — 确认选择
- `proceed` — 推进到下一步
- `open_chest` — 打开宝箱
- `choose_treasure_relic` — 选择宝箱遗物（`option_index`）
- `choose_event_option` — 选择事件选项（`option_index`）
- `crystal_set_tool` — 设置水晶球工具（`tool`：`big` / `small`）
- `crystal_clear_cell` — 清理水晶球格子（`x`、`y`，可选 `tool`：`big` / `small`）
- `choose_capstone_option` — 选择 Capstone 选项（`option_index`）
- `choose_bundle` — 选择卡包（`option_index`）
- `confirm_bundle` — 确认卡包
- `choose_rest_option` — 选择休息点选项（`option_index`，部分多人选项需 `target_index`）
- `open_shop_inventory` — 打开商店库存
- `close_shop_inventory` — 关闭商店库存
- `buy_card` — 购买卡牌（`option_index`）
- `buy_relic` — 购买遗物（`option_index`）
- `buy_potion` — 购买药水（`option_index`）
- `buy_blitz_entry` — 选择 Blitz 商店选项（`option_index`，v0.113.0+）
- `remove_card_at_shop` — 商店删牌
- `select_character` — 选择角色（`option_index`）
- `embark` — 出发
- `unready` — 取消准备
- `host_multiplayer_lobby` — 创建多人房间
- `join_multiplayer_lobby` — 加入多人房间
- `ready_multiplayer_lobby` — 多人准备
- `disconnect_multiplayer_lobby` — 断开多人连接
- `increase_ascension` — 提高进阶等级
- `decrease_ascension` — 降低进阶等级
- `use_potion` — 使用药水（`option_index`，需要目标时再加 `target_index`）
- `discard_potion` — 丢弃药水（`option_index`）
- `run_console_command` — 调试控制台命令，仅在 `STS2_ENABLE_DEBUG_ACTIONS=1` 时注册
- `inject_event_churn` — **开发向调试动作**，仅在 `STS2_ENABLE_DEBUG_ACTIONS=1` 时可用。用 `option_index` 指定发布多少条 `debug_churn` 合成事件（默认 300，最小 257，即必须能填满单个订阅者的 256 格队列，最大 5000；越界返回 400 `invalid_request`）。这些事件走的是和其它事件完全相同的发布路径，只是数据里带 `synthetic: true` 与 1 起的 `index`。它不改变游戏状态，唯一用途是让慢订阅者契约能在实机里被观察到：把一个不读取的客户端队列顶满，确认该订阅者被关闭、其它订阅者不受影响。
- `confirm_modal` — 确认阻塞弹窗
- `dismiss_modal` — 关闭阻塞弹窗
- `return_to_main_menu` — 返回主菜单
- `invite_ai_teammate` — 邀请 AI 队友（拉起第二个游戏实例）。游玩模型已验证时队友自动打；未配置或未验证时队友照常拉起、照常进图，但停在原地等外部接管，见「两条组队路线」。首次调用若双开尚未完成，会立刻返回 200、`status: "pending"`、`stable: false`，不必等队友窗口连上；`message` 是「进行中」语义，不要把可能过期的 `dual_status` 当做成败。双开进行中不再出现在 `available_actions`。若因玩家自身状态被拦（当前是单人模式，或本会话正在自动游玩），返回 409 `invalid_action`，且 `/health` 的 `dual_launch_outcome` 记为 `Rejected`、`dual_status` 写明原因——早期版本这类失败会无声地一直挂在 `pending`。
- `continue_ai_teammate` — 继续上次的联机存档并重新拉起 AI 队友。出现在 `available_actions` 的条件：主机（非 companion）主菜单、当前角色没有自动游玩、没有正在进行的双开、且磁盘上有联机存档。读档流程已经启动后失败返回 `continue_failed`。读档前会只读比对存档 `players[].net_id` 与本机 NetId（离线／`-fastmp` 主机即启动参数 `--clientId`，未传为 1）和队友 NetId（主机 id + 1）：任一不匹配返回**不可重试**的 `invalid_action`，以免触发游戏把该存档改名成 `*.VAL.corrupt` 的破坏性读档。首次调用同样可能立刻返回 200 `pending`。
<!-- END ACTION CONTRACT -->

这两个动作共用同一档拆分：游玩模型未验证时，`invite_ai_teammate` 与 `continue_ai_teammate` 照常拉起队友，只是队友不自动开始游玩，等你接管。两条路线各自的前置要求见「两条组队路线」。

### 请求体

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `action` | string | **必填**。动作名称 |
| `card_index` | number \| null | 手牌索引（`play_card` 时使用） |
| `card_cid` | number \| null | play_card 的可选稳定身份（compact hand[].cid），HTTP 必须同时给 card_index。在动作租约内核对同一手牌位置：不符返回 409 invalid_target，详情 stale=true / actual_card_cid；不改打其他牌、不自动重放。只给 cid 返回 400 invalid_request；不传兼容旧行为 |
| `target_index` | number \| null | 目标索引（需要指定目标的卡牌使用） |
| `option_index` | number \| null | 选项索引（地图/奖励/选牌等使用） |
| `x` | number \| null | 水晶球格子的 X 坐标（`crystal_clear_cell`） |
| `y` | number \| null | 水晶球格子的 Y 坐标（`crystal_clear_cell`） |
| `tool` | string \| null | 水晶球工具：`big` 或 `small` |
| `client_context` | object \| null | 可选的客户端上下文（如调用来源标识）。`client_context.decision_reason`（string）会被记进 `GET /decisions`，作为这一步的玩家可见理由 |
| `command` | string \| null | 控制台命令（仅 `run_console_command`） |
| `player_id` | string \| null | 多人场景下的行动归属校验；不属于本机角色时返回 `forbidden_actor` |

### 通用响应结构（ActionResponsePayload）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `action` | string | 执行的动作名 |
| `status` | string | `"completed"`、`"pending"` 或 `"failed"` |
| `stable` | boolean | 状态是否已稳定 |
| `message` | string | 人类可读的结果描述 |
| `state` | object | 执行后的最新游戏状态快照（同 `GET /state` 的 `data`） |

---

## `POST /session/control`

启动或暂停**本机角色**的自动游玩。游戏内悬浮窗的「开始自动游玩」按钮走的是同一个入口，脚本与验收流程用它替代鼠标点击。

- 仅接受 loopback 请求，非本机来源返回 403 `local_only`
- 请求体 `{"running": true}` 启动，`{"running": false}` 暂停；字段缺失或不是布尔值返回 400 `invalid_request`
- 在 `companion` 实例上等价于控制该实例自身，见下方 `/companion/control`。`running: true` 与游戏内「继续游玩」、`POST /teammate/control` 是同一道门禁：游玩模型未验证时返回 409 `session_not_ready`，消息就是「测试连接」那条提示；`running: false` 任何时候都可用，暂停不受门禁影响

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260911_121549_7955_4",
  "data": {
    "phase": "running",
    "play_running": true,
    "play_phase": "running"
  }
}
```

暂停请求在当轮任务尚未结束时返回 409 `pause_pending`；实例尚未进入可游玩状态时返回 409 `session_not_ready`。返回 `play_running: true` 只表示会话已启动，随后可能因为对局边界、预算或连续决策失败而停止，停止原因读 `/health` 的 `stop_kind`。

### 典型用法

```powershell
Invoke-RestMethod -Uri 'http://127.0.0.1:8080/session/control' -Method POST `
  -Body '{"running":true}' -ContentType 'application/json'
```

---

## `GET /events/stream`

服务端推送的事件流，用于等待状态变化，而不是反复轮询 `/state`。

- `Content-Type: text/event-stream`，分块传输
 - 心跳：每 15 秒发送一行 SSE 注释（`:` 开头），连接保持打开
 - 建立连接时先发一行 `: stream opened` 注释

### 帧格式

一帧由四部分组成，以空行结束：

```
id: 897
event: combat_started
data: {
data:   "event_id": 897,
data:   "type": "combat_started",
data:   "timestamp_utc": "2026-09-11T12:45:53.9202914Z",
data:   "data": {
data:     "run_id": "C9LRZTK3L1B4",
data:     "turn": 1
data:   }
data: }

```

注意：JSON 是**多行**输出的，同一帧会有多行 `data:`。按 SSE 规范，客户端必须把所有 `data:` 行用换行符拼接后再整体解析，不能只读第一行。`mcp_server/src/sts2_mcp/client.py` 的 `wait_for_event` 就是这样处理的。

帧内容：`id:` 为事件序号，`event:` 为事件类型，`data:` 为完整事件信封，含 `event_id`、`type`、`timestamp_utc` 与事件特有的 `data`。`event_id` 在本进程内单调递增，但服务端不保存 replay backlog。

事件轮询按需运行：没有订阅者时不会周期构建完整 `/state`；首个订阅者会唤醒唯一共享 poll loop，最后一个订阅者离开后轮询进入 idle，并丢弃上一段会话保留的快照。因此：

- 一个连接建立时若当前已有快照（同一段活跃会话内），会**立即**收到 `stream_ready`；
- 若还没有快照（首次订阅，或上一段会话已随最后一位订阅者结束），连接会先收到首次采样产生的 `session_started`，**紧接着**收到同一份采样的 `stream_ready`，顺序固定为 `session_started` → `stream_ready`。

每个客户端使用容量 256 的有界队列。队列满时服务端**不会静默丢弃旧事件，也不会阻塞 producer**，而是完成并关闭该慢客户端的 stream；客户端应重连，并以新的 `stream_ready`（或一次新 `/state`）重新对齐。`event_id` 全局递增；其他订阅的初始快照也会使用编号，因此单个订阅不保证编号连续。编号跳变不能单独证明丢失了广播事件，服务端也不提供历史补发；重连后应读取新快照。官方 Python `wait_for_event` 会在其原有总 deadline 内重连。

状态没有变化时不会重复发帧：轮询只在某个事件的载荷与上一次已发布的不同时才发送它。`stream_ready` 只在两种时机出现——连接建立时（已有快照）与一段会话的首次采样后各一次；轮询本身只更新快照，不再广播。

进程关闭时轮询先停止、再清空订阅者，因此关闭之后不会再有旧生命周期的状态被写成 `stream_ready`。最后一个订阅者断开后，服务端要到下一次写失败才会发现（心跳间隔 15 秒，最坏两次心跳约 30 秒）；这段时间里连接在 TCP 意义上仍然是打开的，因此仍会被计为订阅者。2026-09-20 实机实测：断开后约 33 秒轮询停止，之后 `samples` 不再增长。RST/写失败（例如 `curl` 立刻退出产生的重置）会被更早发现。

事件类型：

| 类型 | 触发时机 |
| --- | --- |
| `stream_ready` | 连接建立后立刻补发一次当前状态（`run_id`、`screen`、`in_combat`、`turn`、`action_window_open`），让新客户端不必先轮询 `/state` |
| `session_started` | 会话开始 |
| `screen_changed` | 界面切换 |
| `combat_started` / `combat_ended` | 进入 / 离开战斗 |
| `combat_turn_changed` | 战斗回合变化 |
| `player_action_window_opened` / `player_action_window_closed` | 玩家可操作窗口开 / 关 |
| `route_decision_required` | 地图需要选路 |
| `reward_decision_required` | 奖励需要选择 |
| `event_state_changed` | 事件内部状态变化 |
| `available_actions_changed` | 可用动作集合变化 |
| `decision_made` | 一次**被接受**的动作写进决策日志（与 `GET /decisions` 同一份记录）。载荷为 `id`、`source`、`action`、`reason`、`state_fingerprint`、`requests_spent`、`total_tokens`、`timestamp_utc`；被拒绝或失败的动作不发此事件 |
| `debug_churn` | 仅由调试动作 `inject_event_churn` 发布（需 `STS2_ENABLE_DEBUG_ACTIONS=1`）。载荷含 `synthetic: true` 与 1 起的 `index`，用于在实机里把慢订阅者的队列顶满 |

**事件类型名由 `EventChurnPolicy.EventType` 常量给出，不是字面量。** 门禁的事件名提取只认字面量，所以这里显式说明：`debug_churn` 是变量拼出来的名字，不会被自动提取发现——新增任何**变量形式**的事件名时，必须同时更新本表和提取规则，否则两者都会静默漏检。

2026-09-11 在隔离副本上实测：45 秒窗口内收到 `: stream opened`、2 次 `: heartbeat` 与 123 行帧内容，事件类型覆盖 `stream_ready`、`screen_changed`（SHOP→COMBAT）、`combat_started`、`player_action_window_opened`、`available_actions_changed`。证据 `build/validation-2026-09-11/sse-frames.jsonl`（gitignore）。

---

## 两条组队路线

「邀请 AI 队友」有两条路线，前置要求不同。游戏界面在「游玩 → 多人」中显式选择。已有 HTTP/MCP 邀请动作继续按**游玩模型是否已验证**决定路线（`FirstRunSetup.Evaluate(settings).ReadyToInvite`），不需要额外参数。

| | AI 自走 | 外部接管 |
| --- | --- | --- |
| 前置要求 | 主菜单、本窗口不是队友实例、当前角色没有自动游玩，**并且**游玩模型已配置、端点合法、`测试连接` 已通过 | 只要前三条结构条件；**模型可以完全没配** |
| 队友进程 | 加入大厅 → 点开局 → 进图后自动出牌 | 加入大厅 → 点开局 → 进图后**停在原地**：子进程拿到 `STS2_AGENT_AUTOPLAY=0`，`/health` 报 `play_phase: "paused"` 与 `session_requests: 0`，从不出牌也从不调用模型 |
| 谁在打 | 队友进程里的模型循环 | 外部 MCP 客户端在队友实例上用 `decide`/`act`，或直接调用该实例的 `GET /state` 和 `POST /action` |
| 开始 / 暂停 | 主窗口的「暂停队友 / 继续游玩」，或 `POST /teammate/control` | 外部客户端自行发出或停止发送动作；不调用 `POST /teammate/control` |
| 怎么识别 | `/health` 的 `companion.auto_play` 为 `true` | 同一字段为 `false` |

两条路线共用同一组结构条件，所以拆分只在模型这一档，不构成绕过：不是队友实例、当前角色没有正在跑的自动游玩、必须在主菜单，缺一条都拉不起来。

外部接管时，只有**队友实例**为本次会话默认开启原生 MCP；主窗口的 MCP 设置不变。用主窗口「游玩 → 多人 → 复制 MCP 地址」得到 `http://127.0.0.1:<队友端口>/mcp`，把它作为 Streamable HTTP URL 填进 DSH 等本机客户端。在外部客户端用 `health_check` 确认 `instance_role` 为 `companion`，再用 `decide` 和 `act` 游玩。也可连接同一实例的 REST，或让 Python sidecar 的 `STS2_API_BASE_URL` 指向不带 `/mcp` 的基础地址。两者只作用于**队友自己的角色**（`CompanionActPolicy`，REST 越界返回 403 `forbidden_actor`），均不需要队友会话令牌。

```powershell
# 未配置任何模型也能拉起队友；它起来后停在原地等接管
Invoke-RestMethod -Uri 'http://127.0.0.1:8080/action' -Method POST -ContentType 'application/json' `
  -Body '{"action":"invite_ai_teammate"}'

# 找到队友实例的 HTTP API（端口通常不是 8080，以响应为准）
(Invoke-RestMethod -Uri 'http://127.0.0.1:8080/health').data.companion

# 让队友开始 / 暂停自动游玩：走主窗口，不需要队友会话令牌
Invoke-RestMethod -Uri 'http://127.0.0.1:8080/teammate/control' -Method POST -ContentType 'application/json' `
  -Body '{"running":true}'
```

---

## `POST /teammate/control`

从主窗口开始 / 暂停本次组队队友的**内置自动游玩**，不用于外部接管。调用者**不需要**持有 `X-STS2-Companion-Session`——主窗口自己拿着该令牌，并由它去调队友实例的 `POST /companion/control`。

- 鉴权：仅 loopback（非本机 403 `local_only`），且仅主窗口（在 `companion` 实例上 409 `not_host`）。与其他本机端点同级；令牌不下发给调用方，也不出现在任何响应里。
- 请求体：`{"running": true|false}`，`running` 必须是布尔值
- 响应：`data.phase` 是队友回报的阶段（`running` / `paused` / `stopping`），`data.play_running` / `data.play_phase` 是主窗口视角，`data.companion_auto_play` 是本次组队的路线
- 失败：未组队、队友进程已退出、上一条控制未完成、或队友没有确认时返回 409 `teammate_control_failed`（可重试）
- `running: true` 需要已验证的游玩模型，与游戏内「继续游玩」按钮同一道门禁；未验证时该请求失败，队友保持暂停

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260913_101500_0001_7",
  "data": {
    "phase": "paused",
    "play_running": false,
    "play_phase": "paused",
    "companion_auto_play": false
  }
}
```

---

## `GET /diagnostics`

返回与覆盖层「导出诊断」按钮相同的脱敏诊断文本（`text/plain; charset=utf-8`）：mod 版本、实例角色、自动游玩状态、会话计数、最近事件、最近请求 ID 与掩码后的设置摘要。仅 loopback（非本机 403 `local_only`）。不含 API Key、Authorization 头、会话令牌，默认也不含对话或队伍聊天正文。用于不开窗口排查问题（一条 `curl http://127.0.0.1:8080/diagnostics` 即可）。

## `GET /strategy` 与 `POST /strategy`

双层决策模式（dual-layer）的策略面。开启后由 TypeSafe Jev 模型逐动作执行，LLM 只做战略规划；这两条路由是外部规划器（planner）读取与调整 Jev 当前所遵循策略的入口。游戏内规划器与外部 MCP 客户端写的是同一个 `StrategyStore`，因此两条路径是同一种体验。

- 鉴权：仅 loopback（非本机 403 `local_only`），与其他本机控制端点同级
- `GET /strategy` 响应保留 `data.strategy`（当前策略：`posture` / `goal` / `instructions` / `option_hints` / `plan_screen` / `plan_round` / `updated_at` / `source`）、`data.dual_layer`（本实例的双层开关状态，host 读单人开关、companion 读多人开关）、`data.jev_configured`（Jev 的 base URL 与 key 是否已配齐）；新增只读 `data.run_summary`（与 `get_run_summary` 的 `run` 相同的原始状态摘要；无有效 `run_id` 时为 `null`）、`data.screen`（当前原始状态屏幕名，可空）、`data.recent_jev_decisions`（同一 `run_id` 最多 5 个 Jev 已接受决策，按时间从旧到新，仅 `id` / `timestamp` / `action` / `confidence`）、`data.confidence_trend`（有信心样本时含 `count`、`average`、`latest`、`direction`；否则 `null`）。`direction` 为 `rising` / `falling` / `steady`，单个样本为 `insufficient_data`；该趋势按最多 5 个近期 Jev 决策中具有 `confidence` 的样本计算。无局时决策列表为空，不借用上一局。此响应由与原生 MCP `get_planner_briefing` 相同的 C# 投影生成，Python MCP 直接转发 `/strategy` 的 `data`，不另行跨帧读取 `/state`/`/decisions`。不包含理由、提示词、Jev key 或请求体。
- `POST /strategy` 请求体 `{"strategy": {...}}`（或直接是策略对象）；`posture` / `goal` / `instructions` / `option_hints` 均可选，**省略的字段保留当前值**（与原生 MCP `update_play_strategy` 共用同一合并；此前本路由会把省略字段重置为默认值）。显式传入的 `option_hints` 整体替换旧表。`source` 记为 `mcp`、`updated_at` 记为当前时间。一个可识别且类型正确的字段都没有（含 `{}`）或不是对象时返回 400 `invalid_request`，不会把策略重置为默认
- 策略字段约定：`posture` 是整体倾向（如 `aggressive` / `defensive` / `balanced`）；`goal` 是一句话的宏观目标，放在每次 Jev 选择的最前面，超过 400 字符截断；`instructions` 是长期指导，**不要**点名具体卡牌下标或目标——它们每帧都变；`option_hints` 按**动作类别**（`play_card`、`end_turn`、`choose_map_node`…）写，执行端会映射到当前帧的具体选项 ID（如 `play_card:0->1`），写成下标的键会被丢弃
- `plan_screen` / `plan_round` 是只读来源信息：游戏内规划器记录该策略写于哪个屏幕与第几个战斗回合，Jev 请求据此标注跨战斗沿用的旧策略。外部写入不能设置它们；只改 `posture` 时保留，改写 `goal` / `instructions` / `option_hints` 时清空

### `GET /strategy` 响应示例

```json
{
  "ok": true,
  "request_id": "req_20261005_101500_0001_7",
  "data": {
    "strategy": {
      "posture": "balanced",
      "instructions": "优先格挡，血量低于 30% 时转防守。",
      "option_hints": {},
      "updated_at": "2026-10-05T10:15:00.0000000+08:00",
      "source": "mcp"
    },
    "dual_layer": true,
    "jev_configured": true,
    "run_summary": {
      "character_id": "IRONCLAD",
      "character_name": "Ironclad",
      "floor": 5,
      "act_id": "ACT_1",
      "boss_id": "THE_GUARDIAN",
      "ascension": 0,
      "current_hp": 63,
      "max_hp": 80,
      "gold": 110,
      "max_energy": 3,
      "deck_size": 12,
      "relic_count": 2,
      "potion_count": 2,
      "potions_occupied": 1,
      "party": []
    },
    "screen": "COMBAT",
    "recent_jev_decisions": [
      {"id": 42, "timestamp": "2026-10-05T10:14:59Z", "action": "play_card", "confidence": 0.82}
    ],
    "confidence_trend": {"count": 1, "average": 0.82, "latest": 0.82, "direction": "insufficient_data"}
  }
}
```

---

## `GET /companion/jev`、`POST /companion/control` 与 `POST /companion/message`

AI 队友实例上的受控端点，由宿主进程在本地调用，普通玩家窗口不使用。

- 仅在 `companion` 实例、loopback，且请求头 `X-STS2-Companion-Session` 与实例持有的会话令牌一致时可用；否则返回 403 `companion_session_required`
- 令牌由宿主拉起队友进程时生成，通过环境变量传给队友，只存在于本机双开场景
- `GET /companion/jev`：无需请求体；响应 `data` 为 `CompanionJevSnapshot`，包含 `choice`、`probabilities`、`danger`、`latency`（当前队友对应 Jev 面板的可空文本；尚无读数时为空态）和 `dual_layer_coop_enabled`（当前队友生效的多人双层开关，布尔值）。仅返回队友实例读数，不返回 API Key、会话令牌、设置全文或上一实例的伪读数；该端点不是通用公开健康检查，仅供持令牌宿主轮询
- `POST /companion/control`：旧请求体 `{"running": true|false}` 仍然有效，响应 `data.phase`；队友被远程暂停后不会再自行启动。另可单独传 `{"settings": {"dual_layer_coop_enabled": true, "jev_base_url": "...", "jev_api_key": "...", "jev_model": "...", "jev_confidence_threshold": 0.6, "jev_request_timeout_seconds": 90}}`，兼容旧 Jev-only 请求。可选 `settings.play_settings` 同步模型、Key、检测记录、预算、`NonCombatOnlyEnabled`、语言与主动发言；子字段使用配置类的 PascalCase 名称。它不接受角色、路径、界面或 MCP 开关。完整配置先暂停并等待动作结束（最多 30 秒），持久化后仅在原本处于 running、没有新的显式暂停请求、调用未取消且仍满足工具验证时恢复。暂停请求在等待配置保存锁之前就阻止后续自动恢复；原本处于 stopping 的任务不会因为保存设置重启。取消若发生在持久化之后，配置可能已落盘，但不会自动恢复；暂停未完成返回 409 `pause_pending`。不得与 `running` 同时传。响应仅含 `data.phase` / `data.settings_applied` / `data.play_settings_applied` / `data.dual_layer_coop_enabled`，**不会回显 key**。完整同步客户端必须确认 `play_settings_applied=true`；旧队友不支持时显示未确认，不得假报成功。控制请求最大 128 KiB，消息请求仍为 16000 字节
- `POST /companion/message`：请求体 `{"message": "..."}`（1–2000 字符），响应 `data.reply` 为队友的回复

### `POST /companion/message` 的带类型信号（可选）

自由文本对决策循环不可靠：「我打左边那个」既没有说清是哪个 `enemy_index`，两个人重复说也无法判断指的是不是同一个。所以 `message` 之外可以再带一个**可选**的 `intent` 对象，`message` 本身仍然是必填的、仍然是人读的那份。

| 字段 | 类型 | 适用 `type` | 说明 |
| --- | --- | --- | --- |
| `type` | string | 必填 | `focus_fire`、`target_announce`、`potion_ownership` 之一 |
| `enemy_index` | number | `focus_fire` / `target_announce` | 本回合针对的敌人索引（`combat.enemies[].i` 的那套），必填 |
| `potion_index` | number | `potion_ownership` | 药水槽索引，必填 |
| `player_id` | string | `potion_ownership` | 这瓶药水归谁；省略则该行显示为「未指定玩家」 |
| `potion_id` | string | `potion_ownership` | 药水 ID；省略则显示为「一瓶药水」 |

- **向后兼容**：不带 `intent` 的请求与以前完全一致；`intent: null` 等同于不带。
- **格式错误会被拒绝，不会被丢弃**：`type` 缺失或未知、该类型必填字段缺失、字段类型不对，一律 400 `invalid_request`。静默丢弃一个信号看起来就像队友无视了指令。
- **多出来的字段会被忽略**，便于前后版本共存。

收到的信号会以独立字段进入队友的决策上下文（与消息文本并列，各自回答不同的问题），并在 `focus_fire` / `target_announce` 存在时给队友的下一步决策追加一条**约束**：队友本回合在打 `enemy_index N`，除非那个敌人已经必死或只剩最后一击，否则不要把伤害再倾泻在它身上。这是提示词层面的约束，不是硬性改写出牌——模型能看到实况血量与 `lethal_risks`，能区分「别重复」和「补刀」，在代码里拒绝动作反而会拿走这个判断。

---

## `GET /data/{collection}`

导出游戏元数据集合，供 MCP 侧做卡牌 / 遗物 / 怪物等查询。集合名不区分大小写，未知集合返回 404 `collection_not_found`。

| 集合 | 内容 |
| --- | --- |
| `cards` | 卡牌：id、名称、费用、稀有度、类型、关键词、标签、动态数值变量等 |
| `relics` | 遗物：id、名称、稀有度、描述 |
| `monsters` | 怪物：id、名称、生命范围、意图 |
| `potions` | 药水：id、名称、稀有度、目标类型 |
| `events` | 事件：id、标题、选项 |
| `powers` | 增益 / 减益：id、名称、类型、描述 |
| `characters` | 角色：id、名称、初始牌组/遗物/药水、基础球槽 `orb_slots` 与基础箭矢槽 `arrow_slots`（Fool 为 1，其余角色为 0） |

导出需要读取游戏对象，因此经游戏线程执行；数据规模较大（卡牌集合数百 KB），不适合每次决策都拉取。MCP 侧（`sts2_mcp.client.Sts2Client.get_game_data_collection`）会在进程内缓存。

**元数据是单机量纲。** `monsters` 的 `min_hp` / `max_hp` 是该怪掷出的基础血量范围，而联机对局里游戏会按 `玩家数 × 章节系数`（act 0 为 1.1、act 1 为 1.2、act 2 为 1.2，act 2 的 Boss 房为 1.3）放大后再落到实况敌人身上，所以两者常常对不上。要对齐时看实况 `combat.enemies[].base_max_hp`：它与元数据同量纲，`max_hp` 才是缩放后的值。

MCP 侧的 `get_relevant_game_data` 读取这份元数据时，`item_ids` 可以省略：省略后由当前屏幕决定要查哪些 id——战斗看手牌与敌人，商店看货架（卡牌 / 遗物 / 药水都用货架上的 offer id），卡牌奖励看 `reward.card_options[]` / 紧凑视图的 `reward.cards[]`，选牌屏看 `selection.cards[]`，宝箱看 `chest.relic_options[]` / 紧凑视图的 `chest.relics[]`，卡包选择看 `bundles[].cards[]`，事件看当前事件——并把字段裁剪到该场景需要的子集。查询按集合分开：屏上 offer 的是卡牌时，问 `relics` 不会拿卡牌 id 作答，反之亦然；奖励屏的金币 / 药水 / 遗物行没有稳定 id，因此不臆造，直接走回落。屏幕归类到某场景但该场景的载荷在这块屏上没有内容时（例如 `FAKE_MERCHANT` 归为商店却没有 `shop` 载荷），或该屏本来就不提供这个集合时，回落到牌库 / 遗物 / 药水这些角色级 id；确实没有该集合的 id 时返回 `{}`，不臆造。要问特定 id 时照常传 `item_ids`。

### 典型用法

```powershell
Invoke-RestMethod -Uri 'http://127.0.0.1:8080/data/cards' | ConvertTo-Json -Depth 3 -Compress
```

---

## `GET /decisions`

按时间顺序返回**已被接受**的决策（最旧在前，最新在最后），用于复盘「这一步为什么这么打」。这是进程内共享的一份日志：游戏内自动游玩、`POST /action`（外部 agent）和原生 MCP 的 `act` 都写同一份，`source` 区分来源。

查询参数 `limit` 可选，默认 50，最大 200；超出范围会被夹到边界，非法值回落到默认值。

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `id` | number | 进程内单调递增序号，从 1 开始 |
| `timestamp` | string | ISO 8601 UTC 时间戳 |
| `source` | string | 写入者：`agent_loop`（游戏内自动游玩的 LLM 决策）、`jev`（双层模式下 Jev 执行模型的决策，带 `confidence`）、`autopilot`（只有一个合理答案的「小事」——无牌可出时结束回合、单一路线、无取舍的奖励、只有「确定」的提示弹窗等——不问模型直接完成，`requests_spent` 为 0；选牌、商店、药水、多选项永远不会是这个来源；设置 `autopilotEnabled` 可关）、`http_api`（`POST /action`）、`native_mcp`（原生 MCP `act`） |
| `action` | string | 被接受的动作名 |
| `reason` | string \| null | 该动作携带的一句话理由；调用方没给时为 `null` |
| `state_fingerprint` | string \| null | 动作执行后的紧凑状态指纹（无进展守卫用）；不可得时为 `null` |
| `requests_spent` | number | 这一步花掉的模型请求数（`http_api` / `native_mcp` 记为 0） |
| `total_tokens` | number \| null | 这一步的 token 总量；模型未回报用量时为 `null` |
| `run_id` | string \| null | 这一步属于哪一局；尚未识别到对局时为 `null`（Mod 内部的占位值 `run_unknown` 不会被写进来，否则它会把开局前的决策都混进同一个桶） |
| `confidence` | number \| null | 仅 `jev` 行：Jev 对所选动作的置信度（0–1），低于阈值的选择不会执行、也就不会出现在日志里；其他来源没有该值（字段省略或为 `null`） |
| `option_ids` | string[] \| null | 仅双层回合：该帧枚举给 Jev 的全部选项 ID（按帧顺序，封顶 48 个）。用于事后复盘"当时到底能不能出那张牌"——2026-09-23 的连续 `end_turn` 就是缺这份证据无法定性 |
| `probabilities` | object \| null | 仅 `jev` 行：Jev 报告的逐选项概率分布（键为选项 ID） |
| `danger` | number \| null | 仅 `jev` 行：Jev 对当前帧的危险度评分（0–4） |
| `strategy_updated_at` | string \| null | 仅双层回合：决策所依据策略的 `updated_at` 时间戳，区分"这步用的是哪个版本的计划" |
| `jev_attempt` | boolean \| null | 仅 `agent_loop` 行且为 `true` 时出现：该步是 Jev 未能提交后的 LLM 回退（Jev 已花掉一次请求）；普通 LLM 决策行省略 |
| `tool_rounds` | number \| null | 仅经过 LLM 工具循环的行：这一步一共跑了几轮模型请求（含读工具轮、重发与催促）；Jev / 自动处理等不问 LLM 的行省略 |
| `read_tool_rounds` | number \| null | 同上：其中有几轮只调用了读工具（读状态、查元数据、等待），没有出手 |
| `stream_demoted` | boolean \| null | 仅为 `true` 时出现：这一步的流式回复不可用（全空或动作参数被截断），整轮以非流式重发过一次 |
| `turn_id` | string \| null | 仅整回合规划的步骤行：同一次模型请求产生的各步共享同一个值 |
| `plan_index` | number \| null | 同上：该步在计划里的序号（0 = 模型直接给出的第一步） |
| `plan_size` | number \| null | 同上：这次计划一共几步（含第一步）；请求数与 token 只记在 `plan_index` 为 0 的那一行，后续行为 0，所以按行求和仍是真实花费 |

只有**被接受**的动作才会进日志：动作名不在 `available_actions` 里、索引越界或执行失败时都不记录，所以日志里不会出现玩家界面上从未发生过的选择。

理由文本来自模型的 `reason` 参数（见 `POST /action` 的 `client_context.decision_reason`），落盘前会经过与诊断导出相同的脱敏和长度裁剪。

日志同时以 JSONL 追加到设置文件同目录的 `decisions.jsonl`（默认 `%APPDATA%\STS2AIAgent\decisions.jsonl`），超过 2 MB 时轮转为 `decisions.jsonl.previous`。写盘是尽力而为：诊断目录不可写时只影响落盘，不影响对局。

`run_id` 是给「本局花了多少」用的：一次自动游玩会话可以跨过不止一局，所以会话总量与本局总量回答的是两个问题。覆盖层「决策日志」页两行都显示；本局 token 在模型未回报用量时显示为**未知**，而不是 0——「没花」和「没人告诉我们」不是同一件事。

### 响应示例

```json
{
  "ok": true,
  "request_id": "…",
  "data": []
}
```

---

## `GET /vision/screenshot`

读取当前游戏视口的一帧 JPEG。这是视觉路径的只读出口，不执行游戏动作，也不把截图发给模型。

- 仅接受 loopback 请求，非本机来源返回 403 `local_only`
- 成功时 `Content-Type: image/jpeg`，响应体就是图片字节，不套 JSON 信封
- 视口还没准备好时返回 409 `screenshot_unavailable`

---

## `POST /mcp/control`

开启或关闭进程内原生 MCP。游戏内「接入」页的开关走同一个 `SetMcpEnabled`，外部客户端不用重启游戏、也不用改设置文件后再等热加载。

- 仅接受 loopback 请求，非本机来源返回 403 `local_only`
- 请求体 `{"running": true}` 开启，`{"running": false}` 关闭；字段缺失或不是布尔值返回 400 `invalid_request`
- 这个开关不启动、不暂停自动游玩，也不执行游戏动作；在外部接管的队友实例上只影响该进程本次会话，不改写继承的 MCP 设置
- 监听细节：优先使用 Windows HTTP.sys；该系统调用返回错误 6（无效句柄）时，同一个端口上的路由改由回环 socket 传输提供，`/health`、`/state`、`/action`、SSE 与 `/mcp` 的契约与状态码不变

### 响应示例

```json
{
  "ok": true,
  "request_id": "req_20260922_140000_1",
  "data": {
    "mcp_enabled": true
  }
}
```

---

## `POST /mcp`（原生 MCP）

进程内 MCP 端点，路径为 `/mcp`（`/mcp/` 等价，路由匹配不区分大小写）。这是 MCP Streamable HTTP 的**独立面**：`OPTIONS` 返回 204，`DELETE` 清除 MCP session 并返回 `{ok:true}`，JSON-RPC 只接受 `POST`；`GET` 和其它方法返回 405 `method_not_allowed`。它与其它路由共用同一个 HTTP 监听端口，默认 `http://127.0.0.1:8080/mcp`；端口由哪个传输提供（HTTP.sys 或回环 socket）对客户端不可见。

- 普通窗口由游戏内悬浮窗的 MCP 开关（settings 的 `mcpEnabled`）决定；明确为外部接管启动的队友实例本次会话默认开启。未开启时返回 403 `mcp_disabled`
- 走 MCP Streamable HTTP 语义：请求体为 JSON-RPC，响应为 JSON 或 SSE
- **Origin 策略**：带 `Origin` 头的请求必须与端点 authority 一致（可另带 `Host` 头，同样需匹配），否则 403 `origin_not_allowed`。缺少 `Origin` 的请求放行（原生客户端）。`Origin: null` 一律拒绝
- 该端点使用自己的错误信封（`{ok:false, error:{code,message}}`）与 JSON-RPC 错误码，不套用本文档其余路由的 `request_id` 信封


### 原生 MCP 工具面

`/mcp` 与 Python sidecar 是**同一个工具面的两份实现**（理由见 ADR 0002）：工具名与参数名由
`mcp_server/tests/test_native_tool_alignment.py` 双向比对，豁免表为空，两侧必须一致。

| 工具 | 用途 |
| --- | --- |
| `health_check` | Mod 是否加载、端点是否开启 |
| `get_game_state` | compact `agent_view`（默认状态读取） |
| `get_raw_game_state` | 完整 `/state` |
| `get_available_actions` | 动作描述符（`requires_index` / `requires_target` / 目标提示） |
| `decide` | **一次状态读取**同时给出 `state`、`available_actions` 与 `scene_guidance` |
| `get_scene_guidance` | 当前屏幕的策略与 playbook 段落 |
| `get_decision_log` / `get_run_summary` / `diff_state` | 决策日志 / 本轮摘要 / 状态差异 |
| `get_game_data_item` / `get_game_data_items` / `get_relevant_game_data` | 游戏元数据查询 |
| `wait_until_actionable` | 等待重新可操作，然后返回 compact `agent_view`（`raw_state: true` 时返回完整 `/state`） |
| `act` | 统一动作入口 |
| `run_console_command` / `inject_event_churn` | 仅 `STS2_ENABLE_DEBUG_ACTIONS=1` 时注册 |

Python sidecar 另有 `wait_for_event`（事件流便捷工具），原生面不含它；这在两侧比对里是唯一被明确允许的差异。

`decide` 与 `get_scene_guidance` 各自只做一次状态读取：sidecar 的 `decide` 读 `GET /decision-snapshot`，一次 game-thread
状态构建同时产出 compact 状态与动作描述符；`get_scene_guidance` 读一次 `GET /state`。`/state` 的 `available_actions`
与 `/actions/available` 的描述符本来就来自同一次遍历（ADR 0001），`/decision-snapshot` 让这两半连帧都相同，因此调用方
不会再拿一份动作描述符去索引另一帧的状态。`act` 也复用同一次快照做合法性检查与索引校验，不再各建一次状态。

旧 mod 没有 `/decision-snapshot` 时会以 404 `not_found` 作答，`decide` 仅对这一种情况回退为「读 `/state` + 读
`/actions/available`」两次调用；其它错误照常抛出，不会被第二次读取掩盖。

### `act` 的结果契约

`act` 的 `state` 是**动作之后那份状态的 compact `agent_view`**（与 `get_game_state` 同形），而不是完整
`/state`：后者的字段在 compact 里大多换过名字（见「compact 的字段改名对照表」），且一次约 4,000–9,500 token。
`action`、`status`、`stable`、`message` 等其余键原样保留。

- 需要完整载荷时传 `raw_state: true`（默认 `false`）：此时 `state` 就是 `POST /action` 返回的 `data.state`。
- Mod 未暴露 `agent_view` 时回退为完整载荷，与 `get_game_state` 的 `compact_agent_view: false` 同义。
- `status: "pending"`（或 `stable: false`）时不要立刻重发同一个动作：先按返回的屏幕流程等待。
- `wait_until_actionable` 的 `state` 与 `act` / `get_game_state` 同形（compact，带 `compact_agent_view` 标记），
  同样支持 `raw_state: true`；等待发生在动画与转场期间，正是最不需要完整载荷的时候。
- `status: "outcome_unknown"`（Python sidecar 独有，见 `mcp_server/README.md`）：动作请求可能已执行但响应丢失。
  客户端只做**一次** `/state` 对齐，把读到的状态放在 `reconciliation.state`（compact，带标记）；
  `reconciliation` 用 `state_read` / `action_effect_compared` / `action_outcome` 说明「读了状态、但从未把动作效果与它比对、结果仍是未知」，
  顶层的 `succeeded` / `status` 描述的是那次读取而不是动作本身。**绝不要自动重放该动作。**

### MCP `act` 的整回合规划（原生与 Python 两面）

以下是 MCP 编排参数，不是新增游戏动作，也不改变 `POST /action` 的单动作契约。

| 参数/返回字段 | 类型 | 契约 |
| --- | --- | --- |
| `card_cid` | integer \| null | 用 `combat.hand[].cid` 指认卡牌；优先于 `card_index`，卡牌已不在手中则拒绝，不猜索引 |
| `then` | object[] \| null | 可选剩余战斗步骤，最多 9 个；每步 `action`、`card_cid`、`target_index`、`option_index`、`reason`。后续出牌必须使用稳定的 `card_cid`。只允许出牌、结束回合、用药、弃药；禁止菜单或调试操作 |
| `plan` | object | 仅传入非空 `then` 时新增：`steps`（含第一步的逐步结果）、`executed`、`stop_reason`、`warnings`。原先第一步的 `status`/`state` 等字段不覆盖 |
| `final_state` | object | 最后一个已执行步骤携带的状态；该步骤未返回状态时省略，不为补字段再执行动作 |

每步前重新读状态；出现选择、换屏、换回合、新牌、掉血或目标失效即停止。任何 `pending`、`stable:false`、拒绝、`outcome_unknown` 都停止剩余步骤，绝不自动重放。编排有 30 秒预算；Python 在每次操作前检查预算，单次 HTTP 调用另受客户端传输超时约束。不传新参数的调用维持原响应形状。

### 工具错误的统一形状

`tools/call` 的失败内容（`isError: true`）是一段 JSON 文本，其中的 `error` 与 HTTP 路由同形：

```json
{
  "error": {
    "code": "invalid_target",
    "message": "card_index 9 is not in the latest combat.hand.",
    "details": {
      "action": "play_card",
      "field": "card_index",
      "submitted": 9,
      "valid_field": "combat.hand",
      "valid_indices": [0, 1, 2],
      "locked": false,
      "available_actions": ["end_turn", "play_card"]
    },
    "retryable": false,
    "status_code": 409
  }
}
```

- 索引类拒绝（`invalid_request` / `invalid_target`）在 `details` 里给出 `field`（出错的字段）、
  `submitted`（提交的值）、`valid_field`（该索引在 compact 状态里的路径）与 `valid_indices`
  （payload 当前真正接受的索引），所以模型能直接改正，而不是重发同一个索引。
- 人类可读文案没有变，仍在 `error.message`（上例就是原来那条字符串）。
- 异常路径同样给出 `code` / `message` / `details` / `retryable`；`status_code` 只在它是
  `ApiException` 时出现，否则省略。Python sidecar 侧沿用同一组键：Mod 的 HTTP `error.details`
  原样保留，并补上 `field` / `submitted` / `valid_indices`（由 `hand_count`、`option_count` 之类的
  计数推出）。

### `get_scene_guidance` 与 `decide.scene_guidance` 的结果契约

两个面都以这四个共享键作答（`decide` 里的 `scene_guidance` 与 `get_scene_guidance` 的返回值相同）：

| 键 | 类型 | 说明 |
| --- | --- | --- |
| `screen` | string \| null | `state.screen`；取不到时为 `null` |
| `scene` | string | `screen` 映射到的元数据场景：`combat` / `shop` / `event` / `reward` / `card_selection` / `chest` / `bundle_selection` / `menu`（`menu` 是其余屏幕的兜底） |
| `guidance` | string | 该屏的策略段落。没有策略选择的屏幕（如奖励屏）是空字符串，这是答案而不是失败 |
| `playbook` | string | 该屏的操作流程段落，**永不为空**：映射不到章节的屏幕给章节索引，避免把「没有内容」当成「没有需要知道的」 |

Python sidecar 另加 `event_id`、`event_options` 与 `guidance_source`：它们来自仓库里的离线事件风险
索引（`docs/game-knowledge/events.md`），Mod 不携带，因此原生面只答上面四个共享键。

`event_id` 原样回传 `state.event.event_id`（如 `NEOW`），不改写。查表用的是它的规范形式
`canonical_event_id`：`StringHelper.Slugify` 同一个算法，所以实况的 `NEOW` 与表里的类名 `Neow`
落到同一个键。`event_options` 的每一行是表里的一行，`option` 字段是**去掉** `<EVENT>.pages.` 前缀的
页内键（`INITIAL.options.ARCANE_SCROLL`）；把实况 `text_key` 去掉同一个前缀即可与它逐字配对。
判别只做大小写归一与这一个前缀剥离，不做前缀/子串/相似度匹配，因此两张表里名字相近的两个事件
不会被合并；表里没有的 id 返回空数组，而不是最近似的一行。


## 已实现动作详细说明

### `end_turn`

结束当前战斗回合。

- **前提**：`screen = "COMBAT"`，处于玩家出牌阶段
- **参数**：无
- **稳定条件**：回合数变化 或 不再是玩家阶段 或 战斗已结束
- **超时**：5 秒

```
请求: { "action": "end_turn" }
```

```json
{
  "ok": true,
  "request_id": "req_20260310_120010_0001",
  "data": {
    "action": "end_turn",
    "status": "completed",
    "stable": true,
    "message": "Action completed.",
    "state": { "screen": "COMBAT", "turn": 2, "..." : "..." }
  }
}
```

### `play_card`

打出当前手牌中的一张牌。

- **前提**：`screen = "COMBAT"`，手牌中有 `playable = true` 的卡
- **参数**：
  - `card_index`（必填）：`combat.hand[]` 的索引
  - `target_index`（条件必填）：当卡牌 `requires_target = true` 时，为 `combat.enemies[]` 的索引
- **稳定条件**：卡牌离开手牌 且 玩家驱动的动作队列清空
- **超时**：5 秒

```json
{
  "action": "play_card",
  "card_index": 0,
  "target_index": 0
}
```

**错误场景**：

| 场景 | 错误码 | 说明 |
| --- | --- | --- |
| 缺少 `card_index` | `invalid_request` | "play_card requires card_index." |
| `card_index` 越界 | `invalid_target` | "card_index is out of range." |
| 卡牌需要目标但未传 `target_index` | `invalid_target` | "This card requires target_index." |
| `target_index` 越界 | `invalid_target` | "target_index is out of range." |
| 卡牌不可打出 | `invalid_action` | "Card cannot be played in the current state." |

### `choose_map_node`

在地图界面选择一个节点前往。

- **前提**：`screen = "MAP"`，`map.available_nodes` 非空
- **参数**：`option_index`（必填）：`map.available_nodes[]` 的索引
- **稳定条件**：房间已进入 或 地图坐标发生变化 或 界面切换
- **超时**：10 秒

路线规划应基于 `map.nodes[]` 的全图父子连线；`map.available_nodes[]` 只用于执行当前一步。

```json
{
  "action": "choose_map_node",
  "option_index": 0
}
```

### `resolve_rewards`

一次性推进整个奖励流程：逐个领取可领取的奖励、处理遇到的卡牌奖励选择、最后点击继续。

- **前提**：`screen = "REWARD"`（`reward.rewards[]` 中有可领取项，或已处于卡牌奖励子界面）
- **参数**（两者都可省略）
  - `option_index`：`-1` 跳过卡牌奖励；`0/1/2...` 选择对应位置的卡牌（索引对应 `reward.card_options[]`）；**缺省时不再自动选牌**——遇到卡牌选择会停下并返回 `pending`，由调用方决策
  - `card_index`：`option_index` 的向后兼容别名，语义相同
- **行为**：与 `collect_rewards_and_proceed` 共用同一套奖励推进流程；显式选择只作用于本次调用遇到的第一处卡牌奖励选择。未携带选择时，流程在卡牌选择界面停下（`reward.pending_card_choice = true`），返回 `pending`——卡牌是构筑决策，不再由 Mod 代取第一张
- **稳定条件**：奖励流程结束、界面切换，或停在卡牌选择界面等待决策
- **超时**：20 秒
- **重试语义**：显式选择属于**携带它的那一次调用**。若本次调用返回 `pending`，用相同参数重试 `resolve_rewards` 会重新携带该选择；不带选择重试（或改用 `collect_rewards_and_proceed`）会再次停在卡牌选择处，不会自动取牌

```json
{
  "action": "resolve_rewards",
  "option_index": 1
}
```

### `claim_reward`

> Note (`2026-03-11`): when the claimed reward is a card reward, `skip_reward_cards` only closes the current card-selection overlay. The underlying reward may still remain in `reward.rewards[]`, so callers should always re-read state after skipping.

在奖励主界面领取一个奖励。

- **前提**：`screen = "REWARD"`，`reward.rewards[]` 中有 `claimable = true` 的项
- **参数**：`option_index`（必填）：`reward.rewards[]` 中可领取项的索引
- **行为**：点击奖励按钮。如果是卡牌奖励，界面会切换到卡牌选择子界面（`pending_card_choice = true`），此时应接着调用 `choose_reward_card` 或 `skip_reward_cards`
- **药水栏已满**：药水奖励不会被点击，直接返回 409 `invalid_action`，`details.reason = "potion_slots_full"`（此前游戏吞掉点击、动作仍返回 `completed`，见 #219）。先用 `discard_potion`（奖励主界面允许；卡牌选择子界面不允许）腾出一格，再重新领取
- **稳定条件**：奖励按钮数量变化 或 界面切换
- **超时**：10 秒

```json
{
  "action": "claim_reward",
  "option_index": 1
}
```

### `choose_reward_card`

在卡牌奖励子界面选择一张卡加入牌库。

- **前提**：`screen = "REWARD"`，`reward.pending_card_choice = true`，`reward.card_options[]` 非空
- **参数**：`option_index`（必填）：`reward.card_options[]` 的索引
- **稳定条件**：离开卡牌选择子界面 或 卡牌数量变化
- **超时**：10 秒

```json
{
  "action": "choose_reward_card",
  "option_index": 0
}
```

### `skip_reward_cards`

> Note (`2026-03-11`): this action dismisses the current card-reward selection overlay. It does not guarantee that the underlying reward is consumed. After calling it, inspect `reward.rewards[]` and `reward.can_proceed` again.

在卡牌奖励子界面跳过拿牌。

- **前提**：`screen = "REWARD"`，`reward.pending_card_choice = true`，`reward.alternatives[]` 非空
- **参数**：可选的 `option_index`，取自当前 `reward.alternatives[]` 的索引。例如“献祭”的索引为 1 时传 1。
- **行为**：省略时点击首个可用按钮。指定时只点击对应按钮，越界或禁用返回 `invalid_target`。
- **跳过范围**：跳过意图绑定到记录它的那次奖励集合（同一个奖励屏实例），不会影响之后其他奖励集合的卡牌奖励；若无法解析出所属奖励集合，该意图不生效——宁可不跳过（重新出现选牌屏，可恢复），也不静默丢弃奖励
- **超时**：10 秒

```
请求: { "action": "skip_reward_cards" }
```

### `collect_rewards_and_proceed`

自动收取全部奖励并点击继续。

- **前提**：`screen = "REWARD"`
- **参数**：无
- **行为**：
  1. 逐个领取可领取的奖励（跳过无空位的药水）
  2. 遇到卡牌选择时**停下并返回 `pending`**（`reward.pending_card_choice = true`），由调用方用 `choose_reward_card` / `skip_reward_cards` 决策——不再自动选择第一张
  3. 无卡牌决策待处理时点击继续按钮
- **超时**：20 秒
- **注意**：适合无人值守推进非卡牌奖励。卡牌选择是构筑决策，需用 `choose_reward_card` / `skip_reward_cards` 或带 `option_index` 的 `resolve_rewards` 显式做出

```
请求: { "action": "collect_rewards_and_proceed" }
```

### `select_deck_card`

在选牌界面选择一张牌。牌库网格的每一次点击都会结算并返回 `completed`；战斗手牌多选只累积当前这一步并返回 `pending`，需要再用 `confirm_selection` 收尾。

- **前提**：`screen = "CARD_SELECTION"`，`selection.cards[]` 非空
- **参数**：`option_index`（必填）：`selection.cards[]` 的索引
- **行为**：按 `selection.kind` 分两种
  - 牌库网格（`deck_card_select`、`deck_upgrade_select`、`deck_transform_select`、`deck_enchant_select`、`choose_card_select`）：点击被原生界面确认后返回 `completed`。**这不代表界面已关闭**：`min_select < max_select` 时界面会保持打开继续收集，读 `selection.selected_count` / `max_select` 决定是否还要继续点；点满或想提前结束时用 `confirm_selection` 收尾（见下）
  - 战斗手牌多选（`combat_hand_select`、`combat_hand_upgrade_select`）：只计入这一步并返回 `pending`，界面保持打开。读 `selection.selected_count` / `max_select` / `requires_confirmation` 判断是否还需要继续选，选完用 `confirm_selection` 结束
  - 已实机验证：删牌、升级（单选）、附魔（原生偏好为 0/3，API 有效最少选择 1 张）、变化（0/6，多选）、事件多选（2/2）。附魔/变化这类 `min_select < max_select` 的界面每次点击在约 0.15 秒内返回，不再空转超时
  - 牌库网格只在滚动位置附近生成卡牌。目标牌不在屏幕上时，先滚动网格把它带到屏幕上再点击；仍然够不到时返回 409 `invalid_target`，`details.reason = "card_not_reachable"`；滚动期间界面关闭或切换时返回 409 `invalid_action`，`details.reason = "screen_changed"`，不会点击
- **稳定条件**：牌库网格的点击被原生界面接受（`selected_count` 变化）；战斗手牌多选在 `confirm_selection` 之后离开选牌界面
- **超时**：10 秒，滚动另计最多 6 秒

```json
{
  "action": "select_deck_card",
  "option_index": 0
}
```

### `confirm_selection`

结束一次需要确认的选牌。一次调用会走完整段原生流程：需要时先点界面的确认按钮打开预览，再点预览里的确认。

- **前提**：`selection.can_confirm = true`（原生确认按钮可用时才会出现在 available_actions）
- **参数**：无
- **行为**：牌库网格的 `min_select < max_select` 场景（附魔、变化，以及 `min_select` 为 0 的奖励选牌）与战斗手牌多选都用它收尾。选满 `max_select` 时 `select_deck_card` 通常会自行收尾，因此它主要用于**提前结束**
  - 附魔界面的原生确认忽略空选择，因此 `selection.min_select` 至少为 1；未选牌时 `can_confirm=false`，也不公开 `confirm_selection`，直接请求该动作返回 409。选择 1 到 `max_select` 张都可以确认，无需为提前结束而选满。
- **稳定条件**：离开选牌界面
- **超时**：10 秒。实机验证：附魔（0/3）与变化（0/6）都在一次调用内完成（约 0.17–0.19 秒），不需要第二次调用

### `open_chest`

打开宝箱房中的宝箱，触发开箱动画并展示可选遗物。

- **前提**：`screen` = `CHEST`，宝箱尚未打开（`chest.is_opened` = false）
- **参数**：无
- **稳定条件**：宝箱房内的遗物选择界面已展开，`chest.relic_options[]` 可读
- **超时**：10 秒

```
请求: { "action": "open_chest" }
```

### `choose_treasure_relic`

从打开的宝箱中选择一个遗物。

- **前提**：`screen` = `CHEST`，宝箱已打开，`chest.relic_options` 非空
- **参数**：

```json
{
  "action": "choose_treasure_relic",
  "option_index": 0
}
```

| 字段 | 必须 | 说明 |
| --- | --- | --- |
| `option_index` | 是 | `chest.relic_options[]` 的索引 |

- **稳定条件**：遗物被授予，界面回到宝箱房主界面
- **超时**：10 秒

### `choose_event_option`

选择事件房中的一个选项。

- **前提**：`screen` = `EVENT`，`event.options` 非空
- **参数**：

| 字段 | 必须 | 说明 |
| --- | --- | --- |
| `option_index` | 是 | `event.options[]` 的索引 |

- 选择普通选项时，事件可能进入下一阶段（新选项出现）、结束（`is_finished`=true）、或触发战斗
- 选择 `is_proceed`=true 的选项时，返回地图
- 事件完成后（`is_finished`=true），仅 `option_index`=0（proceed）有效
- **稳定条件**：事件选项变化 / 事件完成 / 界面切换
- **超时**：10 秒

```
请求: { "action": "choose_event_option", "option_index": 0 }
```

### `crystal_set_tool`

切换水晶球占卜工具，并同步游戏画面中大小占卜按钮的 active 状态。

- **前提**：`screen = "CRYSTAL_SPHERE"` 且 `is_finished = false`
- **参数**：`tool`（必填），只能是 `big` 或 `small`

```json
{ "action": "crystal_set_tool", "tool": "small" }
```

### `crystal_clear_cell`

在指定坐标消耗一次占卜。可以在同一请求中原子切换工具，避免“先切工具、后点格子”之间读取到
过期状态。

- **前提**：`screen = "CRYSTAL_SPHERE"` 且 `is_finished = false`
- **参数**：`x`、`y` 必填；`tool` 可选（`big` 或 `small`）
- **稳定条件**：剩余次数实际下降、奖励子屏接管，或最后一次占卜后 `proceed` 可用

```json
{ "action": "crystal_clear_cell", "x": 5, "y": 6, "tool": "big" }
```

### `choose_rest_option`

选择休息点的一个操作。

- **前提**：`screen` = `REST`，`rest.options` 中存在 `is_enabled`=true 的选项
- **参数**：

| 字段 | 必须 | 说明 |
| --- | --- | --- |
| `option_index` | 是 | `rest.options[]` 的索引 |

- `HEAL`：恢复约 30% HP，完成后 ProceedButton 出现，调用 `proceed` 离开
- `SMITH`：界面切换到 `CARD_SELECTION`，使用 `select_deck_card` 选牌升级
- 其他选项：行为因圣物/游戏状态而异
- **稳定条件**：界面切换（如卡牌选择）或 ProceedButton 出现
- **超时**：10 秒

```
请求: { "action": "choose_rest_option", "option_index": 0 }
```

### `open_shop_inventory`

打开商店库存面板。

- **前提**：`screen` = `SHOP`，`shop.is_open` = false，`shop.can_open` = true
- **参数**：无
- **稳定条件**：库存面板打开，`shop.is_open` 变为 true
- **超时**：10 秒

```
请求: { "action": "open_shop_inventory" }
```

### `close_shop_inventory`

关闭商店库存面板。

- **前提**：`screen` = `SHOP`，`shop.is_open` = true，`shop.can_close` = true
- **参数**：无
- **稳定条件**：库存面板关闭，`shop.is_open` 变为 false
- **超时**：10 秒

```
请求: { "action": "close_shop_inventory" }
```

### `buy_card`

购买商店中的一张卡牌。

- **前提**：`screen` = `SHOP`，`shop.is_open` = true，`shop.cards[]` 中存在 `available`=true 的条目
- **参数**：`option_index`（必填）：`shop.cards[]` 的索引
- **稳定条件**：金币变化、商品消失/失效，或界面切换
- **超时**：10 秒

```
请求: { "action": "buy_card", "option_index": 0 }
```

### `buy_relic`

购买商店中的一个遗物。

- **前提**：`screen` = `SHOP`，`shop.is_open` = true，`shop.relics[]` 中存在 `available`=true 的条目
- **参数**：`option_index`（必填）：`shop.relics[]` 的索引
- **稳定条件**：金币变化、商品消失/失效，或界面切换
- **超时**：10 秒

```
请求: { "action": "buy_relic", "option_index": 0 }
```

### `buy_potion`

购买商店中的一瓶药水。

- **前提**：`screen` = `SHOP`，`shop.is_open` = true，`shop.potions[]` 中存在 `available`=true 的条目
- **参数**：`option_index`（必填）：`shop.potions[]` 的索引
- **稳定条件**：金币变化、商品消失/失效，或界面切换
- **超时**：10 秒

```
请求: { "action": "buy_potion", "option_index": 0 }
```

### `buy_blitz_entry`

选择 Blitz 商店的一个选项（v0.113.0+）。Blitz 商店不花金币：玩家在若干选择项中挑
`blitz_choices_remaining` 项，卡牌奖励/升级/删牌/转化类选项之后会再弹对应的选择屏。

- **前提**：`screen` = `SHOP`，`shop.is_blitz` = true，`shop.is_open` = true，
  `shop.blitz_choices_remaining` > 0 且 `shop.blitz_entries[]` 中存在 `status` = `available` 的条目
- **参数**：`option_index`（必填）：`shop.blitz_entries[]` 的索引
- **稳定条件**：所选条目 `status` 变为非 `available`、卡牌/牌库选择屏弹出，或商店关闭
- **超时**：10 秒

```
请求: { "action": "buy_blitz_entry", "option_index": 0 }
```

### `remove_card_at_shop`

购买商店删牌服务，进入牌库选牌界面。

- **前提**：`screen` = `SHOP`，`shop.is_open` = true，`shop.card_removal.available` = true
- **参数**：无
- **行为**：动作本身采用 fire-and-forget，避免 HTTP 调用阻塞在后续选牌流程
- **稳定条件**：界面切换到 `CARD_SELECTION`，或库存状态发生变化
- **超时**：10 秒

```
请求: { "action": "remove_card_at_shop" }
```

### `proceed`

> Note (`2026-03-11`): `proceed` can also appear on the main `REWARD` screen when the game's own proceed button is enabled. It is still not applicable while `reward.pending_card_choice = true`.

点击当前界面的"继续"按钮。

- **前提**：界面存在可用的 `ProceedButton`（宝箱房、休息点结束后等）
- **参数**：无
- **不适用于**：奖励界面（应使用 `collect_rewards_and_proceed` 或手动流程）
- **稳定条件**：界面切换 或 按钮消失/禁用
- **超时**：10 秒

```
请求: { "action": "proceed" }
```

### `choose_timeline_epoch`

在时间线界面选择一个纪元。

- **前提**：`timeline.can_choose_epoch = true`（界面里存在状态为 `obtained` / `complete` 的槽位）
- **参数**：`option_index`（必填）：`timeline.slots[].index`，即完整槽位列表中的位置；紧凑视图里同一个位置是 `slots[].i`。执行侧读的是同一份列表，不再套用"只含可操作槽位"的过滤下标
- **行为**：点击该槽位并要求点击后状态稳定
- **错误**：缺 `option_index` 返回 400 `invalid_request`；越界或槽位不可操作（`timeline.slots[].is_actionable = false`）返回 409 `invalid_target`，两种情况都带 `option_index` 与 `option_index_space: "timeline.slots[].index"`（越界另带 `slot_count`，槽位不可操作另带 `slot_state` 与 `is_actionable: false`），且在点击之前抛出
- **稳定条件**：槽位状态不再变化
- **超时**：15 秒

### `close_main_menu_submenu`

关闭主菜单子菜单。

- **前提**：`screen = "MAIN_MENU"` 且子菜单打开（存在可弹出的子菜单栈），或 `screen = "PATCH_NOTES"`
- **参数**：无
- **行为**：子菜单弹出子菜单栈栈顶；补丁说明页 `PATCH_NOTES` 也由这个动作关闭（优先点返回按钮，按钮不可用时调界面自身的 `Close()`）
- **稳定条件**：子菜单栈收起 / 离开补丁说明页；关闭无效时返回 `pending` 而不是 `completed`
- **超时**：10 秒

### `close_cards_view`

关闭可关闭的看牌屏。

- **前提**：当前是可关闭的看牌屏 `CARDS_VIEW` / `CARD_PILE` 且存在可用的返回按钮，或当前是 `CARD_INSPECT` / `RELIC_INSPECT` 浮层
- **参数**：无
- **行为**：`CARDS_VIEW` / `CARD_PILE` 点各自的返回按钮（两屏的按钮节点都是 `BackButton`）；`CARD_INSPECT` / `RELIC_INSPECT` 两个查看浮层也由这个动作关闭（调用浮层自身的 `Close()`）
- **稳定条件**：离开原界面 / 浮层不再是当前界面；`CARDS_VIEW` / `CARD_PILE` 仍为当前屏时返回 `pending` 而不是 `completed`
- **超时**：10 秒

---

## 典型调用流程

### 战斗回合

```
1. GET /state                          → 获取手牌、敌人、能量
2. 选择可打出的卡牌（playable=true）
3. POST /action { play_card, card_index, target_index? }  → 出牌
4. 重复 1-3 直到没有可打出的卡或决定结束
5. POST /action { end_turn }           → 结束回合
6. 重复 1-5 直到战斗结束
```

### 战斗结算 → 地图推进

```
1. GET /state                          → screen=REWARD
2a. POST /action { collect_rewards_and_proceed }  → 收取非卡牌奖励；若有卡牌选择会停在选牌界面（pending_card_choice=true）
    POST /action { choose_reward_card, option_index=2 }  → 按构筑决策选卡（或 skip_reward_cards 跳过）
--- 或 ---
2b. POST /action { claim_reward, option_index=0 }  → 手动领取金币
    POST /action { claim_reward, option_index=1 }  → 点击卡牌奖励
    GET /state                                     → 确认 pending_card_choice=true
    POST /action { choose_reward_card, option_index=2 }  → 选卡
    POST /action { proceed }                       → 继续（如果有按钮）
3. GET /state                          → screen=MAP
4. POST /action { choose_map_node, option_index=0 }  → 选路
```

### 宝箱房

```
1. GET /state                          → screen=CHEST, chest.is_opened=false
2. POST /action { open_chest }         → 打开宝箱，等待遗物展示
3. GET /state                          → chest.relic_options[] 列出可选遗物
4. POST /action { choose_treasure_relic, option_index=0 }  → 选择遗物
5. GET /state                          → chest.has_relic_been_claimed=true
6. POST /action { proceed }            → 继续到地图
```

### 事件房

```
1. GET /state                          → screen=EVENT, event.options[] 列出可选选项
2. 选择 is_locked=false 的选项
3. POST /action { choose_event_option, option_index=0 }  → 选择选项
4. GET /state                          → 事件可能更新选项或完成
5. 若 event.is_finished=true，选项仅剩 proceed（index=0）
6. POST /action { choose_event_option, option_index=0 }  → 离开事件，返回地图
```

### 水晶球占卜

```
1. GET /state                          → screen=CRYSTAL_SPHERE
2. 读取 crystal_sphere.items / hidden_cells，规划不完整揭示**已揭示**坏物品的坐标
   （未揭示物品的 `kind` / `is_good` 是 `null`，只能按占格规划）
3. POST /action { crystal_clear_cell, x, y, tool="big" }
4. 重复 1-3，直到 divinations_left=0
5. 处理可能出现的奖励子屏；回到占卜屏后 POST /action { proceed }
```

### 休息点（恢复 HP）

```
1. GET /state                          → screen=REST, rest.options[] 列出可选操作
2. 选择 is_enabled=true 的 HEAL 选项
3. POST /action { choose_rest_option, option_index=0 }  → 恢复 HP
4. GET /state                          → ProceedButton 可用
5. POST /action { proceed }            → 继续到地图
```

### 休息点（升级牌）

```
1. GET /state                          → screen=REST, rest.options[] 列出可选操作
2. 选择 SMITH 选项（is_enabled=true 表示有可升级卡牌）
3. POST /action { choose_rest_option, option_index=N }  → 进入卡牌选择
4. GET /state                          → screen=CARD_SELECTION, selection.cards[]
5. POST /action { select_deck_card, option_index=M }    → 选择要升级的卡牌
6. GET /state                          → 回到 REST，ProceedButton 可用
7. POST /action { proceed }            → 继续到地图
```

### 商店（购买商品）

```
1. GET /state                          → screen=SHOP, shop.is_open=false
2. POST /action { open_shop_inventory } → 打开库存面板
3. GET /state                          → shop.cards[] / shop.relics[] / shop.potions[]
4. POST /action { buy_card, option_index=0 } 或 buy_relic / buy_potion
5. GET /state                          → 金币和库存更新
6. POST /action { close_shop_inventory } → 关闭库存
7. POST /action { proceed }            → 离开商店，返回地图
```

### 商店（删牌）

```
1. GET /state                          → screen=SHOP, shop.card_removal.available=true
2. POST /action { open_shop_inventory } → 打开库存面板
3. POST /action { remove_card_at_shop } → 进入 CARD_SELECTION
4. GET /state                          → screen=CARD_SELECTION, selection.cards[]
5. POST /action { select_deck_card, option_index=M } → 选择要移除的卡牌
6. GET /state                          → 返回 SHOP 或可继续离开
7. POST /action { proceed }            → 返回地图
```

---

## 补充说明

截至 `2026-03-11`，此前列为后续计划的以下能力都已经落地到代码与 MCP：

| 功能 | 对应字段 / 动作 | 当前状态 |
| --- | --- | --- |
| 主菜单续局 / 放弃 | `continue_run` / `abandon_run` | 已实现，待实机验证 |
| 主菜单开局入口 | `open_character_select` | 已实现，待实机验证 |
| 主菜单时间线入口 | `open_timeline` / `close_main_menu_submenu`（也关闭补丁说明页 `PATCH_NOTES`） | 已实现，待实机验证 |
| 时间线交互 | `timeline` / `choose_timeline_epoch`（索引空间 = `timeline.slots[].index`） / `confirm_timeline_overlay` | 已实现，待实机验证 |
| 查看浮层 | `CARD_INSPECT` / `RELIC_INSPECT`；用 `close_cards_view` 关闭 | 已实现，待实机验证 |
| 假商人事件商店 | `FAKE_MERCHANT`；`open_shop_inventory` 可打开 | 已实现，待实机验证 |
| 角色选择 | `character_select` / `select_character` / `embark` | 已实现，待实机验证 |
| 继续联机存档 | `MULTIPLAYER_LOAD` / `continue_ai_teammate` / `embark` | 已实现，2026-09-12 本地双实例实测通过 |
| 药水系统 | `run.potions[*].can_use` / `use_potion` / `discard_potion` | 已实现，待实机验证 |
| 阻塞弹窗 | `modal` / `confirm_modal` / `dismiss_modal` | 已实现，待实机验证 |
| 游戏结束 | `game_over` / `return_to_main_menu` | 已实现，待实机验证 |

新增字段与动作的详细说明见 [phase-5-full-chain.md](../docs/phase-5-full-chain.md)。

### Debug 动作

`run_console_command` 与 `inject_event_churn` 仅用于开发期调试 / 验证，默认关闭。

- 启用方式：设置环境变量 `STS2_ENABLE_DEBUG_ACTIONS=1`
- 发布建议：不要在正式发布默认配置中启用
- 设计目标：用于本地实机验证提速，不应成为正式游玩 agent 的常规依赖

`inject_event_churn` 专用于验证 `/events/stream` 的慢订阅者契约：它发布 N 条 `debug_churn`
合成事件，走的是和其它事件完全相同的发布路径。典型用法是打开一个**不读取**流、再打开一个正常
读取的流，然后 `POST {"action":"inject_event_churn","option_index":400}`：不读取的那条会被填满
256 格队列并**被服务端关闭**，正常那条继续收事件，游戏日志出现
`Disconnected 1 slow event subscriber(s)`。在此之前该路径只有离线证据，因为实机无法自然产生
256 次状态变化（轮询只在字段真正变化时发布）。`count` 上限 5000，低于 257 会被拒绝，理由写在
`EventChurnPolicy` 里：填不满一个队列的请求证明不了任何事。

## Companion startup and endpoint discovery

The companion loads the same complete DLL/PCK/manifest set as the running host, located from the loaded assembly rather than a default Steam library. A partial or different local installation is refused before spawning; existing files are preserved and the launch message identifies the conflict. Initialization failures are reported through a session-specific file selected by the host (`STS2_COMPANION_STARTUP_PATH`), independent of the child's TEMP setting. A listener publishes its actual port. The legacy PID port file remains supported; the total discovery budget includes every probe. Retrying an invitation after a timeout may reconnect the existing process, preserving its original autoplay/external-takeover mode.

HTTP startup does not require a verified model or `mcp_enabled`. Game lobby connectivity alone does not prove that the mod's HTTP API initialized. External-takeover companions intentionally wait with zero model requests. Model-driven companions require verified play configuration.

The mod also publishes local `sts2-ai-agent-instance-<pid>.json` hints. Python MCP uses these when neither an explicit base URL nor `STS2_API_BASE_URL` is supplied. It checks service, status, role, PID and port against `/health`, ignoring stale hints. Default selection is `human`; set `STS2_API_INSTANCE=companion` or a numeric PID to select another instance. Multiple matching live instances produce an actionable error. Without hints, the legacy default remains port 8080; an explicit selector with no match fails instead of falling back to the human window. The hints contain no session tokens or API keys.

## Endpoint thinking protocol

Endpoint settings now include `thinkingProtocol`: `auto` (existing behavior), `deepseek`, `reasoning_effort`, or `prompt`. The endpoint dropdown applies equally to direct and proxy URLs. An explicit model `thinkingMode` takes precedence for normal play. Probes disable thinking for the DeepSeek endpoint profile regardless of model alias; official DeepSeek URLs retain that default in auto mode. Raw HTTP sends `thinking` at the top level, without the SDK-only `extra_body` wrapper. Changing the protocol or model thinking settings invalidates cached verification.

A 401/403, invalid model, incompatible thinking configuration or unrelated 400 remains a failed/unknown probe. Only an explicit unsupported tools/function-calling response or a successful response without a tool call records tools as unsupported.

## Compact ownership and additional planning metadata

`agent_view.version` is now **14** (v13 added `combat.hand[].cid` / `type` / `vs` and `combat.threat`, see the compact additions table; v12 introduced the ownership rules below). Top-level `in_combat` is copied from the same raw snapshot and remains true through combat selection screens and modals. Non-combat-only autoplay yields on combat, unknown screens or absent/malformed ownership, rechecks before model dispatch, and checks automatic actions inside the shared execution lease. Direct external actions remain available.

Raw `map.is_open` (compact `map.open`) distinguishes a visible map overlay from model-backed graph availability. During a run, graph nodes and edges remain readable outside the overlay; travel flags and clickable options are inactive there. Upgrade selection cards carry optional `upgrade` metadata (also on compact `selection.cards[]`), using the detached canonical preview described above: available, unavailable, or null for maxed cards. Non-upgrade selections leave it null. Main reward screens permit explicit potion discard; card-reward sub-screens continue blocking it. Bulk reward cleanup takes non-potions first, so capacity-granting relics are collected before potions, and never discards a potion automatically.
