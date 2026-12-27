"""Offline predecessor for the A2-01 synthetic-only recovery exercise.

Only the archived prerequisite is seeded. Target authoring, review and adoption
are ordinary HTTP operations in the separate rehearsal runner.
"""
import datetime as dt
import importlib.util
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
fixture_spec = importlib.util.spec_from_file_location("native_fixture", ROOT / "scripts/test-native-synthetic-retry.py")
native = importlib.util.module_from_spec(fixture_spec)
fixture_spec.loader.exec_module(native)

OLD = "旧稿标记。雨已经停了。"
A = "版甲标记。灯塔已经熄灭。"
B = "版乙标记。灯还亮着。\n\n风在门外停了，随后传来两声轻响。"
NOTES = dict(characters="核对角色行动。", causality="核对动作因果。", priorContext="核对前章。",
             suspense="保留门外悬念。", language="保持短句。", readingInterest="愿看下一段。",
             revisionBasis="核对当前准确版本。")


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def literal(value):
    return "'" + value.replace("'", "''") + "'"


def digest(value):
    return native.sha(compact(value)).upper()


def seed(execute, proof_root):
    owner, reviewer, project, first, chapter, run, request, selection, grant, source = [native.uid() for _ in range(10)]
    branch, outline = native.stable("branch", project), native.stable("outline", project)
    owner_phone, reviewer_phone = "00000000001", "00000000002"
    expires = (dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=24)).replace(microsecond=0).isoformat()
    stamp = dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat()
    policy = native.role_policy()
    body = native.ROLE_NAME + native.FIRST_LINE
    body_hash = native.sha(body).upper()
    identity = compact(policy)
    contract = dict(projectId=project, outlineId=outline, chapterId=first, chapterNumber=1,
                    generationMode=0, identityPolicy=policy, continuitySourcePolicy="NativeFirstCaseV1",
                    selectedPredecessors=[], continuationSource=None)
    writer = native.role_reply(native.FIRST_LINE)
    raw_writer = compact(writer)
    raw_summary = compact(native.summary_review(native.FIRST_LINE))
    semantic = compact(dict(scores=native.REVIEW_SCORES, must_include_checks=[]))
    execute((ROOT / "muse-space/tests/author-collaboration-fixture.sql").read_text(encoding="utf-8"))
    execute(f"""INSERT INTO users ("Id","PhoneNumber","Role","CreatedAt") VALUES
        ('{owner}','{owner_phone}','User',now()),('{reviewer}','{reviewer_phone}','User',now());
        INSERT INTO story_projects ("Id","UserId","Name","OutlineType","CreatedAt","UpdatedAt")
        VALUES ('{project}','{owner}','A2-01 合成项目','原创主线',now(),now());
        INSERT INTO outline_chains ("Id","StoryProjectId","Name","Mode","DisplayOrder","CreatedAt")
        VALUES ('{branch}','{project}','合成分支',0,0,now());
        INSERT INTO story_outlines ("Id","StoryProjectId","ChainId","ChainIndex","Name","Mode","DivergencePolicy","IsDefault","CreatedAt","UpdatedAt")
        VALUES ('{outline}','{project}','{branch}',1,'合成大纲',0,0,true,now(),now());
        INSERT INTO chapters ("Id","StoryProjectId","StoryOutlineId","Number","Status","Title","Goal","Summary",
          "DraftText","FinalText","DraftSummary","LastDraftTaskId","IdentityPolicyJson","ContractSnapshot")
        VALUES ('{first}','{project}','{outline}',1,3,'合成前章','合成目标','合成前情',
          {literal(body)},{literal(body)},{literal(body)},'{first}',{literal(identity)},{literal(compact(contract))}),
          ('{chapter}','{project}','{outline}',2,1,'合成目标章','合成目标','合成摘要',
          {literal(OLD)},NULL,NULL,NULL,NULL,NULL);""")
    version = int(execute(f"""SELECT xmin::text FROM chapters WHERE "Id"='{first}'"""))
    target_version = int(execute(f"""SELECT xmin::text FROM chapters WHERE "Id"='{chapter}'"""))
    generation, ready = version - 2, version - 1
    approval = native.sha("A2-01 synthetic predecessor approval")
    admission = dict(runId=run, requestId=request, taskId=first, ownerId=owner, projectId=project,
                     branchId=branch, outlineId=outline, chapterId=first, chapterNumber=1, chapterVersion=generation,
                     approvalSha256=approval, phaseBudget=6, maxRunPhaseCalls=6, roleProtocol=True)
    proof = {"native-run.json": dict(run=run, owner=owner, project=project, branch=branch, outline=outline,
                                     max=6, root=proof_root, roleProtocol=True),
             "native-chapter-1.slot": admission, f"{first}.native-admission.json": admission}
    sources = dict(owner=owner, project=project, outline=outline, chapter=first, number=1,
                   version=generation, task=first, pins=[], roleLifecycle=True)
    proof[f"{first}.sources"] = sources
    stages = []
    for seq, phase in enumerate(native.CHAPTER_ONE_PHASES, 1):
        step = {"PostEvents": "events", "PostCanon": "facts", "PostThreads": "threads"}.get(phase)
        ticket = native.uid()
        prompt = native.sha(phase + " synthetic prerequisite")
        reservation = dict(runId=run, taskId=first, phase=phase, ticket=ticket, approvalSha256=approval, promptSha256=prompt)
        evidence = {"LlmGenerate": raw_writer, "SemanticJudge": semantic, "SummaryGround": raw_summary}.get(phase, "[]")
        binding = dict(task=first, ticket=ticket, phase=phase, sequence=1, owner=owner, project=project,
                       outline=outline, chapter=first, number=1, version=generation, promptSha256=prompt,
                       expiresUtc=expires, protocol=2, request=request, manifestSha256=approval)
        receipt = dict(binding=binding, resultSha256=native.sha(evidence))
        proof[f"native-phase-{seq}.slot"] = reservation
        proof[f"{first}.{phase}.native-reserved.json"] = reservation
        proof[f"{first}.{phase}.consumed"] = receipt
        if step:
            stage = dict(step=step, ownerId=owner, projectId=project, outlineId=outline, chapterId=first,
                         chapterNumber=1, taskId=first, readyVersion=ready, textHash=body_hash,
                         payloadHash=digest([]), payload=[])
            stages.append(stage)
            proof[f"{first}.{phase}.candidate"] = dict(binding=binding, resultSha256=receipt["resultSha256"],
                consumedSha256=digest(receipt), readyVersion=ready, draftHash=body_hash,
                candidateSha256=stage["payloadHash"], sourcesSha256=digest(sources))
    trace = dict(buildVersion="a2-01-offline-synthetic-predecessor", contract=contract,
                 originalDraft=body, originalDraftSha256=native.sha(body),
                 originalWriterProtocol=writer["protocol"], originalWriterReply=raw_writer,
                 originalWriterReplySha256=native.sha(raw_writer), originalRenderedDraftSha256=native.sha(body),
                 originalRenderedSummary=body, originalRenderedSummarySha256=native.sha(body),
                 originalStructuredBody=compact(writer["scene_segments"]),
                 originalStructuredBodySha256=native.sha(compact(writer["scene_segments"])),
                 requiredSummaryEvidenceProtocol="summary-evidence-v1",
                 summaryEvidence=dict(protocol="summary-evidence-v1", bodySha256=native.sha(body),
                                      summarySha256=native.sha(body), reply=raw_summary, replySha256=native.sha(raw_summary),
                                      passed=True, failure=None),
                 roleSemanticReply=semantic, roleSemanticReplySha256=native.sha(semantic),
                 reviews=[dict(round=1, status="Passed", scores=[], mustInclude=[], systemPrompt="", userPrompt="",
                               attempt=1, textHash=body_hash)], savedTextHash=body_hash, stagedDerived=stages,
                 derivedPublication=dict(id=selection, ownerId=owner, projectId=project, outlineId=outline, chapterId=first,
                                         chapterNumber=1, taskId=first, readyVersion=ready, selectedVersion=version,
                                         textHash=body_hash, stageHashes={s["step"]: s["payloadHash"] for s in stages},
                                         selectedAt=stamp))
    material = "保留门外动静的悬念。"
    source_sha = native.sha(material)
    execute(f"""INSERT INTO background_tasks ("Id","TaskType","Status","Progress","Title","CreatedAt","UpdatedAt","FinishedAt",
      "StoryProjectId","ChapterId","UserId","Provider","RequestId","ChapterVersion") VALUES
      ('{first}',2,2,100,'仅用于恢复的合成前史',now(),now(),now(),'{project}','{first}','{owner}','DotCloud','{request}',{generation});
      INSERT INTO chapter_draft_traces ("TaskId","Payload") VALUES ('{first}',{literal(compact(trace))});
      INSERT INTO ms_continuation_targets (chapter_id,owner_id,project_id,outline_id,chapter_number,initial_version,approval_ref)
      VALUES ('{chapter}','{owner}','{project}','{outline}',2,'{target_version}','{approval}');
      INSERT INTO ms_continuation_sources (id,chapter_id,owner_id,project_id,outline_id,version,purpose,repository_commit,
        repository_path,line_number,content,byte_length,sha)
      VALUES ('{source}','{chapter}','{owner}','{project}','{outline}',1,'chapter_outline',repeat('a',40),
        'synthetic-fixture',1,{literal(material)},{len(material.encode())},'{source_sha}');
      INSERT INTO ms_author_collaboration_grants (id,owner_id,project_id,outline_id,outline_updated_at,chapter_id,
        chapter_version,previous_chapter_id,previous_version,previous_selection_id,previous_sha,
        source_ids,source_versions,source_sha256,expires_at)
      SELECT '{grant}','{owner}','{project}','{outline}',"UpdatedAt",'{chapter}',{target_version},
        '{first}',{version},'{selection}','{native.sha(body)}',ARRAY['{source}']::uuid[],ARRAY[1],
        ARRAY['{source_sha}'],'{expires}' FROM story_outlines WHERE "Id"='{outline}';
      INSERT INTO ms_author_collaboration_members (grant_id,user_id,role,expires_at)
      VALUES ('{grant}','{reviewer}','reviewer','{expires}');""")
    basis = execute(f"""SELECT encode(sha256(convert_to(jsonb_build_array(
      id,owner_id,project_id,outline_id,extract(epoch FROM outline_updated_at),chapter_id,chapter_version,
      previous_chapter_id,previous_version,previous_selection_id,previous_sha,source_ids,source_versions,source_sha256
      )::text,'UTF8')),'hex') FROM ms_author_collaboration_grants WHERE id='{grant}'""")
    return dict(owner=owner, reviewer=reviewer, project=project, chapter=chapter, first=first, grant=grant,
                ownerPhone=owner_phone, reviewerPhone=reviewer_phone, outline=outline, basis=basis,
                expires=expires, selection=selection, source=source), proof
