# v0.20.1 发布记录（2026-12-12）

> 历史快照。当前状态见 [PRODUCT_PLAN_CURRENT.md](../PRODUCT_PLAN_CURRENT.md)。

- [PR #270](https://github.com/CharTyr/STS2-Agent/pull/270) 经 `dev` 合入 `main`。发布标签 `v0.20.1` 指向 `88d9c48ac3f997f9b982fe363f02a9b7e74cf57d`。
- [GitHub Release](https://github.com/CharTyr/STS2-Agent/releases/tag/v0.20.1) 已公开。Windows ZIP 为 1033650 字节，GitHub 报告的 SHA-256 为 `1B3F50A3063C68AC054B89B7D6F97BBF9F73B2BA7C6FE24C83D78A9008BE6824`，与本地 ZIP 一致。
- [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3796486050) 的现有条目已公开更新。北京时间 01:54:52，服务端确认 `visibility=0`、`file_size=2370712` 和内容 ID `8506491443777095771`，与本地 `content/` 字节和一致。
- 两渠道从干净的工作树构建，共用 2330112 字节的 DLL，SHA-256 为 `48E999DAA3967940DE3E9BF879089E38F5E2CAE9891E3CB7017657E28E6EC705`。本地构建指纹分别覆盖 GitHub 的 34 个文件和 3020194 字节、工坊的 5 个文件和 2370712 字节。[构建指纹索引](build-fingerprints.md)

## 验证

- 最终打包产物 `STS2AIAgent.dll` 在本机安装的 public beta `v0.115.0` 隔离沙箱中通过发布兼容冒烟（`patch-check --release-smoke`：主菜单、战斗状态、原生 MCP、卡牌升级预览与实际出牌均通过，`active_faults=0`，8/8 `api_bindings` 全部可用）。`min_game_version` 维持 `0.111.1` 且保留旧版反射回退；因本机未保留 `v0.111.1` 副本，经用户确认跳过 `v0.111.1` 实机冒烟，因此本次发布对 `v0.111.1` 的实机兼容性未验证。
- `v0.115.0` 实机专项验证：通过隔离实例验证 `WUPPY`（瓦皮）宠物状态暴露、`TWIN_SHOT` 多段伤害计算、`HARMONIC_SHIELD` 的 `CalculatedBlockGains` 多次格挡预览、`STEADY_CADENCE` 通过 `MelodyCmd.Has*Melody` 实时清空活跃旋律，以及修复后的 Python `Sts2Client.get_game_data_collection("cards")` 实机返回 718 张卡牌数据。
- [Issue #267](https://github.com/CharTyr/STS2-Agent/issues/267) 隔离双开联机实机复验（外部 Agent 模式 + 已验证单人模型配置）：新建联机局开局进入 `EVENT.NEOW` 与存档续玩（`continue_ai_teammate` 恢复 `current_run_mp.save` 后重新进入未选择的 `EVENT.NEOW`）两种场景均静置 8 秒保持未代选（`is_finished=false`、`play_running=false`、`mcp_enabled=true`、`reqs=0`、`godot.log` 零 `Companion bootstrap EVENT|choose_event_option` 记录），随后经队友原生 `/mcp` 正常完成事件选择。
- 有窗口隔离实机内置自动游玩探针（`scripts/test-in-game-autoplay.ps1`）在 `v0.115.0` 上通过：主菜单→选角→首次引导→地图→第一层战斗出牌与 `TurnPlan` 全程 4 次请求、选角加载期 0 次浪费请求、退出后 Turbo 恢复 Normal、`active_faults=0`、UI 0 报错、真实 Steam 存档与配置文件 0 改动。
- 本地发布前检查与 PR #270 的 GitHub CI（`contracts`、`linux-offline`、`Sourcery review`）全部通过：C# 核心单测 1,209 项、Python MCP 单元测试 477 项、API schema 单测 7 项、决策基准单测 19 项、离线 ABI 审计（8/8 项能力绑定）、12 项静态验证闸门均全绿。
- 工坊发布验证以 Steam `workshop_log.txt` 上传完成日志（`Upload finished for workshop item 3796486050 : OK`）与公开 Steam Web API 复核为准。
