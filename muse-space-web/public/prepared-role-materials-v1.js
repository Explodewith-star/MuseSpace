// Independent ordinary-author manuscript history. No draft generation or product adoption calls.
(() => {
  "use strict";
  const idPattern = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}';
  const routePattern = new RegExp('^/projects/('+idPattern+')/chapters/('+idPattern+')/?$','i');
  let key = '', mounted = null, epoch = 0, identityWidget = null;
  const el = (tag, text, attrs={}) => {
    const x = document.createElement(tag);
    if (text !== null) x.textContent = text;
    for (const [k,v] of Object.entries(attrs)) x.setAttribute(k,v);
    return x;
  };
  function scope() {
    const m = location.pathname.match(routePattern), token = localStorage.getItem('musespace_token');
    if (!m || !token) return null;
    return { key: m[1]+'/'+m[2], path: '/api/projects/'+m[1]+'/chapters/'+m[2]+'/prepared-role-materials-v1', token };
  }
  async function request(s, suffix='', body) {
    const r = await fetch(s.path+suffix, {
      method: body === undefined ? 'GET' : 'POST',
      headers: {'Authorization':'Bearer '+s.token,'Content-Type':'application/json'},
      cache:'no-store', body: body === undefined ? undefined : JSON.stringify(body)
    });
    const j = await r.json();
    if (!r.ok || j.success !== true) throw Error(j.errorMessage || 'HTTP '+r.status);
    return j.data;
  }
  function append(p, ...nodes) { for (const n of nodes) p.append(n); }
  async function start() {
    const s = scope();
    if (!s) { if(mounted) mounted.remove(); if(identityWidget) identityWidget.remove(); identityWidget=null; key=''; epoch++; mounted=null; return; }
    const k=s.key+'#'+s.token;
    if (key===k && mounted?.isConnected) { s.path=mounted.getAttribute('data-prepared-api-path')||s.path;installIdentityWidget(s,epoch); return; }
    if (key===k && !mounted) return;
    key=k; const sequence=++epoch;
    if (mounted) mounted.remove(); mounted=null;
    let data;
    try { data=await request(s); } catch { s.path=s.path.replace(/prepared-role-materials-v1$/,'prepared-continuation-materials-v1');try{data=await request(s);}catch{return;} }
    if (sequence!==epoch || scope()?.key!==s.key || scope()?.token!==s.token) return;
    const panel = el('section',null,{'id':'prepared-role-materials-v1','aria-label':'首案已批准角色资料','data-prepared-role-scope':s.key,'data-prepared-api-path':s.path});
    panel.style.cssText='margin:16px 0;padding:16px;border:1px solid #94a3b8;border-radius:12px;background:var(--color-bg-card, #f8fafc);color:var(--color-text-primary,#18253a);max-width:100%;overflow-wrap:anywhere;';
    let busy=false, snapshot=data, message='', content='', form={purpose:'chapter_outline',commit:'',path:'',line:'',content:''},selected=new Set(),preview=null;
    // The old response/element must not cross a same-tab logout, account change or navigation.
    function valid() {
      const active=scope();
      if (sequence===epoch && active?.key===s.key && active?.token===s.token) return true;
      panel.replaceChildren(); panel.remove(); content='';
      if(mounted===panel) mounted=null;
      if(sequence===epoch) { key=''; epoch++; schedule(); }
      return false;
    }
    const messageNode = () => el('p',message,{'role':'status','data-prepared-role-message':''});
    async function update() {
      if(busy||!valid())return;
      busy=true; render();
      try { const latest=await request(s); if(!valid())return; snapshot=latest; message='已刷新首案已批准角色资料。'; }
      catch(e) { if(valid())message='读取未确认：'+e.message; }
      finally {busy=false;render();}
    }
    async function perform(suffix, body) {
      if(busy||!valid()) return;
      busy=true;message='提交中';render();
      try { await request(s,suffix,body); if(!valid())return; const latest=await request(s); if(!valid())return; snapshot=latest; message='操作已保存。'; if(suffix==='/sources') {form.content='';} preview=null; }
      catch(e){ if(valid())message='操作未确认：'+e.message+'；请刷新后确认，不自动重试。';}
      finally {busy=false;render();}
    }
    function render() {
      if (!valid()) return;
      panel.replaceChildren();
      panel.setAttribute("data-identity-import-available",String(snapshot.identityImportAvailable===true));
      append(panel,el('h2','首案已批准角色资料'),el('p','已准备首案作者材料槽，未授权默认不可见；预览不触发任何模型、生成任务或正式采用。'));
      const reload=el('button','刷新资料',{'type':'button','data-prepared-role-refresh':''}); reload.disabled=busy;reload.onclick=()=>{preview=null;update();};append(panel,reload);
      const fields=[['purpose','用途'],['commit','固定提交'],['path','仓库路径'],['line','行号'],['content','原始行正文']];
      for(const [key,label] of fields){
        const wrap=el('label',label), node=key==='purpose'?el('select',null):el(key==='content'?'textarea':'input',null,{'type':key==='line'?'number':'text'});
        node.setAttribute('aria-label',label);node.setAttribute('data-prepared-role-field',key);
        if(key==='purpose') for(const choice of (snapshot.continuation?['chapter_title','chapter_outline','style_rule']:['chapter_outline','style_rule'])) node.append(el('option',choice,{value:choice}));
        node.value=form[key];node.disabled=busy;node.oninput=()=>form[key]=node.value;wrap.append(node);
        wrap.style.cssText='display:block;margin:6px 0';append(panel,wrap);
      }
      const save=el('button','保存来源',{'type':'button','data-prepared-role-save':''});save.disabled=busy;
      save.onclick=()=>perform('/sources',{...form,line:Number(form.line),expectedChapterVersion:snapshot.chapterVersion});
      append(panel,save,messageNode(),el('h3','来源历史'));
      for(const v of snapshot.sources){
        const row=el('article',null,{'data-prepared-role-source':v.id});
        const check=el('input',null,{'type':'checkbox','data-prepared-role-select':v.id});check.disabled=busy||v.deactivated;check.checked=selected.has(v.id)&&!v.deactivated;
        check.onchange=()=>{if(check.checked)selected.add(v.id);else selected.delete(v.id);render();};
        append(row,check,el('span',v.purpose+' · '+v.path+':'+v.line+' · '+v.sha+' · '+(v.deactivated?'已停用':'有效候选')));
        const details=el('details',null);append(details,el('summary','查看原始行（仅本人）'),el('pre',v.content,{'data-prepared-role-content':''}));append(row,details);
        const deactivate=el('button','停用',{'type':'button','data-prepared-role-deactivate':v.id});deactivate.disabled=busy||v.deactivated;
        deactivate.onclick=()=>{selected.delete(v.id);perform('/deactivate',{sourceId:v.id,version:v.version,expectedChapterVersion:snapshot.chapterVersion});};append(row,deactivate);append(panel,row);
      }
      const active=snapshot.sources.filter(v=>selected.has(v.id)&&!v.deactivated);
      const count=snapshot.continuation?snapshot.expectedSourceCount:4;
      const grant=el('button',snapshot.continuation?'明确提交已确认'+count+'项权限':'明确提交已确认四项权限',{'type':'button','data-prepared-role-grant':''});
      grant.disabled=busy||!snapshot.approvalAvailable||active.length!==count;
      grant.onclick=()=>{if(!confirm(snapshot.continuation?'明确记录本章已批准来源：写手与语义审核共享当前资料；仅写手/承接证据可使用实际选稿前章，盲读只等本轮匿名原稿，不包含额外评审资料；不是生成授权。':'明确记录本章已批准的四条来源：写手与语义审核共享，盲读只等本轮匿名原稿，不包含额外评审资料；不是生成授权。'))return;
        perform('/grants',{expectedChapterVersion:snapshot.chapterVersion,sources:active.map(v=>({sourceId:v.id,version:v.version,sha:v.sha}))});};
      const inspect=el('button','只读权限预览',{'type':'button','data-prepared-role-preview':''});inspect.disabled=busy;
      inspect.onclick=async()=>{if(busy||!valid())return;busy=true;preview=null;render();try{const v=await request(s,'/preview');if(valid())preview=v;}catch(e){if(valid())message='预览未确认：'+e.message;}finally{busy=false;render();}};
      append(panel,grant,inspect,el('h3','授权历史'));
      for(const g of snapshot.grants)append(panel,el('p','授权 '+g.id+' · 章节版本 '+g.chapterVersion,{'data-prepared-role-grant-history':g.id}));
      if(preview) append(panel,el('pre',JSON.stringify(preview,null,2),{'data-prepared-role-preview-result':''}));
    }
    if(!valid()) return;
    render();
    if(!valid())return;
    const target=document.querySelector('#chapter-plan');
    if(target && target.parentElement) target.parentElement.insertBefore(panel,target);
    else { const main=document.querySelector('main'); (main||document.body).append(panel); }
    mounted=panel;
    installIdentityWidget(s,sequence);
  }
  function installIdentityWidget(s,sequence) {
    const target=document.querySelector('.identity-policy');
    if(mounted?.getAttribute('data-identity-import-available')!=='true')return;
    if(!target || identityWidget?.isConnected) return;
    const box=el('section',null,{'data-prepared-identity-import':''});
    const load=el('button','从已批准来源预填身份和动作',{'type':'button','data-prepared-identity-load':''});
    const details=el('div',null,{'data-prepared-identity-review':''});
    box.append(load,details);
    target.append(box); identityWidget=box;
    const valid=()=>{const current=scope(); if(sequence===epoch&&current?.key===s.key&&current?.token===s.token&&box.isConnected)return true;box.replaceChildren();box.remove();return false;};
    const chapterPath=s.path.replace(/\/prepared-(role|continuation)-materials-v1$/,'');
    async function chapterRequest(method='GET',body) {
      if(!valid())throw Error('章节或账号变化');
      const r=await fetch(chapterPath,{method,cache:'no-store',headers:{Authorization:'Bearer '+s.token,'Content-Type':'application/json'},body:body===undefined?undefined:JSON.stringify(body)});
      const j=await r.json(); if(!r.ok||j.success!==true)throw Error(j.errorMessage||'HTTP '+r.status);return j.data;
    }
    let busy=false;
    load.onclick=async()=>{
      if(busy||!valid())return;busy=true;load.disabled=true;details.replaceChildren();
      try{
        const proposal=await request(s,'/identity-import'); if(!valid())return;
        const policy=proposal.policy, pin=proposal.scope, version=Number(pin.version);
        if(pin.project+'/'+pin.chapter!==s.key||!Number.isInteger(version)||version<=0||version>4294967295||
           policy?.version!==2||proposal.requiresExplicitIdentityPut!==true||proposal.dispatchAuthorized!==false)throw Error('来源身份预填未确认');
        details.append(el('p',proposal.inheritedIdentitySha256?'从本章已批准来源及实际已选前章原身份ID预填；请逐项核实后明确确认。此次操作不是材料授权或生成。':'仅从本章四项已批准来源预填；请逐项核实，确认后使用原身份清单保存接口。此次操作不是材料授权或生成。'));
        for(const c of policy.characters)details.append(el('p',c.name+' · '+c.id+' · '+(c.required?'必出':'可选')+' · 别名：'+(c.aliases.join('、')||'无')+' · 禁名：'+(c.forbiddenNames.join('、')||'无')));
        for(const a of policy.roleActions)details.append(el('p',a.actorId+' · '+a.description+' · '+a.id+' · '+(a.required?'必需':'可选')));
        details.append(el('p','通用必需动作：'+(policy.requiredActions.join('；')||'无')+'；延期/可选动作：'+(policy.deferredOrOptionalActions.join('；')||'无')+'；校验 SHA-256：'+proposal.identitySha256+'；当前章节版本：'+pin.version));
        const label=el('label',null), confirm=el('input',null,{'type':'checkbox','data-prepared-identity-confirm':''}),save=el('button','保存作者确认清单',{'type':'button','data-prepared-identity-save':''});
        label.append(confirm,document.createTextNode('我确认上述原字姓名、角色 ID、动作归属与来源范围均准确。'));
        save.disabled=true;confirm.onchange=()=>save.disabled=!confirm.checked||busy;
        details.append(label,save);
        save.onclick=async()=>{
          if(busy||!valid()||!confirm.checked)return;busy=true;save.disabled=true;confirm.disabled=true;load.disabled=true;
          try{
            const freshProposal=await request(s,'/identity-import');if(!valid())return;
            if(freshProposal.identitySha256!==proposal.identitySha256||freshProposal.inheritedIdentitySha256!==proposal.inheritedIdentitySha256||freshProposal.scope.version!==pin.version||
               freshProposal.scope.owner!==pin.owner||freshProposal.scope.project!==pin.project||freshProposal.scope.outline!==pin.outline||freshProposal.scope.chapter!==pin.chapter)
               throw Error('来源或权限已变化，请重新预填。');
            const before=await chapterRequest();if(!valid())return;
            if(before.adoptionVersion!==version||(proposal.inheritedIdentitySha256?(before.identityPolicySha256!==proposal.inheritedIdentitySha256||before.identityPolicyStale!==true):!!before.identityPolicy)||before.status!==0||before.draftText||before.finalText||before.lastDraftTaskId||
               before.id!==pin.chapter||before.storyProjectId!==pin.project||before.storyOutlineId!==pin.outline)throw Error('章节已变化，请重新读取。');
            const updated=await chapterRequest('PUT',{identityPolicy:policy,identityPolicyExpectedChapterVersion:version});if(!valid())return;
            const after=await chapterRequest();if(!valid())return;
            if(updated.identityPolicySha256!==proposal.identitySha256||after.identityPolicySha256!==proposal.identitySha256||
               updated.adoptionVersion!==after.adoptionVersion||after.identityPolicyStale!==false||after.adoptionVersion===version)throw Error('未确认保存结果，请刷新并核对；不要重试旧版本。');
            details.replaceChildren(el('p','身份清单已由原接口保存并重新读取确认；材料授权仍需独立确认。',{'role':'status'}));
            location.reload();
          }catch(e){if(valid())details.replaceChildren(el('p','身份清单未确认：'+e.message,{'role':'alert'}));}
          finally{busy=false;if(valid())load.disabled=false;}
        };
      }catch(e){if(valid())details.replaceChildren(el('p','暂不可预填：'+e.message,{'role':'status'}));}
      finally{busy=false;if(valid())load.disabled=false;}
    };
  }
  let scheduled=false;
  function schedule() {
    const active=scope(), expected=active ? active.key+'#'+active.token : '';
    if(key && key!==expected) {
      if(mounted) { mounted.replaceChildren();mounted.remove(); }
      if(identityWidget){identityWidget.replaceChildren();identityWidget.remove();identityWidget=null;}
      mounted=null;key='';epoch++;
    }
    if(scheduled)return;scheduled=true;setTimeout(()=>{scheduled=false;void start();},60);
  }
  // Route updates are ordinary Vue navigation (history API). Observer also catches page mount.
  new MutationObserver(schedule).observe(document.body,{childList:true,subtree:true});
  addEventListener('popstate',schedule); addEventListener('storage',schedule);
  document.addEventListener('click',schedule,true);
  schedule();
})();
