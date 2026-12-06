import test from 'node:test';
import assert from 'node:assert/strict';
import { importConfiguration } from './load-configuration.mjs';
const { createManualMarkState, buildManualMarkPresentation } = await importConfiguration('ManualMarkStateJs.js');
// Each entry of each tracker's line, read as one sentence: "Tracker · result".
const said = p => p.lines.flatMap(l => l.entries.map(e => `${l.tracker} · ${e.text}`));
test('newer sending revision replaces pending without accepting a stale response',()=>{
 const state=createManualMarkState(); state.upsert({operationId:'own',revision:1,state:'Pending'});state.upsert({operationId:'own',revision:2,state:'Sending'});state.upsert({operationId:'own',revision:1,state:'Pending'});
 assert.equal(state.operations.get('own').state,'Sending');assert.equal(state.operations.size,1);
});
test('pending operations have priority and are never evicted by result volume',()=>{
 const state=createManualMarkState();for(let i=0;i<12;i++)state.upsert({operationId:'pending'+i,revision:1,state:'Pending'});
 for(let i=0;i<20;i++)state.upsert({operationId:'result'+i,revision:1,state:'Confirmed'});
 assert.equal(state.operations.size,32); assert.equal(state.visible()[0].state,'Pending'); assert.equal(state.visible().length,2);
});
test('only terminal cards have timers and sending uses a spinner',()=>{
 for(const s of ['Pending','Queued','Sending'])assert.equal(buildManualMarkPresentation({state:s}).terminal,false);
 assert.equal(buildManualMarkPresentation({state:'Sending'}).spinner,true);
 assert.equal(buildManualMarkPresentation({state:'Unconfirmed'}).heading,'Not confirmed');
 assert.equal(buildManualMarkPresentation({state:'Confirmed'}).terminal,true);
});
test('identity reset removes operations and dismissal never claims rollback',()=>{
 const state=createManualMarkState();state.upsert({operationId:'op',revision:1,state:'Sending'});state.hide('op');assert.equal(state.visible().length,0);state.clear();assert.equal(state.operations.size,0);
 assert.match(buildManualMarkPresentation({state:'Sending'}).detail,/already started/);
});

test('retained terminal history is bounded without discarding active confirmations',()=>{
 const state=createManualMarkState();
 state.upsert({operationId:'pending',revision:1,state:'Pending'});
 for(let i=0;i<300;i++)state.upsert({operationId:`done-${i}`,revision:1,state:'Confirmed'});
 assert.ok(state.operations.size<=256);assert.ok(state.operations.has('pending'));
});

const show='JoJo\'s Bizarre Adventure',first='STEEL BALL RUN JoJo\'s Bizarre Adventure 1st STAGE',sequel='STEEL BALL RUN JoJo\'s Bizarre Adventure 2nd - 3rd STAGE';
const sbr=(extra)=>({provider:'AniList',targetTitle:show,statusOnly:false,meaningfulChange:false,...extra});
test('the 08:22 run names both STAGE entries and drops the sentence that repeats the heading',()=>{
 const p=buildManualMarkPresentation({state:'Confirmed',sourceTitle:show,reason:'Trackers updated.',outcomes:[
  sbr({targetId:'a',targetTitle:first,kind:'Confirmed',progress:1,status:'Completed',step:'progress',meaningfulChange:true}),
  sbr({targetId:'b',targetTitle:sequel,kind:'Confirmed',progress:1,status:'Watching',step:'progress',meaningfulChange:true})]});
 assert.equal(p.lines.length,1,'one tracker, one line');assert.equal(p.heading,'Logged to AniList');
 assert.deepEqual(p.lines[0].entries.map(e=>[e.entry,e.text]),[[first,'Episode 1 · Completed'],[sequel,'Episode 1 · Watching']]);
 assert.equal(p.detail,'');assert.equal(p.tone,'success');assert.equal(p.icon,'check');
});
test('the 08:28 repeat run is neutral and still says which entry each line means',()=>{
 const p=buildManualMarkPresentation({state:'NoChange',sourceTitle:show,reason:'No tracker changes were needed.',outcomes:[
  sbr({targetId:'a',targetTitle:first,kind:'NoChange',step:'manual-forward-only'}),
  sbr({targetId:'b',targetTitle:sequel,kind:'NoChange',step:'manual-forward-only'})]});
 assert.equal(p.tone,'neutral');assert.equal(p.detail,'');
 assert.equal(p.heading,'Already up to date');
 assert.deepEqual(p.lines[0].entries.map(e=>[e.entry,e.text]),[[first,'Already at or past this episode'],[sequel,'Already at or past this episode']]);
});
test('waiting and ended states keep their sentence; dismissed is neutral, not an error',()=>{
 assert.equal(buildManualMarkPresentation({state:'Pending'}).tone,'active');
 assert.match(buildManualMarkPresentation({state:'Pending'}).detail,/Confirm within two minutes/);
 const dismissed=buildManualMarkPresentation({state:'Dismissed',reason:'Trackers were not updated. Jellyfin stays marked watched.'});
 assert.equal(dismissed.tone,'neutral');assert.equal(dismissed.detail,'Trackers were not updated. Jellyfin stays marked watched.');
 assert.equal(buildManualMarkPresentation({state:'Failed',reason:'Not retried automatically.'}).detail,'Not retried automatically.');
 assert.equal(buildManualMarkPresentation({state:'Failed'}).tone,'error');
});
test('tracker results read as sentences, never raw outcome names',()=>{
 const lines=said(buildManualMarkPresentation({state:'Partial',outcomes:[
  {provider:'Mal',kind:'Confirmed',progress:5,status:'Watching',step:'progress'},
  {provider:'AniList',kind:'NoChange',progress:5,status:'Watching',step:'progress'},
  {provider:'Kitsu',kind:'NoChange',step:'manual-forward-only'},
  {provider:'Annict',kind:'Skipped',step:'rewatch-unsupported'},
  {provider:'Shikimori',kind:'Skipped',step:'rewatch-disabled'},
  {provider:'Simkl',kind:'Unresolved',step:'resolve'}]}));
 assert.deepEqual(lines,[
  'MyAnimeList · Episode 5 · Watching',
  'AniList · Already up to date · Episode 5',
  'Kitsu · Already at or past this episode',
  'Annict · Rewatching is not supported',
  'Shikimori · Completed, and rewatching is off',
  'Simkl · No matching entry found']);
 for(const line of lines)assert.doesNotMatch(line,/NoChange|Unresolved|\bepisodes\b/);
});
test('failed, unconfirmed and status-only results stay readable',()=>{
 const lines=said(buildManualMarkPresentation({state:'Partial',outcomes:[
  {provider:'AniList',kind:'Failed',step:'progress'},
  {provider:'Mal',kind:'Unconfirmed',progress:2,step:'progress'},
  {provider:'Annict',kind:'Confirmed',status:'Watching',statusOnly:true,step:'status'},
  {provider:'Kitsu',kind:'Skipped',step:'plan-to-watch-only'},
  {provider:'Other',kind:'Mystery'}]}));
 assert.deepEqual(lines,[
  'AniList · Update failed',
  'MyAnimeList · Update not confirmed · Episode 2',
  'Annict · Watching',
  'Kitsu · Not on Plan to Watch',
  'Tracker · Updated']);
 assert.deepEqual(buildManualMarkPresentation({state:'Pending'}).lines,[]);
});

test('an episode a saved match ignores says so',()=>{
 const lines=said(buildManualMarkPresentation({state:'Partial',outcomes:[{provider:'AniList',kind:'Skipped',step:'match-ignored'}]}));
 assert.deepEqual(lines,['AniList · Ignored by a saved match']);
});

test('an unresolved result on the card says why',()=>{
 const [line]=said(buildManualMarkPresentation({state:'Unresolved',outcomes:[{provider:'Simkl',kind:'Unresolved',step:'resolve',reason:'past-entry-end'}]}));
 assert.equal(line,'Simkl · No entry covers this episode');
});

test('the card links to settings when they are where to fix the result',()=>{
 const link=(state,...outcomes)=>buildManualMarkPresentation({state,outcomes}).settingsLink;
 const rejected={provider:'AniList',kind:'Failed',step:'unauthorized'};
 assert.equal(link('Skipped',{provider:'AniList',kind:'Skipped',step:'rewatch-disabled'}),true);assert.equal(link('Unresolved'),true);assert.equal(link('Failed',rejected),true);assert.equal(link('Partial',rejected),true);
 assert.equal(link('Failed',{...rejected,step:'transient'}),false);assert.equal(link('Confirmed'),false);assert.equal(link('Pending'),false);
});

test('a bulk or movie mark that trackers never saw says why and offers no settings',()=>{
 const reason='This mark changes Jellyfin only. Use manual sync for bulk marks, movies or another user\u2019s trackers.';
 const p=buildManualMarkPresentation({state:'Skipped',outcomes:[],reason});
 assert.equal(p.detail,reason);assert.equal(p.settingsLink,false);assert.deepEqual(p.lines,[]);
});

test('a waiting card names the tracker it will update when there is only one',()=>{
 const one=buildManualMarkPresentation({state:'Pending',trackers:['AniList']});
 assert.equal(one.heading,'Update AniList?');assert.equal(one.confirmLabel,'Update AniList');
 const several=buildManualMarkPresentation({state:'Pending',trackers:['AniList','Kitsu']});
 assert.equal(several.heading,'Update trackers?');assert.equal(several.confirmLabel,'Update trackers');
 assert.equal(buildManualMarkPresentation({state:'Pending'}).heading,'Update trackers?','a card made before the upgrade');
});
test('finished cards word their results as the playback toast does',()=>{
 const confirmed=(...providers)=>buildManualMarkPresentation({state:'Confirmed',outcomes:providers.map(provider=>({provider,targetId:'1',kind:'Confirmed',progress:7,status:'Watching',meaningfulChange:true}))});
 assert.equal(confirmed('AniList').heading,'Logged to AniList');assert.equal(confirmed('AniList','Kitsu').heading,'Logged');
 const failed=buildManualMarkPresentation({state:'Failed',reason:'Sign in to Kitsu again.',outcomes:[{provider:'Kitsu',kind:'Failed',step:'unauthorized'}]});
 assert.equal(failed.heading,'Not updated');assert.equal(failed.detail,'','the line carries the note');
 assert.equal(failed.lines[0].entries[0].note,'Sign in to Kitsu again.');
 assert.equal(buildManualMarkPresentation({state:'Partial',outcomes:[]}).heading,'Partial update');
});
test('a partial card says what happens to its failure in the failed line',()=>{
 const p=buildManualMarkPresentation({state:'Partial',outcomes:[{provider:'AniList',targetId:'1',kind:'Confirmed',progress:7,status:'Watching',meaningfulChange:true},
  {provider:'Kitsu',targetId:'2',kind:'Failed',step:'transient',retrying:true}]});
 assert.equal(p.lines[1].entries[0].note,'Will retry automatically.');
 const stopped=buildManualMarkPresentation({state:'Partial',outcomes:[{provider:'Kitsu',targetId:'2',kind:'Failed',step:'transient'}]});
 assert.equal(stopped.lines[0].entries[0].note,'Not retried automatically.','nothing was queued');
});
test('the card offers Undo for its undoable writes and Edit progress once it has results',()=>{
 const write={provider:'AniList',targetId:'1',kind:'Confirmed',progress:7,status:'Watching',meaningfulChange:true,undoable:true};
 assert.deepEqual(buildManualMarkPresentation({state:'Partial',outcomes:[write,{provider:'Kitsu',kind:'Failed',step:'transient'}]}).undoTargets,[{provider:'AniList',targetId:'1'}]);
 assert.deepEqual(buildManualMarkPresentation({state:'Superseded',outcomes:[write]}).undoTargets,[]);
 for(const state of ['Confirmed','Partial','NoChange','Unresolved','Failed','Unconfirmed','Superseded'])
  assert.equal(buildManualMarkPresentation({state,outcomes:[write]}).editLink,true,state);
 for(const state of ['Pending','Queued','Sending','Cancelled','Dismissed','Expired'])
  assert.equal(buildManualMarkPresentation({state}).editLink,false,state);
 assert.equal(buildManualMarkPresentation({state:'Skipped',outcomes:[]}).editLink,false,'a bulk or movie mark never reached a tracker');
});
