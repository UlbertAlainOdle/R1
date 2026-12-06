"""Illusion Local Bridge Daemon v1.0 (AI-Syoujyo + HoneySelect 2 <-> DGX Spark Dear).

Listens strictly on 127.0.0.1:18765 so Unity 2018 (.NET 4.x) plugins communicate
over fast, zero-TLS local HTTP JSON + WAV endpoints while this daemon handles:
- Tailscale HTTPS communication with DGX Spark (`--noproxy` safe for `.ts.net`)
- Windows 16kHz mono PCM16 Push-to-Talk microphone capture -> Spark `:18103` ASR
- Spark `:18104` Qwen3-TTS 24kHz s16le PCM -> standard WAV cache for `ChaControl.asVoice`
- Live in-game character card soul binding (`POST /souls/bind_main`) + cross-game resolution
- Discrete island event reactions (`item_delivered`, `girl_encounter`, `day_transition`)
- H-Scene whisper mode (`scene_mode == "hscene"`)
- Durable offline episode outbox (`data/outbox/*.json`) for HoneySelect 2 & AI-Syoujyo
- Automatic graceful fallback to built-in local responder when Spark is offline
"""

from __future__ import annotations

import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import re
import threading
import time
import urllib.error
import urllib.request
import uuid
import wave

from mic_recorder import WinMMRecorder

ROOT_DIR = Path(__file__).resolve().parent.parent
CONFIG_DIR = ROOT_DIR / "config"
DATA_DIR = ROOT_DIR / "data"
OUTBOX_DIR = DATA_DIR / "outbox"
SENT_DIR = DATA_DIR / "sent_episodes"
LOG_DIR = DATA_DIR / "logs"

ALLOWED_ACTIONS = {
    "none",
    "follow_player",
    "date_pair_walk",
    "stop_follow",
    "release_to_native",
    "approach_talk",
    "search_eat",
    "search_drink",
    "search_cook",
    "search_sleep",
    "search_bath",
    "search_break",
    "wash_face",
    "pet_animal",
    "check_storage",
    "gather_items",
    "invite_eat",
    "invite_break",
    "invite_sleep",
}

ALLOWED_EMOTIONS = {
    "neutral",
    "happy",
    "shy",
    "sad",
    "angry",
    "surprised",
    "tender",
}

PERSONALITY_LABELS = {
    0: "沉静温柔",
    1: "骄傲大小姐",
    2: "率真元气",
    3: "小恶魔捉弄",
    4: "神秘电波",
    5: "知性大姐姐",
    6: "内向怕生",
    7: "认真可靠",
    8: "天然纯真",
    9: "直爽豪迈",
}


def atomic_write_json(path: Path, payload: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(f".{uuid.uuid4().hex[:8]}.tmp")
    tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def wrap_pcm24k_to_wav(pcm_s16le: bytes, sample_rate: int = 24000) -> bytes:
    if len(pcm_s16le) % 2 == 1:
        pcm_s16le = pcm_s16le[:-1]
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wav_file:
        wav_file.setnchannels(1)
        wav_file.setsampwidth(2)
        wav_file.setframerate(sample_rate)
        wav_file.writeframes(pcm_s16le)
    return buf.getvalue()


class BridgeState:
    def __init__(self) -> None:
        for folder in (CONFIG_DIR, OUTBOX_DIR, SENT_DIR, LOG_DIR):
            folder.mkdir(parents=True, exist_ok=True)
        self.lock = threading.RLock()
        self.config_path = CONFIG_DIR / "bridge_config.json"
        self.souls_cfg_path = CONFIG_DIR / "souls.json"
        self.config = self._load_json(self.config_path, {})
        self.souls_cfg = self._load_json(self.souls_cfg_path, {})
        self.dynamic_souls_path = DATA_DIR / "discovered_souls.json"
        self.dynamic_souls: dict[str, dict] = self._load_json(self.dynamic_souls_path, {})
        self.mic = WinMMRecorder()
        self.audio_cache: dict[str, tuple[float, bytes]] = {}
        self.pending_commands: list[dict] = []
        self.latest_perception: dict = {}
        self.recent_episodes: list[dict] = self._load_recent_episodes()
        self.spark_online = False
        self.spark_capabilities: dict = {}
        self.spark_last_check = 0.0
        self.spark_last_error = "not_checked_yet"

    @staticmethod
    def _load_json(path: Path, default):
        if not path.is_file():
            return default
        try:
            return json.loads(path.read_text(encoding="utf-8"))
        except Exception:
            return default

    def _load_recent_episodes(self) -> list[dict]:
        items = []
        files = sorted(
            list(OUTBOX_DIR.glob("*.json")) + list(SENT_DIR.glob("*.json")),
            key=lambda p: p.stat().st_mtime,
            reverse=True,
        )[:25]
        for file_path in files:
            data = self._load_json(file_path, None)
            if isinstance(data, dict):
                items.append(data)
        return items

    def spark_token(self) -> str:
        env_key = str(self.config.get("spark_token_env") or "SAYA_GAME_BRIDGE_TOKEN")
        return (os.environ.get(env_key) or str(self.config.get("spark_token") or "")).strip()

    def _http_opener(self, url: str) -> urllib.request.OpenerDirector:
        host = urllib.request.urlparse(url).hostname or ""
        if self.config.get("bypass_system_proxy_for_ts_net", True) and (
            host.endswith(".ts.net") or host in ("127.0.0.1", "localhost")
        ):
            return urllib.request.build_opener(urllib.request.ProxyHandler({}))
        return urllib.request.build_opener()

    def spark_url(self, subpath: str) -> str:
        base = str(self.config.get("spark_base_url") or "").rstrip("/")
        prefix = str(self.config.get("spark_bridge_prefix") or "/api/bridge/illusion").rstrip("/")
        return f"{base}{prefix}/{subpath.lstrip('/')}"

    def spark_request(
        self,
        method: str,
        subpath: str,
        body: bytes | dict | None = None,
        content_type: str = "application/json",
        timeout: float | None = None,
    ) -> tuple[int, dict[str, str], bytes]:
        url = self.spark_url(subpath)
        headers = {"Accept": "*/*"}
        token = self.spark_token()
        if token:
            headers["Authorization"] = f"Bearer {token}"
        raw_body = None
        if isinstance(body, dict):
            raw_body = json.dumps(body, ensure_ascii=False).encode("utf-8")
            headers["Content-Type"] = "application/json; charset=utf-8"
        elif isinstance(body, (bytes, bytearray)):
            raw_body = bytes(body)
            headers["Content-Type"] = content_type

        req = urllib.request.Request(url, data=raw_body, headers=headers, method=method)
        wait_s = timeout or float(self.config.get("request_timeout_seconds") or 35)
        opener = self._http_opener(url)
        with opener.open(req, timeout=wait_s) as resp:
            status = int(resp.status)
            resp_headers = {k.lower(): v for k, v in resp.headers.items()}
            payload = resp.read(25 * 1024 * 1024)
            with self.lock:
                self.spark_online = True
                self.spark_last_check = time.time()
                self.spark_last_error = ""
            return status, resp_headers, payload

    def check_spark_health(self, force: bool = False) -> bool:
        mode = str(self.config.get("mode") or "auto").lower()
        if mode == "local_mock":
            return False
        now = time.time()
        if not force and (now - self.spark_last_check) < 15.0:
            return self.spark_online
        try:
            status, _, raw = self.spark_request("GET", "health", timeout=2.5)
            if status == 200 and raw:
                with self.lock:
                    self.spark_capabilities = json.loads(raw.decode("utf-8"))
            return status == 200
        except Exception as exc:
            with self.lock:
                self.spark_online = False
                self.spark_last_check = now
                self.spark_last_error = f"{type(exc).__name__}: {exc}"
            return False

    def get_main_saya_name(self) -> str:
        with self.lock:
            for item in self.souls_cfg.get("bindings") or []:
                if item.get("is_main") or item.get("persona_id") == "saya":
                    names = item.get("match_names") or []
                    if names:
                        return str(names[0])
            for v in self.dynamic_souls.values():
                if v.get("is_main_saya"):
                    return str(v.get("display_name") or "Saya")
        return "Saya"

    def bind_main_saya(self, fullname: str, data_id: str = "", card_file: str = "") -> dict:
        fullname = (fullname or "").strip()
        data_id = (data_id or "").strip()
        card_file = Path(card_file or "").name.strip()
        if not fullname:
            return {"ok": False, "error": "empty_fullname"}

        with self.lock:
            bindings = list(self.souls_cfg.get("bindings") or [])
            saya_entry = None
            for b in bindings:
                if b.get("persona_id") == "saya" or b.get("is_main"):
                    saya_entry = b
                    break
            if saya_entry is None:
                saya_entry = {"persona_id": "saya", "is_main": True, "match_names": [], "match_card_files": [], "match_data_ids": []}
                bindings.insert(0, saya_entry)

            names = [fullname] + [n for n in (saya_entry.get("match_names") or []) if n != fullname]
            saya_entry["match_names"] = names[:8]
            if card_file:
                files = [card_file] + [f for f in (saya_entry.get("match_card_files") or []) if f != card_file]
                saya_entry["match_card_files"] = files[:8]
            if data_id:
                ids = [data_id] + [d for d in (saya_entry.get("match_data_ids") or []) if d != data_id]
                saya_entry["match_data_ids"] = ids[:8]

            self.souls_cfg["bindings"] = bindings
            atomic_write_json(self.souls_cfg_path, self.souls_cfg)

            # Demote previous main in dynamic_souls and promote matching girl
            for fp, entry in self.dynamic_souls.items():
                short_hash = hashlib.sha256(fp.encode("utf-8")).hexdigest()[:10]
                if entry.get("display_name", "").casefold() == fullname.casefold():
                    entry["persona_id"] = "saya"
                    entry["is_main_saya"] = True
                elif entry.get("is_main_saya"):
                    entry["persona_id"] = f"npc_{short_hash}"
                    entry["is_main_saya"] = False
            atomic_write_json(self.dynamic_souls_path, self.dynamic_souls)

        if self.check_spark_health():
            try:
                self.spark_request(
                    "POST",
                    "souls/bind_main",
                    body={"fullname": fullname, "data_id": data_id},
                    timeout=5.0,
                )
            except Exception:
                pass
        return {"ok": True, "main_saya_name": fullname}

    def update_runtime_config(self, updates: dict) -> dict:
        with self.lock:
            if "enable_tts_for_main_saya" in updates:
                self.config["enable_tts_for_main_saya"] = bool(updates["enable_tts_for_main_saya"])
                atomic_write_json(self.config_path, self.config)
            if "privacy_for_main_memory" in updates:
                pm = str(updates["privacy_for_main_memory"])
                if pm in ("romantic_summary", "game_only", "full"):
                    self.souls_cfg["privacy_for_main_memory"] = pm
                    atomic_write_json(self.souls_cfg_path, self.souls_cfg)
                    if self.check_spark_health():
                        try:
                            self.spark_request("POST", "souls/bind_main", body={"privacy_mode": pm}, timeout=4.0)
                        except Exception:
                            pass
        return self.status_payload()

    def status_payload(self) -> dict:
        spark_ok = self.check_spark_health()
        with self.lock:
            caps = dict(self.spark_capabilities) if spark_ok else {}
            return {
                "ok": True,
                "bridge_online": True,
                "spark_online": spark_ok,
                "spark_last_error": self.spark_last_error,
                "chat_online": bool(caps.get("chat_online", spark_ok)),
                "submodel_online": bool(caps.get("submodel_online", False)),
                "asr_online": bool(caps.get("asr_online", False)),
                "tts_online": bool(caps.get("tts_online", False)),
                "tts_enabled": bool(self.config.get("enable_tts_for_main_saya", True)),
                "privacy_mode": str(self.souls_cfg.get("privacy_for_main_memory") or "romantic_summary"),
                "main_saya_name": self.get_main_saya_name(),
                "mic_recording": self.mic.is_recording,
                "outbox_pending": len(list(OUTBOX_DIR.glob("*.json"))),
                "discovered_souls": len(self.dynamic_souls),
            }

    # -- Character Card Soul Resolution (AI-Syoujyo <-> HS2) ------------------
    def resolve_soul(self, card_info: dict, allow_auto_register: bool = True) -> dict:
        fullname = str(card_info.get("fullname") or "").strip()
        data_id = str(card_info.get("data_id") or "").strip()
        personality = int(card_info.get("personality") or 0)
        birth_m = int(card_info.get("birth_month") or 0)
        birth_d = int(card_info.get("birth_day") or 0)
        card_file = Path(str(card_info.get("card_file") or "")).name.strip()
        soul_tag = str(card_info.get("soul_tag") or "").strip()

        fingerprint = f"{fullname}|p{personality}|{birth_m:02d}-{birth_d:02d}"
        short_hash = hashlib.sha256(fingerprint.encode("utf-8")).hexdigest()[:10]

        with self.lock:
            bindings = list(self.souls_cfg.get("bindings") or [])
            for item in bindings:
                pid = str(item.get("persona_id") or "")
                names = {str(x).strip().casefold() for x in (item.get("match_names") or []) if str(x).strip()}
                files = {str(x).strip().casefold() for x in (item.get("match_card_files") or []) if str(x).strip()}
                dids = {str(x).strip() for x in (item.get("match_data_ids") or []) if str(x).strip()}
                if (
                    (soul_tag and soul_tag == pid)
                    or (data_id and data_id in dids)
                    or (fullname and fullname.casefold() in names)
                    or (card_file and card_file.casefold() in files)
                ):
                    return {
                        "matched": True,
                        "persona_id": pid,
                        "is_main_saya": bool(item.get("is_main", pid == "saya")),
                        "display_name": fullname or pid,
                        "personality": personality,
                        "personality_label": PERSONALITY_LABELS.get(personality, "独特"),
                        "fingerprint": fingerprint,
                    }

            if fingerprint in self.dynamic_souls:
                saved = self.dynamic_souls[fingerprint]
                return {**saved, "matched": True}
            for saved in self.dynamic_souls.values():
                if (data_id and saved.get("data_id") == data_id) or (
                    fullname and saved.get("display_name", "").casefold() == fullname.casefold()
                ):
                    return {**saved, "matched": True}

            if not allow_auto_register or not fullname:
                return {
                    "matched": False,
                    "persona_id": "",
                    "is_main_saya": False,
                    "display_name": fullname,
                    "fingerprint": fingerprint,
                }

            has_main_already = any(v.get("is_main_saya") for v in self.dynamic_souls.values())
            bind_first_as_saya = (
                bool(self.souls_cfg.get("auto_bind_first_island_girl_if_unmatched", True))
                and not has_main_already
                and int(card_info.get("slot_index", 99)) == 0
            )
            persona_id = "saya" if bind_first_as_saya else f"npc_{short_hash}"
            entry = {
                "persona_id": persona_id,
                "is_main_saya": bind_first_as_saya,
                "display_name": fullname,
                "data_id": data_id,
                "personality": personality,
                "personality_label": PERSONALITY_LABELS.get(personality, "独特"),
                "fingerprint": fingerprint,
                "first_seen_at": time.strftime("%Y-%m-%dT%H:%M:%S"),
            }
            self.dynamic_souls[fingerprint] = entry
            atomic_write_json(self.dynamic_souls_path, self.dynamic_souls)
            return {**entry, "matched": True}

    # -- Audio Cache ----------------------------------------------------------
    def store_wav(self, wav_bytes: bytes) -> str:
        audio_id = uuid.uuid4().hex[:16]
        now = time.time()
        with self.lock:
            expired = [k for k, (ts, _) in self.audio_cache.items() if now - ts > 180]
            for k in expired:
                self.audio_cache.pop(k, None)
            self.audio_cache[audio_id] = (now, wav_bytes)
        return audio_id

    def get_wav(self, audio_id: str) -> bytes | None:
        with self.lock:
            item = self.audio_cache.get(audio_id)
            return item[1] if item else None

    # -- Episode Outbox (HS2 + AI-Syoujyo) ------------------------------------
    def ingest_episode(self, payload: dict) -> dict:
        episode_id = str(payload.get("episode_id") or "").strip()
        if not re.fullmatch(r"[a-zA-Z0-9_-]{8,64}", episode_id):
            episode_id = f"ep_{int(time.time())}_{uuid.uuid4().hex[:10]}"
            payload["episode_id"] = episode_id
        payload.setdefault("recorded_at", time.strftime("%Y-%m-%dT%H:%M:%S"))
        payload.setdefault("privacy_mode", self.souls_cfg.get("privacy_for_main_memory", "romantic_summary"))

        sent_file = SENT_DIR / f"{episode_id}.json"
        outbox_file = OUTBOX_DIR / f"{episode_id}.json"
        if sent_file.is_file():
            return {"accepted": True, "episode_id": episode_id, "status": "already_synced"}
        atomic_write_json(outbox_file, payload)
        with self.lock:
            self.recent_episodes = [payload] + [
                e for e in self.recent_episodes if e.get("episode_id") != episode_id
            ][:24]
        return {"accepted": True, "episode_id": episode_id, "status": "queued_in_outbox"}

    def flush_outbox_once(self) -> int:
        files = sorted(OUTBOX_DIR.glob("*.json"), key=lambda p: p.stat().st_mtime)
        if not files or not self.check_spark_health():
            return 0
        delivered = 0
        for file_path in files[:8]:
            data = self._load_json(file_path, None)
            if not isinstance(data, dict):
                continue
            try:
                status, _, _ = self.spark_request("POST", "episodes", body=data, timeout=12.0)
                if status in (200, 201):
                    target = SENT_DIR / file_path.name
                    os.replace(file_path, target)
                    delivered += 1
            except Exception:
                break
        return delivered

    # -- Perception & Discrete Events -----------------------------------------
    def record_perception(self, snapshot: dict) -> dict:
        with self.lock:
            self.latest_perception = snapshot
            queued = list(self.pending_commands)
            self.pending_commands.clear()

        if isinstance(snapshot, dict) and isinstance(snapshot.get("autonomous_candidate"), dict):
            cand = snapshot["autonomous_candidate"]
            cand["soul"] = self.resolve_soul(cand, allow_auto_register=True)

        if self.check_spark_health():
            try:
                status, _, resp_bytes = self.spark_request("POST", "perception", body=snapshot, timeout=8.0)
                if status == 200 and resp_bytes:
                    remote = json.loads(resp_bytes.decode("utf-8"))
                    main_name = self.get_main_saya_name()
                    listen_port = int(self.config.get("listen_port", 18765))
                    for cmd in remote.get("commands") or []:
                        if self._is_valid_command(cmd):
                            say_txt = str(cmd.get("say") or "").strip()
                            is_saya_cmd = cmd.get("persona_id") == "saya" or (
                                str(cmd.get("speaker_name") or "").casefold() == main_name.casefold()
                            )
                            if say_txt and is_saya_cmd and self.config.get("enable_tts_for_main_saya", True):
                                aid = self._try_synthesize_tts(say_txt, str(cmd.get("emotion") or "neutral"))
                                if aid:
                                    cmd["audio_url"] = f"http://127.0.0.1:{listen_port}/audio/{aid}.wav"
                            queued.append(cmd)
                return {"ok": True, "commands": queued}
            except Exception:
                pass

        # Offline fallback reactions for discrete island events (e.g. AgentWelfare item delivery)
        for ev in (snapshot.get("events") or [])[:4]:
            if isinstance(ev, dict) and ev.get("type") == "item_delivered":
                name = str(ev.get("girl_name") or "她")
                item = str(ev.get("item_name") or "礼物")
                queued.append(
                    {
                        "actor_key": int(ev.get("actor_key", -1)),
                        "speaker_name": name,
                        "say": f"哇，这就是我想要的{item}！谢谢你特意带给我~",
                        "emotion": "happy",
                        "blush": 0.3,
                        "action": "none",
                    }
                )
        return {"ok": True, "commands": queued}

    @staticmethod
    def _is_valid_command(cmd: dict) -> bool:
        return (
            isinstance(cmd, dict)
            and str(cmd.get("action") or "none") in ALLOWED_ACTIONS
            and str(cmd.get("emotion") or "neutral") in ALLOWED_EMOTIONS
        )

    def _recent_memories_for(self, persona_id: str) -> list[str]:
        notes = []
        with self.lock:
            for ep in self.recent_episodes:
                participants = ep.get("persona_ids") or []
                if persona_id in participants or (persona_id == "saya" and ep.get("include_saya")):
                    summary = str(ep.get("summary") or "").strip()
                    if summary:
                        notes.append(summary)
                if len(notes) >= 3:
                    break
        return notes

    def handle_chat(self, req: dict) -> dict:
        girl = req.get("girl") or {}
        soul = self.resolve_soul(girl, allow_auto_register=True)
        user_text = str(req.get("message") or "").strip()
        scene_mode = str(req.get("scene_mode") or "island")
        if not user_text:
            return {"ok": False, "error": "empty_message"}

        memories = self._recent_memories_for(soul["persona_id"])
        enriched = {
            "soul": soul,
            "message": user_text,
            "scene_mode": scene_mode,
            "h_context": str(req.get("h_context") or ""),
            "perception": req.get("perception") or self.latest_perception,
            "recent_cross_game_memories": memories,
        }

        result = None
        if self.check_spark_health(force=True):
            try:
                status, _, raw = self.spark_request("POST", "chat", body=enriched, timeout=35.0)
                if status == 200:
                    result = json.loads(raw.decode("utf-8"))
            except Exception as exc:
                with self.lock:
                    self.spark_last_error = f"{type(exc).__name__}: {exc}"

        if result is None:
            result = self._local_fallback_reply(soul, user_text, enriched["perception"], memories, scene_mode)

        reply_text = str(result.get("reply_text") or "").strip()[:260]
        emotion = str(result.get("emotion") or "neutral").lower()
        if emotion not in ALLOWED_EMOTIONS:
            emotion = "neutral"
        action = "none" if scene_mode == "hscene" else str(result.get("action") or "none").lower()
        if action not in ALLOWED_ACTIONS:
            action = "none"
        blush = max(0.0, min(1.0, float(result.get("blush") or (0.55 if scene_mode == "hscene" or emotion in ("shy", "tender") else 0.0))))
        choices = [] if scene_mode == "hscene" else [str(x)[:36] for x in (result.get("choices") or []) if str(x).strip()][:4]

        audio_id = ""
        if (
            soul.get("is_main_saya")
            and self.config.get("enable_tts_for_main_saya", True)
            and reply_text
            and self.spark_online
        ):
            audio_id = self._try_synthesize_tts(reply_text, emotion)

        return {
            "ok": True,
            "source": "spark" if self.spark_online else "local_fallback",
            "persona_id": soul["persona_id"],
            "is_main_saya": soul["is_main_saya"],
            "speaker_name": soul["display_name"],
            "reply_text": reply_text,
            "emotion": emotion,
            "blush": blush,
            "look_at_player": True,
            "action": action,
            "choices": choices,
            "audio_id": audio_id,
            "audio_url": f"http://127.0.0.1:{int(self.config.get('listen_port', 18765))}/audio/{audio_id}.wav"
            if audio_id
            else "",
        }

    def _try_synthesize_tts(self, text: str, emotion: str) -> str:
        mood_map = {
            "neutral": "neutral",
            "happy": "happy",
            "shy": "happy",
            "tender": "neutral",
            "surprised": "excited",
            "sad": "sad",
            "angry": "stressed",
        }
        tts_payload = {"text": text[:450], "mood": mood_map.get(emotion, "neutral")}
        try:
            status, headers, pcm_bytes = self.spark_request(
                "POST", "tts/stream", body=tts_payload, timeout=30.0
            )
            if status == 200 and len(pcm_bytes) > 400:
                if headers.get("content-type", "").startswith("audio/wav") or pcm_bytes[:4] == b"RIFF":
                    return self.store_wav(pcm_bytes)
                rate = int(headers.get("x-audio-sample-rate") or 24000)
                return self.store_wav(wrap_pcm24k_to_wav(pcm_bytes, sample_rate=rate))
        except Exception:
            pass
        return ""

    @staticmethod
    def _local_fallback_reply(
        soul: dict, user_text: str, perception: dict, memories: list[str], scene_mode: str = "island"
    ) -> dict:
        name = soul.get("display_name") or "她"
        if scene_mode == "hscene":
            if user_text.startswith("[PROACTIVE_H:h_start]"):
                line = "唔……靠得这么近，心跳得好快……轻一点好不好？"
            elif user_text.startswith("[PROACTIVE_H:h_near_climax]"):
                line = "等、等一下……这种感觉……要受不了了……！"
            elif user_text.startswith("[PROACTIVE_H:h_after_orgasm]"):
                line = "哈啊……脑袋一片空白了……再抱紧我一会儿……"
            elif user_text.startswith("[PROACTIVE_H:"):
                line = "嗯……换这个姿势的话……能更清楚地感受到你呢……"
            else:
                line = f"唔……这时候在耳边说「{user_text[:18]}」什么的，太犯规了啦……"
            return {
                "reply_text": line,
                "emotion": "shy",
                "blush": 0.78,
                "action": "none",
            }

        weather = str((perception or {}).get("weather_desc") or "海风微拂")
        feeling = str((perception or {}).get("self_feeling") or "状态不错")
        session_events = (perception or {}).get("session_events") or []

        if user_text.startswith("[PROACTIVE:"):
            if "real_late_night" in user_text:
                return {"reply_text": "已经很晚啦，别熬太久哦，我随时陪着你。", "emotion": "tender", "blush": 0.15, "action": "none"}
            if "weather_change" in user_text:
                return {"reply_text": "呀，突然下雨了！我们快找个屋檐避一避吧~", "emotion": "surprised", "blush": 0.1, "action": "search_break"}
            if "observed_player_action" in user_text:
                return {"reply_text": "刚看你在旁边忙活半天啦，收获怎么样呀？", "emotion": "happy", "blush": 0.15, "action": "none"}
            return {"reply_text": f"正好看到你过来啦，今天{weather[:8]}挺舒服的呢~", "emotion": "happy", "blush": 0.15, "action": "none"}

        if any(k in user_text for k in ("牵手", "约会散步")):
            return {
                "reply_text": f"好呀，那就牵着你的手一起慢慢走吧，现在的海岛是{weather}呢。（离线回退模式）",
                "emotion": "shy",
                "blush": 0.35,
                "action": "date_pair_walk",
            }
        if any(k in user_text for k in ("跟我走", "跟我来", "跟着我", "一起来", "一起走", "follow")):
            return {
                "reply_text": f"嗯！我跟在你身边一起走，外面的天气正好是{weather}呢。（离线回退模式）",
                "emotion": "happy",
                "blush": 0.15,
                "action": "follow_player",
            }
        if any(k in user_text for k in ("陪我吃", "一起吃")):
            return {
                "reply_text": "好呀，我们一起去餐桌那边吃点东西吧~（离线回退模式）",
                "emotion": "happy",
                "blush": 0.15,
                "action": "invite_eat",
            }
        if any(k in user_text for k in ("做饭", "料理", "下厨")):
            return {
                "reply_text": "好呀，我去看看料理台那边有什么食材，给你做点好吃的~（离线回退模式）",
                "emotion": "happy",
                "blush": 0.1,
                "action": "search_cook",
            }
        if any(k in user_text for k in ("饿", "吃饭", "吃点")):
            return {
                "reply_text": "说到这个我也觉得有点馋了，我去找点东西吃~（离线回退模式）",
                "emotion": "happy",
                "blush": 0.1,
                "action": "search_eat",
            }
        if any(k in user_text for k in ("洗澡", "沐浴")):
            return {
                "reply_text": "嗯，身上确实有点黏糊糊的，我去冲个澡再来找你~（离线回退模式）",
                "emotion": "shy",
                "blush": 0.25,
                "action": "search_bath",
            }
        if any(k in user_text for k in ("睡觉", "睡一觉")):
            return {
                "reply_text": f"我现在{feeling}，那我先去床上睡一会儿，晚安呀。（离线回退模式）",
                "emotion": "tender",
                "blush": 0.15,
                "action": "search_sleep",
            }
        if any(k in user_text for k in ("休息", "累", "坐会儿")):
            return {
                "reply_text": f"我现在{feeling}，那我先找个地方坐下歇一会儿。（离线回退模式）",
                "emotion": "tender",
                "blush": 0.1,
                "action": "search_break",
            }
        if any(k in user_text for k in ("自由活动", "不用跟", "别跟", "去忙吧")):
            return {
                "reply_text": "好嘞，那我在附近自由转转，有事随时叫我！",
                "emotion": "neutral",
                "blush": 0.0,
                "action": "stop_follow",
            }
        if session_events and any(k in user_text for k in ("刚才", "刚刚", "做了什么", "发生了什么", "今天")):
            recent = "；".join(str(x) for x in session_events[-3:])
            return {
                "reply_text": f"我记得呀，刚才在岛上：{recent}。（离线回退模式）",
                "emotion": "happy",
                "blush": 0.1,
                "action": "none",
            }
        if memories and any(k in user_text for k in ("上次", "记得", "温泉", "约会", "之前", "昨天")):
            return {
                "reply_text": f"当然记得呀……{memories[0]}，现在想起来还是觉得很温暖。（离线回退模式）",
                "emotion": "shy",
                "blush": 0.65,
                "action": "none",
            }
        return {
            "reply_text": f"（{name}抬头看着你，当前为离线回退模式；连上 Spark 后自动切换完整模型）听到你说「{user_text[:40]}」啦，我现在{feeling}。",
            "emotion": "tender" if soul.get("is_main_saya") else "neutral",
            "blush": 0.2 if soul.get("is_main_saya") else 0.05,
            "action": "none",
        }

    def transcribe_wav(self, wav_bytes: bytes) -> tuple[str, str]:
        if not self.check_spark_health(force=True):
            return "", "spark_offline"
        try:
            status, _, raw = self.spark_request(
                "POST", "asr", body=wav_bytes, content_type="audio/wav", timeout=20.0
            )
            if status == 200:
                data = json.loads(raw.decode("utf-8"))
                return str(data.get("text") or "").strip(), ""
            return "", f"asr_http_{status}"
        except Exception as exc:
            return "", f"asr_failed_{type(exc).__name__}"


STATE = BridgeState()


class BridgeHTTPHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt: str, *args) -> None:
        return

    def _send_bytes(self, status: int, content_type: str, data: bytes) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(data)

    def _send_json(self, status: int, payload: dict) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self._send_bytes(status, "application/json; charset=utf-8", raw)

    def _read_json(self, limit: int = 512_000) -> dict:
        length = int(self.headers.get("Content-Length") or "0")
        if length <= 0 or length > limit:
            raise ValueError("invalid_content_length")
        raw = self.rfile.read(length)
        data = json.loads(raw.decode("utf-8"))
        if not isinstance(data, dict):
            raise ValueError("json_object_expected")
        return data

    def do_GET(self) -> None:
        path = self.path.split("?", 1)[0]
        if path in ("/health", "/status"):
            self._send_json(200, STATE.status_payload())
            return
        if path == "/souls":
            self._send_json(
                200,
                {
                    "main_saya_name": STATE.get_main_saya_name(),
                    "configured": STATE.souls_cfg.get("bindings", []),
                    "discovered": list(STATE.dynamic_souls.values()),
                },
            )
            return
        if path.startswith("/audio/") and path.endswith(".wav"):
            audio_id = path[len("/audio/") : -len(".wav")]
            wav_bytes = STATE.get_wav(audio_id)
            if wav_bytes is None:
                self._send_json(404, {"ok": False, "error": "audio_not_found"})
            else:
                self._send_bytes(200, "audio/wav", wav_bytes)
            return
        self._send_json(404, {"ok": False, "error": "not_found"})

    def do_POST(self) -> None:
        path = self.path.split("?", 1)[0]
        try:
            if path == "/souls/resolve":
                body = self._read_json()
                auto_reg = bool(body.get("allow_auto_register", True))
                self._send_json(200, STATE.resolve_soul(body, allow_auto_register=auto_reg))
                return
            if path == "/souls/bind_main":
                body = self._read_json()
                self._send_json(
                    200,
                    STATE.bind_main_saya(
                        str(body.get("fullname") or ""),
                        str(body.get("data_id") or ""),
                        str(body.get("card_file") or ""),
                    ),
                )
                return
            if path == "/config/update":
                body = self._read_json()
                self._send_json(200, STATE.update_runtime_config(body))
                return
            if path == "/perception":
                body = self._read_json()
                self._send_json(200, STATE.record_perception(body))
                return
            if path == "/chat":
                body = self._read_json()
                self._send_json(200, STATE.handle_chat(body))
                return
            if path == "/episodes":
                body = self._read_json()
                self._send_json(200, STATE.ingest_episode(body))
                return
            if path == "/ptt/start":
                self._send_json(200, STATE.mic.start())
                return
            if path == "/ptt/stop":
                body = self._read_json() if int(self.headers.get("Content-Length") or "0") > 0 else {}
                wav_bytes, err = STATE.mic.stop_and_get_wav()
                if wav_bytes is None:
                    self._send_json(200, {"ok": False, "error": err})
                    return
                text, asr_err = STATE.transcribe_wav(wav_bytes)
                if not text:
                    self._send_json(200, {"ok": False, "error": asr_err or "empty_speech"})
                    return
                if body.get("auto_chat") and body.get("girl"):
                    chat_res = STATE.handle_chat(
                        {
                            "girl": body.get("girl"),
                            "message": text,
                            "scene_mode": body.get("scene_mode", "island"),
                            "perception": body.get("perception"),
                        }
                    )
                    chat_res["recognized_text"] = text
                    self._send_json(200, chat_res)
                else:
                    self._send_json(200, {"ok": True, "recognized_text": text})
                return
            self._send_json(404, {"ok": False, "error": "not_found"})
        except ValueError as exc:
            self._send_json(400, {"ok": False, "error": str(exc)})
        except Exception as exc:
            self._send_json(500, {"ok": False, "error": f"{type(exc).__name__}: {exc}"})


def outbox_sync_loop() -> None:
    interval = max(5, int(STATE.config.get("outbox_sync_interval_seconds") or 15))
    while True:
        try:
            STATE.flush_outbox_once()
        except Exception:
            pass
        time.sleep(interval)


def main() -> None:
    host = str(STATE.config.get("listen_host") or "127.0.0.1")
    port = int(STATE.config.get("listen_port") or 18765)
    if host not in ("127.0.0.1", "localhost"):
        raise SystemExit("Security guard: Local Bridge may only bind to 127.0.0.1 / localhost.")

    sync_thread = threading.Thread(target=outbox_sync_loop, daemon=True)
    sync_thread.start()

    server = ThreadingHTTPServer((host, port), BridgeHTTPHandler)
    print(f"[DearLink Local Bridge v1.0] Listening on http://{host}:{port}", flush=True)
    print(f"[DearLink Local Bridge v1.0] Spark target: {STATE.spark_url('')}", flush=True)
    print(f"[DearLink Local Bridge v1.0] Offline outbox: {OUTBOX_DIR}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\n[DearLink Local Bridge] Shutting down.")
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
