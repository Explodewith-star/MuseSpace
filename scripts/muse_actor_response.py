#!/usr/bin/env python3
"""Dot actor first-response encoder (role native/ordinary). It does not generate,
retry, repair, settle, or reclassify a prior response. The actor supplies the
semantic decisions and selects exact source spans. One standard JSON serialization
is passed to the existing immutable canonical actor-reply entry point.
"""
from __future__ import annotations
import datetime as dt
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import subprocess
import sys
from dataclasses import dataclass

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("muse_local_phase", HERE / "muse-local-phase.py")
assert spec and spec.loader
local = importlib.util.module_from_spec(spec)
spec.loader.exec_module(local)

class ResponseError(ValueError):
    pass

def require(ok, code):
    if not ok:
        raise ResponseError(code)

def digest(data: bytes):
    return hashlib.sha256(data).hexdigest()

def unique_pairs(pairs):
    out = {}
    for k,v in pairs:
        require(k not in out, "DUPLICATE_JSON_KEY")
        out[k] = v
    return out

def read_json(data):
    return json.loads(data, object_pairs_hook=unique_pairs,
                      parse_constant=lambda x: (_ for _ in ()).throw(ResponseError("NONFINITE_JSON")))

def typed_json(value: dict) -> bytes:
    """Serialize the actor's original *typed* answer, not prior raw model bytes.
    No strings are normalized, substituted, repaired, shortened or added."""
    require(type(value) is dict, "TYPED_OBJECT_REQUIRED")
    def check(x, depth=0):
        require(depth <= 12, "JSON_DEPTH")
        if type(x) is dict:
            require(all(type(k) is str for k in x), "JSON_OBJECT_KEYS")
            for k,v in x.items(): check(k, depth+1); check(v, depth+1)
        elif type(x) is list:
            for y in x: check(y,depth+1)
        else:
            require(type(x) in (str,int,float,bool,type(None)), "JSON_VALUE_TYPE")
            # UTF-8 will reject lone surrogates. No lossy encode.
            if type(x) is str: x.encode("utf-8", errors="strict")
    check(value)
    payload = json.dumps(value, ensure_ascii=False, separators=(",",":"), allow_nan=False).encode("utf-8")
    require(read_json(payload) == value, "JSON_ROUNDTRIP")
    require(0 < len(payload) <= 800000, "CANONICAL_PAYLOAD_BYTES")
    return payload

@dataclass(frozen=True)
class Span:
    start: int
    length: int

@dataclass(frozen=True)
class QuoteRef:
    source_sha256: str
    span: Span

class Source:
    """Immutable frozen original. UTF16 coordinates are .NET string coordinates.
    A quote is always the actual substring, never actor transcription or fuzzy matching."""
    def __init__(self, text: str, roles=()):
        require(type(text) is str, "SOURCE_TEXT")
        self.text = text
        self.raw = text.encode("utf-16-le", errors="strict")
        self.sha256 = digest(text.encode("utf-8", errors="strict"))
        self.roles = tuple(roles)
        for r in self.roles:
            require(type(r) is dict and set(r)=={"roleId","startUtf16","lengthUtf16"} and type(r["roleId"]) is str,
                    "ROLE_SPAN_SHAPE")
            self.quote(Span(r["startUtf16"],r["lengthUtf16"]))
    @property
    def length(self): return len(self.raw)//2
    def quote(self, span: Span) -> str:
        require(type(span) is Span and type(span.start) is int and type(span.length) is int and
                span.start >= 0 and 0 < span.length <= self.length and
                span.start+span.length <= self.length, "SOURCE_SPAN_RANGE")
        try: return self.raw[2*span.start:2*(span.start+span.length)].decode("utf-16-le", errors="strict")
        except UnicodeDecodeError as ex: raise ResponseError("SOURCE_SPAN_SPLITS_SURROGATE") from ex
    def ref(self, span: Span):
        self.quote(span)
        return QuoteRef(self.sha256,span)
    def exact(self, text: str) -> Span:
        """Optional explicit short exact and unique source selection. No fuzzy search,
        no guessed replacement if text cannot be found. Prefer numbered source cuts."""
        require(type(text) is str and text, "EXACT_SELECTION_EMPTY")
        at=self.text.find(text)
        require(at>=0 and self.text.find(text,at+1)<0, "EXACT_SELECTION_NOT_UNIQUE")
        return Span(len(self.text[:at].encode("utf-16-le"))//2,len(text.encode("utf-16-le"))//2)
    def intersecting_roles(self, span: Span, complete=False):
        self.quote(span)
        a,b=span.start,span.start+span.length
        if complete:
            return {r["roleId"] for r in self.roles if a<=r["startUtf16"] and r["startUtf16"]+r["lengthUtf16"]<=b}
        return {r["roleId"] for r in self.roles if r["startUtf16"]<b and a<r["startUtf16"]+r["lengthUtf16"]}
    def catalog(self):
        """Stable source-local sentence/clause catalog, including every original code
        unit. Punctuation remains attached. The actor picks IDs or explicit UTF16
        cuts and remains responsible for semantic support."""
        # Split at natural clause endings, include exactly the actual delimiter.
        cursor=0; rows=[]
        for match in re.finditer(r"[^。！？；，、：\n]+[。！？；，、：\n]*|[。！？；，、：\n]+",self.text):
            v=match.group()
            length=len(v.encode("utf-16-le"))//2
            span=Span(cursor,length)
            require(self.quote(span)==v,"CATALOG_SOURCE_BINDING")
            rows.append({"id":len(rows)+1,"startUtf16":cursor,"lengthUtf16":length,
                         "text":v,"roleIds":sorted(self.intersecting_roles(span))})
            cursor+=length
        require(cursor==self.length,"CATALOG_COVERAGE")
        return rows
    def select(self, row_id: int, offset: int=0, length: int|None=None):
        rows=self.catalog()
        require(type(row_id) is int and 1<=row_id<=len(rows),"SOURCE_ROW_ID")
        row=rows[row_id-1]
        require(type(offset) is int and 0<=offset<row["lengthUtf16"],"SOURCE_ROW_OFFSET")
        if length is None: length=row["lengthUtf16"]-offset
        require(type(length) is int and 0<length<=row["lengthUtf16"]-offset,"SOURCE_ROW_LENGTH")
        span=Span(row["startUtf16"]+offset,length)
        self.quote(span)
        return span
    def join_contiguous(self,*spans: Span):
        require(bool(spans),"SOURCE_JOIN_EMPTY")
        for s in spans: self.quote(s)
        require(all(a.start+a.length==b.start for a,b in zip(spans,spans[1:])),"SOURCE_JOIN_NOT_CONTIGUOUS")
        return Span(spans[0].start,sum(s.length for s in spans))

def summary_claim(summary: Source, body: Source, claim: Span, role_ids: list[str],
                  evidence: list[Span]):
    """Only source binding is mechanical. The reviewing actor decides independent
    minimal facts, role IDs (including implicit actors), evidence and entailment."""
    require(type(role_ids) is list and len(role_ids)<=64 and
            all(type(x) is str for x in role_ids) and len(role_ids)==len(set(role_ids)),
            "SUMMARY_ROLE_IDS")
    require(type(evidence) is list and 1<=len(evidence)<=12 and
            len(evidence)==len(set(evidence)), "SUMMARY_EVIDENCE_COUNT")
    q=summary.quote(claim)
    for r in summary.roles:
        a,b=r["startUtf16"],r["startUtf16"]+r["lengthUtf16"]
        if a<claim.start+claim.length and claim.start<b:
            require(claim.start<=a and b<=claim.start+claim.length,"SUMMARY_ROLE_SPLIT")
    require(summary.intersecting_roles(claim).issubset(role_ids),"SUMMARY_ROLE_MISSING")
    cited=set()
    refs=[]
    for ref in evidence:
        require(ref.length<=2048,"SUMMARY_QUOTE_LENGTH")
        quote=body.quote(ref)
        cited|=body.intersecting_roles(ref, complete=True)
        refs.append({"startUtf16":ref.start,"lengthUtf16":ref.length,"quote":quote})
    require(set(role_ids).issubset(cited),"SUMMARY_ROLE_UNCITED")
    require(bool(role_ids) or not cited,"ACTORLESS_CLAIM_HAS_ROLE_EVIDENCE")
    return {"summaryStartUtf16":claim.start,"summaryLengthUtf16":claim.length,
            "summaryQuote":q,"roleIds":role_ids.copy(),"evidence":refs,"finding":"supported"}

def summary_answer(summary: Source, claims: list[dict], *, accurate: bool):
    require(type(accurate) is bool and type(claims) is list,"SUMMARY_ANSWER_TYPE")
    if not accurate:
        require(not claims,"NEGATIVE_SUMMARY_NO_REWRITE")
        return {"protocol":"summary-evidence-v1","accurate":False,"claims":[]}
    require(1<=len(claims)<=128,"SUMMARY_CLAIM_COUNT")
    cursor=0
    for c in claims:
        require(c["summaryStartUtf16"]==cursor,"SUMMARY_COVERAGE")
        require(summary.quote(Span(cursor,c["summaryLengthUtf16"]))==c["summaryQuote"],"SUMMARY_SOURCE_BINDING")
        cursor+=c["summaryLengthUtf16"]
    require(cursor==summary.length,"SUMMARY_COVERAGE")
    return {"protocol":"summary-evidence-v1","accurate":True,"claims":claims.copy()}

def semantic_body(user_prompt):
    """Header is emitted by product in role-v2 prompt before all user content.
    Body is the exact bound suffix; problem text can itself contain headings."""
    match=re.match(r"\Amuse-evidence-source-v1 utf16=([0-9]+) sha256=([0-9a-f]{64})\n",user_prompt)
    require(match is not None,"SEMANTIC_SOURCE_BINDING_MISSING")
    length=int(match[1])
    require(0<length<=100000,"SEMANTIC_SOURCE_LENGTH")
    raw=user_prompt.encode("utf-16-le")
    try: body=raw[-2*length:].decode("utf-16-le",errors="strict")
    except UnicodeDecodeError as ex: raise ResponseError("SEMANTIC_SOURCE_BOUNDARY") from ex
    source=Source(body)
    require(source.length==length and source.sha256==match[2],"SEMANTIC_SOURCE_SHA")
    return source

class Actor:
    """Open only the current private role phase. Decision-making stays with actor.
    Publishing is one attempt per instance plus canonical on-disk exactly-once."""
    def __init__(self, descriptor: Path|str):
        self.descriptor=Path(descriptor)
        d=read_json(local.read(self.descriptor,8192));self.d=d
        b=d["binding"];self.binding=b
        self.mailbox=Path(d["projection"]).parent
        self.task=b["task"]; self.phase=b["phase"]
        require(local.good_uuid(self.task) and self.phase in local.PHASES,"ACTOR_BINDING")
        p=self.mailbox/(self.task+"."+self.phase+".projection.private.json")
        require(str(p)==d["projection"] and d["approvedOutputSlot"]==
                str(self.mailbox/(self.task+"."+self.phase+".approved-reply.txt")),"ACTOR_SOURCE_PATH")
        raw=local.read(p,2400000)
        self.projection=read_json(raw)
        require(d["protocol"]==2 and self.projection["binding"]==b and b["protocol"]==2 and
            self.projection["claimId"]==d["claimId"] and digest(raw)==d["projectionSha256"] and
            all(d[k]==b[k] for k in ("task","request","ticket","phase")) and
            b["promptSha256"]==digest((self.projection["systemPrompt"]+"\0"+self.projection["userPrompt"]).encode()) and
            local.utc()<local.expiry(d["expiresUtc"])<=local.expiry(b["expiresUtc"]),
            "ACTOR_SOURCE_BINDING")
        self.attempted=False
    def sources(self):
        if self.phase=="SemanticJudge": return semantic_body(self.projection["userPrompt"]),None
        require(self.phase=="SummaryGround","PHASE_NO_EVIDENCE_SOURCE")
        p=read_json(self.projection["userPrompt"])
        return Source(p["body"],p["bodyRoleSpans"]),Source(p["summary"],p["summaryRoleSpans"])
    def _prefix(self,suffix):
        return self.mailbox/(self.task+"."+self.phase+suffix)
    def publish(self, answer: dict):
        # Single original submission; not an interface for repair or replay.
        require(not self.attempted,"ACTOR_ALREADY_ATTEMPTED")
        self.attempted=True
        require(local.utc()<local.expiry(self.d["expiresUtc"]) and
                not any(self._prefix(s).exists() for s in (".hold",".consumed",".reply-attempt",
                ".approved-reply.txt",".actor-receipt.json")),"ACTOR_NO_REISSUE")
        binding={"binding":self.binding,"claimId":self.d["claimId"],
                 "projectionSha256":self.d["projectionSha256"],"codec":"typed-source-v1"}
        local.write(self._prefix(".actor-typed-attempt.json"),binding)
        try:
            body=summary=None
            if self.phase in ("SemanticJudge","SummaryGround"):
                body,summary=self.sources()
            refs=[]
            # Semantic evidence fields must come from explicit frozen source
            # references. No automatic restoration from a model's mistyped quote.
            if self.phase=="SemanticJudge":
                for row in answer.get("must_include_checks",[]):
                    require(type(row) is dict and type(row.get("evidence")) is list and
                            all(type(q) is QuoteRef for q in row["evidence"]),"SEMANTIC_EVIDENCE_REF_REQUIRED")
                    for key in ("action","cause","effect"):
                        if row.get(key) not in (None,""):
                            require(type(row[key]) is QuoteRef,"SEMANTIC_ACTION_REF_REQUIRED")
                for key in ("counts","disclosure_checks"):
                    for row in answer.get(key,[]):
                        if "quote" in row and row["quote"] not in (None,""):
                            require(type(row["quote"]) is QuoteRef,"SEMANTIC_QUOTE_REF_REQUIRED")
            def materialize(x,path=()):
                if type(x) is QuoteRef:
                    require(body is not None and x.source_sha256==body.sha256,"QUOTEREF_FOREIGN_SOURCE")
                    quote=body.quote(x.span)
                    refs.append({"path":list(path),"source":"body","startUtf16":x.span.start,"lengthUtf16":x.span.length})
                    return quote
                if type(x) is list:return [materialize(v,path+(i,)) for i,v in enumerate(x)]
                if type(x) is dict:return {k:materialize(v,path+(k,)) for k,v in x.items()}
                return x
            value=materialize(answer)
            summary_claim_count=summary_evidence_count=0
            if self.phase=="SummaryGround":
                # Validate exact declared coordinates and role choices again;
                # equality is required. Never fill an omitted role or edit quote.
                require(type(value) is dict and set(value)=={"protocol","accurate","claims"} and
                        value["protocol"]=="summary-evidence-v1","SUMMARY_ENVELOPE")
                checked=[]
                require(not refs,"SUMMARY_USE_EXPLICIT_SPANS")
                for i,c in enumerate(value["claims"]):
                    claim_span=Span(c["summaryStartUtf16"],c["summaryLengthUtf16"])
                    evidence_spans=[Span(x["startUtf16"],x["lengthUtf16"]) for x in c["evidence"]]
                    regenerated=summary_claim(summary,body,claim_span,c["roleIds"],evidence_spans)
                    require(regenerated==c,"SUMMARY_TYPED_SOURCE_MISMATCH")
                    refs.append({"path":["claims",i,"summaryQuote"],"source":"summary",
                                 "startUtf16":claim_span.start,"lengthUtf16":claim_span.length})
                    for j,x in enumerate(evidence_spans):
                        refs.append({"path":["claims",i,"evidence",j,"quote"],"source":"body",
                                     "startUtf16":x.start,"lengthUtf16":x.length})
                    summary_claim_count+=1;summary_evidence_count+=len(evidence_spans)
                    checked.append(c)
                require(summary_answer(summary,checked,accurate=value["accurate"])==value,"SUMMARY_TYPED_SOURCE_MISMATCH")
            payload=typed_json(value)
            local.write(self._prefix(".actor-typed-source.json"),
                binding|{"replySha256":digest(payload),"bytes":len(payload),
                         "bodySha256":body.sha256 if body else None,
                         "summarySha256":summary.sha256 if summary else None,
                         "referenceCount":len(refs),"references":refs,
                         "summaryClaimCount":summary_claim_count,"summaryEvidenceCount":summary_evidence_count})
            # No draft target-length check, heuristic quote repair, or content mutation here.
            # Strict product parser and semantic gate remain the final authority.
            return subprocess.run([sys.executable,str(HERE/"muse-local-phase.py"),str(self.mailbox),
                                   self.task,self.phase,"actor-reply","--descriptor",str(self.descriptor)],
                                  input=payload,check=True,capture_output=True,text=False).stdout.decode("utf-8")
        except Exception as ex:
            # No content or private source in diagnostic. If physical write failed,
            # its original stage remains, and the ticket cannot be automatically retried.
            local.write(self._prefix(".actor-typed-failure.json"),binding|
                        {"failure":str(ex) if isinstance(ex,ResponseError) else type(ex).__name__})
            raise

def main():
    import argparse
    p=argparse.ArgumentParser(description="Inspect bound source catalog; do not publish from this CLI.")
    p.add_argument("descriptor",type=Path)
    a=p.parse_args();actor=Actor(a.descriptor);body,summary=actor.sources()
    print(json.dumps({"bodySha256":body.sha256,"body":body.catalog(),
        "summarySha256":summary.sha256 if summary else None,"summary":summary.catalog() if summary else []},
        ensure_ascii=False,indent=2))
if __name__=="__main__":
    try: main()
    except (ValueError,KeyError,TypeError,UnicodeError,PermissionError) as ex:
        raise SystemExit("HOLD: source unavailable; no model response published") from ex
