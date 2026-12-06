import test from 'node:test';
import assert from 'node:assert/strict';
import {importConfiguration} from './load-configuration.mjs';
const {startNotifications}=await importConfiguration('NotificationsJs.js');
class Element extends EventTarget {
 constructor(tag){super();this.tagName=tag.toUpperCase();this.children=[];this.dataset={};this.style={};this.isConnected=true;}
 append(...items){for(const item of items){if(!item)continue;item.remove();item.parent=this;this.children.push(item);}}
 prepend(...items){for(const item of [...items].reverse()){item.remove();item.parent=this;this.children.unshift(item);}}
 get parentElement(){return this.parent??null;}
 insertBefore(item,before){if(before===item)return;if(Element.doc?.activeElement&&item.contains(Element.doc.activeElement))Element.doc.activeElement=null;item.remove();item.parent=this;this.children.splice(before?this.children.indexOf(before):this.children.length,0,item);}
 // A real element loses focus when it moves; the fixture's document follows that, so tests can see focus given back.
 focus(){if(Element.doc)Element.doc.activeElement=this;}
 remove(){if(this.parent)this.parent.children=this.parent.children.filter(x=>x!==this);this.parent=null;}
 setAttribute(name,value){this[name]=value;}
 contains(element){return this===element||this.children.some(x=>x.contains(element));}
}
function setup(ajax, manualFetch){
 const doc=new EventTarget();Element.doc=doc;doc.head=new Element('head');doc.body=new Element('body');doc.activeElement=null;doc.hidden=false;doc.fullscreenElement=null;doc.createElement=tag=>new Element(tag);
 doc.querySelector=()=>null;doc.querySelectorAll=()=>[];
 const win=new EventTarget();win.timeouts=new Map();win.intervals=new Map();let serial=0;
 win.setTimeout=(fn,delay)=>{const id=++serial;win.timeouts.set(id,{fn,delay});return id;};win.clearTimeout=id=>win.timeouts.delete(id);
 win.setInterval=(fn,delay)=>{const id=++serial;win.intervals.set(id,{fn,delay});return id;};win.clearInterval=id=>win.intervals.delete(id);
 win.ApiClient={isLoggedIn:()=>true,serverAddress:()=>'/jellyfin',getCurrentUserId:()=> 'user',deviceId:()=> 'device',accessToken:()=> 'token',setRequestHeaders:headers=>{headers.Authorization='fixture';},getUrl:(path,params)=> '/jellyfin/'+path+(params?.cursor?'?cursor='+params.cursor:''),ajax};
 win.fetch=async(url,args)=> { if(url.includes('/manual-marks') && manualFetch)return manualFetch(url,args); if(url.includes('/manual-marks'))return {ok:true,status:200,json:async()=>({operations:[]})}; const result=await ajax({...args,url});return {ok:true,json:async()=>result}; };
 const tick=async()=>{const first=[...win.timeouts].sort((a,b)=>a[1].delay-b[1].delay)[0];if(first){win.timeouts.delete(first[0]);await first[1].fn();}await new Promise(resolve=>setImmediate(resolve));};
 return {win,doc,tick};
}
const response=(extra={})=>({enabled:true,cursor:'epoch:0',reset:false,events:[],...extra});
const event={eventId:'one',operationId:'one',createdUtc:new Date().toISOString(),sourceTitle:'Literal <script>',sourceEpisode:3,outcomes:[{provider:'AniList',targetId:'1',targetTitle:'Literal <script>',kind:'Confirmed',progress:3,status:'Watching',meaningfulChange:true}]};
test('one request across repeated navigation; disposal aborts request and all timers',async()=>{
 let requests=0,signal,resolve;const env=setup(args=>{requests++;signal=args.signal;return new Promise(r=>resolve=r);});
 const runtime=startNotifications(env.win,env.doc);env.doc.dispatchEvent(new Event('viewshow'));await env.tick();assert.equal(requests,1);
 runtime.dispose();assert.equal(signal.aborted,true);assert.equal(env.win.timeouts.size,0);resolve(response());await new Promise(resolve=>setImmediate(resolve));await new Promise(resolve=>setImmediate(resolve));
 assert.equal(env.win.timeouts.size,0);assert.equal(env.win.intervals.size,0);assert.equal(env.doc.body.children.length,0);
});
test('ordinary polls retain cursor; reset/disabled remove owned toasts',async()=>{
 const urls=[];let calls=0;const env=setup(async args=>{urls.push(args.url);calls++;return response(calls===2?{cursor:'epoch:1',events:[event]}:calls===3?{enabled:false,cursor:'epoch:2'}:{});});
 const runtime=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));await env.tick();assert.match(urls[1],/cursor=epoch:0/);
 assert.equal(env.doc.body.children.length,1);await env.tick();assert.equal(env.doc.body.children.length,0);assert.equal([...env.win.timeouts.values()][0].delay,5000);runtime.dispose();
});
test('only confirmed tracker changes invalidate the progress popup cache', async () => {
    const unchanged = { ...event, outcomes: [{ ...event.outcomes[0], kind: 'NoChange', meaningfulChange: false }] };
    let calls = 0, invalidations = 0;
    const env = setup(async () => response({ events: [++calls === 1 ? unchanged : event] }));
    env.doc.addEventListener('anidoki:progress-changed', () => { invalidations += 1; });
    const runtime = startNotifications(env.win, env.doc);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(invalidations, 0);
    await env.tick();
    assert.equal(invalidations, 1);
    runtime.dispose();
});
test('fullscreen mounts rich overlay in container and suppresses video-only overlay',async()=>{
 let calls=0;const env=setup(async()=>response({events:++calls===1?[]:[event]}));const runtime=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));await env.tick();
 const full=new Element('section');env.doc.fullscreenElement=full;env.doc.dispatchEvent(new Event('fullscreenchange'));assert.equal(full.children.length,1);
 env.doc.fullscreenElement=new Element('video');env.doc.dispatchEvent(new Event('fullscreenchange'));assert.equal(full.children[0].hidden,true);
 env.doc.fullscreenElement=null;env.doc.dispatchEvent(new Event('fullscreenchange'));assert.equal(env.doc.body.children.length,1);runtime.dispose();
});
test('logout clears visible UI immediately on navigation; stale response cannot render',async()=>{
 let calls=0;const env=setup(async()=>response({events:++calls===1?[]:[event]}));const runtime=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));await env.tick();
 assert.equal(env.doc.body.children.length,1);env.win.ApiClient.isLoggedIn=()=>false;env.doc.dispatchEvent(new Event('viewshow'));assert.equal(env.doc.body.children.length,0);runtime.dispose();
});
test('missing plugin tears down while transient transport backs off without writes',async()=>{
 const missing=setup(async()=>{throw {status:404};});startNotifications(missing.win,missing.doc);await new Promise(resolve=>setImmediate(resolve));await new Promise(resolve=>setImmediate(resolve));assert.equal(missing.win.timeouts.size,0);
 const transient=setup(async()=>{throw {status:500};});const runtime=startNotifications(transient.win,transient.doc);await new Promise(resolve=>setImmediate(resolve));await new Promise(resolve=>setImmediate(resolve));assert.equal([...transient.win.timeouts.values()][0].delay,5000);await transient.tick();assert.equal([...transient.win.timeouts.values()][0].delay,10000);runtime.dispose();
});
test('pagehide stops scheduling until pageshow and reinitialization disposes prior runtime',async()=>{
 const env=setup(async()=>response());const first=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));env.win.dispatchEvent(new Event('pagehide'));assert.equal(env.win.timeouts.size,0);
 env.win.dispatchEvent(new Event('pageshow'));assert.equal(env.win.timeouts.size,1);const next=startNotifications(env.win,env.doc);assert.notEqual(first,next);await new Promise(resolve=>setImmediate(resolve));next.dispose();assert.equal(env.win.timeouts.size,0);
});
test('navigation before ApiClient readiness cannot cancel style bootstrap',async()=>{
 let calls=0;const env=setup(async()=>{calls++;return response();});const api=env.win.ApiClient;delete env.win.ApiClient;
 const runtime=startNotifications(env.win,env.doc);env.doc.dispatchEvent(new Event('viewshow'));await env.tick();assert.equal(calls,0);
 env.win.ApiClient=api;await env.tick();assert.equal(env.doc.head.children.length,1);assert.equal(calls,1);runtime.dispose();
});
test('pagehide during bootstrap resumes installing styles on pageshow',async()=>{
 const env=setup(async()=>response());const api=env.win.ApiClient;delete env.win.ApiClient;const runtime=startNotifications(env.win,env.doc);
 env.win.dispatchEvent(new Event('pagehide'));assert.equal(env.win.timeouts.size,0);env.win.ApiClient=api;
 env.win.dispatchEvent(new Event('pageshow'));await new Promise(resolve=>setImmediate(resolve));assert.equal(env.doc.head.children.length,1);runtime.dispose();
});
test('authorization rejection after visible toast stops render interval and same-identity polling',async()=>{
 let calls=0;const env=setup(async()=>{if(++calls===3)throw {status:403};return response({events:calls===2?[event]:[]});});
 const runtime=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));await env.tick();assert.equal(env.win.intervals.size,1);
 await env.tick();assert.equal(env.win.intervals.size,0);assert.equal(env.doc.body.children.length,0);await env.tick();assert.equal(calls,3);runtime.dispose();
});
test('WebKit fullscreen uses prefixed container and pauses unsupported native video overlay',async()=>{
 let calls=0;const env=setup(async()=>response({events:++calls===1?[]:[event]}));const runtime=startNotifications(env.win,env.doc);await new Promise(resolve=>setImmediate(resolve));await env.tick();
 const full=new Element('section');env.doc.webkitFullscreenElement=full;env.doc.dispatchEvent(new Event('webkitfullscreenchange'));assert.equal(full.children.length,1);
 env.doc.dispatchEvent(new Event('webkitbeginfullscreen'));assert.equal(full.children[0].hidden,true);
 env.doc.dispatchEvent(new Event('webkitendfullscreen'));assert.equal(full.children[0].hidden,false);
 env.doc.webkitFullscreenElement=null;env.doc.dispatchEvent(new Event('webkitfullscreenchange'));assert.equal(env.doc.body.children.length,1);runtime.dispose();
});

const manualOperation = (state = 'Pending', revision = 1) => ({ operationId: 'manual-one', revision, sourceTitle: 'Own show', sourceEpisode: 1, episodeTitle: 'Episode title', state, expiresUtc: new Date(Date.now()+120000).toISOString(), reason: 'Confirm tracker update', outcomes: [] });
const elements = root => [root,...root.children.flatMap(elements)];
const flush = () => new Promise(resolve=>setImmediate(resolve));
test('manual confirmation stays visible with success toasts disabled and sends only on explicit action', async()=>{
 const requests=[];let current=manualOperation();
 const env=setup(async()=>response({enabled:false}),async(url,args)=>{
  requests.push({url,method:args.method});
  if(url.endsWith('/capability'))return {ok:true,status:204};
  if(url.endsWith('/confirm')){current=manualOperation('Sending',3);return {ok:true,status:202,json:async()=>current};}
  return {ok:true,status:200,json:async()=>({manualUpdatesEnabled:true,operations:[current]})};
 });
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 let buttons=elements(env.doc.body).filter(e=>e.tagName==='BUTTON');
 assert.ok(buttons.some(e=>e.textContent==='Update trackers'&&e.className.includes('doki-button-primary')));
 assert.equal(elements(env.doc.body).some(e=>e.className==='doki-toast-countdown-fill'),false);
 assert.equal(requests.filter(r=>r.url.endsWith('/confirm')).length,0);
 assert.equal([...env.win.timeouts.values()].some(t=>t.delay===2000),true);
 buttons.find(e=>e.textContent==='Update trackers').dispatchEvent(new Event('click'));await flush();
 assert.equal(requests.filter(r=>r.url.endsWith('/confirm')).length,1);
 assert.ok(elements(env.doc.body).some(e=>e.className==='doki-update-spinner'));
 assert.equal(elements(env.doc.body).filter(e=>e.textContent==='Update trackers').length,0);
 runtime.dispose();assert.equal(env.doc.body.children.length,0);
});
test('uncertain confirm is not repeated and authoritative snapshot recovers state', async()=>{
 let confirms=0,current=manualOperation();
 const env=setup(async()=>response(),async(url,args)=>{
  if(url.endsWith('/capability'))return {ok:true,status:204};
  if(url.endsWith('/confirm')){confirms++;current=manualOperation('Queued',2);throw new Error('response lost');}
  return {ok:true,status:200,json:async()=>({operations:[current]})};
 });
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 elements(env.doc.body).find(e=>e.textContent==='Update trackers').dispatchEvent(new Event('click'));await flush();await env.tick();
 assert.equal(confirms,1);assert.equal(elements(env.doc.body).some(e=>e.textContent==='Update trackers'),false);
 runtime.dispose();
});
test('close on a pending confirmation sends dismiss and logout aborts an in-flight command',async()=>{
 let signal,dismisses=0;
 const env=setup(async()=>response(),async(url,args)=>{
  if(url.endsWith('/capability'))return {ok:true,status:204};
  if(url.endsWith('/dismiss')){dismisses++;signal=args.signal;return new Promise(()=>{});}
  return {ok:true,status:200,json:async()=>({operations:[manualOperation()]})};
 });
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 elements(env.doc.body).find(e=>e['aria-label']==='Dismiss tracker confirmation').dispatchEvent(new Event('click'));await flush();
 assert.equal(dismisses,1);env.win.ApiClient.isLoggedIn=()=>false;env.doc.dispatchEvent(new Event('viewshow'));
 assert.equal(signal.aborted,true);assert.equal(env.doc.body.children.length,0);runtime.dispose();
});

test('a dismissed manual prompt shows a visible countdown only after the decision', async()=>{
 let current=manualOperation();
 const env=setup(async()=>response({enabled:false}),async(url)=>{
  if(url.endsWith('/capability'))return {ok:true,status:204};
  if(url.endsWith('/dismiss')){current=manualOperation('Dismissed',2);return {ok:true,status:200,json:async()=>current};}
  return {ok:true,status:200,json:async()=>({operations:[current]})};
 });
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 assert.equal(elements(env.doc.body).some(e=>e.className==='doki-toast-countdown-fill'),false);
 elements(env.doc.body).find(e=>e['aria-label']==='Dismiss tracker confirmation').dispatchEvent(new Event('click'));await flush();
 const bar=elements(env.doc.body).find(e=>e.className==='doki-toast-countdown-fill');
 assert.ok(bar);
 for(const {fn} of env.win.intervals.values())fn();
 assert.match(bar.style.transform,/^scaleX\(/);
 runtime.dispose();
});

test('a playback toast puts each tracker result in the results box, with tone and icon as data', async()=>{
 const twoTrackers={...event,eventId:'two',operationId:'two',outcomes:[...event.outcomes,{...event.outcomes[0],provider:'Mal'}]};
 let calls=0;const env=setup(async()=>response({events:++calls===1?[]:[twoTrackers]}));
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 const all=elements(env.doc.body), toast=all.find(e=>e.className==='doki-toast');
 assert.equal(toast.dataset.tone,'success');
 const label=all.find(e=>e.className==='doki-toast-label');
 assert.equal(label.textContent,'Logged');assert.equal(label.dataset.icon,'check');
 const rows=all.filter(e=>e.className==='doki-toast-line');
 assert.equal(all.filter(e=>e.className==='doki-toast-lines').length,1);assert.equal(rows.length,2);
 assert.deepEqual(rows.map(r=>r.dataset.icon),['check','check']);
 assert.deepEqual(elements(rows[1]).filter(e=>e.className==='doki-toast-line-name').map(e=>e.textContent),['MyAnimeList'],'the tracker has its own column');
 assert.deepEqual(elements(rows[1]).filter(e=>e.className==='doki-toast-line-main').map(e=>e.textContent),['Episode 3 · Watching']);
 assert.ok(elements(rows[0]).some(e=>e.className==='doki-sr-only'&&e.textContent==='Updated: '));
 runtime.dispose();
});

const settingsHref='#/userpluginsettings.html?pageUrl=/AniDoki/settings';
const missed={...event.outcomes[0],kind:'Skipped',step:'rewatch-disabled',progress:null,status:null,meaningfulChange:false};
const links=env=>elements(env.doc.body).filter(e=>e.tagName==='A');
const showAttention=async(outcomes,extra)=>{
 let calls=0;const attention={...event,eventId:'missed',operationId:'missed',attention:true,outcomes};
 const env=setup(async()=>response({...extra,events:++calls===1?[]:[attention]}));
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 return {env,runtime};
};
test('an attention toast links to tracking settings only when the settings page has a route',async()=>{
 const on=await showAttention([missed],{userPages:true,settingsPage:true});
 assert.deepEqual(links(on.env).map(a=>[a.href,a['aria-label']]),[[settingsHref,'Tracking settings']]);
 assert.equal(links(on.env)[0].dataset.icon,'gear');
 assert.ok(elements(links(on.env)[0]).some(e=>e.className==='doki-toast-tip'&&e.textContent==='Tracking settings'&&e['aria-hidden']==='true'),'its name shows as a tooltip');
 assert.equal(elements(on.env.doc.body).find(e=>e.className==='doki-toast').dataset.tone,'attention');
 links(on.env)[0].dispatchEvent(new Event('click'));
 for(const [id,{fn,delay}] of [...on.env.win.timeouts])if(delay===0){on.env.win.timeouts.delete(id);await fn();}
 assert.equal(elements(on.env.doc.body).some(e=>e.className==='doki-toast'),false,'following the link closes the toast');
 on.runtime.dispose();
 // Without Plugin Pages the server says userPages but not settingsPage: the link would lead nowhere.
 for(const extra of [{userPages:false},{},{userPages:true,settingsPage:false}]){
  const off=await showAttention([missed],extra);
  assert.equal(elements(off.env.doc.body).filter(e=>e.className==='doki-toast').length,1);assert.equal(links(off.env).length,0);off.runtime.dispose();
 }
});
test('a named failure shows its note under the result',async()=>{
 const {env,runtime}=await showAttention([{...missed,kind:'Failed',step:'transient',targetTitle:'Second season',retrying:true}],{userPages:true});
 assert.deepEqual(elements(env.doc.body).filter(e=>e.className==='doki-toast-line-sub').map(e=>e.textContent),['Update failed','Will retry automatically.']);
 assert.equal(links(env).length,0,'a failure that retries needs no settings');runtime.dispose();
});
test('an attention toast does not report a progress change',async()=>{
 let changes=0;const attention={...event,attention:true,outcomes:[missed]};
 const env=setup(async()=>response({events:[attention]}));env.doc.addEventListener('anidoki:progress-changed',()=>{changes+=1;});
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 assert.equal(elements(env.doc.body).filter(e=>e.className==='doki-toast').length,1);assert.equal(changes,0);runtime.dispose();
});
test('a skipped manual card links to tracking settings only when the settings page has a route',async()=>{
 const card={...manualOperation('Skipped',2),outcomes:[missed]};
 for(const [settingsPage,expected] of [[true,[settingsHref]],[false,[]]]){
  const env=setup(async()=>response({enabled:false,userPages:true,settingsPage}),async url=>url.endsWith('/capability')?{ok:true,status:204}:{ok:true,status:200,json:async()=>({operations:[card]})});
  const runtime=startNotifications(env.win,env.doc);await flush();await flush();
  assert.deepEqual(links(env).map(a=>a.href),expected,`settingsPage ${settingsPage}`);runtime.dispose();
 }
});

test('a poll leaves the toasts and their host in place, so a focused link keeps its focus',async()=>{
 const second={...event,eventId:'later',operationId:'later',sourceTitle:'Later'};let calls=0;
 const env=setup(async()=>response({events:[[],[event],[],[second]][calls++]??[]}));
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 const toast=elements(env.doc.body).find(e=>e.className==='doki-toast'),host=toast.parent;let moved=0;
 for(const item of [toast,host]){const remove=item.remove.bind(item);item.remove=()=>{moved+=1;remove();};}
 await env.tick();assert.equal(moved,0);
 await env.tick();assert.equal(moved,0,'a newer toast is put before it, without moving it');
 assert.deepEqual(elements(host).filter(e=>e.className==='doki-toast-title').map(e=>e.textContent),['Later','Literal <script>']);
 runtime.dispose();
});

// ---- 7.3: Undo and Edit progress ----
const undoable={...event,eventId:'undo-me',operationId:'played',sourceItemId:'episode-item',sourceTitle:'Anime',outcomes:[{...event.outcomes[0],targetTitle:'Anime',undoable:true}]};
const buttons=env=>elements(env.doc.body).filter(e=>e.className==='doki-toast-icon');
const named=(env,name)=>buttons(env).find(e=>e['aria-label']===name);
// Events first, then the undo's POST and the read of its result.
function undoServer({result='Saved',refuse=false,userPages=true}={}){
 const calls=[];let polls=0;
 const ajax=async args=>{
  calls.push(args);
  if(args.url.endsWith('AniDoki/user/progress/undo')){if(refuse)throw {status:409};return {operationId:'edit',restored:[{provider:'AniList',targetId:'1',status:'Watching',progress:2}]};}
  if(args.url.includes('AniDoki/user/progress/undo/'))return {operationId:'edit',finished:true,results:[{provider:'AniList',entryId:'1',result}]};
  return response({userPages,events:++polls===1?[]:[undoable]});
 };
 return {ajax,calls};
}
const settle=async env=>{for(let i=0;i<6;i++)await flush();for(const [id,{fn,delay}] of [...env.win.timeouts])if(delay===1000){env.win.timeouts.delete(id);await fn();}for(let i=0;i<6;i++)await flush();};
test('Undo on a playback toast restores the entry and says so',async()=>{
 const server=undoServer();const env=setup(server.ajax);let changes=0;env.doc.addEventListener('anidoki:progress-changed',()=>{changes+=1;});
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 assert.deepEqual(buttons(env).map(e=>e['aria-label']),['Undo','Edit progress']);assert.equal(changes,1,'the update itself');
 named(env,'Undo').dispatchEvent(new Event('click'));
 const busy=named(env,'Undoing…');assert.equal(busy.disabled,true,'one undo at a time');
 await settle(env);
 const post=server.calls.find(c=>c.method==='POST');
 assert.deepEqual(JSON.parse(post.body),{operationId:'played',targets:[{provider:'AniList',targetId:'1'}]});
 assert.equal(elements(env.doc.body).find(e=>e.className==='doki-toast-label').textContent,'Undone update to AniList');
 assert.deepEqual(elements(env.doc.body).filter(e=>/doki-toast-line-(main|sub)/.test(e.className)).map(e=>e.textContent),['Undone · Episode 2','Jellyfin still shows it watched.']);
 assert.equal(named(env,'Undo'),undefined,'nothing left to undo');assert.equal(changes,2,'the popup and library refresh');
 runtime.dispose();
});
test('Undo of an entry changed on the tracker since writes nothing and says why',async()=>{
 const env=setup(undoServer({result:'Stale'}).ajax);let changes=0;env.doc.addEventListener('anidoki:progress-changed',()=>{changes+=1;});
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 named(env,'Undo').dispatchEvent(new Event('click'));await settle(env);
 assert.equal(elements(env.doc.body).find(e=>e.className==='doki-toast-label').textContent,'Logged to AniList');
 assert.deepEqual(elements(env.doc.body).filter(e=>/doki-toast-line-(main|sub)/.test(e.className)).map(e=>e.textContent),['Not undone','Changed on AniList since.']);
 assert.equal(changes,1);runtime.dispose();
});
test('A refused Undo says where to change the entry',async()=>{
 const env=setup(undoServer({refuse:true,userPages:false}).ajax);
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 assert.deepEqual(buttons(env).map(e=>e['aria-label']),['Undo'],'without user pages there is no popup to open');
 named(env,'Undo').dispatchEvent(new Event('click'));await settle(env);
 assert.deepEqual(elements(env.doc.body).filter(e=>/doki-toast-line-(main|sub)/.test(e.className)).map(e=>e.textContent),["Couldn't undo",'Change it on AniList.']);
 runtime.dispose();
});
test('Edit progress closes the toast and opens the popup for the played item',async()=>{
 const env=setup(undoServer().ajax);const opened=[];env.win.__anidokiProgressPopup={open:id=>opened.push(id)};
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 named(env,'Edit progress').dispatchEvent(new Event('click'));
 assert.deepEqual(opened,['episode-item']);assert.equal(elements(env.doc.body).some(e=>e.className==='doki-toast'),false);
 runtime.dispose();
});
test('Edit progress falls back to the deep link when the popup has not loaded',async()=>{
 const env=setup(undoServer().ajax);let assigned;env.win.location={href:'https://media.example/web/index.html#/home.html',assign:url=>{assigned=url;}};
 const runtime=startNotifications(env.win,env.doc);await flush();await env.tick();
 named(env,'Edit progress').dispatchEvent(new Event('click'));
 assert.equal(assigned,'https://media.example/web/index.html?anidoki=episode-item#/home.html');runtime.dispose();
});
test('a waiting card has one button, named for its tracker, and the × dismisses',async()=>{
 const card={...manualOperation(),trackers:['AniList']};
 const env=setup(async()=>response({enabled:false}),async url=>url.endsWith('/capability')?{ok:true,status:204}:{ok:true,status:200,json:async()=>({operations:[card]})});
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 const confirm=elements(env.doc.body).filter(e=>e.tagName==='BUTTON'&&e.className.includes('doki-button'));
 assert.deepEqual(confirm.map(e=>[e.textContent,e.dataset.icon]),[['Update AniList','up']]);
 assert.equal(elements(env.doc.body).find(e=>e.className==='doki-toast-label').textContent,'Update AniList?');
 assert.equal(elements(env.doc.body).some(e=>e.textContent==='Dismiss'),false);runtime.dispose();
});
test('a partial manual card can undo its write',async()=>{
 const card={...manualOperation('Partial',3),sourceItemId:'episode-item',outcomes:[{provider:'AniList',targetId:'1',targetTitle:'Own show',kind:'Confirmed',progress:1,status:'Watching',meaningfulChange:true,undoable:true},
  {provider:'Kitsu',targetId:'2',targetTitle:'Own show',kind:'Failed',step:'transient'}]};
 const server=undoServer();
 const env=setup(async args=>args.url.includes('progress/undo')?server.ajax(args):response({enabled:false,userPages:true}),
  async url=>url.endsWith('/capability')?{ok:true,status:204}:{ok:true,status:200,json:async()=>({operations:[card]})});
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 assert.deepEqual(buttons(env).map(e=>e['aria-label']),['Undo','Edit progress']);
 named(env,'Undo').dispatchEvent(new Event('click'));await settle(env);
 assert.equal(elements(env.doc.body).find(e=>e.className==='doki-toast-label').textContent,'Undone');
 assert.ok(elements(env.doc.body).some(e=>e.className==='doki-toast-line-main'&&e.textContent==='Undone · Episode 2'));
 runtime.dispose();
});
test('a card rebuilt while focused keeps focus when it is put back in order',async()=>{
 let first=manualOperation(),second={...manualOperation(),operationId:'manual-two',sourceTitle:'Second show'};
 const env=setup(async()=>response({enabled:false}),async url=>url.endsWith('/capability')?{ok:true,status:204}:{ok:true,status:200,json:async()=>({operations:[first,second]})});
 const runtime=startNotifications(env.win,env.doc);await flush();await flush();
 const host=env.doc.body.children[0];const card=()=>host.children.find(e=>elements(e).some(x=>x.className==='doki-toast-title'&&x.textContent==='Own show'));
 elements(card()).find(e=>e.textContent==='Update trackers').focus();
 first=manualOperation('Queued',2);await env.tick();await flush();
 assert.equal(host.children.indexOf(card()),1,'still first after the announcement');
 assert.ok(card().contains(env.doc.activeElement),'focus stays in the card');
 runtime.dispose();
});
