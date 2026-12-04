"""One-click diagnostic & acceptance checker for DearLink (Windows side)."""

from __future__ import annotations

import ctypes
import json
import os
from pathlib import Path
import subprocess
import sys
import urllib.request

ROOT = Path(__file__).resolve().parent.parent
CONFIG_FILE = ROOT / "config" / "bridge_config.json"
SOULS_FILE = ROOT / "config" / "souls.json"
OUTBOX_DIR = ROOT / "data" / "outbox"
SAFETY_SCRIPT = ROOT / "safety" / "manage_deployment.ps1"


def badge(ok: bool, warn: bool = False) -> str:
    if ok:
        return "[PASS]"
    return "[WARN]" if warn else "[FAIL]"


def main() -> int:
    print("============================================================")
    print("  DearLink 全链路状态与验收自检工具 (v1.0)")
    print("============================================================\n")

    # 1. Baseline & Plugin Deployment Check
    res = subprocess.run(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SAFETY_SCRIPT), "-Action", "verify"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    deploy_ok = res.returncode == 0 and "DEPLOYED" in res.stdout
    clean_only = res.returncode == 0 and "CLEAN BASELINE" in res.stdout
    if deploy_ok:
        print(f"{badge(True)} 1. 游戏插件部署与基线校验：双游戏插件已就位，所有原版文件 SHA-256 100% 完好")
    elif clean_only:
        print(f"{badge(False, True)} 1. 游戏插件当前处于【已回退未安装】状态（双击 一键部署_deploy.bat 即可启用）")
    else:
        print(f"{badge(False)} 1. 基线校验异常：\n{res.stdout}\n{res.stderr}")

    # 2. Windows Microphone Check
    mic_devs = ctypes.windll.winmm.waveInGetNumDevs() if hasattr(ctypes, "windll") else 0
    print(
        f"{badge(mic_devs > 0, True)} 2. 本机语音输入设备：检测到 {mic_devs} 个录音设备"
        + ("" if mic_devs > 0 else "（未插麦克风时仍可正常使用 Enter 打字交互）")
    )

    # 3. Local Bridge Daemon Check
    cfg = json.loads(CONFIG_FILE.read_text(encoding="utf-8")) if CONFIG_FILE.is_file() else {}
    port = int(cfg.get("listen_port") or 18765)
    opener_local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    bridge_status = None
    try:
        with opener_local.open(f"http://127.0.0.1:{port}/status", timeout=2.0) as r:
            bridge_status = json.loads(r.read().decode("utf-8"))
    except Exception:
        bridge_status = None

    outbox_count = len(list(OUTBOX_DIR.glob("*.json"))) if OUTBOX_DIR.is_dir() else 0
    if bridge_status and bridge_status.get("bridge_online"):
        print(
            f"{badge(True)} 3. 本机 Local Bridge (127.0.0.1:{port})：运行中 ｜ "
            f"当前主角={bridge_status.get('main_saya_name')} ｜ 隐私模式={bridge_status.get('privacy_mode')} ｜ "
            f"离线信箱待传={outbox_count} 条"
        )
    else:
        print(
            f"{badge(False, True)} 3. 本机 Local Bridge (127.0.0.1:{port})：当前未启动"
            f"（游玩前请先双击 启动桥接_start_bridge.bat；离线信箱现有 {outbox_count} 条）"
        )

    # 4. Spark Token & URL Check
    spark_base = str(cfg.get("spark_base_url") or "").rstrip("/")
    prefix = str(cfg.get("spark_bridge_prefix") or "/api/bridge/illusion").rstrip("/")
    env_name = str(cfg.get("spark_token_env") or "SAYA_GAME_BRIDGE_TOKEN")
    token = (os.environ.get(env_name) or str(cfg.get("spark_token") or "")).strip()
    if token:
        print(f"{badge(True)} 4. Spark 鉴权密钥：已配置 ({token[:6]}...{token[-4:]})")
    else:
        print(
            f"{badge(False, True)} 4. Spark 鉴权密钥：尚未填写（目前会自动使用本机离线回退模式；"
            f"在 Spark 运行安装脚本后将生成的 Token 填入 config\\bridge_config.json 的 spark_token 即可连云）"
        )

    # 5. Remote DGX Spark Connectivity Check
    health_url = f"{spark_base}{prefix}/health"
    headers = {"Authorization": f"Bearer {token}"} if token else {}
    req = urllib.request.Request(health_url, headers=headers, method="GET")
    try:
        with opener_local.open(req, timeout=3.5) as resp:
            remote = json.loads(resp.read().decode("utf-8"))
            print(
                f"{badge(True)} 5. DGX Spark 远端连通 ({spark_base})：在线！\n"
                f"       - 主模型 (:{remote.get('chat_port', 18082)}) : {'就绪' if remote.get('chat_online') else '未就绪'}\n"
                f"       - 子模型 (:{remote.get('submodel_port', 18083)}) : {'独立就绪' if remote.get('submodel_online') else '未启动（自动由主模型代管）'}\n"
                f"       - 语音识别 ASR (:18103) : {'就绪' if remote.get('asr_online') else '未就绪'}\n"
                f"       - 语音合成 TTS (:18104) : {'就绪' if remote.get('tts_online') else '未就绪'}"
            )
    except Exception as exc:
        print(
            f"{badge(False, True)} 5. DGX Spark 远端连通 ({spark_base})：暂未连通 ({type(exc).__name__}: {exc})\n"
            f"       -> 不影响本机先行体验离线模式；开启 Tailscale 并在 Spark 执行安装后即可自动打通。"
        )

    print("\n============================================================")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
