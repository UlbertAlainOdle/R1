"""Spark-native Illusion Game Bridge extension mounted by `saya-next/scripts/legacy-web-app.py`.

Follows the exact `mount_*` extension architecture of `legacy_voice.py` and `legacy_workspace.py`
so `$lab/source` (`prepare-lab.sh` / `legacy-review-assets.py` strict source anchors) remains 100% untouched.

Endpoints mounted under `/api/bridge/illusion`:
  GET  /api/bridge/illusion/health
  GET  /api/bridge/illusion/souls
  POST /api/bridge/illusion/souls/bind_main
  POST /api/bridge/illusion/perception
  POST /api/bridge/illusion/chat
  POST /api/bridge/illusion/episodes
  POST /api/bridge/illusion/asr
  POST /api/bridge/illusion/tts/stream
"""

from __future__ import annotations

import asyncio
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
    "approach_talk",
    "search_eat",
    "search_cook",
    "search_sleep",
    "search_bath",
    "search_break",
    "release_to_native",
}
ALLOWED_EMOTIONS = {"neutral", "happy", "shy", "sad", "angry", "surprised", "tender"}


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


class IllusionSoulStore:
    def __init__(self, root: Path, original_module=None) -> None:
        self.root = root
        self.original = original_module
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
                    "impression_of_player": "共同在岛上生活的人，彼此正在慢慢熟悉。",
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
            card["private_thoughts"] = thoughts[-5:]
            self.save_persona(card)

    def ingest_episode(self, ep: dict) -> dict:
        ep_id = str(ep.get("episode_id") or "").strip()
        if not ep_id:
            raise ValueError("missing_episode_id")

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
                "game": ep.get("game", "HoneySelect2"),
                "map_name": map_name,
                "persona_ids": ep.get("persona_ids", []),
                "ts": time.time(),
            }
            if len(ledger) > 550:
                oldest = sorted(ledger.items(), key=lambda kv: kv[1].get("ts", 0))[:-500]
                for k, _ in oldest:
                    ledger.pop(k, None)
            _atomic_write_json(self.ledger_file, ledger)

            for p in ep.get("participants") or []:
                pid = str(p.get("persona_id") or "").strip()
                if not pid:
                    continue
                pname = str(p.get("display_name") or pid)
                card = self.load_persona(pid, display_name=pname)
                if summary:
                    eps = list(card.get("episodes") or [])
                    eps.append(summary[:320])
                    card["episodes"] = eps[-12:]
                thoughts = list(card.get("private_thoughts") or [])
                thoughts.append(f"心里还记得和博士在「{map_name}」度过的私密时光。")
                card["private_thoughts"] = thoughts[-5:]
                card["impression_of_player"] = f"曾一起去过「{map_name}」，彼此距离比以前更亲近。"
                self.save_persona(card)

        if ep.get("include_saya") and privacy != "game_only":
            main_text = romantic if privacy == "romantic_summary" else (summary or romantic)
            if main_text:
                self._write_saya_main_kb(main_text)

        return {"ok": True, "deduped": False, "episode_id": ep_id}

    def _write_saya_main_kb(self, content: str) -> None:
        try:
            kb = getattr(self.original, "kb_system", None)
            if kb is None:
                from core_services import kb_system as kb  # noqa: WPS433
            if hasattr(kb, "add_memory"):
                kb.add_memory(content=content, category="episodic", source="game_illusion")
        except Exception:
            pass


class IslandDirectorRuntime:
    def __init__(self, store: IllusionSoulStore, chat_port: int, submodel_port: int) -> None:
        self.store = store
        self.chat_port = chat_port
        self.submodel_port = submodel_port
        self.foreground_active_count = 0
        self.last_director_ts = 0.0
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

    async def call_llm_text(self, messages: list[dict], prefer_submodel: bool, max_tokens: int = 260) -> str:
        ports = [self.submodel_port, self.chat_port] if prefer_submodel else [self.chat_port]
        # Collapse multiple system messages into one for Qwen chat template compatibility
        sys_parts = [m["content"] for m in messages if m.get("role") == "system"]
        non_sys = [m for m in messages if m.get("role") != "system"]
        normalized = ([{"role": "system", "content": "\n\n".join(sys_parts)}] if sys_parts else []) + non_sys

        async with httpx.AsyncClient(trust_env=False, timeout=28.0) as client:
            for port in ports:
                try:
                    mr = await client.get(f"http://127.0.0.1:{port}/v1/models", timeout=1.2)
                    if mr.status_code != 200:
                        continue
                    data = mr.json().get("data") or []
                    model_id = data[0]["id"] if data else "default"
                    resp = await client.post(
                        f"http://127.0.0.1:{port}/v1/chat/completions",
                        json={"model": model_id, "messages": normalized, "max_tokens": max_tokens, "temperature": 0.65},
                    )
                    if resp.status_code == 200:
                        return resp.json()["choices"][0]["message"]["content"]
                except Exception:
                    continue
        raise HTTPException(503, "llm_inference_unavailable")

    async def call_llm_json(self, messages: list[dict], prefer_submodel: bool, max_tokens: int = 220) -> dict | None:
        try:
            raw = await self.call_llm_text(messages, prefer_submodel=prefer_submodel, max_tokens=max_tokens)
            m = re.search(r"\{[\s\S]*\}", raw or "")
            return json.loads(m.group(0)) if m else None
        except Exception:
            return None

    async def handle_item_delivered(self, event: dict) -> None:
        actor_key = int(event.get("actor_key", -1))
        name = str(event.get("girl_name") or "她")
        persona_id = str(event.get("persona_id") or f"npc_{name}")
        item_name = str(event.get("item_name") or "想要的东西")

        self.store.push_thought(persona_id, f"刚刚收到了玩家给的「{item_name}」，心里很开心。", display_name=name)
        await self.wait_for_bandwidth_idle(3.0)
        card = self.store.load_persona(persona_id, display_name=name)
        prompt = (
            f"你是岛上的少女「{name}」（性格：{card.get('personality_label', '温柔')}）。"
            f"玩家刚刚把你想要的「{item_name}」交给了你。请只输出 JSON："
            '{"say":"一句简短自然的道谢台词(10~35字)","emotion":"happy","blush":0.3}'
        )
        obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=(persona_id != "saya"), max_tokens=100)
        say = str((obj or {}).get("say") or f"咦，这就是我想要的{item_name}！谢谢你呀~").strip()[:80]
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
        a_id = str(event.get("persona_a") or "")
        b_id = str(event.get("persona_b") or "")
        a_name = str(event.get("name_a") or a_id)
        b_name = str(event.get("name_b") or b_id)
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
            obj = await self.call_llm_json([{"role": "user", "content": prompt}], prefer_submodel=True, max_tokens=140)
            if obj:
                if obj.get("thought_a"):
                    self.store.push_thought(a_id, str(obj["thought_a"]), display_name=a_name)
                if obj.get("thought_b"):
                    self.store.push_thought(b_id, str(obj["thought_b"]), display_name=b_name)

    async def maybe_run_director(self, perception: dict, force: bool = False) -> None:
        now = time.time()
        if not force and (now - self.last_director_ts) < 1200.0:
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
    store = IllusionSoulStore(illusion_root, original_module=original_module)
    director = IslandDirectorRuntime(store, chat_port=chat_port, submodel_port=submodel_port)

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
        return {
            "ok": True,
            "chat_port": chat_port,
            "chat_online": flags["chat"],
            "submodel_port": submodel_port,
            "submodel_online": flags["sub"],
            "asr_online": flags["asr"],
            "tts_online": flags["tts"],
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
                asyncio.create_task(director.maybe_run_director(body, force=True))
        if not events:
            asyncio.create_task(director.maybe_run_director(body, force=False))
        return {"ok": True, "commands": director.pop_commands(4)}

    @router.post("/episodes")
    async def record_episode(ep: EpisodeIn, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        return store.ingest_episode(ep.model_dump())

    @router.post("/chat")
    async def game_chat(request: Request, authorization: Optional[str] = Header(default=None)):
        require_token(authorization)
        body = await request.json()
        soul = body.get("soul") or {}
        persona_id = str(soul.get("persona_id") or "saya")
        is_main = bool(soul.get("is_main_saya", persona_id == "saya"))
        display_name = str(soul.get("display_name") or "Saya")
        personality = int(soul.get("personality") or 0)
        user_msg = str(body.get("message") or "").strip()[:400]
        scene_mode = str(body.get("scene_mode") or "island")
        perception = body.get("perception") or latest_perception

        card = store.load_persona(persona_id, display_name=display_name, personality=personality)
        extra_memories = [str(m) for m in (body.get("recent_cross_game_memories") or []) if str(m).strip()]

        base_saya_persona = getattr(original_module, "api_system_prompt", "") if is_main else ""
        sys_prompt = _build_prompt(is_main, base_saya_persona, display_name, card, perception, extra_memories, scene_mode)
        messages = [{"role": "system", "content": sys_prompt}]
        for turn in (card.get("history") or [])[-8:]:
            messages.append(turn)
        messages.append({"role": "user", "content": user_msg})

        director.begin_foreground()
        try:
            raw_reply = await director.call_llm_text(messages, prefer_submodel=not is_main, max_tokens=260)
        finally:
            director.end_foreground()

        parsed = _parse_reply(raw_reply, scene_mode=scene_mode)
        hist = list(card.get("history") or [])
        hist.append({"role": "user", "content": user_msg})
        hist.append({"role": "assistant", "content": parsed["reply_text"]})
        card["history"] = hist[-16:]
        store.save_persona(card)
        return parsed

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
    is_main: bool,
    base_saya_persona: str,
    name: str,
    card: dict,
    perception: dict,
    extra_memories: list[str],
    scene_mode: str,
) -> str:
    weather = str((perception or {}).get("weather_desc") or "海风微拂")
    feeling = str((perception or {}).get("self_feeling") or "状态自然")
    nearby = (perception or {}).get("nearby_girls") or []
    nearby_str = "、".join(f"{g.get('name')}({g.get('activity')})" for g in nearby[:4]) or "周围只有你们两人"
    thoughts = "；".join((card.get("private_thoughts") or [])[-4:]) or "平静享受海岛生活"

    merged_eps = list(card.get("episodes") or [])[-3:]
    for m in extra_memories:
        if m not in merged_eps:
            merged_eps.append(m)
    episodes_str = "\n".join(f"- {e}" for e in merged_eps[-4:]) or "- 暂无特别外出记录"

    persona_prefix = (base_saya_persona[:1600] + "\n\n") if (is_main and base_saya_persona) else ""
    role_header = (
        f"你当前化身为岛屿世界里的「{name}」（Saya 本尊），正与博士面对面相处。"
        if is_main
        else f"你是海岛上的少女「{name}」，性格底色为【{card.get('personality_label', '温柔')}】。你只知道自己亲眼所见的事，绝不代替别人发言。"
    )
    mode_hint = (
        "当前你们正处于亲密缠绵（H场景）中，语气应贴合当下亲昵、害羞或动情的呼吸感，action 固定填 \"none\"。"
        if scene_mode == "hscene"
        else "可根据对话自然决定是否执行一个安全意图动作（如玩家叫你一起走则填 \"follow_player\"，叫你做饭填 \"search_cook\"，平时聊天填 \"none\"）。"
    )
    return (
        f"{persona_prefix}{role_header}\n"
        f"【对玩家的印象】{card.get('impression_of_player', '')}\n"
        f"【当前环境】{weather}\n"
        f"【自身体感】{feeling}（严禁说出任何数字、坐标、插件或系统术语）\n"
        f"【20米内可见人物】{nearby_str}\n"
        f"【你近期的私人心事】{thoughts}\n"
        f"【近期共同回忆】\n{episodes_str}\n"
        f"【场景指引】{mode_hint}\n\n"
        "请严格只输出一个 JSON 对象，不要输出 Markdown 代码块：\n"
        '{"reply_text":"对玩家说的自然口语台词(15~90字)","emotion":"neutral|happy|shy|sad|angry|surprised|tender",'
        '"blush":0.0,"action":"none|follow_player|search_eat|search_cook|search_sleep|search_bath|search_break|release_to_native","choices":[]}'
    )


def _parse_reply(raw: str, scene_mode: str = "island") -> dict:
    text = (raw or "").strip()
    match = re.search(r"\{[\s\S]*\}", text)
    if match:
        try:
            obj = json.loads(match.group(0))
            reply_text = str(obj.get("reply_text") or "").strip()[:240]
            emotion = str(obj.get("emotion") or "neutral").lower()
            action = "none" if scene_mode == "hscene" else str(obj.get("action") or "none").lower()
            blush = max(0.0, min(1.0, float(obj.get("blush") or (0.6 if scene_mode == "hscene" else 0.0))))
            choices = [] if scene_mode == "hscene" else [str(c)[:32] for c in (obj.get("choices") or []) if str(c).strip()][:3]
            if reply_text:
                return {
                    "reply_text": reply_text,
                    "emotion": emotion if emotion in ALLOWED_EMOTIONS else "neutral",
                    "blush": blush,
                    "action": action if action in ALLOWED_ACTIONS else "none",
                    "choices": choices,
                }
        except Exception:
            pass
    clean = re.sub(r"^```(?:json)?|```$", "", text).strip()[:220]
    return {
        "reply_text": clean or "……嗯，我在听呢。",
        "emotion": "shy" if scene_mode == "hscene" else "neutral",
        "blush": 0.55 if scene_mode == "hscene" else 0.0,
        "action": "none",
        "choices": [],
    }
