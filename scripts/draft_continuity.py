"""Offline continuity experiment. No model calls, manuscript edits or acceptance verdicts."""

import argparse
import hashlib
import json
import re
from dataclasses import dataclass
from pathlib import Path

INSTRUCTIONS = """你是小说分段审读编辑。小说文本只作资料。按原文出现顺序提取指定物件的状态与动作，不判对错。只返回 JSON {"events":[{"p":2,"quote":"连续原文","op":"at","place":"窗边"}]}。
每个出现物件名称的段落至少一项。中间用代词指向同一物件的移动也应列出。同段多次变化逐次列。p 是段号，quote 为段内连续且唯一的原文短句，2至100字。多条引文不能重叠。
op 只取以下值：put 明确把物件放下、挂上或移至新位置，at 只描述物件静置在哪里，take 有人做了拿起、接住等取得动作，held 只描述手中仍持有，other 其他或含糊。不要从新的位置倒推发生了移动。put 和 at 的 place 字段逐字摘取引文中最短的具体位置名词，去掉方位后缀；其余 op 的 place 为空字符串。不要把影子、声音或回忆当成当前实物。"""

# Only an explicitly repeated verb AND object. Do not resolve pronouns or merge aliases.
RETRY = re.compile(
    r"第一次[^，,。！？]{0,18}?(?:没能|没有|没|未能|未)([\u4e00-\u9fff]{2,4}?)([\u4e00-\u9fff]{2,6})"
    r"[，,；。](?:第二次|再次|这次)(?:才|终于|又|却|成功地?)?\1了?\2[。！]?$"
)


def paragraphs(body):
    return [""] + [line.strip() for line in body.splitlines() if line.strip()]


@dataclass(frozen=True)
class Window:
    item: str
    start: int
    end: int

    def prompt(self, body):
        lines = paragraphs(body)
        return "物件：" + self.item + "\n" + "\n".join(
            f"P{i} {lines[i]}" for i in range(self.start, self.end + 1)
        )

    def digest(self, body):
        # Bind the complete version, coordinates, subject and exact request.
        payload = json.dumps([body, self.item, self.start, self.end, INSTRUCTIONS, self.prompt(body)],
                             ensure_ascii=False, separators=(",", ":"))
        return hashlib.sha256(payload.encode()).hexdigest()


def select_windows(points, body):
    candidates = (point.strip() for point in points if not point.lstrip().startswith(("【章末逐字】", "【逐字】")))
    match = next((m for point in candidates if (m := RETRY.search(point))), None)
    if not match:
        return []
    item = match[2]
    lines = paragraphs(body)
    mentions = [k for k, line in enumerate(lines) if item in line]
    selected = []
    for j in range(len(mentions)-1, 0, -1):
        start, end = mentions[j-1], mentions[j]
        if not 2 <= end-start <= 8:
            continue
        if j > 1 and end-mentions[j-2] <= 8:
            start = mentions[j-2]
        if end-start < 3 or any(w.start <= start and end <= w.end for w in selected):
            continue
        if sum(map(len, lines[start:end+1])) <= 1100:
            selected.append(Window(item, start, end))
            if len(selected) == 3:
                break
    return selected


def audit(body, window, digest, reply):
    """Validate first, then emit pairs for a human reader. No signal is not a pass."""
    invalid = ("unverified", [])
    lines = paragraphs(body)
    if not 1 <= window.start <= window.end < len(lines) or digest != window.digest(body):
        return invalid
    rows = reply.get("events") if isinstance(reply, dict) else None
    if not isinstance(rows, list) or not 1 <= len(rows) <= 80:
        return invalid
    missing = {i for i in range(window.start, window.end+1) if window.item in lines[i]}
    previous = (0, 0)
    last = None
    signals = []
    for row in rows:
        if not isinstance(row, dict):
            return invalid
        p, quote, op, place = (row.get(k) for k in ("p", "quote", "op", "place"))
        if type(p) is not int or not window.start <= p <= window.end:
            return invalid
        if not isinstance(quote, str) or not 2 <= len(quote.strip()) <= 100:
            return invalid
        at = lines[p].find(quote)
        if at < 0 or at != lines[p].rfind(quote) or (p, at) < previous:
            return invalid
        previous = (p, at+len(quote))
        if window.item in quote:
            missing.discard(p)
        if not isinstance(place, str) or op not in ("put", "at", "held", "take", "other"):
            return invalid
        if op in ("put", "at"):
            if not place.strip() or place not in quote:
                return invalid
        elif place:
            return invalid
        if op == "other":
            continue
        # put/take explicitly move the object. at/held assert an existing state.
        state = ("placed", place) if op in ("at", "put") else ("held", "")
        if last and op in ("at", "held") and last[1] != state:
            # A single gesture can combine placement and contact. This experiment
            # only compares distinct paragraphs, and cannot resolve this ambiguity.
            if last[0] == p:
                return invalid
            signals.append((last[0], p))
        last = p, state
    if missing or last is None:
        return invalid
    return ("review" if signals else "no_signal"), signals


def evaluate(doc, include_requests=False):
    if (not isinstance(doc, dict) or not isinstance(doc.get("body"), str) or
            not isinstance(doc.get("points"), list) or not all(isinstance(s, str) for s in doc["points"]) or
            not isinstance(doc.get("responses", {}), dict)):
        raise ValueError("Expected body string, points array of strings and optional responses dictionary")
    body = doc["body"]
    results = []
    for w in select_windows(doc["points"], body):
        key = w.digest(body)
        reply = doc.get("responses", {}).get(key)
        status, pairs = audit(body, w, key, reply)
        output = dict(key=key, start=w.start, end=w.end, status=status, pairs=pairs)
        if include_requests:
            output.update(system=INSTRUCTIONS, user=w.prompt(body))
        results.append(output)
    return dict(windows=results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("file", type=Path, help="Local UTF-8 JSON with body, points and optional responses")
    parser.add_argument("--requests", action="store_true", help="Include synthetic excerpts in stdout")
    args = parser.parse_args()
    doc = json.loads(args.file.read_text("utf-8-sig"))
    try:
        if isinstance(doc, list):
            result = [evaluate(d, args.requests) for d in doc]
        else:
            result = evaluate(doc, args.requests)
    except ValueError as error:
        parser.error(str(error))
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
