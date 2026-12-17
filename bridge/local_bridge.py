"""Illusion Local Bridge Daemon v5.0 (AI-Syoujyo + HoneySelect 2 <-> DGX Spark Dear).

Listens strictly on 127.0.0.1:18765 so Unity 2018 (.NET 4.x) plugins communicate
over fast, zero-TLS local HTTP JSON + WAV endpoints while this daemon handles:
- Zero-manual-step headless auto-start (`pythonw.exe` safe logging + singleton hot-upgrade)
- Tailscale HTTPS communication with DGX Spark (`--noproxy` safe for `.ts.net`)
- Windows 16kHz mono PCM16 Push-to-Talk microphone capture -> Spark `:18103` ASR
- Spark `:18104` Qwen3-TTS 24kHz s16le PCM -> standard WAV cache for `VoiceCoordinator`
- Live in-game character card soul binding (`POST /souls/bind_main`) + cross-game resolution
- Relationship-gated bidirectional dialogue -> action inference (co-interactions + consensual romance)
- Landmark & indoor/outdoor shelter awareness + short-term promise tracking (zero-Spark-redeploy compatible!)
- Four-category timestamped event memory ledger with dynamic salience & anti-repetition tracking
- Physiological sensory-adaptation cooldowns (eliminating repetitive hunger/status complaining)
- Durable offline episode outbox (`data/outbox/*.json`) for HoneySelect 2 & AI-Syoujyo
"""

from __future__ import annotations

import argparse
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import math
import os
from pathlib import Path
import re
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
import wave

from mic_recorder import WinMMRecorder

BRIDGE_VERSION = "5.2.0"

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
    "invite_sleep": "床铺卧榻",
    "wash_face": "洗手洗漱台",
    "pet_animal": "小动物活动点",
    "check_storage": "储物箱",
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

REFUSAL_RE = re.compile(
    r"不想(?!拒绝)|(?<!要)不要(?!紧|客气)|先不|待会再|等会再|改天|太累|没空|(?<!怎么)(?<!没法)(?<!无法)(?<!不想)(?<!不会)拒绝|算了|不用了|还太早|不太好吧"
)
PAST_QUERY_RE = re.compile(r"刚才|刚刚|之前|上次|记得|昨天|前天|亲密|缠绵|舒服|礼物|牵手|约会|约定|答应|做了什么|发生")
HUNGER_TALK_RE = re.compile(r"饿|肚子|吃饭|吃点|填饱|食物")
TIRED_TALK_RE = re.compile(r"好累|疲倦|犯困|想睡")
BATH_TALK_RE = re.compile(r"出汗|洗澡|沐浴|泡澡|黏糊")
DEFERRED_PROMISE_RE = re.compile(
    r"(?:等我?忙完|忙完之?后|钓完鱼|做完饭|盖完房|待会儿?|一会儿?|晚一?点)[^，。！？]{0,10}"
    r"(?:一起|陪你|陪我|再去|去吃|吃饭|散步|走走|休息|泡澡|洗澡|睡觉|去海边)"
)
INTIMATE_REQUEST_RE = re.compile(r"亲热|想要你|抱紧你亲|做爱|羞羞的事|深入亲近|回床上亲热|交合|缠绵一下")

CATEGORY_DISPLAY = {
    "SHARED": "与博士共同经历",
    "OTHERS": "看到他人互动",
    "PLAYER": "看到博士做的事",
    "SELF": "你自己做的事",
    "GLOBAL": "海岛环境",
}

CATEGORY_BASE_HALF_LIFE_MIN = {
    "SHARED": 180.0,
    "OTHERS": 75.0,
    "PLAYER": 25.0,
    "SELF": 30.0,
    "GLOBAL": 8.0,
}


def atomic_write_json(path: Path, payload: dict | list) -> None:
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


def check_facility_compatible(action: str, nearby_facilities: list) -> bool:
    req = FACILITY_REQUIREMENTS.get(action)
    if not req:
        return True
    if not nearby_facilities:
        return True
    joined = " ".join(str(x) for x in nearby_facilities)
    return req in joined


def degrade_missing_facility_action(action: str, nearby_facilities: list, dist_player: float) -> str:
    if check_facility_compatible(action, nearby_facilities):
        return action
    # In v5.1+, C# `FindBestAgentActionPoint` / `FindBestPlayerDateActionPoint` / `ExecuteDirectEatIntent`
    # searches the entire loaded NavMesh chunk across arbitrary distances and has safe stand-eat / chair
    # fallbacks, so only degrade `search_cook` when genuinely out in the wild with no stove in 135m!
    if action == "search_cook":
        return "invite_eat" if dist_player <= 18.0 else "search_eat"
    return action


def enforce_relationship_plausibility(
    action: str,
    is_main_saya: bool,
    self_state: dict | None,
    is_autonomous: bool = False,
) -> str:
    """Gates intimate or lovers-only actions against actual relationship stage (`phase` & `favor`)
    so newly met NPC girls (`phase == 0`) behave with believable boundaries while bound Saya or
    high-affection lovers (`phase >= 2` / `favor >= 50`) unlock full romantic co-interactions!
    """
    if action in ("none", ""):
        return "none"
    st = self_state or {}
    phase = int(st.get("phase") or 0)
    favor = int(st.get("favor") or 0)
    is_intimate_partner = is_main_saya or phase >= 2 or favor >= 50

    if action == "invite_h":
        # Never allow autonomous background roam to trigger H unsolicited; require dialogue consent + relationship!
        if is_autonomous or not is_intimate_partner:
            return "none"
        return "invite_h"

    if not is_intimate_partner and phase == 0 and favor < 45:
        if action == "invite_sleep":
            return "search_sleep"
        if action == "date_pair_walk":
            return "follow_player"
    return action


def infer_action_from_turn(
    user_msg: str,
    reply_text: str,
    current_action: str,
    perception: dict | None,
    scene_mode: str = "island",
    is_main_saya: bool = False,
) -> str:
    """Bidirectional dialogue-to-action inference (v5.0):
    1. Preserves & co-interaction-upgrades valid LLM actions (e.g. upgrading solo `search_eat` to
       `invite_eat` if she explicitly invited Doctor in `reply_text` while nearby).
    2. Rescues `action="none"` BOTH when the player asked for an action AND when the character
       herself declared what she wants/plans to do in `reply_text`, with relationship-stage gating!
    """
    if scene_mode == "hscene":
        return "none"

    act = ACTION_ALIASES.get(str(current_action or "none").strip().lower(), str(current_action or "none").strip().lower())
    if act not in ALLOWED_ACTIONS:
        act = "none"

    perc = perception or {}
    facilities = perc.get("nearby_facilities") or []
    p_state = perc.get("player_state") or {}
    s_state = perc.get("self_state") or {}
    dist_player = float(p_state.get("distance_m") or s_state.get("distance_to_player_m") or 12.0)
    in_ongoing_event = bool(p_state.get("in_ongoing_event", False) or s_state.get("busy_in_transaction", False))

    r = (reply_text or "").strip()
    u = "" if (user_msg or "").startswith("[PROACTIVE") else (user_msg or "").strip()

    # Do not trigger immediate movement if this turn is explicitly a deferred "after I finish X" promise!
    if u and DEFERRED_PROMISE_RE.search(u) and act != "stop_follow":
        return "none"

    # Single-Transaction Guard (v5.2): while an active co-interaction (Follow / DateEat / DateBreak /
    # DateSleep / pending invite) is ALREADY underway, suppress non-explicit LLM actions unless the
    # player explicitly asked to cancel/stop or switch!
    if in_ongoing_event:
        if u and any(k in u for k in ("别跟", "不用跟", "自己去玩", "自由活动", "解散", "不用陪", "停下", "先不去了", "取消")):
            return "stop_follow"
        if not u or not any(
            k in u for k in ("一起", "陪我", "跟我", "牵手", "去吃", "去做饭", "去洗澡", "去睡", "去休息", "亲热", "换个地方")
        ):
            return "none"

    # Co-interaction upgrade & misrouted `gather_items` rescue when model talked about eating!
    if act != "none":
        if act == "gather_items" and not REFUSAL_RE.search(r) and re.search(r"饿|吃饭|吃点|填饱肚子|吃东西|尝尝", r):
            act = "invite_eat" if (dist_player <= 20.0 and any(k in r for k in ("一起", "陪我", "我们", "一块"))) else "search_eat"
        if dist_player <= 20.0 and any(k in r for k in ("一起", "陪我", "我们去", "一块", "我们一起")):
            if act == "search_eat":
                act = "invite_eat"
            elif act == "search_break":
                act = "invite_break"
            elif act == "search_sleep":
                act = "invite_sleep"
        act = enforce_relationship_plausibility(act, is_main_saya, s_state, is_autonomous=False)
        return degrade_missing_facility_action(act, facilities, dist_player)

    if not r or REFUSAL_RE.search(r):
        return "none"

    inferred = "none"

    # A. Player explicit request + girl warm agreement
    if u:
        if any(k in u for k in ("别跟", "不用跟", "自己去玩", "自由活动", "解散", "不用陪")):
            inferred = "stop_follow"
        elif dist_player <= 16.0 and INTIMATE_REQUEST_RE.search(u):
            inferred = "invite_h"
        elif any(k in u for k in ("牵手", "约会散步", "十指相扣")):
            inferred = "date_pair_walk"
        elif any(k in u for k in ("跟我走", "跟我来", "跟着我", "陪我走", "一起走", "带我去", "跟上")):
            inferred = "follow_player"
        elif any(k in u for k in ("陪我吃", "一起吃饭", "一块吃", "一起去吃")):
            inferred = "invite_eat"
        elif any(k in u for k in ("陪我睡", "一起睡", "回房睡", "一起休息")):
            inferred = "invite_sleep"
        elif any(k in u for k in ("陪我坐", "坐会儿", "一起歇")):
            inferred = "invite_break"
        elif any(k in u for k in ("去做饭", "做顿饭", "下厨", "做点吃的", "去料理")):
            inferred = "search_cook"
        elif any(k in u for k in ("去吃饭", "找点吃的", "去吃东西", "去吃吧")):
            inferred = "search_eat"
        elif any(k in u for k in ("去喝水", "喝点东西", "喝杯")):
            inferred = "search_drink"
        elif any(k in u for k in ("去洗澡", "洗个澡", "泡个澡", "去沐浴")):
            inferred = "search_bath"
        elif any(k in u for k in ("去睡觉", "睡一觉", "上床休息")):
            inferred = "search_sleep"
        elif any(k in u for k in ("去休息", "歇会儿", "坐下歇")):
            inferred = "search_break"
        elif any(k in u for k in ("摸摸猫", "逗猫", "找小动物")):
            inferred = "pet_animal"

    # B. Character's OWN declared intention in `reply_text` (flexible natural Chinese phrasing!)
    if inferred == "none":
        co_near = dist_player <= 20.0
        if re.search(r"(?:一起|陪我|一块|我们)[^，。！？]{0,6}(?:去吃|吃饭|吃点|尝尝)", r):
            inferred = "invite_eat" if co_near else "search_eat"
        elif re.search(r"(?:一起|陪我|我们)[^，。！？]{0,6}(?:去坐|坐下|避雨|避避雨|歇会|歇一会|休息)", r) or "去那边坐" in r:
            inferred = "invite_break" if co_near else "search_break"
        elif re.search(r"(?:一起|陪我|我们)[^，。！？]{0,6}(?:回屋睡|回房睡|去睡|上床休息|回屋休息|回房休息)", r):
            inferred = "invite_sleep" if co_near else "search_sleep"
        elif re.search(r"牵(?:着你的)?手[^，。！？]{0,6}(?:走|散步|逛)", r):
            inferred = "date_pair_walk" if co_near else "none"
        elif re.search(r"(?:跟你|跟着你|陪你)[^，。！？]{0,5}(?:一起)?(?:走|去|逛|转)", r):
            inferred = "follow_player" if co_near else "approach_talk"
        elif re.search(r"(?:我去|先去|想去|给你|准备去|该去)[^，。！？]{0,6}(?:做饭|下厨|料理台|做点吃的|做顿饭)", r):
            inferred = "search_cook"
        elif (
            re.search(r"(?:我去|先去|想去|去找|准备去|该去|现在去)[^，。！？]{0,6}(?:吃饭|吃点|找点吃|吃的|填饱肚子|吃东西|用餐)", r)
            or re.search(r"(?:肚子饿|好饿|有点饿)[^。！？]{0,14}(?:想吃饭|想吃点|去吃|找吃的|吃东西|填饱肚子)", r)
            or re.search(r"(?:想吃饭|想吃点东西|去填饱肚子)(?:了|啦|呢|吧)?", r)
        ):
            inferred = "invite_eat" if (co_near and any(k in r for k in ("一起", "陪我", "我们", "一块"))) else "search_eat"
        elif re.search(r"(?:我去|先去|想去|去找|准备去)[^，。！？]{0,5}(?:喝口水|喝点水|喝水|找点喝|喝杯)", r) or "想喝水" in r:
            inferred = "search_drink"
        elif re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:洗个?澡|冲个?澡|泡个?澡|沐浴)", r):
            inferred = "search_bath"
        elif re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:睡一?觉|睡一?会儿?|上床睡|床上躺)", r):
            inferred = "search_sleep"
        elif re.search(r"(?:我去|先去|想去|找个?地方)[^，。！？]{0,5}(?:坐一?会儿?|歇一?会儿?|坐下歇)", r):
            inferred = "invite_break" if (co_near and "一起" in r) else "search_break"
        elif re.search(r"(?:我去|先去|想去)[^，。！？]{0,5}(?:摸摸|逗逗|找)[^，。！？]{0,4}(?:猫|小动物)", r):
            inferred = "pet_animal"

    if inferred == "none":
        return "none"
    inferred = enforce_relationship_plausibility(inferred, is_main_saya, s_state, is_autonomous=False)
    return degrade_missing_facility_action(inferred, facilities, dist_player)


class DynamicEventMemoryLedger:
    """Persists 4-category timestamped island & cross-game events (`SHARED`, `OTHERS`, `PLAYER`, `SELF`)
    with dynamic salience decay and anti-repetition mention tracking on Windows (`data/island_event_ledger.json`).
    Ensures that even without redeploying DGX Spark, Spark's `/chat` prompt receives clearly attributed,
    timestamped, salience-ranked events and stops repeating current weather/hunger!
    """

    def __init__(self, path: Path) -> None:
        self.path = path
        self.lock = threading.RLock()
        self.records: dict[str, dict] = self._load()
        self.topic_cooldowns: dict[str, float] = {}  # e.g. {"hunger": ts, "tired": ts, "bath": ts}
        self.active_promises: dict[str, dict] = {}  # girl_cf -> {"summary": str, "action": str, "expires": ts}

    def _load(self) -> dict[str, dict]:
        if not self.path.is_file():
            return {}
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8"))
            return raw if isinstance(raw, dict) else {}
        except Exception:
            return {}

    def _save(self) -> None:
        if len(self.records) > 120:
            ordered = sorted(
                self.records.items(),
                key=lambda kv: (float(kv[1].get("base_importance", 0.5)), float(kv[1].get("unix_ts", 0))),
            )
            for k, _ in ordered[:-96]:
                self.records.pop(k, None)
        atomic_write_json(self.path, self.records)

    def ingest_structured_events(self, girl_name: str, structured: list) -> None:
        if not structured or not isinstance(structured, list):
            return
        changed = False
        now = time.time()
        with self.lock:
            for item in structured:
                if not isinstance(item, dict):
                    continue
                ev_id = str(item.get("id") or "").strip()
                text = str(item.get("text") or "").strip()
                if not ev_id or not text:
                    continue
                cat = str(item.get("category") or "SELF").upper()
                if cat not in CATEGORY_DISPLAY:
                    cat = "SELF"
                existing = self.records.get(ev_id)
                c_sharp_mentions = int(item.get("mentioned") or 0)
                if existing is None:
                    base_imp = 0.94 if ("亲密" in text or "礼物" in text or "心愿" in text) else (
                        0.86 if cat in ("SHARED", "OTHERS") else (0.66 if cat in ("PLAYER", "SELF") else 0.25)
                    )
                    self.records[ev_id] = {
                        "id": ev_id,
                        "girl": girl_name,
                        "category": cat,
                        "unix_ts": float(item.get("unix_ts") or now),
                        "game_time": str(item.get("game_time") or ""),
                        "base_importance": base_imp,
                        "half_life_min": CATEGORY_BASE_HALF_LIFE_MIN.get(cat, 30.0),
                        "mentioned": c_sharp_mentions,
                        "text": text,
                    }
                    changed = True
                elif c_sharp_mentions > int(existing.get("mentioned") or 0):
                    existing["mentioned"] = c_sharp_mentions
                    changed = True
            if changed:
                self._save()

    def ingest_episode_milestone(self, girl_name: str, ep: dict) -> None:
        ep_id = "ep_" + str(ep.get("episode_id") or uuid.uuid4().hex[:10])
        summary = str(ep.get("summary") or ep.get("romantic_summary") or "").strip()
        if not summary:
            return
        with self.lock:
            if ep_id not in self.records:
                self.records[ep_id] = {
                    "id": ep_id,
                    "girl": girl_name,
                    "category": "SHARED",
                    "unix_ts": time.time(),
                    "game_time": time.strftime("%m-%d %H:%M"),
                    "base_importance": 0.98,
                    "half_life_min": 240.0,
                    "mentioned": 0,
                    "text": f"你与博士的重要亲密回忆：{summary}",
                }
                self._save()

    def is_feeling_on_cooldown(self, kind: str, cooldown_sec: float = 600.0) -> bool:
        with self.lock:
            last = self.topic_cooldowns.get(kind, 0.0)
            return (time.time() - last) < cooldown_sec

    def track_turn_promises(self, girl_name: str, user_text: str, reply_text: str, executed_action: str) -> None:
        key = (girl_name or "saya").casefold()
        u = (user_text or "").strip()
        r = (reply_text or "").strip()
        now = time.time()
        with self.lock:
            # Clear fulfilled promise if the corresponding co-action just fired!
            cur = self.active_promises.get(key)
            if cur and (
                now >= float(cur.get("expires") or 0)
                or (executed_action != "none" and executed_action == cur.get("target_action"))
            ):
                self.active_promises.pop(key, None)

            if u and not u.startswith("[PROACTIVE") and not REFUSAL_RE.search(r):
                if DEFERRED_PROMISE_RE.search(u) or DEFERRED_PROMISE_RE.search(r):
                    combined = f"{u} {r}"
                    target_act = (
                        "invite_eat" if any(k in combined for k in ("吃", "饭", "料理"))
                        else "date_pair_walk" if any(k in combined for k in ("牵手", "海边", "散步", "走走"))
                        else "invite_sleep" if any(k in combined for k in ("睡", "回房"))
                        else "invite_break"
                    )
                    self.active_promises[key] = {
                        "summary": f"刚才与博士约定好：「{u[:34]}」（她也欣然答应了）",
                        "target_action": target_act,
                        "created": now,
                        "expires": now + 2100.0,  # 35 min TTL
                    }

    def observe_reply_for_anti_repetition(self, girl_name: str, reply_text: str) -> None:
        text = (reply_text or "").strip()
        if not text:
            return
        now = time.time()
        changed = False
        with self.lock:
            if HUNGER_TALK_RE.search(text):
                self.topic_cooldowns["hunger"] = now
            if TIRED_TALK_RE.search(text):
                self.topic_cooldowns["tired"] = now
            if BATH_TALK_RE.search(text):
                self.topic_cooldowns["bath"] = now

            tokens = [
                kw for kw in ("亲密", "缠绵", "高潮", "礼物", "心愿", "牵手", "约会", "钓鱼", "料理", "做饭", "洗澡", "小猫")
                if kw in text
            ]
            for rec in self.records.values():
                if girl_name and rec.get("girl") and rec["girl"].casefold() != girl_name.casefold():
                    continue
                if (now - float(rec.get("unix_ts") or now)) < 4.0:
                    continue
                r_txt = str(rec.get("text") or "")
                # Check shared keywords or witnessed NPC names
                hit = any(tok in r_txt for tok in tokens)
                if not hit:
                    for m in re.findall(r"「([^」]{2,16})」", r_txt):
                        if m.casefold() != (girl_name or "").casefold() and m in text:
                            hit = True
                            break
                if hit:
                    rec["mentioned"] = int(rec.get("mentioned") or 0) + 1
                    changed = True
            if changed:
                self._save()

    def build_enriched_session_events(self, girl_name: str, raw_session_events: list, user_query: str) -> list[str]:
        """Combines C# live `session_events` with persisted high-salience 4-category milestones
        (e.g. earlier H-scenes, gifts, witnessed Doctor+NPC events) and appends a crisp topic-focus
        rule so Spark's LLM naturally references past milestones without repeating present hunger/weather!
        """
        now = time.time()
        asking_past = bool(PAST_QUERY_RE.search(user_query or ""))

        persisted_lines: list[tuple[float, str]] = []
        with self.lock:
            for rec in self.records.values():
                if girl_name and rec.get("girl") and rec["girl"].casefold() != girl_name.casefold():
                    continue
                age_min = max(0.0, (now - float(rec.get("unix_ts") or now)) / 60.0)
                if age_min > 720.0:  # older than 12 hours handled by Dear KB
                    continue
                half_life = max(4.0, float(rec.get("half_life_min") or 30.0))
                base_imp = float(rec.get("base_importance") or 0.5)
                mentions = int(rec.get("mentioned") or 0)
                decay = math.pow(0.5, age_min / half_life)
                mention_factor = 1.15 if mentions == 0 else (0.45 if mentions == 1 else 0.25)
                q_boost = 0.35 if (asking_past and rec.get("category") == "SHARED") else 0.0
                salience = base_imp * decay * mention_factor + q_boost
                if salience < 0.32 and not asking_past:
                    continue

                cat = str(rec.get("category") or "SELF")
                cat_label = CATEGORY_DISPLAY.get(cat, "海岛记忆")
                rel = "刚刚" if age_min < 1.0 else (
                    f"{int(round(age_min))}分钟前" if age_min < 60.0 else f"{age_min / 60.0:.1f}小时前"
                )
                gtime = str(rec.get("game_time") or "").strip()
                stamp = f"{gtime}·{rel}" if gtime else rel
                badge = "｜★高重要度·可自然提起" if (salience >= 0.78 and mentions == 0) else (
                    "｜已聊过勿重复刷屏" if mentions > 0 else ""
                )
                line = f"[{cat_label}｜{stamp}{badge}] {rec.get('text')}"
                persisted_lines.append((salience, line))

        persisted_lines.sort(key=lambda x: x[0], reverse=True)

        merged: list[str] = []
        seen_snippets: set[str] = set()

        # First inject top 4 persisted high-salience milestones (e.g. earlier H-scenes / gifts / witnessed events)
        for _, p_line in persisted_lines[:4]:
            key_snip = re.sub(r"^\[[^\]]+\]\s*", "", p_line)[:26]
            if key_snip not in seen_snippets:
                seen_snippets.add(key_snip)
                merged.append(p_line)

        # Next append live C# 4-category timeline items
        directive_lines: list[str] = []
        for raw in (raw_session_events or [])[-12:]:
            s = str(raw or "").strip()
            if not s:
                continue
            if s.startswith("【★"):
                directive_lines.append(s)
                continue
            key_snip = re.sub(r"^\[[^\]]+\]\s*", "", s)[:26]
            if key_snip not in seen_snippets:
                seen_snippets.add(key_snip)
                merged.append(s)

        merged = merged[-10:]
        with self.lock:
            prom = self.active_promises.get((girl_name or "saya").casefold())
            if prom and now < float(prom.get("expires") or 0):
                age_m = max(1, int(round((now - float(prom.get("created") or now)) / 60.0)))
                merged.append(f"【★待兑现的近期约定（{age_m}分钟前）】{prom['summary']}")
        merged.extend(directive_lines[:1])
        merged.append(
            "【对话自然度与记忆运用准则】请明确区分上方四类事件主语（你自己做的事 / 看到博士做的事 / 看到他人与博士互动 / 与博士共同经历）及时间远近；"
            "优先自然呼应高重要度共同经历（如先前的亲密缠绵、礼物、待兑现约定）或刚目睹的互动，严禁每轮只机械复读当前天气或喊肚子饿！"
        )
        return merged[-12:]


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
        self.event_ledger = DynamicEventMemoryLedger(DATA_DIR / "island_event_ledger.json")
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
                "bridge_version": BRIDGE_VERSION,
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

        for p in payload.get("participants") or []:
            if isinstance(p, dict) and p.get("display_name"):
                self.event_ledger.ingest_episode_milestone(str(p["display_name"]), payload)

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

    def _sanitize_perception_for_spark_chat(self, girl_name: str, raw_perception: dict, user_query: str) -> dict:
        """Prepares `perception` before sending to Spark `/chat` so even an already-running
        Spark v3.0 server receives:
        1. De-obsessed physiological state (removing raw `hunger`/`stamina` integers when normal or
           on sensory-adaptation cooldown so the LLM stops complaining about hunger every turn).
        2. Salience-ranked 4-category timestamped `session_events` including persisted shared milestones.
        """
        perc = dict(raw_perception or {})
        self.event_ledger.ingest_structured_events(girl_name, perc.get("structured_events") or [])

        # Strip raw physiological integers from chat `self_state` unless genuinely critical & not on cooldown
        s_state = dict(perc.get("self_state") or {})
        for noisy_key in ("hunger", "stamina", "dirty", "tiredness", "temperature", "motivation", "immoral"):
            s_state.pop(noisy_key, None)

        feeling = str(perc.get("self_feeling") or "状态舒适自然")
        if self.event_ledger.is_feeling_on_cooldown("hunger") and HUNGER_TALK_RE.search(feeling):
            feeling = "身体状态平稳，注意力放在与博士的互动交流上"
            s_state["body_condition"] = feeling

        location_desc = str(perc.get("location_desc") or "").strip()
        if location_desc:
            s_state["current_location"] = location_desc
            w_desc = str(perc.get("weather_desc") or "").strip()
            if location_desc not in w_desc:
                perc["weather_desc"] = f"所在场所：{location_desc}｜{w_desc}" if w_desc else f"所在场所：{location_desc}"

        perc["self_feeling"] = feeling
        perc["self_state"] = s_state

        perc["session_events"] = self.event_ledger.build_enriched_session_events(
            girl_name,
            perc.get("session_events") or [],
            user_query,
        )
        perc.pop("structured_events", None)
        return perc

    # -- Perception & Discrete Events -----------------------------------------
    def record_perception(self, snapshot: dict) -> dict:
        with self.lock:
            self.latest_perception = snapshot
            queued = list(self.pending_commands)
            self.pending_commands.clear()

        if isinstance(snapshot, dict):
            focus_name = str(snapshot.get("active_focus_girl") or self.get_main_saya_name())
            self.event_ledger.ingest_structured_events(focus_name, snapshot.get("structured_events") or [])

        p_state = (snapshot.get("player_state") or {}) if isinstance(snapshot, dict) else {}
        s_state = (snapshot.get("self_state") or {}) if isinstance(snapshot, dict) else {}
        dist_player = float(p_state.get("distance_m") or 99.0)
        player_busy = bool(p_state.get("is_busy_focused", False))
        in_ongoing_event = bool(p_state.get("in_ongoing_event", False) or s_state.get("busy_in_transaction", False))
        facilities = (snapshot.get("nearby_facilities") or []) if isinstance(snapshot, dict) else []
        unanswered_cnt = 0

        if isinstance(snapshot, dict) and isinstance(snapshot.get("autonomous_candidate"), dict):
            cand = snapshot["autonomous_candidate"]
            cand["soul"] = self.resolve_soul(cand, allow_auto_register=True)
            unanswered_cnt = int(cand.get("unanswered_proactive_count") or 0)
            # Enforce hunger cooldown on autonomous candidate too so Spark v3.0 doesn't spam hunger lines
            if self.event_ledger.is_feeling_on_cooldown("hunger", 480.0):
                cs = dict(cand.get("self_state") or {})
                cs["hunger"] = max(75, int(cs.get("hunger") or 75))
                cand["self_state"] = cs

        if self.check_spark_health():
            try:
                status, _, resp_bytes = self.spark_request("POST", "perception", body=snapshot, timeout=8.0)
                if status == 200 and resp_bytes:
                    remote = json.loads(resp_bytes.decode("utf-8"))
                    main_name = self.get_main_saya_name()
                    listen_port = int(self.config.get("listen_port", 18765))
                    for cmd in remote.get("commands") or []:
                        if not self._is_valid_command(cmd):
                            continue
                        act = str(cmd.get("action") or "none")
                        say_txt = str(cmd.get("say") or "").strip()

                        # Suppress repetitive hunger nagging in ambient autonomous speech
                        if say_txt and HUNGER_TALK_RE.search(say_txt) and self.event_ledger.is_feeling_on_cooldown("hunger", 480.0):
                            say_txt = ""
                            cmd["say"] = ""

                        # Never emit a background action while an ongoing co-event or transaction is active!
                        if in_ongoing_event:
                            act = "none"
                            cmd["action"] = "none"
                            if say_txt:
                                say_txt = ""
                                cmd["say"] = ""

                        # Co-Interaction Game Design Upgrade: if Doctor is nearby (<=16m) & idle, prefer inviting Doctor!
                        if dist_player <= 16.0 and not player_busy and not in_ongoing_event and unanswered_cnt == 0:
                            if act == "search_eat" and check_facility_compatible("invite_eat", facilities):
                                act = "invite_eat"
                                cmd["action"] = act
                            elif act == "search_break" and check_facility_compatible("invite_break", facilities):
                                act = "invite_break"
                                cmd["action"] = act

                        if say_txt:
                            self.event_ledger.observe_reply_for_anti_repetition(str(cmd.get("speaker_name") or main_name), say_txt)

                        is_saya_cmd = cmd.get("persona_id") == "saya" or (
                            str(cmd.get("speaker_name") or "").casefold() == main_name.casefold()
                        )
                        act = enforce_relationship_plausibility(
                            act,
                            bool(is_saya_cmd),
                            (snapshot.get("self_state") if isinstance(snapshot, dict) else None),
                            is_autonomous=True,
                        )
                        cmd["action"] = act
                        if say_txt and is_saya_cmd and self.config.get("enable_tts_for_main_saya", True):
                            aid = self._try_synthesize_tts(say_txt, str(cmd.get("emotion") or "neutral"))
                            if aid:
                                cmd["audio_url"] = f"http://127.0.0.1:{listen_port}/audio/{aid}.wav"
                        if act != "none" or say_txt or cmd.get("switch_focus_to"):
                            queued.append(cmd)
                            break  # Single-transaction cap: never dispatch multiple commands in one perception cycle!
                return {"ok": True, "commands": queued[:1]}
            except Exception:
                pass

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
                if len(notes) >= 5:
                    break
        return notes

    def handle_chat(self, req: dict) -> dict:
        girl = req.get("girl") or {}
        soul = self.resolve_soul(girl, allow_auto_register=True)
        user_text = str(req.get("message") or "").strip()
        scene_mode = str(req.get("scene_mode") or "island")
        if not user_text:
            return {"ok": False, "error": "empty_message"}

        raw_perception = req.get("perception") or self.latest_perception
        sanitized_perception = self._sanitize_perception_for_spark_chat(
            soul["display_name"], raw_perception, user_text
        )
        memories = self._recent_memories_for(soul["persona_id"])
        enriched = {
            "soul": soul,
            "message": user_text,
            "scene_mode": scene_mode,
            "h_context": str(req.get("h_context") or ""),
            "perception": sanitized_perception,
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
            result = self._local_fallback_reply(soul, user_text, sanitized_perception, memories, scene_mode)

        reply_text = str(result.get("reply_text") or "").strip()[:260]
        emotion = str(result.get("emotion") or "neutral").lower()
        if emotion not in ALLOWED_EMOTIONS:
            emotion = "neutral"

        raw_action = "none" if scene_mode == "hscene" else str(result.get("action") or "none").lower()
        action = infer_action_from_turn(
            user_text,
            reply_text,
            raw_action,
            sanitized_perception,
            scene_mode,
            is_main_saya=bool(soul.get("is_main_saya")),
        )

        # Record topics, promises & events referenced in this reply for anti-repetition & follow-through!
        self.event_ledger.observe_reply_for_anti_repetition(soul["display_name"], reply_text)
        self.event_ledger.track_turn_promises(soul["display_name"], user_text, reply_text, action)

        blush = max(
            0.0,
            min(
                1.0,
                float(result.get("blush") or (0.55 if scene_mode == "hscene" or emotion in ("shy", "tender") else 0.0)),
            ),
        )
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
        session_events = [
            str(x) for x in ((perception or {}).get("session_events") or [])
            if not str(x).startswith("【对话自然度")
        ]

        if user_text.startswith("[PROACTIVE:"):
            if "witnessed_" in user_text:
                return {"reply_text": "刚才在那边……我可都看见你和别的女孩子互动了哦？", "emotion": "shy", "blush": 0.35, "action": "none"}
            if "self_finished_cooking" in user_text:
                return {"reply_text": "我刚在厨房做完点吃的，要不要一起去尝尝呀？", "emotion": "happy", "blush": 0.15, "action": "invite_eat"}
            if "shared_afterglow" in user_text:
                return {"reply_text": "一看到你就会想起刚才亲近的时候……还有点害羞呢。", "emotion": "shy", "blush": 0.5, "action": "none"}
            if "real_late_night" in user_text:
                return {"reply_text": "已经很晚啦，别熬太久哦，我随时陪着你。", "emotion": "tender", "blush": 0.15, "action": "none"}
            if "weather_change" in user_text:
                return {"reply_text": "呀，突然下雨了！我们一起去屋檐下坐会儿避避雨吧~", "emotion": "surprised", "blush": 0.1, "action": "invite_break"}
            if "observed_player_action" in user_text:
                return {"reply_text": "刚看你在旁边忙活完啦，接下来想一起去哪转转？", "emotion": "happy", "blush": 0.15, "action": "none"}
            return {"reply_text": "正好看到你过来啦，接下来想让我陪你做什么呀？", "emotion": "happy", "blush": 0.15, "action": "none"}

        if any(k in user_text for k in ("牵手", "约会散步")):
            return {
                "reply_text": "好呀，那就牵着你的手一起慢慢散步吧~（离线回退模式）",
                "emotion": "shy",
                "blush": 0.35,
                "action": "date_pair_walk",
            }
        if any(k in user_text for k in ("跟我走", "跟我来", "跟着我", "一起来", "一起走", "follow")):
            return {
                "reply_text": "嗯！我跟在你身边一起走~（离线回退模式）",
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
                "reply_text": "好呀，我去料理台给你做点好吃的~（离线回退模式）",
                "emotion": "happy",
                "blush": 0.1,
                "action": "search_cook",
            }
        if any(k in user_text for k in ("吃饭", "去吃点")):
            return {
                "reply_text": "好呀，那我们一起去吃点东西吧~（离线回退模式）",
                "emotion": "happy",
                "blush": 0.1,
                "action": "invite_eat",
            }
        if any(k in user_text for k in ("洗澡", "沐浴")):
            return {
                "reply_text": "好，我去冲个澡清爽一下再来找你~（离线回退模式）",
                "emotion": "shy",
                "blush": 0.25,
                "action": "search_bath",
            }
        if any(k in user_text for k in ("睡觉", "睡一觉")):
            return {
                "reply_text": "好呀，那去床上好好睡一觉，晚安~（离线回退模式）",
                "emotion": "tender",
                "blush": 0.15,
                "action": "search_sleep",
            }
        if any(k in user_text for k in ("休息", "坐会儿")):
            return {
                "reply_text": "好呀，我们去那边坐下歇一会儿吧。（离线回退模式）",
                "emotion": "tender",
                "blush": 0.1,
                "action": "invite_break",
            }
        if any(k in user_text for k in ("自由活动", "不用跟", "别跟", "去忙吧")):
            return {
                "reply_text": "好嘞，那我在附近自由转转，有事随时叫我！",
                "emotion": "neutral",
                "blush": 0.0,
                "action": "stop_follow",
            }
        if INTIMATE_REQUEST_RE.search(user_text) and (
            soul.get("is_main_saya") or int(((perception or {}).get("self_state") or {}).get("phase") or 0) >= 2
        ):
            return {
                "reply_text": "唔……你都这么直接说了，我怎么拒绝得了嘛……过来吧。（离线回退模式）",
                "emotion": "shy",
                "blush": 0.78,
                "action": "invite_h",
            }
        if memories and PAST_QUERY_RE.search(user_text):
            return {
                "reply_text": f"我当然记得呀……{memories[0]}，现在想起来心里还是暖暖的。（离线回退模式）",
                "emotion": "shy",
                "blush": 0.55,
                "action": "none",
            }
        if session_events and PAST_QUERY_RE.search(user_text):
            recent = "；".join(str(x) for x in session_events[-2:])
            return {
                "reply_text": f"我记得呢：{recent}。（离线回退模式）",
                "emotion": "happy",
                "blush": 0.15,
                "action": "none",
            }
        return {
            "reply_text": f"（{name}温柔地看着你，当前为离线回退模式）听到你说「{user_text[:36]}」啦，想一起在{weather[:6]}的海岛做点什么吗？",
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
            if path == "/admin/shutdown":
                if self.client_address[0] not in ("127.0.0.1", "::1"):
                    self._send_json(403, {"ok": False, "error": "loopback_only"})
                    return
                self._send_json(200, {"ok": True, "shutting_down": True})
                threading.Thread(target=self.server.shutdown, daemon=True).start()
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


class _SafeLogSink:
    """Headless-safe stream wrapper so `pythonw.exe` (where `sys.stdout` is `None`)
    never throws `AttributeError` on `print(..., flush=True)` and persists logs to disk."""

    def __init__(self, log_path: Path, mirror=None) -> None:
        self.log_path = log_path
        self.mirror = mirror
        self.lock = threading.Lock()
        self.log_path.parent.mkdir(parents=True, exist_ok=True)
        if self.log_path.is_file() and self.log_path.stat().st_size > 1_500_000:
            try:
                tail = self.log_path.read_bytes()[-500_000:]
                self.log_path.write_bytes(tail)
            except Exception:
                pass

    def write(self, data: str) -> int:
        if not data:
            return 0
        with self.lock:
            try:
                with self.log_path.open("a", encoding="utf-8") as fh:
                    fh.write(data)
            except Exception:
                pass
            if self.mirror is not None:
                try:
                    self.mirror.write(data)
                except Exception:
                    pass
        return len(data)

    def flush(self) -> None:
        if self.mirror is not None:
            try:
                self.mirror.flush()
            except Exception:
                pass


def _configure_logging() -> None:
    log_file = LOG_DIR / "local_bridge.log"
    sys.stdout = _SafeLogSink(log_file, sys.stdout)
    sys.stderr = _SafeLogSink(log_file, sys.stderr)


def _check_existing_instance(host: str, port: int) -> dict | None:
    url = f"http://{host}:{port}/status"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(url, timeout=1.2) as resp:
            if resp.status == 200:
                return json.loads(resp.read().decode("utf-8"))
    except Exception:
        pass
    return None


def _shutdown_existing_instance(host: str, port: int) -> bool:
    url = f"http://{host}:{port}/admin/shutdown"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    req = urllib.request.Request(url, data=b"{}", headers={"Content-Type": "application/json"}, method="POST")
    try:
        with opener.open(req, timeout=1.5) as resp:
            ok = resp.status == 200
    except Exception:
        ok = False
    if ok:
        for _ in range(15):
            time.sleep(0.15)
            if _check_existing_instance(host, port) is None:
                return True
    return False


def outbox_sync_loop() -> None:
    interval = max(5, int(STATE.config.get("outbox_sync_interval_seconds") or 15))
    while True:
        try:
            STATE.flush_outbox_once()
        except Exception:
            pass
        time.sleep(interval)


def main() -> None:
    parser = argparse.ArgumentParser(description="DearLink Local Bridge Daemon v5.0")
    parser.add_argument("--replace", action="store_true", help="Gracefully replace an existing bridge instance")
    args, _ = parser.parse_known_args()

    _configure_logging()
    host = str(STATE.config.get("listen_host") or "127.0.0.1")
    port = int(STATE.config.get("listen_port") or 18765)
    if host not in ("127.0.0.1", "localhost"):
        raise SystemExit("Security guard: Local Bridge may only bind to 127.0.0.1 / localhost.")

    existing = _check_existing_instance("127.0.0.1", port)
    if existing is not None:
        running_ver = str(existing.get("bridge_version") or "")
        if running_ver == BRIDGE_VERSION and not args.replace:
            print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Already online on http://{host}:{port}; reusing existing daemon.", flush=True)
            return
        print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Upgrading/replacing older instance ({running_ver or 'unknown'})...", flush=True)
        _shutdown_existing_instance("127.0.0.1", port)

    sync_thread = threading.Thread(target=outbox_sync_loop, daemon=True)
    sync_thread.start()

    try:
        server = ThreadingHTTPServer((host, port), BridgeHTTPHandler)
    except OSError as exc:
        if _check_existing_instance("127.0.0.1", port) is not None:
            print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Port {port} already served by another DearLink instance; exiting cleanly.", flush=True)
            return
        raise SystemExit(f"Failed to bind {host}:{port}: {exc}") from exc

    print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Listening on http://{host}:{port}", flush=True)
    print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Spark target: {STATE.spark_url('')}", flush=True)
    print(f"[DearLink Local Bridge v{BRIDGE_VERSION}] Offline outbox: {OUTBOX_DIR}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\n[DearLink Local Bridge] Shutting down.")
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
