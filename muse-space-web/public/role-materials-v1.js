// Independent ordinary-author manuscript history. No draft generation or product adoption calls.
(() => {
  "use strict";
  const idPattern = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}';
  const routePattern = new RegExp('^/projects/('+idPattern+')/chapters/('+idPattern+')/?$','i');
  let key = '', mounted = null, epoch = 0;
  const el = (tag, text, attrs={}) => {
    const x = document.createElement(tag);
    if (text !== null) x.textContent = text;
    for (const [k,v] of Object.entries(attrs)) x.setAttribute(k,v);
    return x;
  };
  function scope() {
    const m = location.pathname.match(routePattern), token = localStorage.getItem('musespace_token');
    if (!m || !token) return null;
    return { key: m[1]+'/'+m[2], path: '/api/projects/'+m[1]+'/chapters/'+m[2]+'/role-materials-v1', token };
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
    if (!s) { if(mounted) mounted.remove(); key=''; epoch++; mounted=null; return; }
    const k=s.key+'#'+s.token;
    if (key===k && mounted?.isConnected) return;
    if (key===k && !mounted) return;
    key=k; const sequence=++epoch;
    if (mounted) mounted.remove(); mounted=null;
    let data;
    try { data=await request(s); } catch { return; }
    if (sequence!==epoch || scope()?.key!==s.key || scope()?.token!==s.token) return;
    const panel = el('section',null,{'id':'role-materials-v1','aria-label':'角色资料管理','data-role-scope':s.key});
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
    const messageNode = () => el('p',message,{'role':'status','data-role-message':''});
    async function update() {
      if(busy||!valid())return;
      busy=true; render();
      try { const latest=await request(s); if(!valid())return; snapshot=latest; message='已刷新角色资料管理。'; }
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
      append(panel,el('h2','角色资料管理'),el('p','普通作者材料槽，未授权默认不可见；预览不触发任何模型、生成任务或正式采用。'));
      const reload=el('button','刷新资料',{'type':'button','data-role-refresh':''}); reload.disabled=busy;reload.onclick=()=>{preview=null;update();};append(panel,reload);
      const fields=[['purpose','用途'],['commit','固定提交'],['path','仓库路径'],['line','行号'],['content','原始行正文']];
      for(const [key,label] of fields){
        const wrap=el('label',label), node=key==='purpose'?el('select',null):el(key==='content'?'textarea':'input',null,{'type':key==='line'?'number':'text'});
        node.setAttribute('aria-label',label);node.setAttribute('data-role-field',key);
        if(key==='purpose') for(const choice of ['chapter_outline','style_rule']) node.append(el('option',choice,{value:choice}));
        node.value=form[key];node.disabled=busy;node.oninput=()=>form[key]=node.value;wrap.append(node);
        wrap.style.cssText='display:block;margin:6px 0';append(panel,wrap);
      }
      const save=el('button','保存来源',{'type':'button','data-role-save':''});save.disabled=busy;
      save.onclick=()=>perform('/sources',{...form,line:Number(form.line),expectedChapterVersion:snapshot.chapterVersion});
      append(panel,save,messageNode(),el('h3','来源历史'));
      for(const v of snapshot.sources){
        const row=el('article',null,{'data-role-source':v.id});
        const check=el('input',null,{'type':'checkbox','data-role-select':v.id});check.disabled=busy||v.deactivated;check.checked=selected.has(v.id)&&!v.deactivated;
        check.onchange=()=>{if(check.checked)selected.add(v.id);else selected.delete(v.id);render();};
        append(row,check,el('span',v.purpose+' · '+v.path+':'+v.line+' · '+v.sha+' · '+(v.deactivated?'已停用':'有效候选')));
        const details=el('details',null);append(details,el('summary','查看原始行（仅本人）'),el('pre',v.content,{'data-role-content':''}));append(row,details);
        const deactivate=el('button','停用',{'type':'button','data-role-deactivate':v.id});deactivate.disabled=busy||v.deactivated;
        deactivate.onclick=()=>{selected.delete(v.id);perform('/deactivate',{sourceId:v.id,version:v.version,expectedChapterVersion:snapshot.chapterVersion});};append(row,deactivate);append(panel,row);
      }
      const active=snapshot.sources.filter(v=>selected.has(v.id)&&!v.deactivated);
      const grant=el('button','明确提交已确认四项权限',{'type':'button','data-role-grant':''});
      grant.disabled=busy||!snapshot.approvalAvailable||active.length!==4;
      grant.onclick=()=>{if(!confirm('明确记录本章已批准的四条来源：写手与语义审核共享，盲读只等本轮匿名原稿，不包含额外评审资料；不是生成授权。'))return;
        perform('/grants',{expectedChapterVersion:snapshot.chapterVersion,sources:active.map(v=>({sourceId:v.id,version:v.version,sha:v.sha}))});};
      const inspect=el('button','只读权限预览',{'type':'button','data-role-preview':''});inspect.disabled=busy;
      inspect.onclick=async()=>{if(busy||!valid())return;busy=true;preview=null;render();try{const v=await request(s,'/preview');if(valid())preview=v;}catch(e){if(valid())message='预览未确认：'+e.message;}finally{busy=false;render();}};
      append(panel,grant,inspect,el('h3','授权历史'));
      for(const g of snapshot.grants)append(panel,el('p','授权 '+g.id+' · 章节版本 '+g.chapterVersion,{'data-role-grant-history':g.id}));
      if(preview) append(panel,el('pre',JSON.stringify(preview,null,2),{'data-role-preview-result':''}));
    }
    if(!valid()) return;
    render();
    if(!valid())return;
    const target=document.querySelector('#chapter-plan');
    if(target && target.parentElement) target.parentElement.insertBefore(panel,target);
    else { const main=document.querySelector('main'); (main||document.body).append(panel); }
    mounted=panel;
  }
  let scheduled=false;
  function schedule() {
    const active=scope(), expected=active ? active.key+'#'+active.token : '';
    if(key && key!==expected) {
      if(mounted) { mounted.replaceChildren();mounted.remove(); }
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
