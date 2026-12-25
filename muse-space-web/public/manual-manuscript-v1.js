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
    return { key: m[1]+'/'+m[2], path: '/api/projects/'+m[1]+'/chapters/'+m[2]+'/manual-manuscript-v1', token };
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
    const panel = el('section',null,{'id':'manual-manuscript-v1','aria-label':'人工手稿版本','data-manual-scope':s.key});
    panel.style.cssText='margin:16px 0;padding:16px;border:1px solid #94a3b8;border-radius:12px;background:var(--color-bg-card, #f8fafc);color:var(--color-text-primary,#18253a);max-width:100%;overflow-wrap:anywhere;';
    let busy=false, snapshot=data, message='', content='';
    // The old response/element must not cross a same-tab logout, account change or navigation.
    function valid() {
      const active=scope();
      if (sequence===epoch && active?.key===s.key && active?.token===s.token) return true;
      panel.replaceChildren(); panel.remove(); content='';
      if(mounted===panel) mounted=null;
      if(sequence===epoch) { key=''; epoch++; schedule(); }
      return false;
    }
    const messageNode = () => el('p',message,{'role':'status','data-manual-message':''});
    async function update() {
      if(busy||!valid())return;
      busy=true; render();
      try { const latest=await request(s); if(!valid())return; snapshot=latest; message='已刷新人工手稿版本。'; }
      catch(e) { if(valid())message='读取未确认：'+e.message; }
      finally {busy=false;render();}
    }
    async function perform(suffix, body) {
      if(busy||!valid()) return;
      busy=true;message='提交中';render();
      try { await request(s,suffix,body); if(!valid())return; const latest=await request(s); if(!valid())return; snapshot=latest; message='操作已保存。'; if(suffix==='/versions') content=''; }
      catch(e){ if(valid())message='操作未确认：'+e.message+'；请刷新后确认，不自动重试。';}
      finally {busy=false;render();}
    }
    function render() {
      if (!valid()) return;
      panel.replaceChildren();
      append(panel,el('h2','人工手稿版本'),el('p','普通人工内容的独立定稿选择；不触发 AI 生成、评审、正式采用或 Native 证据。'));
      const c=snapshot.current,p=snapshot.parent;
      append(panel,el('p','当前选择 ID：'+(c.id??'无')+'；逻辑代次：'+c.generation+'；'+(c.id?(c.eligible?'当前有效':'已过期，不可作来源'):'尚未选择'),{'data-manual-current':''}),
        el('p','上一章依赖 ID：'+(p.id??'无')+'；逻辑代次：'+p.generation+'；'+(p.eligible?'允许人工保存':'旧来源已过期或上一章未选'),{'data-manual-parent':''}));
      const reload=el('button','刷新人工版本',{'type':'button','data-manual-refresh':''});
      reload.disabled=busy;reload.onclick=update;append(panel,reload);
      const ta=el('textarea',null,{'aria-label':'人工版本正文','rows':'4','maxlength':'65536','data-manual-text':''});
      ta.value=content;ta.style.cssText='display:block;width:100%;margin:8px 0;color:#172033;background:#fff;border:1px solid #888;padding:8px;';
      const save=el('button','保存人工版本',{'type':'button','data-manual-save':''});
      save.disabled=busy||!p.eligible||!content.trim();
      ta.oninput=()=>{content=ta.value;save.disabled=busy||!p.eligible||!content.trim();};
      save.onclick=()=>perform('/versions',{content:ta.value,expectedChoiceId:c.id,expectedGeneration:c.generation,
        parentChoiceId:p.id,parentGeneration:p.generation});
      append(panel,ta,save,messageNode(),el('h3','正文及候选历史'));
      for(const v of snapshot.versions){
        const row=el('article',null,{'data-manual-version':v.id});row.style.cssText='padding:10px 0;border-top:1px solid #b6c2d2;';
        const isCurrent=snapshot.choices.find(k=>k.id===c.id)?.versionId===v.id;
        append(row,el('p',(isCurrent?(c.eligible?'当前有效 · ':'当前已过期 · '):'历史候选 · ')+(v.stale?'已过期 · ':'')+'来源：人工 manual · 版本 ID：'+v.id),
          el('p','正文 SHA-256：'+v.contentSha+'；依赖选择：'+(v.parentChoiceId??'无')+'；依赖代次：'+(v.parentGeneration??0)));
        const body=el('pre',v.content,{'data-manual-version-content':''});body.style.cssText='white-space:pre-wrap;overflow-wrap:anywhere;max-height:15em;overflow:auto;';
        const choose=el('button',isCurrent?'明确重新选择此版本':'选择此版本',{'type':'button','data-manual-choose':v.id});
        choose.disabled=busy||v.stale||!p.eligible||v.parentChoiceId!==p.id||(v.parentGeneration??0)!==p.generation;
        choose.onclick=()=>perform('/choices',{versionId:v.id,requestId:crypto.randomUUID(),expectedChoiceId:c.id,expectedGeneration:c.generation});
        append(row,body,choose);append(panel,row);
      }
      append(panel,el('h3','选择历史（保留每次选择 ID）'));
      for(const ch of snapshot.choices) append(panel,el('p','选择 ID：'+ch.id+'；版本 '+ch.versionId+'；代次 '+ch.generation+(ch.id===c.id?(c.eligible?'；当前有效':'；当前已过期'):'；历史'),{'data-manual-choice':ch.id}));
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
