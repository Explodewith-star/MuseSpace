"""P1-M4-OFF-01: blind hash index and first-draft arithmetic only; no prose or I/O services."""
import argparse
import hashlib
import json
import re
import sys
from pathlib import Path

SLOTS = tuple(f"{group}{i}" for group in "ABCD" for i in range(1, 4))
FLAGS = ("continuable", "baseline", "full_rewrite", "key_false_clear", "severe_false_clear")
TOKEN = {"blind_id", "content_sha256", "binding"}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def digest(value, size=64):
    return isinstance(value, str) and re.fullmatch(f"[0-9a-f]{{{size}}}", value) is not None


def fingerprint(*parts):
    return hashlib.sha256("|".join(parts).encode("ascii")).hexdigest()


def index(manifest):
    """Validate the fixed roster before exposing even one item. Null means undelivered."""
    require(isinstance(manifest, dict) and set(manifest) == {"candidate_sha", "blind_seed", "drafts"}
            and digest(manifest["candidate_sha"], 40) and digest(manifest["blind_seed"])
            and isinstance(manifest["drafts"], list), "invalid_manifest")
    first, later, seen, delivered = {}, [], set(), {}
    for i, row in enumerate(manifest["drafts"]):
        require(isinstance(row, dict) and set(row) == {"slot", "attempt", "kind", "content_sha256"}
                and row["slot"] in SLOTS, f"draft[{i}]: invalid_slot_or_fields")
        slot, attempt, content = row["slot"], row["attempt"], row["content_sha256"]
        require(type(attempt) is int and attempt >= 1 and (content is None or digest(content)),
                f"{slot}: invalid_attempt_or_hash")
        require((slot, attempt) not in seen, f"{slot}: duplicate_attempt")
        seen.add((slot, attempt))
        if attempt > 1:
            require(row["kind"] in ("retry", "revision"), f"{slot}: invalid_later_kind")
            later.append(row)
            continue
        require(row["kind"] == "first", f"{slot}: first_required")
        if content is not None:
            if content in delivered:
                raise ValueError(f"{slot}: duplicate_first_hash_with_{delivered[content]}")
            delivered[content] = slot
        blind_id = fingerprint(manifest["blind_seed"], slot)
        first[slot] = None if content is None else {
            "blind_id": blind_id, "content_sha256": content,
            "binding": fingerprint(blind_id, manifest["candidate_sha"], content),
        }
    missing = sorted(set(SLOTS) - first.keys())
    require(not missing, "missing_first: " + ",".join(missing))
    return first, sorted(later, key=lambda r: (r["slot"], r["attempt"]))


def blind(manifest):
    first, _ = index(manifest)
    return sorted((item for item in first.values() if item), key=lambda item: item["blind_id"])


def evaluate(manifest, reviews):
    first, later = index(manifest)
    slots = {item["blind_id"]: slot for slot, item in first.items() if item}
    require(isinstance(reviews, list), "reviews_array_required")
    by_slot = {}
    for i, row in enumerate(reviews):
        require(isinstance(row, dict) and digest(row.get("blind_id")) and row["blind_id"] in slots,
                f"review[{i}]: unknown_blind_id")
        slot = slots[row["blind_id"]]
        require(slot not in by_slot, f"{slot}: duplicate_review")
        require(TOKEN | {"state"} <= row.keys() <= TOKEN | {"state", "evidence_sha256", *FLAGS}
                and row["state"] in ("reviewed", "pending", "unreviewed", "insufficient_evidence"),
                f"{slot}: invalid_review")
        by_slot[slot] = row

    counts = dict.fromkeys(FLAGS, 0)
    counts.update(undelivered=0, unresolved=0, reviewed=0)
    trace = []
    for slot in SLOTS:
        token, row = first[slot], by_slot.get(slot)
        item = {"slot": slot, "first": token}
        if token is None:
            item["state"] = "undelivered"
            counts["undelivered"] += 1
        elif row is None:
            item["state"] = "unreviewed"
        elif any(row[k] != token[k] for k in TOKEN):
            item["state"] = "stale_review"
        elif row["state"] != "reviewed":
            item["state"] = row["state"]
        elif not digest(row.get("evidence_sha256")) or not all(type(row.get(k)) is bool for k in FLAGS):
            item["state"] = "insufficient_evidence"
        else:
            item["state"] = "reviewed"
            item["evidence_sha256"] = row["evidence_sha256"]
            item["ratings"] = {key: row[key] for key in FLAGS}
            counts["reviewed"] += 1
            for key in FLAGS:
                counts[key] += int(row[key])
        if item["state"] not in ("reviewed", "undelivered"):
            counts["unresolved"] += 1
        trace.append(item)

    failed = [rule for rule, ok in (
        ("continuable>=10", counts["continuable"] >= 10),
        ("baseline>=11", counts["baseline"] >= 11),
        ("full_rewrite<=1", counts["full_rewrite"] <= 1),
        ("key_false_clear=0", counts["key_false_clear"] == 0),
        ("severe_false_clear=0", counts["severe_false_clear"] == 0),
        ("unresolved=0", counts["unresolved"] == 0),
    ) if not ok]
    return {"scope": "offline_arithmetic_only", "candidate_sha": manifest["candidate_sha"],
            "denominator": len(SLOTS), "counts": counts, "failed_rules": failed,
            "thresholds_met": not failed, "items": trace, "excluded_later": later}


def unique(pairs):
    require(len(pairs) == len(dict(pairs)), "duplicate_json_key")
    return dict(pairs)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("blind", "score"):
        cmd = commands.add_parser(name)
        cmd.add_argument("manifest", type=Path)
        if name == "score":
            cmd.add_argument("reviews", type=Path)
    args = parser.parse_args()
    try:
        manifest = load(args.manifest)
        result = blind(manifest) if args.command == "blind" else evaluate(manifest, load(args.reviews))
    except (OSError, UnicodeError, json.JSONDecodeError, RecursionError):
        print("invalid_or_unreadable_json", file=sys.stderr)
        return 2
    except ValueError as exc:
        print(exc, file=sys.stderr)
        return 2
    print(json.dumps(result, sort_keys=True, separators=(",", ":")))
    return int(args.command == "score" and not result["thresholds_met"])


if __name__ == "__main__":
    sys.exit(main())
