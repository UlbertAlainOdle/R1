# DearLink 本机工程与安全回退说明 (v1.0)

完整连接、启用与逐项验收步骤请查阅：
👉 [`E:\Illusion\docs\03-连接启用与验收手册.md`](file:///e:/Illusion/docs/03-%E8%BF%9E%E6%8E%A5%E5%90%AF%E7%94%A8%E4%B8%8E%E9%AA%8C%E6%94%B6%E6%89%8B%E5%86%8C.md)

## 快捷脚本说明

- **`一键自检_verify_all.bat`**：一键检测双游戏插件完整性、麦克风、本机 Bridge 与 DGX Spark 远端连接状态。
- **`启动桥接_start_bridge.bat`**：游玩前双击启动本机守护桥（监听 `127.0.0.1:18765`；未连 Spark 时自动提供离线回退体验）。
- **`一键部署_deploy.bat`**：部署/更新编译好的双游戏插件（已为您部署就位）。
- **`一键回退_rollback.bat`**：关闭游戏后双击即可彻底移除双游戏插件，并按 `safety\baseline_manifest.json` 校验所有原版文件 SHA-256 100% 还原。

## 游戏内默认快捷键（零冲突筛选）

- **主键盘 `Enter`**：走近少女（或 H 场景内）打开防误触打字框
- **按住 `V` 键**：对少女语音说话（松开自动识别发送）
- **`LeftCtrl + K`**：打开/关闭 DearLink 控制面板（查看状态、一键指定谁是 Saya、切换跨端隐私模式）
- **`LeftCtrl + Backspace`**：一键急停释放所有 AI 行为租约，恢复纯原版 AI
