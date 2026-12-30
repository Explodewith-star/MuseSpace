#!/usr/bin/env python3
"""Read-only state reconciliation for a specific previously admitted native task.
Observes actual DB/owner GET/receipt facts supplied by the operator. Does not admit,
enqueue, settle or retry. Only app-side authority may establish Ready.
"""
import argparse, datetime as dt, hashlib, importlib.util, json, os, re
from pathlib import Path
spec=importlib.util.spec_from_file_location("local_phase",Path(__file__).with_name("muse-local-phase.py"))
local=importlib.util.module_from_spec(spec);spec.loader.exec_module(local)
CORE=["LlmGenerate","SemanticJudge","SummaryGround","PostEvents","PostCanon","PostThreads"]
def digest(v):
    return isinstance(v,str) and re.fullmatch(r"[a-fA-F0-9]{64}",v) is not None
def same_digest(a,b):
    return digest(a) and digest(b) and bytes.fromhex(a)==bytes.fromhex(b)
def phase_order(number):return CORE if number==1 else CORE[:3]+["SelectedSourceEvidence"]+CORE[3:]

def classify(pin, db, receipts, ui):
    # Evidence is metadata only. Missing sources or HTTP denial cannot prove ready.
    keys=("task","request","owner","project","chapter","outline")
    if not isinstance(db,dict) or any(db.get(k)!=pin.get(k) for k in keys):
        return "UNKNOWN"
    if type(db.get("pending")) is not bool or type(db.get("status")) is not int:
        return "UNKNOWN"
    order=phase_order(pin["number"]);seen=[];tickets=set()
    for row in receipts:
        b=row.get("binding",{}) if isinstance(row,dict) else {}
        phase=b.get("phase")
        if (len(seen)>=len(order) or phase!=order[len(seen)] or any(b.get(k)!=pin.get(k) for k in keys)
            or b.get("protocol")!=2 or b.get("number")!=pin["number"]
            or b.get("version")!=pin["version"] or b.get("ticket") in tickets
            or not local.good_uuid(b.get("ticket")) or not digest(b.get("promptSha256"))
            or b.get("manifestSha256")!=pin.get("manifestSha256")
            or not digest(row.get("resultSha256"))):return "UNKNOWN"
        tickets.add(b["ticket"]);seen.append(phase)
    accepted=bool(seen) and same_digest(db.get("rawReplySha"),receipts[0].get("resultSha256"))
    # Explicit authoritative hold overrides no-delivery or partial receipt states.
    if db["status"]==3 or db.get("failure") or db.get("warning") or db.get("traceWarning"):
        return "HOLD"
    if (seen and not accepted) or (not seen and db.get("rawReplySha") is not None):
        return "UNKNOWN"
    if db["status"] in (0,1):
        if db["pending"]:return "UNKNOWN"
        return "WRITER_ACCEPTED" if accepted else "ADMITTED"
    if db["status"]!=2 or not accepted or not digest(db.get("draftSha")):
        return "UNKNOWN"
    if db["pending"]:return "POSTPROCESS_PENDING"
    # A DB completion with missing seals or no successful original author read is not Ready.
    if seen!=order or not isinstance(ui,dict) or ui.get("http")!=200:
        return "UNKNOWN"
    if ui.get("task")!=pin["task"] or ui.get("chapter")!=pin["chapter"]:
        return "UNKNOWN"
    if ui.get("publication")=="held":return "HOLD"
    if ui.get("publication")!="ready" or not same_digest(ui.get("draftSha"),db["draftSha"]):
        return "UNKNOWN"
    return "READY"

def record(root,pin,db,receipts,ui):
    # Pin every read against one durable immutable original request. No credentials,
    # reply, projection, prompt, or story text are written into the journal.
    root=Path(root);os.close(local.private_dir(root))
    allowed_pin=("task","request","owner","project","chapter","outline","number","version","manifestSha256")
    assert set(pin)<=set(allowed_pin) and all(local.good_uuid(pin.get(k)) for k in allowed_pin[:6])
    assert type(pin.get("number"))==int and 1<=pin["number"]<=8 and type(pin.get("version"))==int and pin["version"]>0
    if pin.get("manifestSha256") is not None:assert digest(pin["manifestSha256"])
    pin_path=root/"original-request.json"
    if pin_path.exists():assert json.loads(local.read(pin_path,8192))==pin
    else:local.write(pin_path,pin)
    state=classify(pin,db,receipts,ui)
    sanitized_db={k:db.get(k) for k in ("task","request","owner","project","chapter","outline","pending","status","rawReplySha","draftSha") if isinstance(db,dict)}
    for k in ("failure","warning","traceWarning"):
        sanitized_db[k]=bool(db.get(k)) if isinstance(db,dict) else False
    stage={"state":state,"pin":pin,"authority":sanitized_db,"receipts":[{"phase":r.get("binding",{}).get("phase"),"ticket":r.get("binding",{}).get("ticket"),"resultSha256":r.get("resultSha256")} for r in receipts],
           "ui":{k:ui.get(k) for k in ("http","task","chapter","publication","draftSha")} if isinstance(ui,dict) else None,
           "noReissue":True}
    payload=local.raw_json(stage);path=root/(hashlib.sha256(payload).hexdigest()+".observed.json")
    if path.exists():assert local.read(path,50000)==payload
    else:local.atomic(path,payload)
    return stage

def main():
    p=argparse.ArgumentParser();p.add_argument("journal",type=Path);p.add_argument("observation",type=Path);a=p.parse_args()
    x=json.loads(local.read(a.observation,200000));print(json.dumps(record(a.journal,x["pin"],x.get("db"),x.get("receipts",[]),x.get("ui")),ensure_ascii=False))
if __name__=="__main__":main()
