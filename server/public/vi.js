'use strict';
(()=>{
const $=s=>document.querySelector(s), state={repos:[],reposEtag:'',notes:[],notesEtag:''};
const status=message=>{$('#status').textContent=message;};
async function call(url,options={}){const response=await fetch(url,{credentials:'same-origin',cache:'no-store',redirect:'error',...options,headers:{Accept:'application/json',...(options.body?{'Content-Type':'application/json'}:{}),...options.headers}});let data={};try{data=await response.json();}catch{}if(!response.ok)throw Error(data.message||data.error||`HTTP ${response.status}`);return {data,etag:response.headers.get('ETag')};}
function show(id){['login','disabled','workspace'].forEach(name=>{$('#'+name).hidden=name!==id;});$('#logout').hidden=id!=='workspace';}
async function boot(){const {data}=await call('/api/launcher/admin/session');if(!data.enabled)return show('disabled');if(!data.authenticated)return show('login');show('workspace');await Promise.all([loadRepos(),loadNotes(),loadUpdates(),loadCredentials()]);}
function tab(name){for(const button of document.querySelectorAll('.tabs button'))button.setAttribute('aria-current',button.dataset.tab===name?'page':'false');for(const pane of document.querySelectorAll('.pane'))pane.hidden=pane.id!==name;}
document.querySelectorAll('.tabs button').forEach(button=>button.addEventListener('click',()=>tab(button.dataset.tab)));
function repoRow(repo={id:'',name:'',url:'',enabled:true}){const row=document.createElement('div');row.className='repo-row';row.innerHTML='<div class="move"><button type="button" data-move="-1" aria-label="上移">↑</button><button type="button" data-move="1" aria-label="下移">↓</button></div><label>ID<input name="id" required maxlength="64"></label><label>名称 / HTTPS 地址<input name="name" required maxlength="80"><input name="url" type="url" placeholder="https://…" maxlength="2048"></label><label class="switch"><input name="enabled" type="checkbox"> 启用</label><button type="button" class="danger" data-remove>移除</button>';for(const key of ['id','name','url'])row.querySelector(`[name="${key}"]`).value=repo[key];row.querySelector('[name="enabled"]').checked=repo.enabled;row.querySelector('[data-remove]').onclick=()=>row.remove();row.querySelectorAll('[data-move]').forEach(button=>button.onclick=()=>{const parent=row.parentElement,other=button.dataset.move==='-1'?row.previousElementSibling:row.nextElementSibling;if(other){parent.insertBefore(button.dataset.move==='-1'?row:other,button.dataset.move==='-1'?other:row);}});$('#repoList').append(row);}
async function loadRepos(){const {data,etag}=await call('/api/launcher/admin/vi/repositories');state.repos=data.repositories;state.reposEtag=etag;$('#repoList').replaceChildren();data.repositories.forEach(repoRow);}
$('#addRepo').onclick=()=>repoRow();$('#reloadRepos').onclick=()=>loadRepos().catch(e=>status(e.message));
$('#saveRepos').onclick=async()=>{const rows=[...document.querySelectorAll('.repo-row')],repos=rows.map(row=>({id:row.querySelector('[name=id]').value.trim(),name:row.querySelector('[name=name]').value.trim(),url:row.querySelector('[name=url]').value.trim(),enabled:row.querySelector('[name=enabled]').checked}));if(rows.some(row=>![...row.querySelectorAll('input')].filter(x=>x.required).every(x=>x.reportValidity())))return;try{await call('/api/launcher/admin/vi/repositories',{method:'PUT',headers:{'If-Match':state.reposEtag},body:JSON.stringify({repositories:repos})});await loadRepos();status('仓库已保存。');}catch(e){status(e.message+' · 草稿保留，请在确认后刷新。');}};
async function loadUpdates(){const {data}=await call('/api/launcher/admin/vi/updates');$('#updateState').textContent=`更新通道：${data.channels.join(', ')} · 节点：${data.nodes.join(' / ')} · 在线激活：未开放`;}
async function loadNotes(){const {data,etag}=await call('/api/launcher/admin/vi/notes');state.notes=data.notes;state.notesEtag=etag;const list=$('#noteList');list.replaceChildren();for(const note of data.notes){const row=document.createElement('div');row.className='note-row';const info=document.createElement('span');info.textContent=`${note.version} · ${note.text['zh-CN']}`;const small=document.createElement('small');small.textContent=`${note.id} · ${note.status==='draft'?'草稿':'已发布 '+note.publishedAt}`;info.append(small);row.append(info);if(note.status==='draft'){const button=document.createElement('button');button.textContent='确认发布';button.onclick=async()=>{if(!confirm(`将「${note.id}」公开发布？发布后不可更改；目前客户端尚未订阅。`))return;try{await call(`/api/launcher/admin/vi/notes/${encodeURIComponent(note.id)}/publish`,{method:'POST',headers:{'If-Match':state.notesEtag}});await loadNotes();status('日志已公开发布到只读 feed。');}catch(e){status(e.message);}};row.append(button);}list.append(row);}}
$('#reloadNotes').onclick=()=>loadNotes().catch(e=>status(e.message));
$('#noteForm').onsubmit = async event => {
  event.preventDefault();
  const form = event.currentTarget;
  const submit = form.querySelector('button');
  if (submit.disabled) return;
  const fields = new FormData(form);
  const text = {};
  for (const lang of ['zh-CN', 'zh-Hant', 'en', 'ja']) text[lang] = fields.get(lang);
  submit.disabled = true;
  try {
    await call('/api/launcher/admin/vi/notes', {
      method: 'PUT',
      headers: { 'If-Match': state.notesEtag },
      body: JSON.stringify({ id: fields.get('id'), version: fields.get('version'), text }),
    });
    const current = new FormData(form);
    const edited = [...fields].some(([name, value]) => current.get(name) !== value);
    if (!edited) form.reset();
    await loadNotes();
    status(edited ? '草稿已保存。提交后输入的内容仍在编辑框中，尚未保存。' : '草稿已保存，未公开投送。');
  } catch (error) {
    status(error.message);
  } finally {
    submit.disabled = false;
  }
};
async function loadCredentials(){const {data}=await call('/api/launcher/admin/vi/credentials'),list=$('#tokenList');list.replaceChildren();for(const credential of data.credentials){const row=document.createElement('div');row.className='token-row';const description=document.createElement('span');description.textContent=`${credential.id} · ${credential.scopes.join(', ')} · ${credential.revokedAt?'已撤销':'到期 '+credential.expiresAt}`;row.append(description);if(!credential.revokedAt){const button=document.createElement('button');button.className='danger';button.textContent='撤销';button.onclick=async()=>{if(!confirm(`撤销 ${credential.id}？`))return;try{await call(`/api/launcher/admin/vi/credentials/${credential.id}`,{method:'DELETE'});await loadCredentials();status('令牌已撤销。');}catch(e){status(e.message);}};row.append(button);}list.append(row);}}
$('#tokenForm').onsubmit=async event=>{event.preventDefault();const form=event.currentTarget,fields=new FormData(form);try{const {data}=await call('/api/launcher/admin/vi/credentials',{method:'POST',body:JSON.stringify({id:fields.get('id'),scopes:[...form.querySelectorAll('input[type=checkbox]:checked')].map(input=>input.value),expiresAt:new Date(fields.get('expiresAt')).toISOString()})});const box=$('#oneTimeToken');box.replaceChildren();const label=document.createElement('strong');label.textContent='仅此一次显示，请安全保存：';const code=document.createElement('code');code.textContent=data.token;box.append(label,document.createElement('br'),code);box.hidden=false;form.reset();await loadCredentials();status('令牌已签发。');}catch(e){status(e.message);}};
$('#loginForm').onsubmit=async event=>{event.preventDefault();const key=$('#key').value;$('#key').value='';try{await call('/api/launcher/admin/session',{method:'POST',body:JSON.stringify({key})});await boot();}catch(e){status(e.message);}};
$('#logout').onclick=async()=>{try{await call('/api/launcher/admin/session',{method:'DELETE'});$('#oneTimeToken').hidden=true;show('login');status('已退出。');}catch(e){status(e.message);}};
boot().catch(e=>{show('login');status(e.message);});
})();
