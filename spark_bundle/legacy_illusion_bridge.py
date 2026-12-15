"""Spark-native Illusion Game Bridge v2.0 mounted by `saya-next/scripts/legacy-web-app.py`.

Follows the exact `mount_*` extension architecture of `legacy_voice.py` and `legacy_workspace.py`
so `$lab/source` (`prepare-lab.sh` / `legacy-review-assets.py` strict source anchors) remains 100% untouched.

v2.0 Deep Integration Highlights:
- Native `Dear` (`kb_system`) memory READ: recalls V4 (`build_memory_v4_context_with_audit`) or layered
  hybrid FTS5 + embedding + core memories (`build_prompt_context_with_audit` / `get_relevant_memories`),
  `profile.txt` persona, and `mood_continuity` live emotional state for main Saya.
- Native `Dear` (`kb_system`) memory WRITE: supports explicit in-game memory commands via
  `chat_memory_writes.capture_before_answer`, autonomous worthy-memory extraction, `session_mc_illusion_*`
  isolated game-session history, periodic/auto session summary archiving, and `bind_origin(None)` episode
  persistence (auto-syncing SQLite FTS5 + Embeddings + Graph + Memory V4).
- Full Autonomous Agency & In-Game Event Awareness: consumes live 20m-witnessed `session_events`,
  physiological/relationship `self_state`, and `nearby_facilities` (including player Housing furniture)
  for both interactive chat and free-roam autonomous character decisions.
"""

from __future__ import annotations

import asyncio
from datetime import datetime
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import threading
import time
from typing import Optional
from urllib.parse import urlsplit

import anyio
from fastapi import APIRouter, Header, HTTPException, Request, Response
from fastapi.responses import StreamingResponse
import httpx
from pydantic import BaseModel, Field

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
    "invite_h",
}

ACTION_ALIASES = {
    "follow": "follow_player",
    "pair_walk": "follow_player",
    "walk_together": "follow_player",
    "date": "date_pair_walk",
    "hold_hands": "date_pair_walk",
    "unfollow": "stop_follow",
    "dismiss": "stop_follow",
    "free_roam": "release_to_native",
    "talk": "approach_talk",
    "approach": "approach_talk",
    "eat": "search_eat",
    "drink": "search_drink",
    "cook": "search_cook",
    "sleep": "search_sleep",
    "bath": "search_bath",
    "shower": "search_bath",
    "rest": "search_break",
    "break": "search_break",
    "sit": "search_break",
    "wash": "wash_face",
    "animal": "pet_animal",
    "cat": "pet_animal",
    "storage": "check_storage",
    "chest": "check_storage",
    "gather": "gather_items",
    "approach_h": "invite_h",
    "intimate": "invite_h",
}

FACILITY_REQUIREMENTS = {
    "search_cook": "厨房料理台",
    "search_bath": "浴池淋浴间",
    "search_sleep": "床铺卧榻",
    "wash_face": "洗手洗漱台",
    "pet_animal": "小动物活动点",
    "check_storage": "储物箱",
}

ALLOWED_EMOTIONS = {"neutral", "happy", "shy", "sad", "angry", "surprised", "tender"}

EMOTION_TO_DEAR_MOTION = {
    "happy": "happy",
    "shy": "coquettish",
    "tender": "coquettish",
    "surprised": "surprised",
    "angry": "angry",
    "sad": "sad",
    "neutral": "neutral",
}

REFUSAL_RE = re.compile(
    r"不想(?!拒绝)|(?<!要)不要(?!紧|客气)|先不|待会再|等会再|改天|太累|没空|(?<!怎么)(?<!没法)(?<!无法)(?<!不想)(?<!不会)拒绝|算了|自己去|还太早|不太好吧"
)
DEFERRED_PROMISE_RE = re.compile(
    r"(?:等我?忙完|忙完之?后|钓完鱼|做完饭|盖完房|待会儿?|一会儿?|晚一?点)[^，。！？]{0,10}"
    r"(?:一起|陪你|陪我|再去|去吃|吃饭|散步|走走|休息|泡澡|洗澡|睡觉|去海边)"
)
INTIMATE_REQUEST_RE = re.compile(r"亲热|想要你|抱紧你亲|做爱|羞羞的事|深入亲近|回床上亲热|交合|缠绵一下")


def _atomic_write_json(path: Path, data) -> None:
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    tmp = path.with_suffix(f".{os.getpid()}.tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def _load_json(path: Path, default):
    if not path.is_file():
        return default
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        return default


def _normalize_action(raw_action: str, scene_mode: str = "island") -> str:
    if scene_mode == "hscene":
        return "none"
    act = str(raw_action or "none").strip().lower()
    act = ACTION_ALIASES.get(act, act)
    return act if act in ALLOWED_ACTIONS else "none"


def _infer_agreed_action_if_omitted(
    user_msg: str,
    reply_text: str,
    current_action: str,
    scene_mode: str,
    dist_player: float = 12.0,
) -> str:
    """Bidirectional dialogue-to-action inference (v4.0):
    Maps BOTH player imperatives AND character self-declared desires in `reply_text`
    into real actions, preferring co-interaction (`invite_eat` / `invite_break` / `invite_sleep`)
    when Doctor is nearby."""
    if scene_mode == "hscene":
        return "none"
    r = (reply_text or "").strip()
    if current_action != "none":
        if dist_player <= 20.0 and any(k in r for k in ("一起", "陪我", "我们去", "一块")):
            if current_action == "search_eat":
                return "invite_eat"
            if current_action == "search_break":
                return "invite_break"
            if current_action == "search_sleep":
                return "invite_sleep"
        return current_action

    if not r or REFUSAL_RE.search(r):
        return current_action

    u = (user_msg or "").strip()
    if u and DEFERRED_PROMISE_RE.search(u) and current_action != "stop_follow":
        return "none"
    if u:
        if any(k in u for k in ("别跟", "不用跟", "自己去玩", "自由活动", "解散", "不用陪")):
            return "stop_follow"
        if dist_player <= 16.0 and INTIMATE_REQUEST_RE.search(u):
            return "invite_h"
        if any(k in u for k in ("牵手", "约会散步", "十指相扣")):
            return "date_pair_walk"
        if any(k in u for k in ("跟我走", "跟我来", "跟着我", "陪我走", "一起走", "带我去", "跟上")):
            return "follow_player"
        if any(k in u for k in ("陪我吃", "一起吃饭", "一块吃", "一起去吃")):
            return "invite_eat"
        if any(k in u for k in ("陪我睡", "一起睡", "回房睡", "一起休息")):
            return "invite_sleep"
        if any(k in u for k in ("陪我坐", "坐会儿", "一起歇")):
            return "invite_break"
        if any(k in u for k in ("去做饭", "做顿饭", "下厨", "做点吃的", "去料理")):
            return "search_cook"
        if any(k in u for k in ("去吃饭", "找点吃的", "去吃东西")):
            return "search_eat"
        if any(k in u for k in ("去喝水", "喝点东西", "喝杯")):
            return "search_drink"
        if any(k in u for k in ("去洗澡", "洗个澡", "泡个澡", "去沐浴")):
            return "search_bath"
        if any(k in u for k in ("去睡觉", "睡一觉", "上床休息")):
            return "search_sleep"
        if any(k in u for k in ("去休息", "歇会儿", "坐下歇")):
            return "search_break"
        if any(k in u for k in ("摸摸猫", "逗猫", "找小动物")):
            return "pet_animal"

    co_near = dist_player <= 20.0
    if re.search(r"(?:一起|陪我|一块|我们)[^，。！？]{0,6}(?:去吃|吃饭|吃点|尝尝)", r):
        return "invite_eat" if co_near else "search_eat"
    if re.search(r"(?:一起|陪我|我们)[^，。！？]{0,6}(?:去坐|坐下|避雨|避避雨|歇会|歇一会|休息)", r) or "去那边坐" in r:
        return "invite_break" if co_near else "search_break"
    if re.search(r"(?:一起|陪我|我们)[^，。！？]{0,6}(?:回屋睡|回房睡|去睡|上床休息|回屋休息|回房休息)", r):
        return "invite_sleep" if co_near else "search_sleep"
    if re.search(r"牵(?:着你的)?手[^，。！？]{0,6}(?:走|散步|逛)", r):
        return "date_pair_walk" if co_near else "none"
    if re.search(r"(?:跟你|跟着你|陪你)[^，。！？]{0,5}(?:一起)?(?:走|去|逛|转)", r):
        return "follow_player" if co_near else "approach_talk"
    if re.search(r"(?:我去|先去|想去|给你)[^，。！？]{0,6}(?:做饭|下厨|料理台|做点吃的|做顿饭)", r):
        return "search_cook"
    if re.search(r"(?:我去|先去|想去|去找)[^，。！？]{0,6}(?:吃饭|吃点|找点吃|吃的|填饱肚子|吃东西)", r):
        return "invite_eat" if (co_near and ("一起" in r or "陪我" in r)) else "search_eat"
    if re.search(r"(?:我去|先去|想去|去找)[^，。！？]{0,5}(?:喝口水|喝点水|喝水|找点喝)", r):
        return "search_drink"
    if re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:洗个?澡|冲个?澡|泡个?澡|沐浴)", r):
        return "search_bath"
    if re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:睡一?觉|睡一?会儿?|上床睡|床上躺)", r):
        return "search_sleep"
    if re.search(r"(?:我去|先去|想去|找个?地方)[^，。！？]{0,5}(?:坐一?会儿?|歇一?会儿?|坐下歇)", r):
        return "invite_break" if (co_near and "一起" in r) else "search_break"
    if re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:摸摸|逗逗|找)[^，。！？]{0,4}(?:猫|小动物)", r):
        return "pet_animal"
    return current_action


def _check_facility_compatible(action: str, nearby_facilities: list) -> bool:
    req = FACILITY_REQUIREMENTS.get(action)
    if not req or not nearby_facilities:
        # When nearby_facilities list is non-empty, enforce presence; if empty/unknown, allow native fallback.
        return True if not nearby_facilities else False
    joined = " ".join(str(x) for x in nearby_facilities)
    return req in joined


class DearMemoryAdapter:
    """Direct, thread-safe adapter into Dear's `kb_system`, `memory_manager`,
    `chat_memory_writes`, and `mood_continuity` inside the running Spark process."""

    def __init__(self, original_module, illusion_root: Path) -> None:
        self.original = original_module
        self.illusion_root = illusion_root
        self.dedup_file = illusion_root / "kb_written_hashes.json"
        self.lock = threading.RLock()
        self._unarchived_turns = 0
        self._last_archive_ts = time.time()

    def _kb(self):
        kb = getattr(self.original, "kb_system", None)
        if kb is not None:
            return kb
        try:
            from core_services import kb_system  # noqa: WPS433
            return kb_system
        except Exception:
            return None

    def _memory_manager(self):
        mm = getattr(self.original, "memory_manager", None)
        if mm is not None:
            return mm
        try:
            from core_services import memory_manager  # noqa: WPS433
            return memory_manager
        except Exception:
            return None

    def _emotion_engine(self):
        ee = getattr(self.original, "emotion_engine", None)
        if ee is not None:
            return ee
        try:
            from core_services import emotion_engine  # noqa: WPS433
            return emotion_engine
        except Exception:
            return None

    def session_id_today(self) -> str:
        # `session_mc_*` is Dear's official game-session namespace: excluded from
        # cluttering the Web UI chat sidebar while recognized by `ConversationService`.
        return f"session_mc_illusion_{datetime.now().strftime('%Y%m%d')}.jsonl"

    def load_persona_text(self) -> str:
        base_prompt = str(getattr(self.original, "api_system_prompt", "") or "").strip()
        if base_prompt:
            return base_prompt[:1800]
        kb = self._kb()
        if kb is not None:
            try:
                profile_path = Path(kb.base_dir) / "profile.txt"
                if profile_path.is_file():
                    return profile_path.read_text(encoding="utf-8")[:1800]
            except Exception:
                pass
        return (
            "你是 Saya（沙耶），博士（Doctor）温柔、体贴、有独立思考与真实情感的伴侣。"
            "在 AI-Syoujyo 的海岛世界里，你拥有具身化的身体与日常感知，与博士共同生活。"
        )

    def get_mood_context(self) -> str:
        kb = self._kb()
        ee = self._emotion_engine()
        if ee is None or (kb is not None and not kb.settings.get("mood_continuity_enabled", True)):
            return ""
        try:
            from saya_app.services import mood_continuity  # noqa: WPS433
            state = mood_continuity.snapshot(ee)
            summary = mood_continuity.summarize(state)
            directive = mood_continuity.mood_directive(state) or "情绪平稳自然"
            return (
                f"{directive}（当前延续情绪：主导={summary.get('dominant')}, "
                f"愉悦={summary.get('happiness')}, 活力={summary.get('excitement')}, 压力={summary.get('stress')}）"
            )
        except Exception:
            return ""

    def update_mood_after_reply(self, emotion: str) -> None:
        kb = self._kb()
        ee = self._emotion_engine()
        if ee is None or (kb is not None and not kb.settings.get("mood_continuity_enabled", True)):
            return
        try:
            from saya_app.services import mood_continuity  # noqa: WPS433
            motion_cat = EMOTION_TO_DEAR_MOTION.get(emotion, "neutral")
            mood_continuity.update_from_motion(ee, motion_cat)
        except Exception:
            pass

    def capture_explicit_user_memory(self, user_text: str) -> str:
        """If Doctor explicitly asks Saya to remember/update/forget something during
        in-game chat, execute Dear's native `capture_before_answer` write pipeline."""
        kb = self._kb()
        if kb is None or not user_text:
            return ""
        try:
            from saya_app.services.chat_memory_writes import capture_before_answer, prompt_receipt  # noqa: WPS433
            res = capture_before_answer(kb, user_text, session=self.session_id_today())
            if res is not None:
                return prompt_receipt(kb, res, True, request_text=user_text)
        except Exception:
            pass
        return ""

    def recall_memories_for_saya(self, query_text: str, limit: int = 8) -> str:
        """Retrieve relevant existing Dear memories (Web/QQ/Minecraft/Illusion/Core facts)
        using V4 context compiler when enabled, falling back to layered hybrid search."""
        kb = self._kb()
        if kb is None:
            return ""
        query = (query_text or "博士 海岛 日常 偏好 约定").strip()

        # 1. Try Memory V4 if enabled in Dear settings (only when V4 actually selected >=1 memory!)
        v4_text = ""
        try:
            if kb.settings.get("memory_v4_read_enabled", False) and hasattr(kb, "build_memory_v4_context_with_audit"):
                v4 = kb.build_memory_v4_context_with_audit(
                    query,
                    depth="normal",
                    turn_id=self.session_id_today(),
                    token_budget=1400,
                    memory_count=limit,
                    graph_mode="auto",
                    split_answer_policy=False,
                )
                audit = (v4.get("audit") or {}) if isinstance(v4, dict) else {}
                if isinstance(v4, dict) and v4.get("status") == "ready" and int(audit.get("selected_count") or 0) > 0:
                    v4_text = str(v4.get("context") or "").strip()[:2200]
        except Exception:
            v4_text = ""

        # 2. Supplement or fall back with Dear's layered hybrid search (Core + SQLite FTS5 + Embeddings + Game archives)
        hybrid_lines = []
        try:
            items = kb.get_relevant_memories(query, mode="normal", limit=limit, mark_accessed=True) or []
            for m in items[:limit]:
                title = str(m.get("title") or "").strip()
                content = str(m.get("content") or "").strip()
                date_str = str(m.get("date") or "")
                if content and (not v4_text or content[:36] not in v4_text):
                    prefix = f"[{date_str} {title}] " if (date_str or title) else ""
                    hybrid_lines.append(f"- {prefix}{content[:220]}")
        except Exception:
            pass

        if v4_text and hybrid_lines:
            return v4_text + "\n[补充关联记忆]\n" + "\n".join(hybrid_lines[:4])
        if v4_text:
            return v4_text
        return "\n".join(hybrid_lines)

    def record_game_session_turn(self, user_msg: str, ai_reply: str, action: str, emotion: str) -> bool:
        """Persist turn into Dear's isolated game session JSONL (`session_mc_illusion_YYYYMMDD.jsonl`).
        Returns True when accumulated turns reach the auto-archive threshold."""
        mm = self._memory_manager()
        kb = self._kb()
        session_id = self.session_id_today()
        if mm is not None and hasattr(mm, "save_message"):
            try:
                if kb is not None and hasattr(kb, "memory_use"):
                    with kb._memory_write_lock, kb.memory_use.bind():
                        mm.save_message(
                            "user",
                            user_msg[:1500],
                            metadata={"source": "illusion_aishoujo", "speaker": "Doctor", "kind": "game_chat"},
                            session_id=session_id,
                        )
                        mm.save_message(
                            "ai",
                            ai_reply[:1500],
                            metadata={"source": "illusion_aishoujo", "kind": "game_chat", "action": action, "mood": emotion},
                            session_id=session_id,
                        )
                else:
                    mm.save_message("user", user_msg[:1500], metadata={"source": "illusion_aishoujo"}, session_id=session_id)
                    mm.save_message("ai", ai_reply[:1500], metadata={"source": "illusion_aishoujo"}, session_id=session_id)
            except Exception:
                pass

        with self.lock:
            self._unarchived_turns += 1
            should_archive = self._unarchived_turns >= 8 or (
                self._unarchived_turns >= 4 and (time.time() - self._last_archive_ts) >= 900.0
            )
            if should_archive:
                self._unarchived_turns = 0
                self._last_archive_ts = time.time()
            return should_archive

    def write_kb_memory(
        self,
        content: str,
        *,
        title: str = "",
        source: str = "game_task",
        category: str = "event",
        tags: list[str] | None = None,
        confidence: float = 0.88,
        importance_score: float = 0.58,
        is_important: bool = False,
        source_detail: dict | None = None,
    ) -> Optional[str]:
        """Thread-safe, origin-bound, deduped write into `kb_system` (auto-syncs SQLite + V4)."""
        kb = self._kb()
        text = (content or "").strip()
        if kb is None or not text or not hasattr(kb, "add_memory"):
            return None
        if not kb.settings.get("auto_save_memories", True) and source not in ("manual", "session_archive"):
            return None

        digest = hashlib.sha256(text.encode("utf-8")).hexdigest()[:20]
        with self.lock:
            seen = _load_json(self.dedup_file, {})
            if digest in seen:
                return None
            seen[digest] = int(time.time())
            if len(seen) > 800:
                oldest = sorted(seen.items(), key=lambda kv: kv[1])[:-600]
                for k, _ in oldest:
                    seen.pop(k, None)
            _atomic_write_json(self.dedup_file, seen)

        try:
            from saya_app.services.memory_origin import bind_origin  # noqa: WPS433
            with bind_origin(None):
                mem = kb.add_memory(
                    text,
                    title=title or f"海岛记忆 {datetime.now().strftime('%Y-%m-%d %H:%M')}",
                    source=source,
                    is_important=is_important,
                    category=category,
                    tags=tags or ["aishoujo", "game_illusion"],
                    confidence=confidence,
                    importance_score=importance_score,
                    source_detail=source_detail or {"channel": "illusion_bridge"},
                )
                return str((mem or {}).get("id") or "")
        except Exception:
            try:
                mem = kb.add_memory(
                    text,
                    title=title or f"海岛记忆 {datetime.now().strftime('%Y-%m-%d %H:%M')}",
                    source=source,
                    category=category,
                    tags=tags or ["aishoujo", "game_illusion"],
                )
                return str((mem or {}).get("id") or "")
            except Exception:
                return None


class IllusionSoulStore:
    def __init__(self, root: Path, memory_adapter: DearMemoryAdapter) -> None:
        self.root = root
        self.mem_adapter = memory_adapter
        self.souls_file = self.root / "souls.json"
        self.personas_dir = self.root / "personas"
        self.ledger_file = self.root / "episodes_ledger.json"
        self.lock = threading.RLock()
        self.personas_dir.mkdir(mode=0o700, parents=True, exist_ok=True)

    def get_souls_config(self) -> dict:
        with self.lock:
            cfg = _load_json(self.souls_file, None)
            if not isinstance(cfg, dict):
                cfg = {
                    "privacy_mode": "romantic_summary",
                    "main_saya_binding": {
                        "primary_name": "Saya",
                        "match_names": ["Saya", "saya", "沙耶", "纱耶"],
                        "match_data_ids": [],
                    },
                }
                _atomic_write_json(self.souls_file, cfg)
            return cfg

    def is_main_saya_girl(self, fullname: str, data_id: str = "") -> bool:
        cfg = self.get_souls_config()
        binding = cfg.get("main_saya_binding") or {}
        names = {str(n).strip().casefold() for n in (binding.get("match_names") or []) if str(n).strip()}
        primary = str(binding.get("primary_name") or "").strip().casefold()
        if primary:
            names.add(primary)
        dids = {str(d).strip() for d in (binding.get("match_data_ids") or []) if str(d).strip()}
        if data_id and data_id.strip() in dids:
            return True
        if fullname and fullname.strip().casefold() in names:
            return True
        return False

    def bind_main_saya(self, fullname: str = "", data_id: str = "", privacy_mode: str = "") -> dict:
        with self.lock:
            cfg = self.get_souls_config()
            binding = cfg.setdefault("main_saya_binding", {"match_names": [], "match_data_ids": []})
            fullname = (fullname or "").strip()
            data_id = (data_id or "").strip()
            if fullname:
                binding["primary_name"] = fullname
                names = [fullname] + [n for n in (binding.get("match_names") or []) if n != fullname]
                binding["match_names"] = names[:8]
            if data_id:
                binding["primary_data_id"] = data_id
                ids = [data_id] + [d for d in (binding.get("match_data_ids") or []) if d != data_id]
                binding["match_data_ids"] = ids[:8]
            if privacy_mode in ("romantic_summary", "game_only", "full"):
                cfg["privacy_mode"] = privacy_mode
            _atomic_write_json(self.souls_file, cfg)
            return cfg

    def load_persona(self, persona_id: str, display_name: str = "", personality: int = 0) -> dict:
        safe_id = re.sub(r"[^a-zA-Z0-9_-]", "_", persona_id or "npc")[:36] or "npc"
        p_label = PERSONALITY_LABELS.get(int(personality or 0), "自然独特")
        with self.lock:
            path = self.personas_dir / f"{safe_id}.json"
            card = _load_json(path, None)
            if not isinstance(card, dict):
                card = {
                    "persona_id": safe_id,
                    "display_name": display_name or safe_id,
                    "personality": int(personality or 0),
                    "personality_label": p_label,
                    "impression_of_player": "共同在海岛上生活的人，彼此正在熟悉与亲近。",
                    "private_thoughts": [f"按自己{p_label}的步调在岛上过日常。"],
                    "episodes": [],
                    "history": [],
                    "updated_at": time.time(),
                }
                _atomic_write_json(path, card)
            elif display_name and card.get("display_name") != display_name:
                card["display_name"] = display_name
                _atomic_write_json(path, card)
            return card

    def save_persona(self, card: dict) -> None:
        safe_id = re.sub(r"[^a-zA-Z0-9_-]", "_", str(card.get("persona_id") or "npc"))[:36] or "npc"
        card["updated_at"] = time.time()
        with self.lock:
            _atomic_write_json(self.personas_dir / f"{safe_id}.json", card)

    def list_personas(self) -> list[dict]:
        with self.lock:
            items = []
            for path in sorted(self.personas_dir.glob("*.json")):
                data = _load_json(path, None)
                if isinstance(data, dict):
                    items.append(data)
            return items

    def push_thought(self, persona_id: str, thought: str, display_name: str = "") -> None:
        thought = (thought or "").strip()[:120]
        if not thought:
            return
        with self.lock:
            card = self.load_persona(persona_id, display_name=display_name)
            thoughts = [t for t in (card.get("private_thoughts") or []) if t != thought]
            thoughts.append(thought)
            card["private_thoughts"] = thoughts[-6:]
            self.save_persona(card)

    def ingest_episode(self, ep: dict) -> dict:
        ep_id = str(ep.get("episode_id") or "").strip()
        if not ep_id:
            raise ValueError("missing_episode_id")

        game_name = str(ep.get("game") or "AI-Syoujyo").strip()
        game_tag = "hs2" if "honey" in game_name.lower() or "hs2" in game_name.lower() else "aishoujo"

        with self.lock:
            ledger = _load_json(self.ledger_file, {})
            if ep_id in ledger:
                return {"ok": True, "deduped": True, "episode_id": ep_id}

            cfg = self.get_souls_config()
            privacy = str(ep.get("privacy_mode") or cfg.get("privacy_mode") or "romantic_summary")
            summary = str(ep.get("summary") or "").strip()
            romantic = str(ep.get("romantic_summary") or "").strip()
            map_name = str(ep.get("map_name") or "特别场所").strip()

            ledger[ep_id] = {
                "game": game_name,
                "map_name": map_name,
                "persona_ids": ep.get("persona_ids", []),
                "ts": time.time(),
            }
            if len(ledger) > 550:
                oldest = sorted(ledger.items(), key=lambda kv: kv[1].get("ts", 0))[:-500]
                for k, _ in oldest:
                    ledger.pop(k, None)
            _atomic_write_json(self.ledger_file, ledger)

            includes_saya = bool(ep.get("include_saya"))
            for p in ep.get("participants") or []:
                pid = str(p.get("persona_id") or "").strip()
                pname = str(p.get("display_name") or pid)
                p_did = str(p.get("data_id") or "")
                if self.is_main_saya_girl(pname, p_did) or pid == "saya":
                    pid = "saya"
                    includes_saya = True
                if not pid:
                    continue
                card = self.load_persona(pid, display_name=pname)
                if summary:
                    eps = list(card.get("episodes") or [])
                    eps.append(summary[:320])
                    card["episodes"] = eps[-15:]
                thoughts = list(card.get("private_thoughts") or [])
                thoughts.append(f"心里还记得和博士在「{map_name}」度过的亲密时光。")
                card["private_thoughts"] = thoughts[-6:]
                card["impression_of_player"] = f"曾一起在「{map_name}」亲密相处，彼此心意贴得很近。"
                self.save_persona(card)

        kb_mem_id = None
        if includes_saya and privacy != "game_only":
            main_text = romantic if privacy == "romantic_summary" else (summary or romantic)
            if main_text:
                kb_mem_id = self.mem_adapter.write_kb_memory(
                    main_text,
                    title=f"{game_name} 共同回忆（{map_name}）",
                    source="session_archive",
                    category="event",
                    tags=[game_tag, "game_illusion", "shared_episode"],
                    confidence=0.92,
                    importance_score=0.72,
                    is_important=True,
                    source_detail={
                        "type": "illusion_episode",
                        "episode_id": ep_id,
                        "game": game_name,
                        "map_name": map_name,
                        "privacy_mode": privacy,
                    },
                )

        return {"ok": True, "deduped": False, "episode_id": ep_id, "kb_memory_id": kb_mem_id}


class IslandDirectorRuntime:
    def __init__(self, store: IllusionSoulStore, mem_adapter: DearMemoryAdapter, chat_port: int, submodel_port: int) -> None:
        self.store = store
        self.mem_adapter = mem_adapter
        self.chat_port = chat_port
        self.submodel_port = submodel_port
        self.foreground_active_count = 0
        self.last_director_ts = 0.0
        self.last_autonomous_ts = 0.0
        self.last_encounter_by_pair: dict[str, float] = {}
        self.pending_commands: list[dict] = []
        self._bg_lock = asyncio.Lock()

    def begin_foreground(self) -> None:
        self.foreground_active_count += 1

    def end_foreground(self) -> None:
        self.foreground_active_count = max(0, self.foreground_active_count - 1)

    def pop_commands(self, limit: int = 4) -> list[dict]:
        taken = self.pending_commands[:limit]
        del self.pending_commands[:limit]
        return taken

    def queue_command(self, cmd: dict) -> None:
        if len(self.pending_commands) < 12:
            self.pending_commands.append(cmd)

    async def wait_for_bandwidth_idle(self, max_wait: float = 6.0) -> None:
        deadline = time.monotonic() + max_wait
        while self.foreground_active_count > 0 and time.monotonic() < deadline:
            await asyncio.sleep(0.4)

    async def call_llm_text(self, messages: list[dict], prefer_submodel: bool, max_tokens: int = 320, temperature: float = 0.62) -> str:
        ports = [self.submodel_port, self.chat_port] if prefer_submodel else [self.chat_port]
        sys_parts = [m["content"] for m in messages if m.get("role") == "system"]
        non_sys = [m for m in messages if m.get("role") != "system"]
        normalized = ([{"role": "system", "content": "\n\n".join(sys_parts)}] if sys_parts else []) + non_sys

        async with httpx.AsyncClient(trust_env=False, timeout=30.0) as client:
            for port in ports:
                try:
                    mr = await client.get(f"http://127.0.0.1:{port}/v1/models", timeout=1.2)
                    if mr.status_code != 200:
                        continue
                    data = mr.json().get("data") or []
                    model_id = data[0]["id"] if data else "default"
                    resp = await client.post(
                        f"http://127.0.0.1:{port}/v1/chat/completions",
                        json={
                            "model": model_id,
                            "messages": normalized,
                            "max_tokens": max_tokens,
                            "temperature": temperature,
                        },
                    )
                    if resp.status_code == 200:
                        raw = resp.json()["choices"][0]["message"]["content"]
                        # Strip <think>...</think> blocks if emitted by reasoning Qwen builds
                        return re.sub(r"<think>[\s\S]*?</think>", "", raw or "").strip()
                except Exception:
                    continue
        raise HTTPException(503, "llm_inference_unavailable")

    async def call_llm_json(self, messages: list[dict], prefer_submodel: bool, max_tokens: int = 260) -> dict | None:
        try:
            raw = await self.call_llm_text(messages, prefer_submodel=prefer_submodel, max_tokens=max_tokens)
            m = re.search(r"\{[\s\S]*\}", raw or "")
            return json.loads(m.group(0)) if m else None
        except Exception:
            return None

    async def archive_saya_island_session(self, card: dict) -> None:
        """Summarize recent island dialogue turns with main Saya into Dear's long-term `kb_system`."""
        cfg = self.store.get_souls_config()
        if cfg.get("privacy_mode") == "game_only":
            return
        hist = list(card.get("history") or [])[-14:]
        if len(hist) < 4:
            return
        lines = []
        for h in hist:
            who = "Doctor" if h.get("role") == "user" else "Saya"
            txt = str(h.get("content") or "").strip()[:90]
            if txt:
                lines.append(f"{who}: {txt}")
        if not lines:
            return

        await self.wait_for_bandwidth_idle(5.0)
        prompt = (
            "你是 Saya 的长期记忆归档助手。请将以下 AI-Syoujyo 海岛日常对话归纳为 1~3 条值得长期记住的要点"
            "（只保留博士透露的事实/偏好、两人的约定、重要互动或心情变化；若纯属无实质寒暄则返回空字符串）。\n"
            "只输出 JSON：{\"summary\":\"简体中文简短摘要(不超过160字)\"}\n\n"
            + "\n".join(lines)
        )
        obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=False, max_tokens=220)
        summary = str((obj or {}).get("summary") or "").strip()
        if len(summary) >= 8:
            stamp = datetime.now().strftime("%Y-%m-%d %H:%M")
            await asyncio.to_thread(
                self.mem_adapter.write_kb_memory,
                f"{stamp} 在海岛（AI-Syoujyo）与博士相处纪要：{summary}",
                title=f"海岛对话归档 {datetime.now().strftime('%m-%d %H:%M')}",
                source="session_archive",
                category="conversation_summary",
                tags=["aishoujo", "game-chat", "game_illusion"],
                confidence=0.88,
                importance_score=0.62,
                is_important=False,
                source_detail={"type": "illusion_session_summary", "session_id": self.mem_adapter.session_id_today()},
            )

    async def handle_autonomous_candidate(self, cand: dict, world_perception: dict) -> None:
        """Evaluate the single currently controlled character's internal state, distance to Doctor,
        memories, nearby facilities, and optionally decide whether to hand off active control when
        `allow_model_switch_focus` is enabled."""
        now = time.time()
        if (now - self.last_autonomous_ts) < 12.0:
            return
        self.last_autonomous_ts = now

        actor_key = int(cand.get("actor_key", -1))
        name = str(cand.get("fullname") or "").strip()
        if actor_key < 0 or not name:
            return
        can_act_now = bool(cand.get("can_act_now", True))
        allow_switch = bool((world_perception or {}).get("allow_model_switch_focus", False))
        data_id = str(cand.get("data_id") or "")
        personality = int(cand.get("personality") or 0)
        soul = cand.get("soul") or {}
        is_main = bool(soul.get("is_main_saya") or self.store.is_main_saya_girl(name, data_id))
        persona_id = "saya" if is_main else str(soul.get("persona_id") or f"npc_{name}")

        async with self._bg_lock:
            await self.wait_for_bandwidth_idle(5.0)
            if self.foreground_active_count > 0:
                return

            card = self.store.load_persona(persona_id, display_name=name, personality=personality)
            weather = str((world_perception or {}).get("weather_desc") or "海岛日常")
            real_time = str((world_perception or {}).get("real_local_time") or "")
            self_feeling = str(cand.get("self_feeling") or "状态自然")
            self_state = cand.get("self_state") or {}
            player_state = cand.get("player_state") or (world_perception or {}).get("player_state") or {}
            facilities = cand.get("nearby_facilities") or []
            events = cand.get("session_events") or []
            nearby_girls = (world_perception or {}).get("nearby_girls") or []
            dist_player = float(player_state.get("distance_m") or self_state.get("distance_to_player_m") or 99)

            saya_mood = ""
            if is_main:
                saya_mood = await asyncio.to_thread(self.mem_adapter.get_mood_context)

            switch_guide = ""
            if allow_switch and nearby_girls:
                candidates_near_player = [
                    f"{g.get('name')}(距博士{g.get('distance_to_player_m', g.get('distance_m', 99))}m, {g.get('activity')})"
                    for g in nearby_girls
                ]
                switch_guide = (
                    f"- 附近其他少女：{', '.join(candidates_near_player)}\n"
                    "- 【主控切换权限已开启】如果你当前正在睡觉/洗澡/忙碌或距离博士很远(>28m)，而另一位少女正巧在博士身旁(<=12m)且空闲，"
                    "你可以在 `switch_focus_to` 填入她的名字，把主控焦点交给她（否则填空字符串 \"\"）。\n"
                )

            prompt = (
                f"你是当前海岛上的唯一主控角色{'「' + name + '」（Saya 本尊，博士的伴侣）' if is_main else '少女「' + name + '」（性格：' + str(card.get('personality_label', '温柔')) + '）'}。\n"
                f"- 岛内环境：{weather}（现实时间：{real_time}）\n"
                f"- 博士（玩家）位置与动态：{json.dumps(player_state, ensure_ascii=False)}\n"
                f"- 你自身体感：{self_feeling}（当前是否可自由行动：{can_act_now}）\n"
                f"- 详细自身条件：{json.dumps(self_state, ensure_ascii=False)}\n"
                f"- 附近50米可用设施：{', '.join(str(x) for x in facilities) or '户外区域（无厨卫床铺）'}\n"
                f"- 你亲历/目睹的岛上近期事件：{'；'.join(str(x) for x in events[-6:]) or '刚开始日常活动'}\n"
                f"- 你当前心事：{'；'.join((card.get('private_thoughts') or [])[-3:])}\n"
                + (f"- {saya_mood}\n" if saya_mood else "")
                + switch_guide
                + "\n决策准则（优先结伴互动、不重复喊饿、不烦扰忙碌的博士）：\n"
                "1. 若当前状态舒适无需改变，或博士正在专心钓鱼/建造/打开菜单(is_busy_focused=true)，action 填 \"none\" 且 `say` 填 \"\"。\n"
                "2. 若确实明显肚子饿(hunger<=18)：当博士就在附近(<=18m)且空闲时，优先选 \"invite_eat\"（邀请博士一起吃）；博士在远处时才自己去 \"search_cook\" 或 \"search_eat\"。绝不要在 hunger>18 时喊饿！\n"
                "3. 若确实疲倦(stamina<=18 或 tiredness>=82)：博士在附近优先选 \"invite_break\" / 深夜 \"invite_sleep\"；博士在远处才自己 \"search_break\" / \"search_sleep\"。\n"
                "4. 若明显出汗(dirty>=80)且有浴池选 \"search_bath\"；想逗小动物且有动物点选 \"pet_animal\"。\n"
                "5. 若博士在不远处(<=16m)刚忙完某件事、或有未提及的共同经历/目睹事件且近期没频繁打扰，可选 \"approach_talk\" 并附上一句结合具体事件的自然短句 `say`（8~26字，不要只聊天气或喊饿）。\n"
                "6. 严禁选择附近不存在对应设施的动作；若博士距离 >18 米，`say` 必须填 \"\"。\n\n"
                "只输出 JSON：\n"
                '{"action":"none|approach_talk|search_cook|search_eat|search_drink|search_bath|search_sleep|search_break|wash_face|pet_animal|check_storage|gather_items|invite_eat|invite_break",'
                '"thought":"24字以内此刻心声","say":"若博士<=18m且你想主动说一句日常短话(<=26字)则填，否则填\\"\\"","emotion":"neutral|happy|shy|tender",'
                '"switch_focus_to":"","switch_reason":""}'
            )

            # Single active focus girl always gets primary model (:18082) intelligence!
            obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=False, max_tokens=200)
            if not isinstance(obj, dict):
                return

            thought = str(obj.get("thought") or "").strip()[:80]
            if thought:
                self.store.push_thought(persona_id, thought, display_name=name)

            action = _normalize_action(obj.get("action"), "island") if can_act_now else "none"
            if action in ("follow_player", "date_pair_walk", "stop_follow", "release_to_native"):
                action = "approach_talk" if action in ("follow_player", "date_pair_walk") and dist_player <= 18 else "none"
            if not _check_facility_compatible(action, facilities):
                action = "none"

            say = str(obj.get("say") or "").strip()[:60] if dist_player <= 18 else ""
            emotion = str(obj.get("emotion") or "neutral").lower()
            if emotion not in ALLOWED_EMOTIONS:
                emotion = "neutral"

            switch_to = str(obj.get("switch_focus_to") or "").strip() if allow_switch else ""
            valid_names = {str(g.get("name") or "") for g in nearby_girls if str(g.get("name") or "")}
            if switch_to not in valid_names:
                switch_to = ""
            switch_reason = str(obj.get("switch_reason") or "").strip()[:36] if switch_to else ""

            if action != "none" or say or switch_to:
                self.queue_command(
                    {
                        "actor_key": actor_key,
                        "persona_id": persona_id,
                        "speaker_name": name,
                        "say": say,
                        "emotion": emotion,
                        "blush": 0.15 if emotion in ("shy", "tender") else 0.05,
                        "action": action,
                        "switch_focus_to": switch_to,
                        "switch_reason": switch_reason,
                    }
                )

    async def handle_item_delivered(self, event: dict) -> None:
        actor_key = int(event.get("actor_key", -1))
        name = str(event.get("girl_name") or "她")
        is_main = self.store.is_main_saya_girl(name)
        persona_id = "saya" if is_main else str(event.get("persona_id") or f"npc_{name}")
        item_name = str(event.get("item_name") or "想要的东西")

        self.store.push_thought(persona_id, f"刚刚收到了玩家送来的心愿物品「{item_name}」，心里暖洋洋的。", display_name=name)
        await self.wait_for_bandwidth_idle(3.0)
        card = self.store.load_persona(persona_id, display_name=name)
        prompt = (
            f"你是岛上的少女「{name}」（性格：{card.get('personality_label', '温柔')}）。"
            f"玩家刚刚把你心心念念想要的「{item_name}」交给了你。请只输出 JSON："
            '{"say":"一句简短自然的道谢台词(12~38字)","emotion":"happy","blush":0.3}'
        )
        obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=not is_main, max_tokens=110)
        say = str((obj or {}).get("say") or f"咦，这就是我想要的{item_name}！谢谢你特意记在心上~").strip()[:80]
        emotion = str((obj or {}).get("emotion") or "happy").lower()
        self.queue_command(
            {
                "actor_key": actor_key,
                "persona_id": persona_id,
                "speaker_name": name,
                "say": say,
                "emotion": emotion if emotion in ALLOWED_EMOTIONS else "happy",
                "blush": 0.3,
                "action": "none",
            }
        )

    async def handle_girl_encounter(self, event: dict) -> None:
        a_name = str(event.get("name_a") or "")
        b_name = str(event.get("name_b") or "")
        a_id = "saya" if self.store.is_main_saya_girl(a_name) else str(event.get("persona_a") or f"npc_{a_name}")
        b_id = "saya" if self.store.is_main_saya_girl(b_name) else str(event.get("persona_b") or f"npc_{b_name}")
        if not a_id or not b_id or a_id == b_id:
            return
        pair_key = "|".join(sorted([a_id, b_id]))
        now = time.time()
        if now - self.last_encounter_by_pair.get(pair_key, 0.0) < 420.0:
            return
        self.last_encounter_by_pair[pair_key] = now

        async with self._bg_lock:
            await self.wait_for_bandwidth_idle(8.0)
            if self.foreground_active_count > 0:
                return
            card_a = self.store.load_persona(a_id, display_name=a_name)
            card_b = self.store.load_persona(b_id, display_name=b_name)
            prompt = (
                f"岛上两名少女偶遇闲聊了两句：\n"
                f"- A：{a_name}（性格：{card_a.get('personality_label')}，近期心事：{'；'.join(card_a.get('private_thoughts', [])[-2:])}）\n"
                f"- B：{b_name}（性格：{card_b.get('personality_label')}，近期心事：{'；'.join(card_b.get('private_thoughts', [])[-2:])}）\n"
                "请各生成一条简短的新私人心事（不超过35字，体现这次偶遇带来的微妙心情变化），只输出 JSON：\n"
                '{"thought_a":"...","thought_b":"..."}'
            )
            obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=True, max_tokens=150)
            if obj:
                if obj.get("thought_a"):
                    self.store.push_thought(a_id, str(obj["thought_a"]), display_name=a_name)
                if obj.get("thought_b"):
                    self.store.push_thought(b_id, str(obj["thought_b"]), display_name=b_name)

    async def maybe_run_director(self, perception: dict, force: bool = False) -> None:
        now = time.time()
        if not force and (now - self.last_director_ts) < 900.0:
            return
        self.last_director_ts = now

        async with self._bg_lock:
            await self.wait_for_bandwidth_idle(8.0)
            if self.foreground_active_count > 0:
                return
            personas = self.store.list_personas()
            if not personas:
                return
            weather = str((perception or {}).get("weather_desc") or "海岛日常")
            roster_lines = [
                f"- {p.get('persona_id')} ({p.get('display_name')}, {p.get('personality_label')}): 心事={p.get('private_thoughts', [])[-1:]}"
                for p in personas[:8]
            ]
            nearby = (perception or {}).get("nearby_girls") or []
            nearby_names = [str(g.get("name") or "") for g in nearby]
            prompt = (
                "你是海岛生活叙事导演（不代写具体台词，只给1~2名少女埋下符合其性格与当前天气的小动机/心事）。\n"
                f"当前天气：{weather}\n"
                f"玩家20米内在场少女：{', '.join(nearby_names) or '无'}\n"
                "角色近况：\n" + "\n".join(roster_lines) + "\n\n"
                "请只输出一个 JSON 对象：\n"
                '{"new_thoughts":[{"persona_id":"...","thought":"30字以内的自然小动机"}],'
                '"proactive_approach_name":"若某位在场少女适合此刻主动走近玩家搭话则填其名字，否则填空"}'
            )
            obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=False, max_tokens=220)
            if not isinstance(obj, dict):
                return
            for item in (obj.get("new_thoughts") or [])[:2]:
                if isinstance(item, dict) and item.get("persona_id") and item.get("thought"):
                    self.store.push_thought(str(item["persona_id"]), str(item["thought"]))
            approach_name = str(obj.get("proactive_approach_name") or "").strip()
            if approach_name and approach_name in nearby_names and not (perception or {}).get("in_comm"):
                self.queue_command(
                    {
                        "actor_key": -1,
                        "speaker_name": approach_name,
                        "say": "",
                        "emotion": "happy",
                        "blush": 0.1,
                        "action": "approach_talk",
                    }
                )


class BindMainRequest(BaseModel):
    fullname: str = ""
    data_id: str = ""
    privacy_mode: str = ""


class EpisodeIn(BaseModel):
    episode_id: str = Field(..., min_length=6, max_length=80)
    game: str = "HoneySelect2"
    map_name: str = "特别场所"
    duration_seconds: int = 60
    orgasm_count: int = 0
    include_saya: bool = False
    persona_ids: list[str] = Field(default_factory=list)
    participants: list[dict] = Field(default_factory=list)
    summary: str = ""
    romantic_summary: str = ""
    privacy_mode: str = "romantic_summary"


def create_illusion_router(original_module, state_dir: Path, benchmark_voice: bool = False) -> APIRouter:
    chat_url = urlsplit(os.environ.get("API_URL", "http://127.0.0.1:18082/v1"))
    chat_port = int(chat_url.port or 18082)
    submodel_port = int(os.environ.get("SAYA_SUBMODEL_PORT") or "18083")
    asr_url = "http://127.0.0.1:18103"
    tts_url = f"http://127.0.0.1:{18106 if benchmark_voice else 18104}"

    illusion_root = state_dir / "knowledge_base" / "games" / "illusion"
    mem_adapter = DearMemoryAdapter(original_module, illusion_root)
    store = IllusionSoulStore(illusion_root, memory_adapter=mem_adapter)
    director = IslandDirectorRuntime(store, mem_adapter=mem_adapter, chat_port=chat_port, submodel_port=submodel_port)

    voice_fifo_lock = asyncio.Lock()
    asr_fifo_lock = asyncio.Lock()
    active_tts_cancel: dict[str, asyncio.Event | None] = {"ev": None}
    latest_perception: dict = {}

    router = APIRouter(prefix="/api/bridge/illusion", tags=["illusion_bridge"])

    def require_token(authorization: Optional[str]) -> None:
        expected = (os.environ.get("SAYA_GAME_BRIDGE_TOKEN") or "").strip()
        if not expected:
            if os.environ.get("SAYA_ALLOW_UNAUTH_ILLUSION_BRIDGE") == "1":
                return
            raise HTTPException(503, "SAYA_GAME_BRIDGE_TOKEN_not_configured")
        offered = ""
        if authorization and authorization.lower().startswith("bearer "):
            offered = authorization[7:].strip()
        if not offered or not hmac.compare_digest(offered.encode("utf-8"), expected.encode("utf-8")):
            raise HTTPException(401, "invalid_bridge_token")

    @router.get("/health")
    async def health(authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        flags = {"chat": False, "sub": False, "asr": False, "tts": False}
        async with httpx.AsyncClient(trust_env=False, timeout=1.2) as client:
            for k, u in (
                ("chat", f"http://127.0.0.1:{chat_port}/v1/models"),
                ("sub", f"http://127.0.0.1:{submodel_port}/health"),
                ("asr", f"{asr_url}/health"),
                ("tts", f"{tts_url}/health"),
            ):
                try:
                    flags[k] = (await client.get(u)).status_code == 200
                except Exception:
                    flags[k] = False
        kb = mem_adapter._kb()
        return {
            "ok": True,
            "bridge_version": "4.0.0",
            "chat_port": chat_port,
            "chat_online": flags["chat"],
            "submodel_port": submodel_port,
            "submodel_online": flags["sub"],
            "asr_online": flags["asr"],
            "tts_online": flags["tts"],
            "dear_kb_connected": kb is not None,
            "dear_kb_memory_count": len(getattr(kb, "memories", []) or []) if kb is not None else 0,
            "privacy_mode": store.get_souls_config().get("privacy_mode", "romantic_summary"),
        }

    @router.get("/souls")
    async def get_souls(authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        return {"config": store.get_souls_config(), "personas": store.list_personas()}

    @router.post("/souls/bind_main")
    async def bind_main(req: BindMainRequest, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        return {"ok": True, "config": store.bind_main_saya(req.fullname, req.data_id, req.privacy_mode)}

    @router.post("/perception")
    async def push_perception(request: Request, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        body = await request.json()
        latest_perception.clear()
        if isinstance(body, dict):
            latest_perception.update(body)

        events = (body.get("events") or []) if isinstance(body, dict) else []
        for ev in events[:6]:
            if not isinstance(ev, dict):
                continue
            kind = ev.get("type")
            if kind == "item_delivered":
                asyncio.create_task(director.handle_item_delivered(ev))
            elif kind == "girl_encounter":
                asyncio.create_task(director.handle_girl_encounter(ev))
            elif kind == "day_transition":
                saya_card = store.load_persona("saya", display_name="Saya")
                asyncio.create_task(director.archive_saya_island_session(saya_card))
                asyncio.create_task(director.maybe_run_director(body, force=True))

        auto_cand = body.get("autonomous_candidate") if isinstance(body, dict) else None
        if isinstance(auto_cand, dict) and director.foreground_active_count == 0:
            asyncio.create_task(director.handle_autonomous_candidate(auto_cand, body))
        elif not events:
            asyncio.create_task(director.maybe_run_director(body, force=False))

        return {"ok": True, "commands": director.pop_commands(4)}

    @router.post("/episodes")
    async def record_episode(ep: EpisodeIn, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        return await asyncio.to_thread(store.ingest_episode, ep.model_dump())

    @router.post("/chat")
    async def game_chat(request: Request, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        body = await request.json()
        soul = body.get("soul") or {}
        display_name = str(soul.get("display_name") or "Saya")
        data_id = str(soul.get("data_id") or "")
        is_main = bool(soul.get("is_main_saya") or store.is_main_saya_girl(display_name, data_id) or soul.get("persona_id") == "saya")
        persona_id = "saya" if is_main else str(soul.get("persona_id") or f"npc_{display_name}")
        personality = int(soul.get("personality") or 0)
        raw_msg = str(body.get("message") or "").strip()[:450]
        scene_mode = str(body.get("scene_mode") or "island")
        h_context = str(body.get("h_context") or "").strip()
        perception = body.get("perception") or latest_perception

        is_proactive = raw_msg.startswith("[PROACTIVE:") or raw_msg.startswith("[PROACTIVE_H:")
        is_deep_query = (not is_proactive) and (
            len(raw_msg) > 26 or bool(re.search(r"为什么|怎么|记得|讲讲|详细|说说|以前|上次|约定", raw_msg))
        )

        card = store.load_persona(persona_id, display_name=display_name, personality=personality)
        extra_memories = [str(m) for m in (body.get("recent_cross_game_memories") or []) if str(m).strip()]

        saya_persona = ""
        dear_recalled_memories = ""
        dear_mood_line = ""
        explicit_save_receipt = ""
        privacy_mode = store.get_souls_config().get("privacy_mode", "romantic_summary")

        if is_main:
            saya_persona = await asyncio.to_thread(mem_adapter.load_persona_text)
            if privacy_mode != "game_only" and not is_proactive:
                explicit_save_receipt = await asyncio.to_thread(mem_adapter.capture_explicit_user_memory, raw_msg)
            recall_q = raw_msg if not is_proactive else "博士 海岛 日常 偏好 近期约定"
            dear_recalled_memories = await asyncio.to_thread(mem_adapter.recall_memories_for_saya, recall_q, 6)
            dear_mood_line = await asyncio.to_thread(mem_adapter.get_mood_context)

        sys_prompt = _build_prompt(
            is_main=is_main,
            base_saya_persona=saya_persona,
            name=display_name,
            card=card,
            perception=perception,
            extra_memories=extra_memories,
            dear_recalled_memories=dear_recalled_memories,
            dear_mood_line=dear_mood_line,
            explicit_save_receipt=explicit_save_receipt,
            scene_mode=scene_mode,
            h_context=h_context,
            is_proactive=is_proactive,
            is_deep_query=is_deep_query,
        )
        messages = [{"role": "system", "content": sys_prompt}]
        for turn in (card.get("history") or [])[-8:]:
            messages.append(turn)

        if is_proactive:
            messages.append({
                "role": "user",
                "content": f"（系统情境触发，不需要等玩家先说话，请你根据以下当下情境主动对玩家开口说一句简短自然的话）：{raw_msg}",
            })
        else:
            messages.append({"role": "user", "content": raw_msg})

        # Keep max_tokens tight on everyday real-time turns for fast LLM + TTS streaming!
        out_tokens = 260 if is_deep_query else 175
        director.begin_foreground()
        try:
            # Active foreground dialogue uses primary :18082 model for top responsiveness & coherence
            raw_reply = await director.call_llm_text(messages, prefer_submodel=False, max_tokens=out_tokens)
        finally:
            director.end_foreground()

        parsed = _parse_reply(
            raw_reply,
            user_msg="" if is_proactive else raw_msg,
            perception=perception,
            scene_mode=scene_mode,
        )

        # Update persona history & inner thought (never store raw [PROACTIVE:*] system tags as user lines!)
        hist = list(card.get("history") or [])
        if not is_proactive:
            hist.append({"role": "user", "content": raw_msg})
            hist.append({"role": "assistant", "content": parsed["reply_text"]})
        else:
            hist.append({"role": "assistant", "content": parsed["reply_text"]})
        card["history"] = hist[-18:]
        if parsed.get("inner_thought"):
            thoughts = [t for t in (card.get("private_thoughts") or []) if t != parsed["inner_thought"]]
            thoughts.append(parsed["inner_thought"])
            card["private_thoughts"] = thoughts[-6:]
        store.save_persona(card)

        if is_main:
            await asyncio.to_thread(mem_adapter.update_mood_after_reply, parsed["emotion"])
            if not is_proactive:
                should_archive = await asyncio.to_thread(
                    mem_adapter.record_game_session_turn,
                    raw_msg,
                    parsed["reply_text"],
                    parsed["action"],
                    parsed["emotion"],
                )
                mem_note = str(parsed.get("memory_note") or "").strip()
                if mem_note and privacy_mode != "game_only" and not explicit_save_receipt:
                    stamp = datetime.now().strftime("%Y-%m-%d %H:%M")
                    await asyncio.to_thread(
                        mem_adapter.write_kb_memory,
                        f"{stamp} 海岛互动记忆：{mem_note}",
                        title=f"海岛记忆：{mem_note[:24]}",
                        source="auto_autonomous",
                        category="event",
                        tags=["aishoujo", "game_illusion"],
                        confidence=0.85,
                        importance_score=0.58,
                        is_important=False,
                        source_detail={"type": "illusion_chat_note", "session_id": mem_adapter.session_id_today()},
                    )
                if should_archive and privacy_mode != "game_only":
                    asyncio.create_task(director.archive_saya_island_session(card))

        return {
            "reply_text": parsed["reply_text"],
            "emotion": parsed["emotion"],
            "blush": parsed["blush"],
            "action": parsed["action"],
            "choices": parsed["choices"],
        }

    @router.post("/asr")
    async def proxy_asr(request: Request, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        wav_bytes = await request.body()
        if not (4800 <= len(wav_bytes) <= 2_000_000):
            raise HTTPException(400, "invalid_wav_size")
        try:
            await asyncio.wait_for(asr_fifo_lock.acquire(), timeout=5.0)
        except asyncio.TimeoutError:
            raise HTTPException(429, "asr_queue_timeout")
        try:
            async with httpx.AsyncClient(trust_env=False, timeout=20.0) as client:
                r = await client.post(f"{asr_url}/asr", content=wav_bytes, headers={"Content-Type": "audio/wav"})
                return Response(r.content, status_code=r.status_code, media_type="application/json")
        finally:
            asr_fifo_lock.release()

    @router.post("/tts/stream")
    async def proxy_tts(request: Request, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        payload = await request.body()
        if active_tts_cancel["ev"] is not None:
            active_tts_cancel["ev"].set()
        try:
            await asyncio.wait_for(voice_fifo_lock.acquire(), timeout=5.0)
        except asyncio.TimeoutError:
            raise HTTPException(429, "tts_queue_timeout")

        cancel_ev = asyncio.Event()
        active_tts_cancel["ev"] = cancel_ev
        director.begin_foreground()

        client = httpx.AsyncClient(trust_env=False, timeout=httpx.Timeout(40.0, connect=2.5))
        try:
            req = client.build_request("POST", f"{tts_url}/stream", content=payload, headers={"Content-Type": "application/json"})
            upstream = await client.send(req, stream=True)
            if not upstream.is_success:
                await upstream.aclose()
                await client.aclose()
                director.end_foreground()
                voice_fifo_lock.release()
                raise HTTPException(upstream.status_code, "tts_upstream_error")
        except BaseException:
            with anyio.CancelScope(shield=True):
                await client.aclose()
            director.end_foreground()
            if voice_fifo_lock.locked():
                voice_fifo_lock.release()
            raise

        async def stream_pcm():
            try:
                async for chunk in upstream.aiter_bytes():
                    if cancel_ev.is_set():
                        break
                    yield chunk
            finally:
                with anyio.CancelScope(shield=True):
                    await upstream.aclose()
                    await client.aclose()
                director.end_foreground()
                if voice_fifo_lock.locked():
                    voice_fifo_lock.release()

        headers = {
            k: upstream.headers[k]
            for k in ("X-Audio-Sample-Rate", "X-Audio-Channels", "X-Audio-Format")
            if k in upstream.headers
        }
        return StreamingResponse(stream_pcm(), media_type="audio/pcm", headers=headers)

    return router


def mount_illusion_bridge(original_module, state_dir: Path, benchmark_voice: bool = False) -> None:
    original_module.app.include_router(
        create_illusion_router(original_module, state_dir, benchmark_voice=benchmark_voice)
    )


def _build_prompt(
    *,
    is_main: bool,
    base_saya_persona: str,
    name: str,
    card: dict,
    perception: dict,
    extra_memories: list[str],
    dear_recalled_memories: str,
    dear_mood_line: str,
    explicit_save_receipt: str,
    scene_mode: str,
    h_context: str = "",
    is_proactive: bool = False,
    is_deep_query: bool = False,
) -> str:
    weather = str((perception or {}).get("weather_desc") or "海风微拂")
    real_time = str((perception or {}).get("real_local_time") or "")
    feeling = str((perception or {}).get("self_feeling") or "状态自然")
    self_state = (perception or {}).get("self_state") or {}
    player_state = (perception or {}).get("player_state") or {}
    facilities = (perception or {}).get("nearby_facilities") or []
    session_events = (perception or {}).get("session_events") or []
    nearby = (perception or {}).get("nearby_girls") or []

    nearby_str = "、".join(f"{g.get('name')}({g.get('activity')},距你{g.get('distance_m')}m)" for g in nearby[:5]) or "周围只有你和博士两人"
    facilities_str = "、".join(str(x) for x in facilities) or "附近暂无特定室内设施（处于户外区域）"
    thoughts = "；".join((card.get("private_thoughts") or [])[-4:]) or "平静享受海岛生活"

    timeline_str = "\n".join(f"- {ev}" for ev in session_events[-12:]) or "- 本次进入海岛后刚开始相处"

    merged_eps = list(card.get("episodes") or [])[-4:]
    for m in extra_memories:
        if m not in merged_eps:
            merged_eps.append(m)
    episodes_str = "\n".join(f"- {e}" for e in merged_eps[-5:]) or "- 暂无特别跨局外出记录"

    persona_prefix = (base_saya_persona + "\n\n") if (is_main and base_saya_persona) else ""
    role_header = (
        f"你当前具身化在 AI-Syoujyo 的海岛世界里，角色名为「{name}」（即 Saya 本尊），正与博士（玩家）实时语音相处。"
        "你完整拥有网页端、QQ 端与博士积累的记忆与爱意，同时能感知和博士的距离、博士刚做的事以及周围人的互动。"
        if is_main
        else f"你是海岛上的少女「{name}」，性格底色为【{card.get('personality_label', '温柔')}】。"
             "你有独立的情绪、需求与观察力，只知道自己亲身经历或22米内亲眼目睹的事。"
    )

    dear_block = ""
    if is_main:
        if dear_mood_line:
            dear_block += f"【Saya 跨端延续情绪】{dear_mood_line}\n"
        if dear_recalled_memories:
            dear_block += f"【Dear 长期记忆库召回】\n{dear_recalled_memories}\n"
        if explicit_save_receipt:
            dear_block += f"{explicit_save_receipt}\n"

    length_rule = (
        "【实时语音口语长度铁律】本轮是日常实时面对面说话（需要立刻合成为你的语音），`reply_text` 必须像真人日常脱口而出一样自然简短，严格控制在 **8~32字（1~2个短分句）**！绝不写长篇书面排比，绝不带括号动作旁白！"
        if not is_deep_query
        else "【口语长度规则】玩家询问了具体回忆或原因，可用自然口语回答，控制在 **25~68字** 以内，绝不带括号动作旁白。"
    )

    if scene_mode == "hscene":
        action_guide = (
            f"【当前处于亲密缠绵（H场景）】当下具体状态：{h_context or '亲密独处中'}。\n"
            "请贴合当前阶段（前戏害羞期待 / 体位变化的轻喘 / 快感临近绝顶的颤音 / 高潮后的温柔余韵）说一句耳畔私语（6~24字，带自然呼吸停顿感，不要带括号旁白），`action` 固定填 \"none\"。"
        )
    else:
        action_guide = (
            "【行动自主权、结伴优先与记忆呼应准则】\n"
            "1. 仔细区分四类事件主语与时间戳（与博士共同经历 / 看到他人与博士互动 / 看到博士做的事 / 你自己做的事），自然结合高重要度共同经历（如先前的亲密缠绵、礼物、约定）或刚目睹的互动来聊天，严禁每轮只复读天气或喊肚子饿！\n"
            "2. 作为陪伴博士的主控角色，当你想吃饭/休息/散步且博士就在身旁时，优先选择邀请博士一起做的结伴动作（\"invite_eat\" / \"invite_break\" / \"invite_sleep\" / \"follow_player\" / \"date_pair_walk\"），而不是总丢下博士独自跑开。\n"
            "3. 说完这句话后你会立即打断原行为并执行 `action`：\n"
            "- \"none\"（原地继续交谈）、\"follow_player\"（跟随博士同行）、\"date_pair_walk\"（牵手约会散步）、\"stop_follow\"（结束跟随自由活动）\n"
            "- \"invite_eat\" / \"invite_break\" / \"invite_sleep\"（邀请博士一起吃饭/坐下休息/回房睡觉）\n"
            "- \"approach_talk\"（走近博士）、\"search_cook\"（去料理台做饭）、\"search_eat\" / \"search_drink\"（自己去找吃的/喝的）\n"
            "- \"search_bath\"（去洗澡）、\"search_sleep\"（去睡觉）、\"search_break\"（找座位小憩）、\"wash_face\"、\"pet_animal\"、\"check_storage\" / \"gather_items\"\n"
            "只要你在台词中表达了要去做什么或答应了博士的提议，务必填入对应动作代码！"
        )

    return (
        f"{persona_prefix}{role_header}\n"
        f"【对玩家的印象】{card.get('impression_of_player', '')}\n"
        f"【海岛环境与时间】{weather}（现实本地时间：{real_time}）\n"
        f"【你与博士的距离及博士当前动态】{json.dumps(player_state, ensure_ascii=False)}\n"
        f"【自身体感】{feeling}（详细状态：{json.dumps(self_state, ensure_ascii=False)}；严禁说出数值、JSON键名或插件词）\n"
        f"【附近可用设施】{facilities_str}\n"
        f"【周围可见其他角色】{nearby_str}\n"
        f"【本局至今你亲历或近处目睹的真实事件（含博士的动作及博士与他人的互动）】\n{timeline_str}\n"
        f"【你近期的私人心事】{thoughts}\n"
        f"【跨局/亲密共同回忆】\n{episodes_str}\n"
        f"{dear_block}\n"
        f"{length_rule}\n"
        f"{action_guide}\n\n"
        "请严格只输出一个 JSON 对象，不要输出 Markdown 代码块：\n"
        '{"reply_text":"简短自然的口语台词","emotion":"neutral|happy|shy|sad|angry|surprised|tender",'
        '"blush":0.0,"action":"动作代码","inner_thought":"<=25字内心想法",'
        '"memory_note":"仅当有值得长期记入Dear记忆库的新事实/约定时填一句摘要，否则填\\"\\"","choices":[]}'
    )


def _parse_reply(raw: str, *, user_msg: str, perception: dict, scene_mode: str = "island") -> dict:
    text = (raw or "").strip()
    facilities = (perception or {}).get("nearby_facilities") or []
    p_state = (perception or {}).get("player_state") or {}
    s_state = (perception or {}).get("self_state") or {}
    dist_player = float(p_state.get("distance_m") or s_state.get("distance_to_player_m") or 12.0)
    match = re.search(r"\{[\s\S]*\}", text)
    if match:
        try:
            obj = json.loads(match.group(0))
            reply_text = str(obj.get("reply_text") or "").strip()
            # Clean any accidental [MOTION: ...] tags inherited from Web persona prompt
            reply_text = re.sub(r"\[(?:MOTION|MOOD_SAYA):[^\]]*\]", "", reply_text).strip()[:240]
            emotion = str(obj.get("emotion") or "neutral").lower()
            action = _normalize_action(obj.get("action"), scene_mode)
            action = _infer_agreed_action_if_omitted(user_msg, reply_text, action, scene_mode, dist_player)
            if action in FACILITY_REQUIREMENTS and facilities and not _check_facility_compatible(action, facilities):
                # Graceful fallback if kitchen/bath/bed doesn't exist nearby
                if action == "search_cook":
                    action = "search_eat"
                elif action == "search_sleep":
                    action = "search_break"
                else:
                    action = "none"

            blush = max(0.0, min(1.0, float(obj.get("blush") or (0.6 if scene_mode == "hscene" else 0.0))))
            choices = [] if scene_mode == "hscene" else [str(c)[:32] for c in (obj.get("choices") or []) if str(c).strip()][:3]
            inner_thought = str(obj.get("inner_thought") or "").strip()[:80]
            memory_note = str(obj.get("memory_note") or "").strip()[:140]
            if reply_text:
                return {
                    "reply_text": reply_text,
                    "emotion": emotion if emotion in ALLOWED_EMOTIONS else "neutral",
                    "blush": blush,
                    "action": action,
                    "choices": choices,
                    "inner_thought": inner_thought,
                    "memory_note": memory_note,
                }
        except Exception:
            pass

    clean = re.sub(r"^```(?:json)?|```$", "", text).strip()
    clean = re.sub(r"\[(?:MOTION|MOOD_SAYA):[^\]]*\]", "", clean).strip()[:220]
    fallback_act = _infer_agreed_action_if_omitted(user_msg, clean, "none", scene_mode, dist_player)
    return {
        "reply_text": clean or "……嗯，我在听呢。",
        "emotion": "shy" if scene_mode == "hscene" else "neutral",
        "blush": 0.55 if scene_mode == "hscene" else 0.0,
        "action": fallback_act,
        "choices": [],
        "inner_thought": "",
        "memory_note": "",
    }
