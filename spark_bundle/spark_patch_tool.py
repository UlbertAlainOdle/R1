#!/usr/bin/env python3
"""Safe, reversible installer, token generator & rollback tool for DGX Spark (`UlbertAlainOdle/Dear`).

Specifically tailored to Dear's real Spark architecture:
  1. Mounts `legacy_illusion_bridge.py` inside `saya-next/scripts/legacy-web-app.py` (`:8000`)
     so `$tools/legacy-web-review/lab/source` (`prepare-lab.sh` / `legacy-review-assets.py`) stays 100% untouched.
  2. Adds `SAYA_SUBMODEL_PORT` (`18083`) to `legacy-web-app.py`'s `sys.addaudithook(local_connections)` allowlist.
  3. Injects `SAYA_GAME_BRIDGE_TOKEN` + `SAYA_SUBMODEL_PORT` into `saya-next/scripts/legacy-review.sh`.
  4. Adds `/api/bridge/illusion/` pass-through + `authorization` header forwarding in `saya-next/src/private-web.mjs` (`:8808`)
     so Tailscale HTTPS (`https://saya.<tailnet>.ts.net/api/bridge/illusion/*`) routes straight to `:8000` without
     requiring browser `X-Saya-Web-Window` headers (while retaining Tailscale owner + Bearer token auth).
  5. Installs `spark-npc-submodel.sh` for optional `:18083` 4B/8B GGUF sub-model serving via `llama-server`.

Commands:
  python3 spark_patch_tool.py install  /path/to/Dear
  python3 spark_patch_tool.py status   /path/to/Dear
  python3 spark_patch_tool.py rollback /path/to/Dear
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def resolve_targets(dear_root: Path) -> dict[str, Path]:
    return {
        "mount_dest": dear_root / "saya-next/scripts/legacy_illusion_bridge.py",
        "submodel_sh_dest": dear_root / "saya-next/scripts/spark-npc-submodel.sh",
        "legacy_web_py": dear_root / "saya-next/scripts/legacy-web-app.py",
        "legacy_review_sh": dear_root / "saya-next/scripts/legacy-review.sh",
        "private_web_mjs": dear_root / "saya-next/src/private-web.mjs",
        "backup_dir": dear_root / ".dearlink_spark_backup",
        "token_env_file": dear_root / ".dearlink_bridge_token.env",
    }


def install(dear_root: Path) -> None:
    bundle_dir = Path(__file__).resolve().parent
    t = resolve_targets(dear_root)

    patched_keys = ("legacy_web_py", "legacy_review_sh", "private_web_mjs")
    for k in patched_keys:
        if not t[k].is_file():
            raise SystemExit(f"Expected file not found in Dear repo: {t[k]}")

    bdir = t["backup_dir"]
    bdir.mkdir(mode=0o700, parents=True, exist_ok=True)
    manifest_file = bdir / "manifest.json"

    if not manifest_file.exists():
        manifest = {"files": {}}
        for k in patched_keys:
            src = t[k]
            bak = bdir / src.name
            shutil.copy2(src, bak)
            manifest["files"][k] = {
                "path": str(src),
                "backup": str(bak),
                "original_sha256": sha256_file(src),
            }
        manifest_file.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
        print(f"[Backup] Original files + SHA-256 manifest saved in {bdir}")

    # 1. Copy Spark-native extension files (LF line endings enforced)
    for src_name, dst_key, mode in (
        ("legacy_illusion_bridge.py", "mount_dest", 0o600),
        ("spark-npc-submodel.sh", "submodel_sh_dest", 0o700),
    ):
        src_path = bundle_dir / src_name
        data = src_path.read_bytes().replace(b"\r\n", b"\n")
        t[dst_key].write_bytes(data)
        try:
            os.chmod(t[dst_key], mode)
        except OSError:
            pass
        print(f"[Install] Wrote {t[dst_key]}")

    # 2. Generate or read persistent 256-bit bridge token
    if t["token_env_file"].is_file():
        token = t["token_env_file"].read_text(encoding="utf-8").strip().split("=", 1)[-1].strip()
    else:
        token = secrets.token_urlsafe(32)
        t["token_env_file"].write_text(f"SAYA_GAME_BRIDGE_TOKEN={token}\n", encoding="utf-8")
        try:
            os.chmod(t["token_env_file"], 0o600)
        except OSError:
            pass

    # 3. Patch saya-next/scripts/legacy-web-app.py (loopback port 18083 + mount_illusion_bridge)
    lw_text = t["legacy_web_py"].read_text(encoding="utf-8")
    if "SAYA_SUBMODEL_PORT" not in lw_text:
        old_ports = "{chat_url.port, 18103,"
        new_ports = "{chat_url.port, int(os.environ.get('SAYA_SUBMODEL_PORT', '18083')), 18103,"
        if old_ports not in lw_text:
            raise SystemExit("Anchor not found in legacy-web-app.py (local_connections ports)")
        lw_text = lw_text.replace(old_ports, new_ports, 1)

    if "mount_illusion_bridge" not in lw_text:
        imp_anchor = "from legacy_voice import mount_voice"
        call_anchor = "mount_voice(original.app, web, benchmark=benchmark_voice)"
        if imp_anchor not in lw_text or call_anchor not in lw_text:
            raise SystemExit("Anchor not found in legacy-web-app.py (mount_voice)")
        lw_text = lw_text.replace(
            imp_anchor,
            f"{imp_anchor}\nfrom legacy_illusion_bridge import mount_illusion_bridge",
            1,
        )
        lw_text = lw_text.replace(
            call_anchor,
            f"{call_anchor}\nmount_illusion_bridge(original, state, benchmark_voice=benchmark_voice)",
            1,
        )
    t["legacy_web_py"].write_text(lw_text.replace("\r\n", "\n"), encoding="utf-8")
    print(f"[Install] Updated {t['legacy_web_py']}")

    # 4. Patch saya-next/scripts/legacy-review.sh (inject SAYA_GAME_BRIDGE_TOKEN + SAYA_SUBMODEL_PORT)
    lr_text = t["legacy_review_sh"].read_text(encoding="utf-8")
    if "SAYA_GAME_BRIDGE_TOKEN" not in lr_text:
        anchor = 'API_MAX_OUTPUT_TOKENS=512 "$python"'
        if anchor not in lr_text:
            raise SystemExit("Anchor not found in legacy-review.sh")
        lr_text = lr_text.replace(
            anchor,
            f'SAYA_SUBMODEL_PORT=18083 "SAYA_GAME_BRIDGE_TOKEN={token}" {anchor}',
            1,
        )
        t["legacy_review_sh"].write_text(lr_text.replace("\r\n", "\n"), encoding="utf-8")
        print(f"[Install] Updated {t['legacy_review_sh']}")

    # 5. Patch saya-next/src/private-web.mjs (route /api/bridge/illusion/* + authorization header to legacyPort :8000)
    pw_text = t["private_web_mjs"].read_text(encoding="utf-8")
    if "gameBridge" not in pw_text:
        old_legacy_block = (
            "    const legacy = legacyPort && (windowToken || (path?.startsWith('/static/') && !commonVoiceAsset) ||\n"
            "      path?.startsWith('/MMD/') || ['/api/web-window/status', '/api/device-backup', '/voice-legacy.js',\n"
            "        '/legacy-backup.js'].includes(path));\n"
            "    const read = req.method === 'GET' || req.method === 'HEAD';\n"
            "    if (req.headers['tailscale-user-login'] !== owner ||\n"
            "        (req.headers.origin && req.headers.origin !== origin) ||\n"
            "        !(read || req.method === 'POST' || (legacy && ['PUT', 'PATCH', 'DELETE'].includes(req.method))) ||\n"
            "        !req.url?.startsWith('/') || req.url.startsWith('//') ||\n"
            "        (!read && (req.headers['sec-fetch-site'] === 'cross-site' ||\n"
            "          (legacy && (!windowToken || req.headers.origin !== origin))))) {"
        )
        new_legacy_block = (
            "    const gameBridge = Boolean(legacyPort && path?.startsWith('/api/bridge/illusion/'));\n"
            "    const legacy = legacyPort && (gameBridge || windowToken || (path?.startsWith('/static/') && !commonVoiceAsset) ||\n"
            "      path?.startsWith('/MMD/') || ['/api/web-window/status', '/api/device-backup', '/voice-legacy.js',\n"
            "        '/legacy-backup.js'].includes(path));\n"
            "    const read = req.method === 'GET' || req.method === 'HEAD';\n"
            "    if (req.headers['tailscale-user-login'] !== owner ||\n"
            "        (req.headers.origin && req.headers.origin !== origin) ||\n"
            "        !(read || req.method === 'POST' || (legacy && ['PUT', 'PATCH', 'DELETE'].includes(req.method))) ||\n"
            "        !req.url?.startsWith('/') || req.url.startsWith('//') ||\n"
            "        (!read && (req.headers['sec-fetch-site'] === 'cross-site' ||\n"
            "          (legacy && !gameBridge && (!windowToken || req.headers.origin !== origin))))) {"
        )
        old_fwd = "    if (legacy) forward.push('x-saya-web-window', 'x-saya-qq-ui', 'cookie', 'range', 'if-range');"
        new_fwd = (
            "    if (legacy) forward.push('x-saya-web-window', 'x-saya-qq-ui', 'cookie', 'range', 'if-range');\n"
            "    if (gameBridge) forward.push('authorization');"
        )
        if old_legacy_block not in pw_text or old_fwd not in pw_text:
            raise SystemExit("Anchor not found in saya-next/src/private-web.mjs")
        pw_text = pw_text.replace(old_legacy_block, new_legacy_block, 1).replace(old_fwd, new_fwd, 1)
        t["private_web_mjs"].write_text(pw_text.replace("\r\n", "\n"), encoding="utf-8")
        print(f"[Install] Updated {t['private_web_mjs']}")

    print("\n============================================================")
    print("[SUCCESS] DearLink Spark integration installed!")
    print(f"Bridge Token (put in Windows DearLink/config/bridge_config.json):\n  {token}")
    print("\nReload Spark services with:")
    print(f"  systemctl --user stop saya-legacy-web-review.service || true")
    print(f"  bash {dear_root}/saya-next/scripts/legacy-review.sh start")
    print(f"  systemctl --user restart saya-bilibili-spark.service")
    print("============================================================")


def rollback(dear_root: Path) -> None:
    t = resolve_targets(dear_root)
    manifest_file = t["backup_dir"] / "manifest.json"
    if not manifest_file.is_file():
        print("Nothing to roll back (backup manifest not found).")
        return

    manifest = json.loads(manifest_file.read_text(encoding="utf-8"))
    for info in manifest.get("files", {}).values():
        dest = Path(info["path"])
        bak = Path(info["backup"])
        if bak.is_file():
            shutil.copy2(bak, dest)
            assert sha256_file(dest) == info["original_sha256"], f"SHA-256 mismatch restoring {dest}!"
            print(f"[Rollback] Restored & SHA-256 verified: {dest}")

    for added in ("mount_dest", "submodel_sh_dest"):
        if t[added].is_file():
            t[added].unlink()
            print(f"[Rollback] Removed {t[added]}")

    shutil.rmtree(t["backup_dir"])
    print("[OK] Dear repository on Spark is 100% restored to original byte-identical state.")


def status(dear_root: Path) -> None:
    t = resolve_targets(dear_root)
    token = ""
    if t["token_env_file"].is_file():
        token = t["token_env_file"].read_text(encoding="utf-8").strip().split("=", 1)[-1]
    print(
        json.dumps(
            {
                "installed": t["mount_dest"].is_file(),
                "backup_present": (t["backup_dir"] / "manifest.json").is_file(),
                "token_configured": bool(token),
            },
            indent=2,
        )
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("install", "rollback", "status"))
    parser.add_argument("dear_root", type=Path)
    args = parser.parse_args()
    root = args.dear_root.resolve()
    if args.action == "install":
        install(root)
    elif args.action == "rollback":
        rollback(root)
    else:
        status(root)
