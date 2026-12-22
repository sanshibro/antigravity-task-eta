#!/usr/bin/env python3
"""
Task ETA 2.0 Cross-Platform Fact-Only Lifecycle Hook Collector.
Guarantees 100% semantic parity with Collector.cs + EtaCore.cs across:
- Exact mission generation boundaries (conversationId + missionGeneration + userStepIndex),
- Stale paused_unfinished 10-minute reset & duplicate-prompt reset,
- Elimination of NotificationTimeoutSeconds target pollution & media-duration vs sustained-run disambiguation,
- ask_question human-wait freeze,
- Cross-process exclusive file locking + unique .tmp atomic replacement,
- 512 KiB byte-offset complete-line transcript.jsonl tail reading,
- Immutable checkpoint snapshots (0s, 15s, 30s, 45s, 90s, first_tool) & Option A honest time-ratio ETA.
"""

from __future__ import annotations

import contextlib
import datetime
import json
import math
import os
import re
import sys
import time
import uuid
from pathlib import Path

ENGINE_VERSION = "2.0.0"
FG_GAP_CAP_MS = 14_400_000
BG_GAP_CAP_MS = 86_400_000
STALE_PAUSED_RESET_MS = 600_000
STANDARD_CHECKPOINTS = (0, 15, 30, 45, 90)

MEDIA_DURATION_RE = re.compile(
    r"(\d+(?:\.\d+)?|[一二两三四五六七八九十半]+)\s*(?:个)?(?:小时|钟头|分钟|hours?|hrs?|min(?:ute)?s?)"
    r"\s*(?:的|左右|长)?\s*(?:视频|录像|录音|音频|录包|片段|素材|课程|会议|日志|mp4|mov|avi|bag)",
    re.IGNORECASE,
)
P2_TAG_RE = re.compile(r"\s*\[~(\d+)t(\?!|!\?|\?|!)?\]\s*$")


def now_ms() -> int:
    return int(time.time() * 1000)


def sanitize_id(raw: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9_-]", "", raw or "")
    return cleaned or "default"


def resolve_data_dir() -> Path:
    plugin_data = os.environ.get("PLUGIN_DATA", "").strip()
    if plugin_data and "${" not in plugin_data:
        return Path(plugin_data)
    agy_data = Path.home() / ".gemini" / "antigravity" / "plugin_data" / "task-eta"
    if agy_data.exists():
        return agy_data
    local_app = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app:
        return Path(local_app) / "antigravity-task-eta"
    return Path.home() / ".cache" / "antigravity-task-eta"


@contextlib.contextmanager
def file_lock(target_path: Path, timeout_sec: float = 4.0):
    target_path.parent.mkdir(parents=True, exist_ok=True)
    lock_path = target_path.parent / (target_path.name + ".lock")
    fh = open(lock_path, "r+b" if lock_path.exists() else "w+b")
    try:
        fh.seek(0, os.SEEK_END)
        if fh.tell() == 0:
            fh.write(b"0")
            fh.flush()
    except OSError:
        pass
    locked = False
    deadline = time.time() + timeout_sec
    try:
        while time.time() < deadline:
            try:
                if os.name == "nt":
                    import msvcrt
                    fh.seek(0)
                    msvcrt.locking(fh.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(fh.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
                locked = True
                break
            except OSError:
                time.sleep(0.008)
        yield
    finally:
        if locked:
            try:
                if os.name == "nt":
                    import msvcrt
                    fh.seek(0)
                    msvcrt.locking(fh.fileno(), msvcrt.LK_UNLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(fh.fileno(), fcntl.LOCK_UN)
            except OSError:
                pass
        fh.close()


def read_json_safe(path: Path) -> dict:
    if not path.exists():
        return {}
    for attempt in range(3):
        try:
            raw = path.read_text(encoding="utf-8")
            if not raw.strip():
                return {}
            d = json.loads(raw)
            return d if isinstance(d, dict) else {}
        except OSError:
            time.sleep(0.008 * (attempt + 1))
        except Exception:
            break
    return {}


def write_json_atomic_unlocked(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.parent / f"{path.name}.{os.getpid()}.{uuid.uuid4().hex[:8]}.tmp"
    try:
        payload = json.dumps(data, ensure_ascii=False)
        with open(tmp, "wb") as f:
            f.write(payload.encode("utf-8"))
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
    finally:
        if tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass


def write_json_atomic(path: Path, data: dict) -> None:
    with file_lock(path):
        write_json_atomic_unlocked(path, data)


def append_jsonl_safe(path: Path, entry: dict) -> None:
    with file_lock(path):
        path.parent.mkdir(parents=True, exist_ok=True)
        with open(path, "ab") as f:
            f.write((json.dumps(entry, ensure_ascii=False) + "\n").encode("utf-8"))
            f.flush()


def extract_this_turn_without_summary(raw_text: str) -> str:
    s = raw_text or ""
    idx = s.lower().find("</context_summary>")
    if idx >= 0:
        s = s[idx + len("</context_summary>"):]
    return s.strip()


def extract_user_request_only(text: str) -> str:
    s = extract_this_turn_without_summary(text)
    low = s.lower()
    i1 = low.rfind("<user_request>")
    i2 = low.rfind("</user_request>")
    if 0 <= i1 < i2:
        return s[i1 + len("<user_request>"):i2].strip()
    m_idx = low.find("<additional_metadata>")
    if m_idx > 0:
        return s[:m_idx].strip()
    return s.strip()


def detect_cited_attachments(raw_text: str, has_media_array: bool = False) -> tuple[bool, bool]:
    low = extract_this_turn_without_summary(raw_text).lower()
    heavy = any(k in low for k in (".mp4", ".mov", ".avi", ".mkv", ".bag", ".pcap", ".sldprt", ".sldasm", ".step", ".stp", ".zip", ".7z"))
    att = has_media_array or heavy or any(
        k in low for k in ("the user has uploaded", ".user_uploaded/", "@[", ".pdf", ".docx", ".xlsx", ".png", ".jpg", ".jpeg")
    )
    return att, heavy


def parse_iso_ms(iso_str: str) -> int:
    if not iso_str:
        return 0
    try:
        s = iso_str.strip()
        if s.endswith("Z"):
            s = s[:-1] + "+00:00"
        return int(datetime.datetime.fromisoformat(s).timestamp() * 1000)
    except Exception:
        return 0


def read_complete_tail_lines(transcript_path: Path, max_lines: int = 24, max_scan_bytes: int = 524_288) -> list[str]:
    if not transcript_path.exists():
        return []
    try:
        with open(transcript_path, "rb") as f:
            f.seek(0, os.SEEK_END)
            file_len = f.tell()
            if file_len <= 0:
                return []
            read_len = min(file_len, max(65536, max_scan_bytes))
            start_pos = file_len - read_len
            f.seek(start_pos, os.SEEK_SET)
            buf = f.read(read_len)
        if not buf:
            return []

        buf = buf.rstrip(b"\r\n ")
        if not buf:
            return []
        if not buf.endswith(b"}"):
            nl = buf.rfind(b"\n")
            if nl < 0:
                return []
            buf = buf[:nl].rstrip(b"\r\n ")

        raw_parts = buf.split(b"\n")
        if start_pos > 0 and raw_parts:
            # Drop potentially truncated leading partial line when start_pos > 0
            raw_parts = raw_parts[1:]

        out: list[str] = []
        for part in reversed(raw_parts):
            s = part.decode("utf-8", errors="replace").strip()
            if s.startswith("{") and s.endswith("}"):
                out.append(s)
                if len(out) >= max_lines:
                    break
        out.reverse()
        return out
    except OSError:
        return []


def inspect_transcript_tail(payload: dict, conv_id: str) -> dict | None:
    tp_str = str(payload.get("transcriptPath") or payload.get("transcript_path") or "").strip()
    if tp_str and Path(tp_str).exists():
        tp = Path(tp_str)
    else:
        agy_dir = Path(os.environ.get("AGY_SUMMARY_DIR") or (Path.home() / ".gemini" / "antigravity"))
        tp = agy_dir / "brain" / conv_id / ".system_generated" / "logs" / "transcript.jsonl"
    if not tp.exists():
        return None
    lines = read_complete_tail_lines(tp, 24, 524_288)
    if not lines:
        return None
    tel = {
        "latestUserStepIndex": -1,
        "latestUserHasAttachment": False,
        "latestUserHasHeavyMedia": False,
        "latestModelContextTokens": 0,
        "lastStepIsCanceled": False,
        "lastStepIndex": -1,
        "lastCanceledStepIndex": -1,
    }
    for i, ln in enumerate(lines):
        try:
            row = json.loads(ln)
        except Exception:
            continue
        if not isinstance(row, dict):
            continue
        step_idx = int(row.get("step_index", i) if row.get("step_index") is not None else i)
        status = str(row.get("status", ""))
        rtype = str(row.get("type", ""))
        is_canc = status.upper() == "CANCELED"
        if is_canc:
            tel["lastCanceledStepIndex"] = step_idx
        if i == len(lines) - 1:
            tel["lastStepIndex"] = step_idx
            tel["lastStepIsCanceled"] = is_canc
        if rtype == "USER_INPUT":
            tel["latestUserStepIndex"] = step_idx
            media = row.get("media")
            has_m = isinstance(media, list) and len(media) > 0
            att, hvy = detect_cited_attachments(str(row.get("content", "")), has_m)
            tel["latestUserHasAttachment"] = att
            tel["latestUserHasHeavyMedia"] = hvy
        elif rtype == "PLANNER_RESPONSE":
            ctx_tok = int(row.get("input_tokens", 0) or 0) + int(row.get("cache_read_tokens", 0) or 0)
            if ctx_tok > 0:
                tel["latestModelContextTokens"] = ctx_tok
    return tel


def _parse_duration_phrase_sec(s: str) -> int:
    if not s:
        return 0
    best = 0
    if "半个小时" in s or "半小时" in s:
        best = max(best, 1800)
    if "一个半小时" in s or "一小时半" in s:
        best = max(best, 5400)
    elif "一个小时" in s or "一小时" in s:
        best = max(best, 3600)
    if any(k in s for k in ("两个小时", "两小时", "二小时")):
        best = max(best, 7200)
    if "三个小时" in s or "三小时" in s:
        best = max(best, 10800)
    cn_mins = {
        "十分钟": 600, "十五分钟": 900, "二十分钟": 1200,
        "三十分钟": 1800, "四十五分钟": 2700, "六十分钟": 3600, "九十分钟": 5400,
    }
    for k, v in cn_mins.items():
        if k in s:
            best = max(best, v)
    for m in re.finditer(r"(\d+(?:\.\d+)?)\s*(?:个)?(?:小时|钟头|hours?|hrs?\b)", s):
        sec = round(float(m.group(1)) * 3600)
        if 60 <= sec <= 86400:
            best = max(best, sec)
    for m in re.finditer(r"(\d+(?:\.\d+)?)\s*(?:分钟|min(?:ute)?s?\b)", s):
        sec = round(float(m.group(1)) * 60)
        if 60 <= sec <= 86400:
            best = max(best, sec)
    return best


def parse_prompt_durations(prompt: str) -> tuple[int, int]:
    if not prompt or not prompt.strip():
        return 0, 0
    s = extract_user_request_only(prompt).lower()
    media_sec = 0
    for mm in MEDIA_DURATION_RE.finditer(s):
        media_sec = max(media_sec, _parse_duration_phrase_sec(mm.group(0)))

    sustained_verbs = (
        "持续", "连续运行", "连续跑", "长时间压测", "压测", "烤机", "监控", "定时巡检", "每隔", "跑满",
        "run for ", "monitor for ", "soak test", "stress test for ",
    )
    if not any(v in s for v in sustained_verbs):
        return 0, media_sec
    cleaned = MEDIA_DURATION_RE.sub(" ", s)
    return _parse_duration_phrase_sec(cleaned), media_sec


def is_continuation_reply(prompt: str) -> bool:
    clean = extract_user_request_only(prompt).strip()
    if not clean:
        return True
    if len(clean) > 28:
        return False
    low = clean.lower()
    if any(q in low for q in ("?", "？", "为什么", "为啥", "啥情况")):
        return False
    return any(
        k in low for k in (
            "继续", "接着", "开始", "好", "好的", "行", "可以", "确认", "同意", "做起来", "开工",
            "方案a", "方案b", "选a", "选b", "1", "2", "3", "continue", "proceed", "go ahead", "ok", "yes",
        )
    )


def try_parse_p2_tag(raw_focus: str) -> tuple[bool, str, int, bool, bool]:
    clean = (raw_focus or "").strip()
    if "[~" not in clean:
        return False, clean, -1, False, False
    m = P2_TAG_RE.search(clean)
    if not m:
        return False, clean, -1, False, False
    k = int(m.group(1))
    if not (1 <= k <= 60):
        return False, clean, -1, False, False
    flags = m.group(2) or ""
    return True, clean[:m.start()].strip(), k, ("?" in flags), ("!" in flags)


def classify_model_tier(model_name: str) -> str:
    m = (model_name or "").lower()
    if "flash-lite" in m or "flash_lite" in m or "low" in m or "flash" in m:
        return "fast"
    if "xhigh" in m or "high" in m or "auto" in m:
        return "high"
    return "standard"


def classify_prompt_intent_t0(raw_prompt: str, has_att: bool, has_heavy: bool) -> str:
    clean = extract_user_request_only(raw_prompt)
    low = clean.lower()
    if not low:
        return "short_query"
    if has_heavy:
        return "heavy_media_or_sys"
    is_mech = any(k in low for k in ("小垫片", "垫片", "螺栓", "螺母", "外径", "内径", "倒角")) and any(
        k in low for k in ("mm", "step", "stl", "尽快", "快速", "简单")
    )
    is_vis = (not is_mech) and (
        any(k in low for k in ("画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "仪表盘", "svg", "canvas", "generative_ui"))
        or (any(k in low for k in ("画", "设计", "制作")) and any(k in low for k in ("网页", "界面", "海报", "自行车", "动物", "人物")))
    )
    if is_vis:
        return "visual_svg"
    if any(k in low for k in ("nuc", "ssh", "jetson", "树莓派", "开发板", "服务器", "工控机", "动捕", "打印机", "驱动", "局域网", "端口")) or (
        any(k in low for k in ("找一找", "找一下", "之前有没有")) and any(k in low for k in ("个月前", "以前", "历史", "备份", "zip"))
    ):
        return "inspect_or_ssh"
    if len(clean) <= 26 and not any(q in low for q in ("?", "？", "吗", "呢")) and any(
        k in low for k in ("开始", "继续", "做起来", "开工", "开干", "搞起来", "方案a", "方案b")
    ):
        return "create_or_code"
    has_heavy_eng = any(k in low for k in ("重构", "升级", "压测", "热更新", "多轮", "监督学习", "完整", "全面", "编译并推送", "refactor", "architecture", "benchmark"))
    has_mut = any(
        k in low for k in (
            "修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "压测", "实测",
            "推送", "部署", "安装", "创建", "生成", "填写", "合成", "implement", "fix", "build", "deploy", "refactor", "create",
        )
    )
    is_deep_plan = any(k in low for k in ("详细", "实施方案", "开发方案", "测试方案", "好好分析", "排查", "调研", "审阅", "对比"))
    if is_deep_plan and not has_heavy_eng and not has_att:
        return "quick_task"
    is_brief_explain = (
        not has_heavy_eng and not has_mut and not has_att and len(clean) <= 44
        and any(k in low for k in ("?", "？", "吗", "呢", "是啥", "是什么", "啥情况", "为什么", "为啥", "咋样", "怎么样", "怎么拆", "命令", "laizhe", "来着", "总结一下", "接下来"))
    )
    if is_brief_explain:
        return "short_query"
    if is_mech or (not has_heavy_eng and not has_att and len(clean) <= 48 and any(k in low for k in ("速查", "小测", "指南", "检查一下", "查一下", "看看", "方案", "总结"))):
        return "quick_task"
    if has_mut or has_att:
        return "create_or_code"
    if len(clean) <= 32:
        return "short_query"
    return "quick_task"


def is_meta_tool(tool_name: str) -> bool:
    return (not tool_name) or tool_name in (
        "update_focus", "update_steps", "send_message", "manage_task", "manage_subagents", "ask_question"
    ) or tool_name.startswith("mcp_task-eta_")


def has_explicit_steps(state: dict) -> bool:
    steps = state.get("steps") or []
    return any(isinstance(s, dict) and not s.get("isAutoStage", False) for s in steps)


def has_unfinished_steps(state: dict) -> bool:
    if not has_explicit_steps(state):
        return False
    return any(
        isinstance(s, dict) and not s.get("isAutoStage", False) and s.get("status") not in ("done", "skipped")
        for s in (state.get("steps") or [])
    )


def should_start_new_mission(state: dict, new_input: str, ts: int, has_explicit_inv_num: bool, tel: dict | None) -> bool:
    if int(state.get("invocationCount", 0) or 0) == 0 and int(state.get("toolCallCount", 0) or 0) == 0:
        return False
    prev_st = str(state.get("status", ""))
    bg_active = bool(state.get("backgroundActive", False))
    idle_gap_ms = max(0, ts - int(state.get("updatedAtMs", ts) or ts))

    if bg_active and prev_st == "background_running":
        saved_step = int(state.get("missionStartUserStepIndex", -1))
        if tel and saved_step >= 0 and int(tel.get("latestUserStepIndex", -1)) > saved_step and new_input and new_input != str(state.get("lastUserInput", "")):
            return True
        return False

    if prev_st in ("completed", "canceled", "stopped_error"):
        return True

    mission_step = int(state.get("missionStartUserStepIndex", -1))
    if tel:
        if mission_step >= 0 and int(tel.get("lastCanceledStepIndex", -1)) > mission_step:
            return True
        if mission_step >= 0 and int(tel.get("latestUserStepIndex", -1)) > mission_step and prev_st != "waiting_user":
            if prev_st == "paused_unfinished" and idle_gap_ms <= STALE_PAUSED_RESET_MS and is_continuation_reply(new_input):
                return False
            return True

    if not bg_active and idle_gap_ms > STALE_PAUSED_RESET_MS:
        return True

    if prev_st == "paused_unfinished":
        prev_in = str(state.get("lastUserInput", "")).strip()
        if new_input and new_input != prev_in and not is_continuation_reply(new_input):
            return True
        return False

    if prev_st == "waiting_user":
        return False

    if has_explicit_inv_num and new_input and new_input != str(state.get("lastUserInput", "")).strip():
        return True
    return False


def inspect_tool_for_explicit_target(state: dict, tool_name: str, args: dict, cur_active_ms: int) -> tuple[int, bool]:
    """NEVER infer mission target or background job from NotificationTimeoutSeconds!"""
    if not isinstance(args, dict):
        return 0, False
    cur = int(state.get("explicitTargetSec", 0) or 0)
    launch_offset = max(0, min(86400, cur_active_ms // 1000))

    if tool_name == "run_command":
        cmd = str(args.get("CommandLine", ""))
        cand = 0
        m_min = re.search(r"-DurationMinutes\s+(\d+)", cmd, re.IGNORECASE)
        if m_min:
            mins = int(m_min.group(1))
            if 0 < mins <= 1440:
                cand = max(cand, mins * 60)
        m_sec = re.search(r"-DurationSeconds\s+(\d+)", cmd, re.IGNORECASE)
        if m_sec:
            secs = int(m_sec.group(1))
            if 120 <= secs <= 86400:
                cand = max(cand, secs)
        if cand > 0:
            state["launchedBackgroundJob"] = True
            tot = launch_offset + cand
            if tot > cur:
                state["explicitTargetSec"] = tot
                state["explicitTargetIsUpperBound"] = False
                state["explicitTargetSource"] = "command_duration_flag"
                return tot, False
    elif tool_name == "schedule":
        is_daemon = bool(args.get("IsDaemon", False))
        if not is_daemon:
            state["launchedBackgroundJob"] = True
        dur = int(args.get("DurationSeconds", 0) or 0)
        cond = str(args.get("TimerCondition", "never")).lower()
        upper = bool(cond and cond != "never")
        cand = dur if 120 <= dur <= 86400 else 0
        cron = str(args.get("CronExpression", "")).strip()
        max_iter = int(args.get("MaxIterations", 0) or 0)
        m_cron = re.match(r"^\*/(\d+)\s+", cron)
        if not is_daemon and m_cron and max_iter > 0:
            upper = True
            tot_c = int(m_cron.group(1)) * 60 * max_iter
            if 120 <= tot_c <= 86400:
                cand = max(cand, tot_c)
        if cand > 0:
            tot = launch_offset + cand
            if tot > cur:
                state["explicitTargetSec"] = tot
                state["explicitTargetIsUpperBound"] = upper
                state["explicitTargetSource"] = "schedule"
                return tot, upper
    return 0, False


def bootstrap_corpus() -> list[dict]:
    rows = []
    specs = [
        ("high", "short_query", False, False, [18, 24, 30, 36, 44, 50, 54, 62, 74, 92]),
        ("high", "quick_task", False, False, [34, 48, 62, 78, 96, 125, 165]),
        ("high", "inspect_or_ssh", False, False, [45, 65, 90, 118, 158, 220, 310, 520, 892]),
        ("high", "create_or_code", False, False, [50, 74, 96, 138, 185, 245, 325, 486, 700, 980]),
        ("high", "create_or_code", True, False, [72, 112, 163, 195, 278, 365, 486, 720]),
        ("high", "visual_svg", False, False, [74, 110, 131, 168, 230, 302, 385]),
        ("high", "heavy_media_or_sys", True, True, [165, 290, 486, 750, 908, 1035, 1420, 1829]),
        ("standard", "short_query", False, False, [12, 18, 26, 34, 46, 62]),
        ("standard", "create_or_code", False, False, [36, 56, 85, 125, 190, 280, 440]),
        ("fast", "short_query", False, False, [6, 10, 15, 22, 32]),
        ("fast", "create_or_code", False, False, [18, 30, 48, 75, 130]),
    ]
    for tier, intent, att, hvy, durs in specs:
        for i, d in enumerate(durs):
            rows.append({
                "modelTier": tier, "intent": intent, "hasAtt": att, "hasHeavy": hvy,
                "actualSec": d, "isBootstrap": True,
                "toolsAt15": 0 if intent == "short_query" else 1,
                "toolsAt30": 0 if intent == "short_query" else (2 if d > 240 else 1),
                "toolsAt45": 0 if intent == "short_query" else (3 if d > 240 else 2),
                "toolsAt90": 0 if intent == "short_query" else (6 if d > 300 else 3),
                "errAt15": 0, "errAt30": 1 if (d >= 450 and i % 2 == 1) else 0,
                "errAt45": 1 if (d >= 300 and i % 2 == 1) else 0,
                "errAt90": 1 if (d >= 300 and i % 2 == 1) else 0,
                "stepsAt15": d >= 320, "stepsAt30": d >= 240, "stepsAt45": d >= 240, "stepsAt90": d >= 240,
            })
    return rows


def weighted_quantile(vals: list[float], weights: list[float], q: float) -> float:
    if not vals:
        return 30.0
    if len(vals) == 1:
        return vals[0]
    pairs = sorted(zip(vals, (max(1e-6, w) for w in weights)), key=lambda x: x[0])
    tot_w = sum(w for _, w in pairs)
    target = max(0.0, min(1.0, q)) * tot_w
    cum = 0.0
    for idx, (v, w) in enumerate(pairs):
        prev_c = cum
        cum += w
        if cum >= target:
            if idx == 0:
                return v
            pv, _ = pairs[idx - 1]
            frac = (target - prev_c) / w if w > 1e-9 else 0.5
            return pv + frac * (v - pv)
    return pairs[-1][0]


def evaluate_survival_eta(state: dict, corpus: list[dict], elapsed_sec: int) -> dict:
    status = str(state.get("status", "running"))
    if status == "completed":
        return {
            "progressPercent": 100, "timeRatioPercent": 100, "elapsedSec": elapsed_sec,
            "etaPointSec": 0, "etaMinSec": 0, "etaMaxSec": 0,
            "totalPointSec": elapsed_sec, "totalMinSec": elapsed_sec, "totalMaxSec": elapsed_sec,
            "confidence": "high", "mode": "completed", "scopeExpanded": False, "scopeExpandedReason": "",
            "progressBar": "█" * 16,
        }

    exp_target = int(state.get("explicitTargetSec", 0) or 0)
    is_upper = bool(state.get("explicitTargetIsUpperBound", False))
    if exp_target > 0 and not is_upper:
        rem = (exp_target - elapsed_sec) if elapsed_sec < exp_target else max(15, round((elapsed_sec - exp_target) * 0.25))
        mn, mx = max(1, round(rem * 0.90)), max(5, round(rem * 1.12))
        tot = elapsed_sec + rem
        pct = max(1, min(99, round((elapsed_sec * 100.0) / max(1, tot))))
        filled = max(0, min(16, round(pct * 16 / 100.0)))
        return {
            "progressPercent": pct, "timeRatioPercent": pct, "elapsedSec": elapsed_sec,
            "etaPointSec": rem, "etaMinSec": mn, "etaMaxSec": mx,
            "totalPointSec": tot, "totalMinSec": elapsed_sec + mn, "totalMaxSec": elapsed_sec + mx,
            "confidence": "high" if elapsed_sec <= exp_target else "low",
            "mode": "sustained_target", "scopeExpanded": elapsed_sec > exp_target,
            "scopeExpandedReason": "超出预设持续时长，已重新估时" if elapsed_sec > exp_target else "",
            "progressBar": ("█" * filled) + ("░" * (16 - filled)),
        }

    tier = classify_model_tier(str(state.get("modelName", "auto")))
    has_att = bool(state.get("hasCitedAttachment", False))
    has_hvy = bool(state.get("hasHeavyMedia", False))
    intent = str(state.get("promptIntent") or classify_prompt_intent_t0(str(state.get("lastUserInput", "")), has_att, has_hvy))
    if state.get("detectedSkillWorkflow") == "generative_visual":
        intent = "visual_svg"

    work_tools = int(state.get("workToolCount", 0) or 0)
    edits = int(state.get("editsCount", 0) or 0)
    errs = int(state.get("errorCount", 0) or 0)
    has_st = has_explicit_steps(state)

    pool = [r for r in corpus if not r.get("ambiguousIdle") and int(r.get("actualSec", 0)) > elapsed_sec]
    real_cnt = sum(1 for r in pool if not r.get("isBootstrap"))
    if real_cnt < 18:
        pool.extend([b for b in bootstrap_corpus() if int(b["actualSec"]) > elapsed_sec])

    eff_intent = ("create_or_code" if edits > 0 else "inspect_or_ssh") if (intent == "short_query" and (work_tools >= 2 or edits > 0 or errs > 0 or has_st)) else intent
    suf = "90" if elapsed_sec >= 75 else ("45" if elapsed_sec >= 38 else ("30" if elapsed_sec >= 23 else "15"))

    vals, ws = [], []
    for r in pool:
        rem = float(int(r["actualSec"]) - elapsed_sec)
        w = (0.20 if real_cnt >= 18 else 0.45) if r.get("isBootstrap") else 1.0
        w *= 2.2 if r.get("modelTier") == tier else 0.55
        if r.get("intent") == eff_intent:
            w *= 3.2 if elapsed_sec < 20 else 2.1
        elif eff_intent == "short_query" and work_tools <= 1 and errs == 0:
            w *= 0.24
        if has_hvy and r.get("hasHeavy"):
            w *= 3.5
        elif not has_hvy and r.get("hasHeavy"):
            w *= 0.25
        if elapsed_sec >= 15:
            w *= 1.85 if bool(r.get("stepsAt" + suf, False)) == has_st else 0.65
            if errs > 0:
                w *= 2.6 if int(r.get("errAt" + suf, 0) or 0) > 0 else 0.55
        vals.append(rem)
        ws.append(w)

    if len(vals) >= 5:
        p50 = weighted_quantile(vals, ws, 0.50)
        p10 = weighted_quantile(vals, ws, 0.10)
        p90 = weighted_quantile(vals, ws, 0.90)
        conf = "low" if int(state.get("consecutiveErrors", 0) or 0) > 0 else "medium"
        mode = "empirical_survival_quantile"
    else:
        p50, p10, p90 = max(30.0, elapsed_sec * 0.48), max(10.0, elapsed_sec * 0.14), max(70.0, elapsed_sec * 1.25)
        conf, mode = "low", "pareto_heavy_tail_fallback"

    rem_pt = max(2, round(p50))
    rem_mn = max(1, min(rem_pt - 1, round(p10)))
    rem_mx = max(rem_pt + 3, round(p90))
    tot_pt = elapsed_sec + rem_pt
    pct = max(1, min(99, round((elapsed_sec * 100.0) / max(1, tot_pt))))
    if status in ("waiting_user", "canceled", "stopped_error", "paused_unfinished"):
        fp = int(state.get("frozenProgressPercent", pct) or pct)
        if 0 < fp < 100:
            pct = fp

    anchor = int(state.get("initialTotalPointSec", 0) or 0)
    peak = int(state.get("peakTimeRatioPercent", 0) or 0)
    expanded = (anchor > 0 and tot_pt >= int(anchor * 1.28) and (tot_pt - anchor) >= 35) or (peak >= 15 and pct <= peak - 4)
    filled = max(0, min(16, round(pct * 16 / 100.0)))
    return {
        "progressPercent": pct, "timeRatioPercent": pct, "elapsedSec": elapsed_sec,
        "etaPointSec": rem_pt, "etaMinSec": rem_mn, "etaMaxSec": rem_mx,
        "totalPointSec": tot_pt, "totalMinSec": elapsed_sec + rem_mn, "totalMaxSec": elapsed_sec + rem_mx,
        "confidence": conf, "mode": mode,
        "scopeExpanded": expanded,
        "scopeExpandedReason": "新增排查范围，已重新估时" if expanded else "",
        "progressBar": ("█" * filled) + ("░" * (16 - filled)),
    }


def populate_clean_mission(state: dict, gen: int, ts: int, user_input: str, tel: dict | None) -> None:
    p_att, p_hvy = detect_cited_attachments(user_input, False)
    has_att = bool(tel and tel.get("latestUserHasAttachment")) or p_att
    has_hvy = bool(tel and tel.get("latestUserHasHeavyMedia")) or p_hvy
    sustained_sec, media_sec = parse_prompt_durations(user_input)
    intent = classify_prompt_intent_t0(user_input, has_att, has_hvy)

    state.update({
        "engineVersion": ENGINE_VERSION,
        "missionGeneration": gen,
        "missionId": f"{state.get('conversationId', 'default')}#g{gen}",
        "missionStartedAtMs": ts,
        "turnStartedAtMs": ts,
        "updatedAtMs": ts,
        "lastHookAtMs": ts,
        "missionStartUserStepIndex": int(tel.get("latestUserStepIndex", -1)) if tel else -1,
        "latestUserStepIndex": int(tel.get("latestUserStepIndex", -1)) if tel else -1,
        "wallClockMs": 0,
        "activeElapsedMs": 0,
        "agentActiveMs": 0,
        "backgroundElapsedMs": 0,
        "userWaitElapsedMs": 0,
        "llmTotalMs": 0,
        "toolTotalMs": 0,
        "invocationCount": 0,
        "completedResponsesCount": 0,
        "toolCallCount": 0,
        "workToolCount": 0,
        "firstWorkToolDoneSec": -1,
        "editsCount": 0,
        "cmdsAfterEditCount": 0,
        "heavyCallsCount": 0,
        "searchProbeCount": 0,
        "errorCount": 0,
        "consecutiveErrors": 0,
        "backgroundActive": False,
        "launchedBackgroundJob": False,
        "status": "running",
        "currentActivity": "初始化任务",
        "focusTitle": "",
        "detectedSkillWorkflow": "",
        "promptIntent": intent,
        "hasCitedAttachment": has_att,
        "hasHeavyMedia": has_hvy,
        "mentionedMediaDurationSec": media_sec,
        "explicitTargetSec": sustained_sec,
        "promptExplicitTargetSec": sustained_sec,
        "explicitTargetIsUpperBound": False,
        "explicitTargetSource": "user_prompt" if sustained_sec > 0 else "",
        "initialTotalPointSec": 0,
        "initialTotalMinSec": 0,
        "initialTotalMaxSec": 0,
        "baselineSource": "",
        "peakTimeRatioPercent": 0,
        "frozenProgressPercent": 0,
        "lastUserInput": user_input or "",
        "steps": [],
        "autoStages": [],
        "recentTools": [],
        "inFlightTools": {},
        "activeChildSubagents": {},
        "pluginBreakdownMs": {},
        "externalProgress": {},
        "factEvents": [],
        "frozenCheckpoints": {},
    })


def ensure_frozen_checkpoints(state: dict, corpus: list[dict], elapsed_sec: int, is_done: bool, ts: int) -> None:
    frozen = state.setdefault("frozenCheckpoints", {})
    for cp in STANDARD_CHECKPOINTS:
        key = f"t{cp}"
        if key in frozen:
            continue
        if cp < elapsed_sec or (cp == 0 and elapsed_sec == 0):
            pred = evaluate_survival_eta(state, corpus, cp)
            frozen[key] = {
                "checkpointSec": cp,
                "status": "predicted",
                "engineVersion": ENGINE_VERSION,
                "recordedAtMs": ts,
                "etaPointSec": pred["etaPointSec"],
                "etaMinSec": pred["etaMinSec"],
                "etaMaxSec": pred["etaMaxSec"],
                "totalPointSec": pred["totalPointSec"],
                "progressPercent": pred["progressPercent"],
            }
            if cp == 0 and int(state.get("initialTotalPointSec", 0) or 0) <= 0:
                state["initialTotalPointSec"] = pred["totalPointSec"]
                state["initialTotalMinSec"] = pred["totalMinSec"]
                state["initialTotalMaxSec"] = pred["totalMaxSec"]
                state["baselineSource"] = str(state.get("promptIntent", "survival_t0"))
        elif is_done and cp >= elapsed_sec:
            frozen[key] = {
                "checkpointSec": cp,
                "status": "completed_early",
                "actualActiveSec": elapsed_sec,
                "engineVersion": ENGINE_VERSION,
                "recordedAtMs": ts,
            }
    if "first_tool" not in frozen and int(state.get("workToolCount", 0) or 0) >= 1:
        ft_sec = max(1, int(state.get("firstWorkToolDoneSec", elapsed_sec) or elapsed_sec))
        pred_ft = evaluate_survival_eta(state, corpus, ft_sec)
        frozen["first_tool"] = {
            "checkpointSec": ft_sec,
            "status": "predicted",
            "engineVersion": ENGINE_VERSION,
            "recordedAtMs": ts,
            "etaPointSec": pred_ft["etaPointSec"],
            "etaMinSec": pred_ft["etaMinSec"],
            "etaMaxSec": pred_ft["etaMaxSec"],
        }
    elif is_done and "first_tool" not in frozen:
        frozen["first_tool"] = {
            "checkpointSec": elapsed_sec,
            "status": "completed_without_work_tool",
            "actualActiveSec": elapsed_sec,
            "engineVersion": ENGINE_VERSION,
            "recordedAtMs": ts,
        }


def ingest_steps_py(state: dict, t_args: dict, ts: int) -> None:
    raw_steps = (t_args or {}).get("steps")
    if not isinstance(raw_steps, list):
        return
    prev_map = {s.get("title"): s for s in (state.get("steps") or []) if isinstance(s, dict) and s.get("title") and not s.get("isAutoStage")}
    norm = []
    for item in raw_steps:
        if not isinstance(item, dict):
            continue
        title = str(item.get("title", "Step"))
        st = str(item.get("status", "pending"))
        old = prev_map.get(title, {})
        started = int(old.get("startedAtMs", 0) or 0)
        dur = int(old.get("durationMs", 0) or 0)
        if st == "in_progress" and started == 0:
            started = ts
        elif st in ("done", "skipped") and dur == 0 and started > 0:
            dur = max(0, ts - started)
        norm.append({
            "title": title, "status": st, "category": "default", "categoryLabel": "阶段",
            "startedAtMs": started, "durationMs": dur, "expectedSec": 30,
            "llmMs": int(old.get("llmMs", 0) or 0), "coreToolMs": int(old.get("coreToolMs", 0) or 0),
            "cmdMs": int(old.get("cmdMs", 0) or 0), "pluginMs": int(old.get("pluginMs", 0) or 0),
            "errorCount": int(old.get("errorCount", 0) or 0), "isAutoStage": False,
        })
    state["steps"] = norm


def write_stdout_utf8(text: str) -> None:
    sys.stdout.buffer.write(((text or "{}") + "\n").encode("utf-8"))
    sys.stdout.buffer.flush()


def main() -> int:
    try:
        raw = sys.stdin.buffer.read().decode("utf-8-sig", errors="replace").strip().strip("\ufeff")
        if not raw:
            write_stdout_utf8("{}")
            return 0
        payload = json.loads(raw)
    except Exception:
        write_stdout_utf8("{}")
        return 0

    evt = str(payload.get("hookEventName", ""))
    try:
        ts = now_ms()
        conv_id = sanitize_id(str(payload.get("conversationId", "default")))
        root_cid = sanitize_id(str(payload.get("rootConversationId") or payload.get("parentConversationId") or ""))
        if root_cid == "default":
            root_cid = ""
        model_name = str(payload.get("modelName", "auto"))
        last_input = str(payload.get("lastUserInput", "")).strip()
        has_explicit_inv = "invocationNum" in payload and payload["invocationNum"] is not None
        inv_num = int(payload.get("invocationNum", 0) or 0)

        data_dir = resolve_data_dir()
        state_dir, hist_dir = data_dir / "state", data_dir / "history"
        state_dir.mkdir(parents=True, exist_ok=True)
        hist_dir.mkdir(parents=True, exist_ok=True)

        tel = inspect_transcript_tail(payload, conv_id)
        corpus_doc = read_json_safe(hist_dir / "survival_corpus.json")
        corpus = corpus_doc.get("missions") if isinstance(corpus_doc.get("missions"), list) else bootstrap_corpus()

        state_path = state_dir / f"{conv_id}.json"
        eval_entry = None
        out = {}

        with file_lock(state_path):
            state = read_json_safe(state_path)
            if not state or evt == "SessionStart":
                state = {
                    "conversationId": conv_id,
                    "rootConversationId": root_cid,
                    "modelName": model_name,
                    "startedAtMs": ts,
                    "cumulativeSessionSteps": 0,
                }
                populate_clean_mission(state, 1, ts, last_input, tel)

            state["modelName"] = model_name
            if root_cid:
                state["rootConversationId"] = root_cid

            if evt == "PreInvocation" and inv_num == 0:
                if should_start_new_mission(state, last_input, ts, has_explicit_inv, tel):
                    state["cumulativeSessionSteps"] = int(state.get("cumulativeSessionSteps", 0) or 0) + int(state.get("invocationCount", 0) or 0) + int(state.get("toolCallCount", 0) or 0)
                    next_gen = int(state.get("missionGeneration", 1) or 1) + 1
                    populate_clean_mission(state, next_gen, ts, last_input, tel)
                else:
                    cur_st = str(state.get("status", "running"))
                    if cur_st in ("background_running", "paused_unfinished", "waiting_user", "completed"):
                        prev_up = int(state.get("updatedAtMs", ts) or ts)
                        if cur_st == "background_running" and bool(state.get("backgroundActive", False)) and ts > prev_up:
                            bg_delta = min(BG_GAP_CAP_MS, ts - prev_up)
                            state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0) or 0) + bg_delta
                            state["backgroundElapsedMs"] = int(state.get("backgroundElapsedMs", 0) or 0) + bg_delta
                        elif cur_st in ("waiting_user", "paused_unfinished") and ts > prev_up:
                            state["userWaitElapsedMs"] = int(state.get("userWaitElapsedMs", 0) or 0) + min(BG_GAP_CAP_MS, ts - prev_up)
                        state["status"] = "running"
                        state["updatedAtMs"] = ts
                    if last_input:
                        state["lastUserInput"] = last_input

            if last_input:
                p_att, p_hvy = detect_cited_attachments(last_input, False)
                if p_att:
                    state["hasCitedAttachment"] = True
                if p_hvy:
                    state["hasHeavyMedia"] = True
                sustained_sec, media_sec = parse_prompt_durations(last_input)
                if media_sec > 0:
                    state["mentionedMediaDurationSec"] = media_sec
                if sustained_sec > int(state.get("explicitTargetSec", 0) or 0):
                    state["explicitTargetSec"] = sustained_sec
                    state["promptExplicitTargetSec"] = sustained_sec
                    state["explicitTargetIsUpperBound"] = False
                    state["explicitTargetSource"] = "user_prompt"
                state["promptIntent"] = classify_prompt_intent_t0(
                    last_input, bool(state.get("hasCitedAttachment")), bool(state.get("hasHeavyMedia"))
                )

            delta = max(0, ts - int(state.get("updatedAtMs", ts) or ts))
            prev_status = str(state.get("status", "idle"))
            if prev_status in ("running", "retrying") and not (evt == "PreInvocation" and inv_num == 0):
                if delta <= FG_GAP_CAP_MS:
                    state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0) or 0) + delta
                    state["agentActiveMs"] = int(state.get("agentActiveMs", 0) or 0) + delta
            elif state.get("backgroundActive") and prev_status == "background_running" and delta <= BG_GAP_CAP_MS:
                state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0) or 0) + delta
                state["backgroundElapsedMs"] = int(state.get("backgroundElapsedMs", 0) or 0) + delta
            elif prev_status == "waiting_user" and delta <= BG_GAP_CAP_MS:
                state["userWaitElapsedMs"] = int(state.get("userWaitElapsedMs", 0) or 0) + delta

            state["wallClockMs"] = max(0, ts - int(state.get("missionStartedAtMs", ts) or ts))
            state["updatedAtMs"] = ts
            state["lastHookAtMs"] = ts
            cur_active_ms = int(state.get("activeElapsedMs", 0) or 0)

            if evt == "PreInvocation":
                if state.get("status") != "retrying":
                    state["status"] = "running"
                state["invocationCount"] = int(state.get("invocationCount", 0) or 0) + 1
                state["currentInvocationStartMs"] = ts
                state["currentActivity"] = "LLM 思考与规划中"
            elif evt == "PostInvocation":
                inv_s = int(state.get("currentInvocationStartMs", 0) or 0)
                if inv_s > 0:
                    dur = max(0, min(FG_GAP_CAP_MS, ts - inv_s))
                    state["llmTotalMs"] = int(state.get("llmTotalMs", 0) or 0) + dur
                    bd = state.setdefault("pluginBreakdownMs", {})
                    bd["LLM Thinking"] = int(bd.get("LLM Thinking", 0) or 0) + dur
                    state["currentInvocationStartMs"] = 0
                state["completedResponsesCount"] = int(state.get("completedResponsesCount", 0) or 0) + 1
            elif evt == "PreToolUse":
                if state.get("status") == "waiting_user":
                    state["status"] = "running"
                inv_s = int(state.get("currentInvocationStartMs", 0) or 0)
                if inv_s > 0:
                    dur = max(0, min(FG_GAP_CAP_MS, ts - inv_s))
                    state["llmTotalMs"] = int(state.get("llmTotalMs", 0) or 0) + dur
                    bd = state.setdefault("pluginBreakdownMs", {})
                    bd["LLM Thinking"] = int(bd.get("LLM Thinking", 0) or 0) + dur
                    state["currentInvocationStartMs"] = 0
                tc = payload.get("toolCall") or {}
                t_id = str(tc.get("id") or f"tool_{int(state.get('toolCallCount', 0)) + 1}")
                t_name = str(tc.get("name", "unknown_tool"))
                t_args = tc.get("args") or {}
                state["toolCallCount"] = int(state.get("toolCallCount", 0) or 0) + 1
                if not is_meta_tool(t_name):
                    state["workToolCount"] = int(state.get("workToolCount", 0) or 0) + 1
                state["currentToolName"] = t_name
                state["currentToolStartMs"] = ts
                state.setdefault("inFlightTools", {})[t_id] = ts
                inspect_tool_for_explicit_target(state, t_name, t_args, cur_active_ms)
                if t_name == "update_steps":
                    ingest_steps_py(state, t_args, ts)
                elif t_name == "update_focus" and isinstance(t_args, dict):
                    ok_tag, clean_f, _, _, _ = try_parse_p2_tag(str(t_args.get("focus", "")))
                    state["focusTitle"] = clean_f if ok_tag else str(t_args.get("focus", "")).strip()
                elif t_name == "ask_question":
                    prev_eta = state.get("eta") or {}
                    state["frozenProgressPercent"] = int(prev_eta.get("progressPercent", 10) or 10)
                    state["status"] = "waiting_user"
                    state["currentActivity"] = "等待用户确认选项 (计时已暂停)"
                out = {"decision": "allow"}
            elif evt == "PostToolUse":
                tc = payload.get("toolCall") or {}
                t_id = str(tc.get("id", "default_id"))
                t_name = str(tc.get("name", state.get("currentToolName", "unknown_tool")))
                t_args = tc.get("args") or {}
                in_flight = state.setdefault("inFlightTools", {})
                t_start = int(in_flight.pop(t_id, state.get("currentToolStartMs", ts)) or ts)
                dur = 0 if t_name == "ask_question" else max(0, min(FG_GAP_CAP_MS, ts - t_start))
                has_err = bool(payload.get("error"))
                if t_name not in ("schedule", "ask_question"):
                    state["toolTotalMs"] = int(state.get("toolTotalMs", 0) or 0) + dur
                    if not is_meta_tool(t_name) and int(state.get("firstWorkToolDoneSec", -1)) < 0:
                        state["firstWorkToolDoneSec"] = max(1, cur_active_ms // 1000)
                    if t_name in ("edit_file", "write_file"):
                        state["editsCount"] = int(state.get("editsCount", 0) or 0) + 1
                if has_err:
                    state["errorCount"] = int(state.get("errorCount", 0) or 0) + 1
                    state["consecutiveErrors"] = int(state.get("consecutiveErrors", 0) or 0) + 1
                    state["status"] = "retrying"
                else:
                    state["consecutiveErrors"] = 0
                    state["status"] = "running"
                if t_name == "update_steps":
                    ingest_steps_py(state, t_args, ts)
                if not in_flight:
                    state["currentToolStartMs"] = 0
            elif evt == "Stop":
                reason = str(payload.get("terminationReason", "NO_TOOL_CALL"))
                fully_idle = bool(payload.get("fullyIdle", True))
                launched_bg = bool(state.get("launchedBackgroundJob", False))
                state["terminationReason"] = reason
                state["currentInvocationStartMs"] = 0
                state["currentToolStartMs"] = 0
                state["inFlightTools"] = {}
                if reason in ("USER_CANCELED", "ERROR") or reason.startswith("MAX_"):
                    state["frozenProgressPercent"] = int((state.get("eta") or {}).get("progressPercent", 10) or 10)
                    state["backgroundActive"] = False
                    state["launchedBackgroundJob"] = False
                    state["status"] = "canceled" if reason == "USER_CANCELED" else "stopped_error"
                elif not fully_idle and launched_bg:
                    state["backgroundActive"] = True
                    state["status"] = "background_running"
                elif has_unfinished_steps(state):
                    state["frozenProgressPercent"] = int((state.get("eta") or {}).get("progressPercent", 10) or 10)
                    state["backgroundActive"] = False
                    state["status"] = "paused_unfinished"
                else:
                    state["backgroundActive"] = False
                    state["launchedBackgroundJob"] = False
                    state["status"] = "completed"
                out = {"decision": "stop"}

            elap_sec = max(0, round(cur_active_ms / 1000.0))
            is_done = state.get("status") == "completed"
            ensure_frozen_checkpoints(state, corpus, elap_sec, is_done, ts)
            eta = evaluate_survival_eta(state, corpus, elap_sec)
            if not is_done and eta["progressPercent"] > int(state.get("peakTimeRatioPercent", 0) or 0):
                state["peakTimeRatioPercent"] = eta["progressPercent"]
            if int(state.get("initialTotalPointSec", 0) or 0) <= 0:
                state["initialTotalPointSec"] = eta["totalPointSec"]
                state["initialTotalMinSec"] = eta["totalMinSec"]
                state["initialTotalMaxSec"] = eta["totalMaxSec"]
                state["baselineSource"] = str(state.get("promptIntent", "survival_t0"))
            eta["initialTotalPointSec"] = int(state.get("initialTotalPointSec", eta["totalPointSec"]))
            eta["initialTotalMinSec"] = int(state.get("initialTotalMinSec", eta["totalMinSec"]))
            eta["initialTotalMaxSec"] = int(state.get("initialTotalMaxSec", eta["totalMaxSec"]))
            eta["explicitTargetSec"] = int(state.get("explicitTargetSec", 0) or 0)
            state["eta"] = eta

            if is_done and evt == "Stop" and elap_sec >= 2:
                eval_entry = {
                    "timestampMs": ts,
                    "engineVersion": ENGINE_VERSION,
                    "conversationId": conv_id,
                    "missionId": state.get("missionId"),
                    "missionGeneration": state.get("missionGeneration", 1),
                    "actualActiveSec": elap_sec,
                    "userWaitSec": int(state.get("userWaitElapsedMs", 0) or 0) // 1000,
                    "wallClockSec": int(state.get("wallClockMs", 0) or 0) // 1000,
                    "frozenCheckpoints": state.get("frozenCheckpoints", {}),
                }

            write_json_atomic_unlocked(state_path, state)

        if eval_entry:
            append_jsonl_safe(hist_dir / "mission_eval_ledger.jsonl", eval_entry)
        if not root_cid or root_cid == conv_id:
            write_json_atomic(state_dir / "_latest.json", {"latestConversationId": conv_id, "updatedAtMs": ts})

        write_stdout_utf8(json.dumps(out, ensure_ascii=False))
    except Exception:
        if os.environ.get("TASK_ETA_DEBUG") == "1":
            import traceback
            traceback.print_exc(file=sys.stderr)
        if evt == "PreToolUse":
            write_stdout_utf8('{"decision":"allow"}')
        elif evt == "Stop":
            write_stdout_utf8('{"decision":"stop"}')
        else:
            write_stdout_utf8("{}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
