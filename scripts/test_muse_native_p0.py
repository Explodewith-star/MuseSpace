#!/usr/bin/env python3
import datetime as dt, hashlib, importlib.util, json, os, pathlib, subprocess, tempfile, unittest, uuid
P=pathlib.Path(__file__).resolve().parent
s=importlib.util.spec_from_file_location("supervisor",P/"muse-native-supervisor.py")
sup=importlib.util.module_from_spec(s);s.loader.exec_module(sup)
local=sup.local
def uid():return str(uuid.uuid4())
def expiry():return (dt.datetime.now(dt.timezone.utc)+dt.timedelta(minutes=2)).isoformat()
class Bridge(unittest.TestCase):
 def setUp(self):
  self.tmp=tempfile.TemporaryDirectory();self.root=pathlib.Path(self.tmp.name);self.mb=self.root/"mb";self.mb.mkdir(mode=0o700)
  self.pin={k:uid() for k in ("task","request","owner","project","outline","chapter")}|{"number":1,"version":10}
  b=self.pin|{"protocol":2,"phase":"LlmGenerate","sequence":1,"ticket":uid(),"expiresUtc":expiry(),"promptSha256":local.sha(b"sys\0user")}
  self.b=b;self.pref=self.mb/(b["task"]+".LlmGenerate")
  local.write(self.f(".attempt"),b);local.write(self.f(".offer.json"),{"binding":b,"systemPrompt":"sys","userPrompt":"user"})
  order=self.f(".claim-order.json");local.write(order,{"binding":b,"decision":"approved-local-dot-claim","expiresUtc":b["expiresUtc"]})
  self.assertEqual(self.call("claim","--order",order).returncode,0)
  raw=local.read(self.f(".projection.private.json"),2400000);claim=json.loads(raw);self.ps=local.sha(raw)
  self.desc=self.root/"descriptor.json"
  self.descriptor={"protocol":2,"binding":b,"claimId":claim["claimId"],"projection":str(self.f(".projection.private.json")),"projectionSha256":self.ps,"approvedOutputSlot":str(self.f(".approved-reply.txt")),"task":b["task"],"request":b["request"],"phase":b["phase"],"ticket":b["ticket"],"expiresUtc":b["expiresUtc"]}
  local.write(self.desc,self.descriptor)
  self.data="虚构静态输出".encode()
 def tearDown(self):self.tmp.cleanup()
 def f(self,suffix):return pathlib.Path(str(self.pref)+suffix)
 def call(self,op,*args,data=None):
  return subprocess.run(["python3",str(P/"muse-local-phase.py"),str(self.mb),self.b["task"],self.b["phase"],op,*map(str,args)],input=data,capture_output=True)
 def actor(self,data=None,desc=None):return self.call("actor-reply","--descriptor",desc or self.desc,data=self.data if data is None else data)
 def settle(self):
  order=self.f(".settle-order.json")
  if not order.exists():local.write(order,{"binding":self.b,"decision":"approved-local-dot-settle","expiresUtc":self.b["expiresUtc"],"replySha256":local.sha(self.data),"projectionSha256":self.ps})
  return self.call("settle","--order",order,"--reply",self.f(".approved-reply.txt"))
 def bad_desc(self,k,v):
  d=self.root/(k+".json");local.write(d,self.descriptor|{k:v});return d
 def test_one_complete_atomic_and_duplicate_rejected(self):
  self.assertEqual(self.actor().returncode,0);p=self.f(".approved-reply.txt")
  self.assertEqual(local.read(p,800000),self.data);self.assertEqual(p.stat().st_nlink,1);self.assertEqual(p.stat().st_mode&0o777,0o600)
  self.assertNotEqual(self.actor().returncode,0)
  self.assertEqual(self.settle().returncode,0);raw=local.read(self.f(".reply.json"),800000)
  self.assertEqual(json.loads(raw)["text"],self.data.decode());self.assertNotEqual(self.settle().returncode,0)
  self.assertEqual(local.read(self.f(".reply.json"),800000),raw)
 def test_0644_never_repaired(self):
  p=self.f(".approved-reply.txt");p.write_bytes(self.data);p.chmod(0o644)
  self.assertNotEqual(self.actor().returncode,0);self.assertNotEqual(self.settle().returncode,0)
  self.assertEqual(p.stat().st_mode&0o777,0o644);self.assertFalse(self.f(".reply.json").exists())
 def test_0600_direct_write_without_actor_receipt_rejected(self):
  p=self.f(".approved-reply.txt");p.write_bytes(self.data);p.chmod(0o600)
  self.assertNotEqual(self.settle().returncode,0);self.assertFalse(self.f(".reply.json").exists())
 def test_partial_stage_blocks_restart(self):
  p=self.f(".approved-reply.txt.staging");p.write_bytes(b"partial");p.chmod(0o600)
  self.assertNotEqual(self.actor().returncode,0);self.assertFalse(self.f(".approved-reply.txt").exists());self.assertEqual(p.read_bytes(),b"partial")
  self.assertNotEqual(self.settle().returncode,0)
 def test_wrong_request(self):self.assertNotEqual(self.actor(desc=self.bad_desc("request",uid())).returncode,0)
 def test_wrong_ticket(self):self.assertNotEqual(self.actor(desc=self.bad_desc("ticket",uid())).returncode,0)
 def test_wrong_projection_hash(self):self.assertNotEqual(self.actor(desc=self.bad_desc("projectionSha256","0"*64)).returncode,0)
 def test_wrong_owner(self):self.assertNotEqual(self.actor(desc=self.bad_desc("binding",self.b|{"owner":uid()})).returncode,0)
 def test_expired_descriptor(self):self.assertNotEqual(self.actor(desc=self.bad_desc("expiresUtc","2000-01-01T00:00:00+00:00")).returncode,0)
 def test_no_output_symlink(self):
  target=self.root/"target";target.write_bytes(b"unrelated");self.f(".approved-reply.txt").symlink_to(target)
  self.assertNotEqual(self.actor().returncode,0);self.assertEqual(target.read_bytes(),b"unrelated")
 def test_hardlink_rejected(self):
  self.assertEqual(self.actor().returncode,0);os.link(self.f(".approved-reply.txt"),self.root/"extra")
  self.assertNotEqual(self.settle().returncode,0)
 def test_wrong_digest(self):
  self.assertEqual(self.actor().returncode,0);self.f(".approved-reply.txt").write_bytes(b"changed")
  self.assertNotEqual(self.settle().returncode,0)
 def test_wrong_phase(self):self.assertNotEqual(self.actor(desc=self.bad_desc("phase","PostEvents")).returncode,0)
 def test_old_wire_cannot_write(self):
  # Archived v1 proof status is readable, but this v2 command can never claim it.
  self.f(".offer.json").unlink();local.write(self.f(".offer.json"),{"binding":{k:v for k,v in self.b.items() if k not in ("request","protocol")},"systemPrompt":"sys","userPrompt":"user"})
  self.assertNotEqual(self.actor().returncode,0)
 def test_receipt_discovery_no_reissue(self):
  local.write(self.f(".consumed"),{"binding":self.b,"resultSha256":local.sha(self.data)})
  self.assertEqual(self.call("status").stdout.strip(),b"Consumed");self.assertNotEqual(self.actor().returncode,0)
class Supervisor(unittest.TestCase):
 def test_reconcile_and_restart_observations(self):
  pin={k:uid() for k in ("task","request","owner","project","chapter","outline")}|{"number":1,"version":8}
  db={k:pin[k] for k in ("task","request","owner","project","chapter","outline")}|{"status":1,"pending":False}
  rows=[{"binding":pin|{"protocol":2,"phase":phase,"ticket":uid(),"promptSha256":"a"*64},"resultSha256":"a"*64} for phase in sup.CORE]
  ui={"http":200,"chapter":pin["chapter"],"task":pin["task"],"publication":"ready","draftSha":"B"*64}
  self.assertEqual(sup.classify(pin,db,[],None),"ADMITTED")
  self.assertEqual(sup.classify(pin,db,rows[:1],None),"UNKNOWN") # consumed with no raw durable trace
  db|={"rawReplySha":"a"*64};self.assertEqual(sup.classify(pin,db,[],None),"UNKNOWN")
  self.assertEqual(sup.classify(pin,db,rows[:1],None),"WRITER_ACCEPTED")
  db|={"status":2,"pending":True,"draftSha":"b"*64}
  self.assertEqual(sup.classify(pin,db,rows[:3],None),"POSTPROCESS_PENDING")
  self.assertEqual(sup.classify(pin,db,rows,None),"POSTPROCESS_PENDING")
  db["pending"]=False
  self.assertEqual(sup.classify(pin,db,rows[:4],ui),"UNKNOWN")
  self.assertEqual(sup.classify(pin,db,rows,None),"UNKNOWN")
  self.assertEqual(sup.classify(pin,db,rows,ui|{"http":403}),"UNKNOWN")
  self.assertEqual(sup.classify(pin,db,rows,ui),"READY")
  self.assertEqual(sup.classify(pin,db|{"request":uid()},rows,ui),"UNKNOWN")
  self.assertEqual(sup.classify(pin,db|{"status":3,"failure":"LOCAL_DOT_HOLD"},rows[:1],None),"HOLD")
  with tempfile.TemporaryDirectory() as d:
   r=pathlib.Path(d);a=sup.record(r,pin,db,rows,ui);z=list(r.iterdir());b=sup.record(r,pin,db,rows,ui)
   self.assertEqual(a,b);self.assertEqual(set(z),set(r.iterdir()));self.assertTrue(a["noReissue"])
if __name__=="__main__":unittest.main(verbosity=2)
