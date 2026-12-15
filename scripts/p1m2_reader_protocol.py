"""Offline packet and scoring functions; no transport or project writes."""
import hashlib
import json

RULES = (
    "只依据当前正文和问题。是非事实：yes 表示明确成立，no 表示明确否定，"
    "unknown 表示证据不足或有歧义；询问执行者时回答正文明确的姓名，否则为 unknown。"
    "只返回 JSON 对象，键为 answer 和 quotes；quotes 为一至三条可逐字定位的连续短引文，"
    "每条在正文中只出现一次，必要时用多处引文。不要拼接正文原本不相邻的词句。"
)


def packet(row):
    return {"body": row["body"], "question": row["question"], "rules": RULES}


def packet_sha256(outbound):
    canonical = json.dumps(outbound, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


def _unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate")
        result[key] = value
    return result


def score(row, key, raw, *, submitted_packet):
    """Check this frozen packet, not arbitrary prose or interpretation."""
    body = row["body"]
    if (submitted_packet != packet(row)
            or packet_sha256(submitted_packet) != key.get("packet_sha256")):
        return "source_mismatch"
    anchors = key["required_anchors"]
    if (row["id"] != key["id"] or hashlib.sha256(body.encode()).hexdigest() != key["sha256"]
            or not anchors or any(not a or body.count(a) != 1 for a in anchors)):
        return "source_mismatch"
    try:
        obj = json.loads(raw, object_pairs_hook=_unique_keys)
    except (TypeError, ValueError):
        return "format"
    if not isinstance(obj, dict) or set(obj) != {"answer", "quotes"}:
        return "format"
    answer, quotes = obj["answer"], obj["quotes"]
    if (not isinstance(answer, str) or not answer.strip() or not isinstance(quotes, list)
            or not 1 <= len(quotes) <= 3 or any(not isinstance(q, str) or not q.strip() for q in quotes)):
        return "format"
    if len(set(quotes)) != len(quotes) or any(body.count(q) != 1 for q in quotes):
        return "citation"
    expected = {"liang": "梁文", "tian": "田策"}.get(key["expected"], key["expected"])
    if answer != expected:
        return "unknown_false_pass" if expected == "unknown" and answer == "yes" else "wrong_answer"
    if any(not any(a in q for q in quotes) for a in anchors):
        return "insufficient_evidence"
    return "pass"
