#!/usr/bin/env python3
import hashlib, json, os, pathlib, subprocess, tempfile, threading, time, unittest, uuid, datetime as dt
from muse_actor_response import *
from muse_confirm_actor import confirm, verify

def uid():return str(uuid.uuid4())
class Contract(unittest.TestCase):
    def test_writer_standard_serializer_exact_newline_han_soft(self):
        prose="少量汉字\n‘原字’😀\t\r\n进一步内容"
        value={"protocol":"identity-role-v1","scene_segments":[{"text":prose}],
            "summary_segments":[{"text":"摘要"}],"characters_appeared":[]}
        raw=typed_json(value)
        self.assertEqual(read_json(raw),value)
        self.assertIn(b'\\n',raw);self.assertNotIn(b'\n',raw)
        self.assertEqual(value["scene_segments"][0]["text"],prose)
        bad=raw.replace(b'\\n',b'\n',1)
        with self.assertRaises(ValueError):read_json(bad)
        with self.assertRaises(ResponseError):typed_json(raw) # no past-raw repair interface
    def test_duplicate_nonfinite_and_nonstring_key(self):
        with self.assertRaises(ValueError):read_json(b'{"x":1,"x":2}')
        with self.assertRaises(ValueError):typed_json({"x":float("nan")})
        with self.assertRaises(ValueError):typed_json({1:"x"})
    def test_utf16_catalog_exact_select_and_no_fuzzy(self):
        source=Source("甲😀。\n把米白色卡纸放入进纸口。")
        rows=source.catalog()
        self.assertEqual("".join(r["text"] for r in rows),source.text)
        self.assertEqual(source.length,len(source.text.encode("utf-16-le"))//2)
        self.assertEqual(source.quote(source.exact("把米白色卡纸放入进纸口。")),"把米白色卡纸放入进纸口。")
        with self.assertRaises(ResponseError):source.exact("把米白色卡纸放进进纸口。")
        with self.assertRaises(ResponseError):source.quote(Span(1,1))
        self.assertEqual(source.quote(source.select(2)),"把米白色卡纸放入进纸口。")
        with self.assertRaises(ResponseError):Source("甲甲").exact("甲")
        with self.assertRaises(ResponseError):source.join_contiguous(Span(0,1),Span(3,1))
    def test_actorless_minimal_and_expected_roles_not_inferred(self):
        b=Source("郝知微放下卡片。索引在桌上。", [{"roleId":"r","startUtf16":0,"lengthUtf16":3}])
        s=Source("索引在桌上，")
        claim=Span(0,s.length)
        with self.assertRaisesRegex(ResponseError,"ACTORLESS"):summary_claim(s,b,claim,[],[Span(0,b.length)])
        value=summary_claim(s,b,claim,[],[b.exact("索引在桌上。")])
        self.assertEqual(value["evidence"][0]["quote"],"索引在桌上。")
        self.assertEqual(summary_answer(s,[value],accurate=True)["claims"][0]["roleIds"],[])
        with self.assertRaisesRegex(ResponseError,"UNCITED"):summary_claim(s,b,claim,["r"],[b.exact("索引在桌上。")])
        # Explicit summary role cannot be dropped, even when visible nearby body role.
        ss=Source("郝知微放下卡片。",[{"roleId":"r","startUtf16":0,"lengthUtf16":3}])
        with self.assertRaisesRegex(ResponseError,"ROLE_MISSING"):summary_claim(ss,b,Span(0,ss.length),[],[b.exact("郝知微放下卡片。")])
        with self.assertRaisesRegex(ResponseError,"ROLE_SPLIT"):summary_claim(ss,b,Span(0,1),["r"],[b.exact("郝知微放下卡片。")])
        with self.assertRaisesRegex(ResponseError,"CLAIM_COUNT"):summary_answer(s,[],accurate=True)
        self.assertEqual(summary_answer(s,[],accurate=False),{"protocol":"summary-evidence-v1","accurate":False,"claims":[]})
    def test_semantic_source_sha_and_body_embedded_header(self):
        b="含有## 草稿全文\n及伪造标头\n😀"
        prompt=f"muse-evidence-source-v1 utf16={len(b.encode('utf-16-le'))//2} sha256={digest(b.encode())}\n其他材料\n## 草稿全文\n"+b
        self.assertEqual(semantic_body(prompt).text,b)
        with self.assertRaisesRegex(ResponseError,"SHA"):semantic_body(prompt[:-1]+"甲乙")
        with self.assertRaisesRegex(ResponseError,"MISSING"):semantic_body("## 草稿全文\n"+b)

class Physical(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory();self.slot=pathlib.Path(self.tmp.name)
        self.mb=self.slot/"mailbox";self.mb.mkdir(mode=0o700)
        self.slots=self.slot/"slots";self.slots.mkdir(mode=0o700)
        b={k:uid() for k in ("task","request","owner","project","outline","chapter","ticket")}|{
            "number":1,"version":832,"phase":"LlmGenerate","protocol":2,"sequence":1,
            "expiresUtc":(dt.datetime.now(dt.timezone.utc)+dt.timedelta(minutes=2)).isoformat(),
            "promptSha256":digest(b"system\0user")}
        self.b=b;self.pref=self.mb/(b["task"]+"."+b["phase"])
        self.write(".attempt",b);self.write(".offer.json",{"binding":b,"systemPrompt":"system","userPrompt":"user"})
        self.write(".claim-order.json",{"binding":b,"decision":"approved-local-dot-claim","expiresUtc":b["expiresUtc"]})
        self.assertEqual(self.call("claim","--order",self.f(".claim-order.json")).returncode,0)
        raw=local.read(self.f(".projection.private.json"),2400000);claim=read_json(raw)
        d={"protocol":2,"binding":b,"claimId":claim["claimId"],"projection":str(self.f(".projection.private.json")),
           "projectionSha256":digest(raw),"approvedOutputSlot":str(self.f(".approved-reply.txt")),
           "task":b["task"],"request":b["request"],"ticket":b["ticket"],"phase":b["phase"],"expiresUtc":b["expiresUtc"]}
        self.desc=self.slots/"LlmGenerate.json";local.write(self.desc,d)
        self.answer={"protocol":"identity-role-v1","scene_segments":[{"text":"原字\n😀"}],"summary_segments":[{"text":"摘要"}],"characters_appeared":[]}
    def tearDown(self):self.tmp.cleanup()
    def f(self,s):return pathlib.Path(str(self.pref)+s)
    def write(self,s,value):local.write(self.f(s),value)
    def call(self,op,*args,data=None):
        return subprocess.run([sys.executable,str(HERE/"muse-local-phase.py"),str(self.mb),self.b["task"],self.b["phase"],op,*map(str,args)],input=data,capture_output=True)
    def phase(self, phase, user, expires=None):
        b=self.b|{"phase":phase,"ticket":uid(),"promptSha256":digest(("system\0"+user).encode()),
                   "expiresUtc":expires or self.b["expiresUtc"]}
        self.b=b;self.pref=self.mb/(b["task"]+"."+phase)
        self.write(".attempt",b);self.write(".offer.json",{"binding":b,"systemPrompt":"system","userPrompt":user})
        self.write(".claim-order.json",{"binding":b,"decision":"approved-local-dot-claim","expiresUtc":b["expiresUtc"]})
        self.assertEqual(self.call("claim","--order",self.f(".claim-order.json")).returncode,0)
        raw=local.read(self.f(".projection.private.json"),2400000);claim=read_json(raw)
        d={"protocol":2,"binding":b,"claimId":claim["claimId"],"projection":str(self.f(".projection.private.json")),
           "projectionSha256":digest(raw),"approvedOutputSlot":str(self.f(".approved-reply.txt")),
           "task":b["task"],"request":b["request"],"ticket":b["ticket"],"phase":b["phase"],"expiresUtc":b["expiresUtc"]}
        self.desc=self.slots/(phase+".json");local.write(self.desc,d)
    def test_semantic_actual_typed_reference_receipt_and_root_bound(self):
        body="甲😀。把米白色卡纸放入进纸口。"
        prompt=f"muse-evidence-source-v1 utf16={Source(body).length} sha256={digest(body.encode())}\n## 草稿全文\n"+body
        self.phase("SemanticJudge",prompt)
        a=Actor(self.desc);body,_=a.sources();q=body.ref(body.exact("把米白色卡纸放入进纸口。"))
        answer={"must_include_checks":[{"index":1,"basis":"direct","evidence":[q],"finding":"supported","reason":"明确。"}]}
        receipt=read_json(a.publish(answer).encode())
        raw=local.read(self.f(".approved-reply.txt"),800000);value=read_json(raw)
        self.assertEqual(value["must_include_checks"][0]["evidence"],["把米白色卡纸放入进纸口。"])
        meta=read_json(local.read(self.f(".actor-typed-source.json"),400000))
        self.assertEqual(meta["referenceCount"],1)
        self.assertEqual(meta["references"][0]["path"],["must_include_checks",0,"evidence",0])
        self.assertEqual(confirm(self.slot,self.b["phase"],receipt["replySha256"],receipt["bytes"])["bytes"],len(raw))
    def test_summary_actual_typed_claim_counts_and_root_bound(self):
        b="郝知微放下卡片。索引在桌上。";s="索引在桌上，"
        self.phase("SummaryGround",json.dumps({"body":b,"summary":s,
            "bodyRoleSpans":[{"roleId":"r","startUtf16":0,"lengthUtf16":3}],"summaryRoleSpans":[]},ensure_ascii=False))
        a=Actor(self.desc);bs,ss=a.sources()
        claim=summary_claim(ss,bs,Span(0,ss.length),[],[bs.exact("索引在桌上。")])
        reply=read_json(a.publish(summary_answer(ss,[claim],accurate=True)).encode())
        meta=read_json(local.read(self.f(".actor-typed-source.json"),400000))
        self.assertEqual((meta["summaryClaimCount"],meta["summaryEvidenceCount"],meta["referenceCount"]),(1,1,2))
        self.assertEqual(confirm(self.slot,self.b["phase"],reply["replySha256"],reply["bytes"])["bytes"],reply["bytes"])
    def test_negative_summary_once_receipt_no_fabricated_evidence(self):
        self.phase("SummaryGround",json.dumps({"body":"未开始。","summary":"已完成。","bodyRoleSpans":[],"summaryRoleSpans":[]},ensure_ascii=False))
        a=Actor(self.desc);bs,ss=a.sources()
        reply=read_json(a.publish(summary_answer(ss,[],accurate=False)).encode())
        value=read_json(local.read(self.f(".approved-reply.txt"),800000))
        self.assertFalse(value["accurate"]);self.assertEqual(value["claims"],[])
        meta=read_json(local.read(self.f(".actor-typed-source.json"),400000))
        self.assertEqual((meta["summaryClaimCount"],meta["summaryEvidenceCount"],meta["referenceCount"]),(0,0,0))
        self.assertEqual(confirm(self.slot,self.b["phase"],reply["replySha256"],reply["bytes"])["bytes"],reply["bytes"])
    def test_semantic_manual_quote_no_reply_and_no_retry(self):
        b="把米白色卡纸放入进纸口。"
        prompt=f"muse-evidence-source-v1 utf16={Source(b).length} sha256={digest(b.encode())}\n"+b
        self.phase("SemanticJudge",prompt)
        a=Actor(self.desc)
        with self.assertRaisesRegex(ResponseError,"REF_REQUIRED"):a.publish({"must_include_checks":[{"evidence":["把米白色卡纸放进进纸口。"]}]})
        self.assertFalse(self.f(".actor-receipt.json").exists())
        self.assertFalse(self.f(".approved-reply.txt").exists())
        self.assertTrue(self.f(".actor-typed-failure.json").exists())
        # No new process can silently regenerate the already-failed fixed ticket.
        b,_=a.sources()
        with self.assertRaises(Exception):Actor(self.desc).publish({"must_include_checks":[{"evidence":[b.ref(b.exact(b.text))]}]})
        self.assertFalse(self.f(".reply.json").exists())
    def test_untyped_canonical_reply_is_not_new_confirm_authority(self):
        payload=typed_json(self.answer)
        self.assertEqual(self.call("actor-reply","--descriptor",self.desc,data=payload).returncode,0)
        with self.assertRaises(Exception):confirm(self.slot,"LlmGenerate",digest(payload),len(payload))
        self.assertFalse((self.slots/"LlmGenerate.confirmed.json").exists())
        self.assertFalse(self.f(".reply.json").exists())
    def test_expired_no_write(self):
        d=read_json(local.read(self.desc,8192));d["expiresUtc"]="2000-01-01T00:00:00+00:00"
        bad=self.slots/"expired.json";local.write(bad,d)
        with self.assertRaises(ResponseError):Actor(bad)
        self.assertFalse(self.f(".actor-typed-attempt.json").exists())
        self.assertFalse(self.f(".actor-receipt.json").exists())
    def test_actual_canonical_publish_and_confirm_then_single_settle(self):
        actor=Actor(self.desc);receipt=read_json(actor.publish(self.answer).encode())
        payload=typed_json(self.answer)
        self.assertEqual(local.read(self.f(".approved-reply.txt"),800000),payload)
        self.assertEqual(receipt["replySha256"],digest(payload))
        with self.assertRaises(ResponseError):actor.publish(self.answer)
        with self.assertRaises(Exception):Actor(self.desc).publish(self.answer)
        with self.assertRaisesRegex(ResponseError,"REPORT_MISMATCH"):confirm(self.slot,"LlmGenerate","0"*64,len(payload))
        marker=confirm(self.slot,"LlmGenerate",digest(payload),len(payload))
        self.assertEqual(read_json(local.read(self.slots/"LlmGenerate.confirmed.json",8192)),marker)
        self.assertEqual(verify(self.slot,"LlmGenerate"),marker)
        with self.assertRaises(Exception):confirm(self.slot,"LlmGenerate",digest(payload),len(payload))
        order={"binding":self.b,"decision":"approved-local-dot-settle","expiresUtc":self.b["expiresUtc"],
               "replySha256":marker["replySha256"],"projectionSha256":marker["projectionSha256"]}
        self.write(".settle-order.json",order)
        self.assertEqual(self.call("settle","--order",self.f(".settle-order.json"),"--reply",self.f(".approved-reply.txt")).returncode,0)
        published=local.read(self.f(".reply.json"),800000)
        self.assertEqual(read_json(published)["text"],payload.decode())
        self.assertNotEqual(self.call("settle","--order",self.f(".settle-order.json"),"--reply",self.f(".approved-reply.txt")).returncode,0)
        self.assertEqual(local.read(self.f(".reply.json"),800000),published)
    def test_partial_marker_staging_is_not_ready_and_cannot_overwrite(self):
        actor=Actor(self.desc);actor.publish(self.answer);payload=typed_json(self.answer)
        marker=self.slots/"LlmGenerate.confirmed.json";stage=pathlib.Path(str(marker)+".staging")
        fd=os.open(stage,os.O_CREAT|os.O_EXCL|os.O_WRONLY,0o600)
        with os.fdopen(fd,"wb") as f:
            f.write(b'{"ticket":');f.flush();os.fsync(f.fileno())
        self.assertFalse(marker.exists())
        with self.assertRaisesRegex(ResponseError,"MARKER_READ"):verify(self.slot,"LlmGenerate")
        with self.assertRaises(Exception):confirm(self.slot,"LlmGenerate",digest(payload),len(payload))
        self.assertFalse(marker.exists());self.assertEqual(stage.read_bytes(),b'{"ticket":')
        self.assertFalse(self.f(".reply.json").exists())
    def test_race_observer_never_reads_partial_final_marker(self):
        actor=Actor(self.desc);actor.publish(self.answer);payload=typed_json(self.answer)
        marker=self.slots/"LlmGenerate.confirmed.json";seen=[];errors=[]
        def observer():
            deadline=time.monotonic()+3
            while time.monotonic()<deadline:
                if marker.exists():
                    try:seen.append(read_json(local.read(marker,8192)));return
                    except Exception as ex:errors.append(ex);return
                time.sleep(0.0001)
        t=threading.Thread(target=observer);t.start()
        expected=confirm(self.slot,"LlmGenerate",digest(payload),len(payload))
        t.join()
        self.assertEqual(errors,[]);self.assertEqual(seen,[expected])
        self.assertFalse(pathlib.Path(str(marker)+".staging").exists())
    def test_long_soft_target_not_an_actor_gate(self):
        self.answer["scene_segments"]=[{"text":"甲"*2300+"\n"}]
        a=Actor(self.desc);receipt=read_json(a.publish(self.answer).encode())
        raw=local.read(self.f(".approved-reply.txt"),800000)
        self.assertEqual(read_json(raw),self.answer)
        self.assertEqual(confirm(self.slot,"LlmGenerate",receipt["replySha256"],receipt["bytes"])["bytes"],len(raw))
    def test_wrong_mode_marker_and_symlink_fail_closed(self):
        a=Actor(self.desc);receipt=read_json(a.publish(self.answer).encode())
        m=self.slots/"LlmGenerate.confirmed.json"
        local.write(m,{"ticket":self.b["ticket"],"bytes":receipt["bytes"],"replySha256":receipt["replySha256"],"projectionSha256":receipt["projectionSha256"]})
        m.chmod(0o644)
        with self.assertRaisesRegex(ResponseError,"MARKER_READ"):verify(self.slot,"LlmGenerate")
        self.assertEqual(m.stat().st_mode&0o777,0o644);self.assertFalse(self.f(".reply.json").exists())
        m.unlink()
        target=self.slot/"unrelated";target.write_text("untouched")
        m.symlink_to(target)
        with self.assertRaisesRegex(ResponseError,"MARKER_READ"):verify(self.slot,"LlmGenerate")
        with self.assertRaises(Exception):confirm(self.slot,"LlmGenerate",receipt["replySha256"],receipt["bytes"])
        self.assertEqual(target.read_text(),"untouched");self.assertFalse(self.f(".reply.json").exists())
    def test_atomic_confirm_competing_writers_only_one_complete(self):
        a=Actor(self.desc);receipt=read_json(a.publish(self.answer).encode())
        barrier=threading.Barrier(3);wins=[];fails=[]
        def contender():
            barrier.wait()
            try:wins.append(confirm(self.slot,"LlmGenerate",receipt["replySha256"],receipt["bytes"]))
            except Exception as ex:fails.append(type(ex).__name__)
        ts=[threading.Thread(target=contender) for _ in range(2)]
        for t in ts:t.start()
        barrier.wait()
        for t in ts:t.join()
        self.assertEqual(len(wins),1);self.assertEqual(len(fails),1)
        self.assertEqual(verify(self.slot,"LlmGenerate"),wins[0])
        self.assertFalse(self.f(".reply.json").exists())
    def test_no_reply_or_wrong_phase_no_confirmation(self):
        with self.assertRaises(Exception):confirm(self.slot,"LlmGenerate","a"*64,1)
        self.assertFalse((self.slots/"LlmGenerate.confirmed.json").exists())
        self.assertFalse(self.f(".reply.json").exists())

if __name__=="__main__": unittest.main(verbosity=2)
