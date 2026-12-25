#!/usr/bin/env python3
"""Native owner-scoped local handoff. No service, model, queue or sockets.
V2 writes exactly one protected reply via actor-reply; old sealed receipts read-only.
No caller may repair/reissue a rejected prior reply or auto-resume an expired ticket.
"""
import argparse, ctypes, datetime as dt, hashlib, json, os, re, stat, sys, uuid
from pathlib import Path
PHASES = ("LlmGenerate","SemanticJudge","SummaryGround","SelectedSourceEvidence","PostEvents","PostCanon","PostThreads")
os.umask(0o077)

def require(v):
    if not v: raise ValueError("unexpected local phase state")

def sha(x): return hashlib.sha256(x).hexdigest()

def private_dir(path):
    require(path.is_absolute() and path.resolve()==path)
    fd=os.open(path,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW)
    st=os.fstat(fd)
    if not (stat.S_ISDIR(st.st_mode) and stat.S_IMODE(st.st_mode)==0o700 and st.st_uid==os.geteuid()):
        os.close(fd); raise ValueError("private directory required")
    return fd

def read(path, limit):
    path=Path(path)
    d=private_dir(path.parent)
    try:
        fd=os.open(path.name,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK,dir_fd=d)
        with os.fdopen(fd,"rb") as f:
            s=os.fstat(f.fileno())
            require(stat.S_ISREG(s.st_mode) and stat.S_IMODE(s.st_mode)==0o600 and s.st_uid==os.geteuid() and s.st_nlink==1 and 0<s.st_size<=limit)
            raw=f.read(limit+1);require(len(raw)==s.st_size);return raw
    finally: os.close(d)

def raw_json(x): return (json.dumps(x,sort_keys=True,separators=(",",":"),ensure_ascii=True)+"\n").encode()

def atomic(path, payload):
    """Publish complete bytes exactly once via renameat2(RENAME_NOREPLACE).
    A crash leaves an exclusive staging file, not a valid partial final; no delete,
    chmod, or retry of an existing file. No hard-link window."""
    path=Path(path); require(payload and len(payload)<=4_800_000)
    d=private_dir(path.parent)
    stage=path.name+".staging"
    try:
        require(not os.path.lexists(path))
        fd=os.open(stage,os.O_WRONLY|os.O_NOFOLLOW|os.O_CREAT|os.O_EXCL,0o600,dir_fd=d)
        with os.fdopen(fd,"wb") as f:
            f.write(payload);f.flush();os.fsync(f.fileno())
            s=os.fstat(f.fileno())
            require(stat.S_ISREG(s.st_mode) and stat.S_IMODE(s.st_mode)==0o600 and s.st_uid==os.geteuid() and s.st_nlink==1 and s.st_size==len(payload))
        libc=ctypes.CDLL(None,use_errno=True)
        rename=libc.renameat2
        rename.argtypes=(ctypes.c_int,ctypes.c_char_p,ctypes.c_int,ctypes.c_char_p,ctypes.c_uint)
        rename.restype=ctypes.c_int
        if rename(d,os.fsencode(stage),d,os.fsencode(path.name),1):
            raise OSError(ctypes.get_errno(),"atomic exclusive publish failed")
        os.fsync(d)
    finally:os.close(d)

def write(path,x):atomic(path,raw_json(x))
def expiry(v):return dt.datetime.fromisoformat(v.replace("Z","+00:00"))
def utc():return dt.datetime.now(dt.timezone.utc)

def isdigest(v):return isinstance(v,str) and re.fullmatch(r"[0-9a-f]{64}",v) is not None
def good_uuid(v):
    try:return str(uuid.UUID(v))==v and uuid.UUID(v).int!=0
    except (ValueError,TypeError,AttributeError):return False

def main():
    p=argparse.ArgumentParser()
    p.add_argument("mailbox",type=Path)
    p.add_argument("task",type=lambda v:str(uuid.UUID(v)))
    p.add_argument("phase",choices=PHASES)
    p.add_argument("operation",choices=("status","claim","actor-reply","settle"))
    p.add_argument("--order",type=Path)
    p.add_argument("--reply",type=Path)
    p.add_argument("--descriptor",type=Path)
    a=p.parse_args()
    root=a.mailbox
    os.close(private_dir(root))
    def f(s):return root/(a.task+"."+a.phase+s)
    def live():
        require(not f(".hold").exists() and not f(".consumed").exists())
        o=json.loads(read(f(".offer.json"),2400000));b=o["binding"]
        require(b["task"]==a.task and b["phase"]==a.phase and b["sequence"]==1 and expiry(b["expiresUtc"])>utc())
        require(b.get("protocol")==2 and all(good_uuid(b.get(k)) for k in ("request","task","owner","project","outline","chapter","ticket")))
        require("manifestSha256" not in b or isdigest(b["manifestSha256"]))
        require(type(b.get("number")) is int and 1<=b["number"]<=8 and type(b.get("version")) is int and b["version"]>0)
        require(a.phase!="SelectedSourceEvidence" or 2<=b["number"]<=8)
        require(b["promptSha256"]==sha((o["systemPrompt"]+chr(0)+o["userPrompt"]).encode()))
        require(json.loads(read(f(".attempt"),8192))==b)
        return o,b
    def projection(o,b):
        claim=json.loads(read(f(".claim.json"),8192));require(claim["binding"]==b and good_uuid(claim["claimId"]))
        raw=read(f(".projection.private.json"),2400000)
        require(json.loads(raw)=={**o,**claim})
        return claim,sha(raw)
    if a.operation=="status":
        # Existing receipt bytes are never reclassified into product Ready; complete
        # authority is the original DB receipt + raw trace + ordinary owner GET.
        attempt=json.loads(read(f(".attempt"),8192))
        require(attempt["task"]==a.task and attempt["phase"]==a.phase)
        if f(".hold").exists():
            require(json.loads(read(f(".hold"),8192))==attempt)
            print("HOLD");return
        if f(".consumed").exists():
            done=json.loads(read(f(".consumed"),8192))
            require(done["binding"]==attempt and isdigest(done["resultSha256"]))
            print("Consumed");return
        _,b=live();print(json.dumps(dict(binding=b,claimed=f(".claim.json").exists())));return
    o,b=live()
    if a.operation=="actor-reply":
        require(a.order is None and a.reply is None and a.descriptor is not None)
        desc=json.loads(read(a.descriptor,8192));claim,proj=projection(o,b)
        require(desc["protocol"]==2 and desc["binding"]==b and desc["claimId"]==claim["claimId"])
        require(desc["projection"]==str(f(".projection.private.json")) and desc["approvedOutputSlot"]==str(f(".approved-reply.txt")))
        require(desc["projectionSha256"]==proj and desc["request"]==b["request"] and desc["task"]==b["task"] and desc["ticket"]==b["ticket"] and desc["phase"]==b["phase"])
        require(utc()<expiry(desc["expiresUtc"])<=expiry(b["expiresUtc"]))
        payload=sys.stdin.buffer.read(800001);require(0<len(payload)<=800000 and payload.decode("utf-8").strip())
        live();atomic(f(".approved-reply.txt"),payload)
        require(sha(read(f(".approved-reply.txt"),800000))==sha(payload))
        receipt={"binding":b,"claimId":claim["claimId"],"projectionSha256":proj,"replySha256":sha(payload),"bytes":len(payload)}
        write(f(".actor-receipt.json"),receipt)
        print(json.dumps(receipt));return
    require(a.descriptor is None)
    require(a.order is not None and a.order.parent==root and a.order==f("."+a.operation+"-order.json"))
    order=json.loads(read(a.order,8192))
    require(order["binding"]==b and order["decision"]==("approved-local-dot-"+a.operation) and
      utc()<expiry(order["expiresUtc"])<=expiry(b["expiresUtc"]))
    if a.operation=="claim":
        require(a.reply is None)
        claim={"binding":b,"claimId":str(uuid.uuid4())}
        write(f(".claim.json"),claim)
        write(f(".projection.private.json"),{**o,**claim})
        live()
        print(json.dumps({"binding":b,"claimId":claim["claimId"],"projectionSha256":sha(read(f(".projection.private.json"),2400000))}))
    else:
        require(a.reply==f(".approved-reply.txt"))
        response=read(a.reply,800000).decode("utf-8")
        claim,proj=projection(o,b)
        require(sha(response.encode())==order["replySha256"] and proj==order["projectionSha256"])
        actor=json.loads(read(f(".actor-receipt.json"),8192))
        require(actor=={"binding":b,"claimId":claim["claimId"],"projectionSha256":proj,
                       "replySha256":order["replySha256"],"bytes":len(response.encode())})
        # Persist exclusive attempt before publication; restart is read-only and may
        # not replace incomplete publication or consume the same output a second time.
        write(f(".reply-attempt"),{"binding":b,"resultSha256":order["replySha256"]})
        live()
        write(f(".reply.json"),{**claim,"text":response,"resultSha256":order["replySha256"]})
        print("Published once; query original receipt; do not retry.")
if __name__=="__main__":
    try:main()
    except Exception:raise SystemExit("HOLD: no repeat; check only the original task.")
