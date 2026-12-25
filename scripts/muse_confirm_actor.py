#!/usr/bin/env python3
"""Independent root confirmation of ONE actor-reported receipt. Publication is
atomic and exclusive; no settle, repair, auto-resume or second consumption.
Use from the actual operator/root handshake, not from the writing actor.
"""
import argparse
import json
from pathlib import Path
import sys
from muse_actor_response import Actor, Span, local, digest, read_json, require, ResponseError

def _inspect(slot: Path, phase: str, reported_sha: str, reported_bytes: int):
    require(slot.is_absolute() and slot.resolve()==slot, "CONFIRM_SLOT_PATH")
    require(phase in local.PHASES, "CONFIRM_PHASE")
    require(local.isdigest(reported_sha) and type(reported_bytes) is int and
            0<reported_bytes<=800000,"CONFIRM_REPORTED_DIGEST")
    descriptor=slot/"slots"/(phase+".json")
    actor=Actor(descriptor)
    d,b=actor.d,actor.binding
    require(actor.phase==phase and actor.mailbox==slot/"mailbox","CONFIRM_PHASE_BINDING")
    prefix=actor.mailbox/(actor.task+"."+phase)
    def f(s): return Path(str(prefix)+s)
    require(not f(".hold").exists() and not f(".consumed").exists() and
            not f(".reply-attempt").exists() and not f(".settle-order.json").exists()
            and not f(".reply.json").exists(), "CONFIRM_ALREADY_TERMINAL")
    offer=read_json(local.read(f(".offer.json"),2400000))
    claim=read_json(local.read(f(".claim.json"),8192))
    require(offer["binding"]==b and claim["binding"]==b and
            claim["claimId"]==d["claimId"] and actor.projection=={**offer,**claim} and
            read_json(local.read(f(".attempt"),8192))==b,"CONFIRM_PROJECTED_OFFER_BINDING")
    require(local.good_uuid(d["claimId"]), "CONFIRM_CLAIM")
    raw=local.read(f(".approved-reply.txt"),800000)
    require(len(raw)==reported_bytes and digest(raw)==reported_sha,"CONFIRM_ACTOR_REPORT_MISMATCH")
    typed_attempt=read_json(local.read(f(".actor-typed-attempt.json"),8192))
    typed_source=read_json(local.read(f(".actor-typed-source.json"),400000))
    typed_binding={"binding":b,"claimId":claim["claimId"],"projectionSha256":d["projectionSha256"],"codec":"typed-source-v1"}
    body=summary=None
    if phase in ("SemanticJudge","SummaryGround"):
        body,summary=actor.sources()
    require(typed_attempt==typed_binding and typed_source==typed_binding|{
            "replySha256":reported_sha,"bytes":reported_bytes,
            "bodySha256":body.sha256 if body else None,
            "summarySha256":summary.sha256 if summary else None,
            "referenceCount":typed_source.get("referenceCount"),"references":typed_source.get("references"),
            "summaryClaimCount":typed_source.get("summaryClaimCount"),
            "summaryEvidenceCount":typed_source.get("summaryEvidenceCount")} and
            type(typed_source.get("referenceCount")) is int and typed_source["referenceCount"]>=0 and
            type(typed_source.get("references")) is list and
            typed_source["referenceCount"]==len(typed_source["references"]) and
            not f(".actor-typed-failure.json").exists(),"CONFIRM_TYPED_SOURCE_MISMATCH")
    value=read_json(raw)
    seen=set()
    for ref in typed_source["references"]:
        require(type(ref) is dict and set(ref)=={"path","source","startUtf16","lengthUtf16"} and
                type(ref["path"]) is list and all(type(k) in (str,int) for k in ref["path"]) and
                tuple(ref["path"]) not in seen,"CONFIRM_TYPED_REFERENCE_SHAPE")
        seen.add(tuple(ref["path"]))
        selected=body if ref["source"]=="body" else summary if ref["source"]=="summary" else None
        require(selected is not None,"CONFIRM_TYPED_REFERENCE_SOURCE")
        quoted=value
        for k in ref["path"]: quoted=quoted[k]
        require(quoted==selected.quote(Span(ref["startUtf16"],ref["lengthUtf16"])),
                "CONFIRM_TYPED_REFERENCE_MISMATCH")
    if phase=="SummaryGround":
        claims=value["claims"]
        expected={( "claims",i,"summaryQuote") for i in range(len(claims))} | {
            ("claims",i,"evidence",j,"quote") for i,c in enumerate(claims) for j in range(len(c["evidence"]))}
        require(seen==expected and typed_source["summaryClaimCount"]==len(claims) and
                typed_source["summaryEvidenceCount"]==sum(len(c["evidence"]) for c in claims),
                "CONFIRM_SUMMARY_REFERENCE_COVERAGE")
    else:
        require(typed_source["summaryClaimCount"]==typed_source["summaryEvidenceCount"]==0,
                "CONFIRM_UNEXPECTED_SUMMARY_REFERENCES")
    if phase=="SemanticJudge":
        expected={("must_include_checks",i,"evidence",j) for i,c in enumerate(value.get("must_include_checks",[]))
                  for j in range(len(c["evidence"]))}
        expected|={("must_include_checks",i,k) for i,c in enumerate(value.get("must_include_checks",[]))
                   for k in ("action","cause","effect") if c.get(k) not in (None,"")}
        expected|={(k,i,"quote") for k in ("counts","disclosure_checks") for i,c in enumerate(value.get(k,[]))
                    if c.get("quote") not in (None,"")}
        require(expected.issubset(seen),"CONFIRM_SEMANTIC_REFERENCE_COVERAGE")
    receipt=read_json(local.read(f(".actor-receipt.json"),8192))
    require(receipt=={"binding":b,"claimId":claim["claimId"],"projectionSha256":d["projectionSha256"],
        "replySha256":reported_sha,"bytes":reported_bytes},"CONFIRM_ACTUAL_RECEIPT_MISMATCH")
    require(local.utc()<local.expiry(d["expiresUtc"])<=local.expiry(b["expiresUtc"]),
            "CONFIRM_EXPIRED")
    marker=slot/"slots"/(phase+".confirmed.json")
    data={"ticket":d["ticket"],"replySha256":reported_sha,
          "projectionSha256":d["projectionSha256"],"bytes":reported_bytes}
    return marker,data

def verify(slot: Path, phase: str):
    """Read-only operator verification before creating its one settle order.
    Explicit per-invariant diagnostics; a missing/partial marker is never
    treated as permission and no code retries the product."""
    require(slot.is_absolute() and slot.resolve()==slot and phase in local.PHASES,
            "CONFIRM_SLOT_OR_PHASE")
    marker=slot/"slots"/(phase+".confirmed.json")
    try:
        claimed=read_json(local.read(marker,8192))
    except Exception as ex:
        raise ResponseError("CONFIRM_MARKER_READ_"+type(ex).__name__) from ex
    require(type(claimed) is dict and set(claimed)=={"ticket","replySha256","projectionSha256","bytes"},
            "CONFIRM_MARKER_SHAPE")
    expected_path,data=_inspect(slot,phase,claimed["replySha256"],claimed["bytes"])
    require(expected_path==marker and data==claimed,"CONFIRM_MARKER_BINDING")
    # Full re-read guards an unexpected mutation between observation and verification.
    require(read_json(local.read(marker,8192))==data,"CONFIRM_MARKER_CHANGED")
    return data

def confirm(slot: Path, phase: str, reported_sha: str, reported_bytes: int):
    marker,data=_inspect(slot,phase,reported_sha,reported_bytes)
    # The same physical atomic writer tested by canonical actor-reply. Until
    # fsync + renameat2 NOREPLACE succeeds, only staging exists and marker absent.
    local.atomic(marker, local.raw_json(data))
    require(read_json(local.read(marker,8192))==data,"CONFIRM_MARKER_READBACK")
    return data
def main():
    p=argparse.ArgumentParser()
    p.add_argument("slot",type=Path)
    p.add_argument("phase",choices=local.PHASES)
    p.add_argument("sha",nargs="?");p.add_argument("bytes",type=int,nargs="?")
    p.add_argument("--verify",action="store_true",help="read-only operator marker verification")
    a=p.parse_args()
    try:
        require((a.sha is None and a.bytes is None) if a.verify else
                (a.sha is not None and a.bytes is not None),"CONFIRM_ARGUMENTS")
        result=verify(a.slot,a.phase) if a.verify else confirm(a.slot,a.phase,a.sha,a.bytes)
        print(json.dumps(result,sort_keys=True))
        return 0
    except ResponseError as ex:
        print("HOLD: "+str(ex),file=sys.stderr)
    except Exception as ex:
        # never log source prose or secret paths; categorize immutable failure
        print("HOLD: CONFIRM_PHYSICAL_"+type(ex).__name__,file=sys.stderr)
    return 1
if __name__=="__main__": sys.exit(main())
