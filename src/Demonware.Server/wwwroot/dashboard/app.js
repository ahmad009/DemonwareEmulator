(() => {
  const $ = id => document.getElementById(id);
  const labels = {overview:'Overview',players:'Connections',lobbies:'Lobbies & matchmaking',storage:'Storage & publisher',leaderboards:'Leaderboards',events:'Game activity',network:'Network & configuration',admin:'Administration'};
  let token='', current='overview', snapshot=null, timer=null, busy=false, history=[], lastSample=null, storageFolder='files';
  const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
  const n = value => (Number(value)||0).toLocaleString();
  const dur = seconds => { const s=Math.max(0,Number(seconds)||0), d=Math.floor(s/86400), h=Math.floor(s%86400/3600), m=Math.floor(s%3600/60); return d?`${d}d ${h}h`:h?`${h}h ${m}m`:`${m}m`; };
  const stamp = value => { try { return new Date(value).toLocaleString(); } catch { return '—'; } };
  const metric = (title,value,note) => `<article class="metric"><span>${esc(title)}</span><strong>${esc(value)}</strong><small>${esc(note)}</small></article>`;
  const panel = (title,body,note='') => `<section class="panel"><div class="panel-head"><div><h3>${esc(title)}</h3>${note?`<p>${esc(note)}</p>`:''}</div></div>${body}</section>`;
  const kv = (key,value) => `<div class="kv"><span>${esc(key)}</span><b>${esc(value)}</b></div>`;
  const table = (heads,rows) => `<div class="table-wrap"><table><thead><tr>${heads.map(x=>`<th>${esc(x)}</th>`).join('')}</tr></thead><tbody>${rows.length?rows.map(r=>`<tr>${r.map(x=>`<td>${x}</td>`).join('')}</tr>`).join(''):`<tr><td class="empty" colspan="${heads.length}">No records available.</td></tr>`}</tbody></table></div>`;
  const pill = (text,good=false) => `<span class="pill ${good?'good':'warn'}">${esc(text)}</span>`;

  async function api(path, body) {
    const response = await fetch('/api/dashboard/'+path, {method:body===undefined?'GET':'POST',headers:{Authorization:`Bearer ${token}`,...(body===undefined?{}:{'Content-Type':'application/json'})},body:body===undefined?undefined:JSON.stringify(body),cache:'no-store'});
    if(response.status===401) throw new Error('Access denied. Check the dashboard token.');
    if(!response.ok){let message=`HTTP ${response.status}`;try{message=(await response.json()).error||message}catch{}throw new Error(message)}
    return response.json();
  }
  function lock(message='') { clearInterval(timer); timer=null; token=''; snapshot=null; $('shell').hidden=true; $('login').hidden=false; $('login-error').textContent=message; $('login-error').hidden=!message; $('token').value=''; }
  function chart() {
    if(history.length<2)return '<div class="empty">Collecting game request-rate samples…</div>';
    const max=Math.max(1,...history), pts=history.map((v,i)=>`${i/(history.length-1)*580+10},${145-v/max*115}`).join(' ');
    return `<svg class="chart" viewBox="0 0 600 160" role="img" aria-label="Game requests per second"><path d="M10 30H590 M10 68H590 M10 106H590 M10 145H590" stroke="#2b394b"/><polyline points="${pts}" fill="none" stroke="#80aaff" stroke-width="2.5"/><text x="10" y="16" fill="#93a3b8" font-size="11">${max.toFixed(1)} tasks/s peak</text></svg>`;
  }
  function activity(rows) {
    return rows?.length ? rows.slice(0,30).map(x=>`<div class="event"><small>${esc(stamp(x.at))}</small><div><b>${esc(x.area)} · ${esc(x.method)}</b><small>${esc(x.path)} · ${esc(x.remote)}</small></div></div>`).join('') : '<div class="empty">Waiting for server activity.</div>';
  }
  function renderOverview(s) {
    const game=s.game||{}, requests=s.requests||{}, counts=s.storage||[];
    const top=game.connections||[];
    return `<div class="metrics">${metric('Active connections',n(game.activeConnections),'TCP lobby clients')}${metric('Lobby sessions',n(game.sessions?.length),'Matchmaking session records')}${metric('Game tasks',n(game.remoteTasks),'Since server start')}${metric('Uptime',dur(s.uptimeSeconds),'Current process')}</div>
      <div class="columns">${panel('Game request throughput',chart(),'Recent 3 second samples')}${panel('Service status',(s.listeners||[]).map(x=>kv(`${x.name} · ${x.protocol}:${x.port}`,x.listening?'Listening':'Stopped')).join('')||'<div class="empty">No listener telemetry yet.</div>')}</div>
      <div class="columns">${panel('Connections',table(['Remote','Protocol','Last task'],top.slice(0,8).map(x=>[esc(x.remote),pill(x.protocol,x.protocol!=='Detecting'),esc(x.lastTask)])),`${top.length} active`) }${panel('Storage totals',counts.map(x=>kv(x.name,n(x.count))).join(''))}</div>
      ${panel('Recent activity',`<div class="events">${activity(s.events)}</div>`,'HTTP and game protocol events')}`;
  }
  function renderPlayers(s) {
    const rows=(s.game?.connections||[]).map(x=>[
      esc(x.playerName||'—'),esc(x.playerId??'—'),esc(x.title||'—'),esc(x.remote),pill(x.protocol,x.protocol!=='Detecting'),esc(dur((Date.now()-new Date(x.connectedAt).getTime())/1000)),esc(x.lastTask),
      `<button data-action="disconnect" data-id="${esc(x.id)}">Disconnect</button>`
    ]);
    return panel('Live TCP connections',table(['Player name','Player ID','Title','Remote endpoint','Detected protocol','Connected','Last task','Action'],rows),`${rows.length} currently connected`) + panel('Connection notes','<div class="info">Player identity is shown when the wire protocol exposes it. Disconnect closes the selected TCP connection and is recorded in the admin audit.</div>');
  }
  function renderLobbies(s) {
    const sessions=s.game?.sessions||[];
    const rows=sessions.map(x=>[esc(x.id),esc(x.title),esc(x.hostPid),esc(x.players),pill(x.reachable?'Reachable':'Unverified',x.reachable),esc(x.endpoint),esc(x.type)]);
    const methods=(s.game?.taskMethods||[]).filter(x=>/MatchMaking|match/i.test(x.name)).slice(0,12);
    return `<div class="metrics">${metric('Published sessions',n(sessions.length),'Current in-memory matchmaking records')}${metric('Lobby tasks',n(methods.reduce((a,x)=>a+x.count,0)),'Matchmaking task requests')}${metric('TCP clients',n(s.game?.activeConnections),'All detected protocols')}${metric('Search queue','Not available','This server does not keep a search queue')}</div>`+
      panel('Matchmaking sessions',table(['Session ID','Title','Host user','Players','Reachability','Endpoint','Record type'],rows))+
      panel('Matchmaking activity',table(['Task','Requests'],methods.map(x=>[esc(x.name),n(x.count)])));
  }
  async function renderStorage() {
    const files=await api(`files?folder=${encodeURIComponent(storageFolder)}`);
    const folders=['pub','files','profiles','keys','events','fileshare'];
    const select=`<div class="controls"><div><label for="storage-folder">Data folder</label><select id="storage-folder">${folders.map(x=>`<option value="${x}" ${x===storageFolder?'selected':''}>${x}</option>`).join('')}</select></div><span class="muted">Read-only file listing · up to 1000 entries</span></div>`;
    return panel('Server data files',select+table(['Name','Size','Last modified'],files.map(x=>[esc(x.name),`${n(x.size)} bytes`,esc(stamp(x.modified))])),`${files.length} files in ${storageFolder}`)+panel('Publisher assets',table(['File','Size','Last modified'],(storageFolder==='pub'?files:await api('publisher')).slice(0,100).map(x=>[esc(x.name),`${n(x.size)} bytes`,esc(stamp(x.modified))])));
  }
  function renderLeaderboards(s) {
    const boards=s.leaderboards||[];
    return boards.length?boards.map(board=>panel(`Leaderboard ${board.board}`,table(['Rank','User ID','Score','Last update'],(board.rows||[]).map(x=>[n(x.rank),esc(x.pid),n(x.score),esc(x.updatedSecondsAgo?dur(x.updatedSecondsAgo)+' ago':'—')])),`${n(board.count)} stored entries · top 100 shown`)).join(''):
      panel('Leaderboards','<div class="empty">No leaderboard records have been stored yet. Scores are populated by supported bdStats requests.</div>');
  }
  function renderEvents(s) {
    const methods=s.game?.taskMethods||[];
    const rows=methods.map(x=>[esc(x.name),n(x.count)]);
    return `<div class="columns">${panel('Remote task counters',table(['Service / task','Requests'],rows),`${n(s.game?.remoteTasks)} total game tasks`)}${panel('HTTP request counters',Object.entries(s.requests||{}).map(([k,v])=>kv(k,n(v))).join(''))}</div>${panel('Recent HTTP and game events',`<div class="events">${activity(s.events)}</div>`,'Newest first')}`;
  }
  async function renderNetwork(s) {
    const c=s.configuration||{};
    const listeners=(s.listeners||[]).map(x=>[esc(x.name),esc(x.protocol),n(x.port),pill(x.listening?'Listening':'Stopped',x.listening),esc(x.details)]);
    const publisher=await api('publisher');
    const config=kv('Lobby TCP',c.lobbyTcp)+kv('STUN UDP',c.stunUdp)+kv('NAT report port',c.reportUdp)+kv('Public HTTP',c.http)+kv('Public HTTPS/TLS',c.https)+kv('Private HTTP backend',c.httpBackend)+kv('TLS certificate file',c.tlsCertificate)+kv('Data root',s.dataRoot);
    return `<div class="columns">${panel('Configured endpoints',config)}${panel('HTTP API counters',Object.entries(s.requests||{}).map(([k,v])=>kv(k,n(v))).join(''))}</div>${panel('Listener details',table(['Service','Protocol','Port','Status','Details'],listeners))}${panel('Publisher files',table(['Name','Size','Modified'],publisher.slice(0,100).map(x=>[esc(x.name),`${n(x.size)} bytes`,esc(stamp(x.modified))])),'Read-only listing')}`;
  }
  function renderAdmin(s) {
    const audit=s.audit||[];
    return `<div class="columns">${panel('Server process',kv('Uptime',dur(s.uptimeSeconds))+kv('Data root',s.dataRoot)+kv('Dashboard token file',s.tokenPath)+kv('Active connections',n(s.game?.activeConnections))+kv('Total requests',n(s.requests?.total))) }${panel('Administrative actions','<div class="info">This server currently supports disconnecting live TCP connections. Nickname claims, wallet adjustments, broadcasts, and account bans are not implemented by its backend.</div>')}</div>${panel('Admin audit',table(['Time','Action','Target connection','Reason'],audit.map(x=>[esc(stamp(x.at)),esc(x.action),esc(x.target),esc(x.reason)])),'Latest actions')}`;
  }
  async function render(s) {
    switch(current){case'overview':return renderOverview(s);case'players':return renderPlayers(s);case'lobbies':return renderLobbies(s);case'storage':return renderStorage();case'leaderboards':return renderLeaderboards(s);case'events':return renderEvents(s);case'network':return renderNetwork(s);case'admin':return renderAdmin(s);default:return renderOverview(s)}
  }
  async function update(force=false) {
    if(!token||busy)return;
    if(!force&&document.activeElement?.matches('input,select,textarea'))return;
    busy=true;
    try {
      const s=await api('status');
      const now=Date.now();
      if(lastSample&&s.game.remoteTasks>=lastSample.count){history.push((s.game.remoteTasks-lastSample.count)/Math.max(.1,(now-lastSample.time)/1000));if(history.length>60)history.shift()}
      lastSample={count:s.game.remoteTasks,time:now};snapshot=s;
      $('login').hidden=true;$('shell').hidden=false;$('side-status').textContent='Server connected';$('side-dot').classList.add('online');
      $('updated').textContent='Updated '+new Date(s.serverTime).toLocaleTimeString();$('page-title').textContent=labels[current];
      $('view').innerHTML=await render(s);$('notice').hidden=true;
    } catch(e) {
      if(/Access denied/.test(e.message)){lock(e.message);return}
      if($('shell').hidden){$('login-error').textContent=e.message;$('login-error').hidden=false;return}
      $('notice').textContent=e.message;$('notice').hidden=false;$('side-status').textContent='Refresh failed';$('side-dot').classList.remove('online');
    } finally {busy=false}
  }
  $('login-form').addEventListener('submit',async e=>{e.preventDefault();token=$('token').value.trim();try{await update(true);if(snapshot){$('token').value='';timer=setInterval(()=>update(false),3000)}}catch(err){$('login-error').textContent=err.message;$('login-error').hidden=false}});
  $('logout').addEventListener('click',()=>lock());$('refresh').addEventListener('click',()=>update(true));
  $('navigation').addEventListener('click',e=>{const b=e.target.closest('button[data-view]');if(!b)return;current=b.dataset.view;document.querySelectorAll('nav button').forEach(x=>x.classList.toggle('active',x===b));update(true)});
  $('view').addEventListener('click',async e=>{const b=e.target.closest('button[data-action="disconnect"]');if(!b)return;const reason=prompt(`Disconnect ${b.dataset.id}? Enter a reason:`);if(!reason?.trim())return;try{await api('connections/disconnect',{connectionId:b.dataset.id,reason:reason.trim()});await update(true)}catch(err){$('notice').textContent=err.message;$('notice').hidden=false}});
  $('view').addEventListener('change',e=>{if(e.target.id==='storage-folder'){storageFolder=e.target.value;update(true)}});
})();
