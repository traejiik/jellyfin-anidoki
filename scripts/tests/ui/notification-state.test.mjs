import test from 'node:test';
import assert from 'node:assert/strict';
import { importConfiguration } from './load-configuration.mjs';
const { buildPresentation, createNotificationState, createVisibleTimer } = await importConfiguration('NotificationStateJs.js');
const { withUndo } = await importConfiguration('OutcomeLinesJs.js');
const outcome = (provider='AniList',extra={}) => ({provider,targetId:'1',targetTitle:'Anime',kind:'Confirmed',progress:3,status:'Watching',statusOnly:false,meaningfulChange:true,...extra});
const event = (extra={}) => ({eventId:'event',operationId:'operation',createdUtc:new Date(1000).toISOString(),sourceTitle:'Anime',sourceEpisode:3,isMovie:false,outcomes:[outcome()],...extra});
// Each entry of each tracker's line: [tracker, entry, result].
const rows = p => p.lines.flatMap(l => l.entries.map(e => [l.tracker, e.entry, e.text]));
test('confirmed episode and completion presentation',()=> {
 const p=buildPresentation(event());
 assert.equal(p.heading,'Logged to AniList'); assert.equal(p.detail,'Episode 3'); assert.equal(p.tone,'success');
 assert.deepEqual(rows(p),[['AniList','','Episode 3 · Watching']],'the tracker has its own column, so the result does not repeat it');
 assert.equal(buildPresentation(event({outcomes:[outcome('AniList',{status:'Completed'})]})).heading,'Completed on AniList');
});
test('Annict status cannot manufacture an episode',()=> {
 const p=buildPresentation(event({outcomes:[outcome('Annict',{statusOnly:true,progress:null})]}));
 assert.equal(p.heading,'Status updated on Annict'); assert.equal(p.detail,'Episode 3','the top says what was watched');
 assert.deepEqual(rows(p),[['Annict','','Watching']]);
});
test('partial and mapped progress name the result and the entry it landed on',()=> {
 const partial=buildPresentation(event({outcomes:[outcome(),outcome('Mal',{kind:'Unconfirmed',meaningfulChange:false,progress:null})]}));
 assert.equal(partial.heading,'Logged','several trackers: the heading does not list them');
 assert.deepEqual(rows(partial),[['AniList','','Episode 3 · Watching'],['MyAnimeList','','Update not confirmed']]);
 assert.match(partial.lines[1].entries[0].note,/won't be retried/); assert.equal(partial.lines[1].tone,'attention');
 const mapped=buildPresentation(event({sourceEpisode:13,outcomes:[outcome('AniList',{progress:1,targetTitle:'Second season'})]}));
 assert.equal(mapped.heading,'Logged to AniList'); assert.equal(mapped.detail,'Episode 13');
 assert.deepEqual(rows(mapped),[['AniList','Second season','Episode 1 · Watching']]);
});
test('no-change alone yields no toast, and a skip beside a success is a line',()=>{
 assert.equal(buildPresentation(event({outcomes:[outcome('Mal',{kind:'NoChange'})]})),null);
 const p=buildPresentation(event({outcomes:[outcome(),outcome('Kitsu',{kind:'Skipped',step:'rewatch-disabled',meaningfulChange:false,progress:null})]}));
 assert.equal(p.heading,'Logged');assert.equal(p.tone,'success');
 assert.deepEqual(rows(p),[['AniList','','Episode 3 · Watching'],['Kitsu','','Completed, and rewatching is off']]);
});
test('the Steel Ball Run sequel walk logs the 2nd - 3rd STAGE entry by name',()=> {
 const sequel='STEEL BALL RUN JoJo\'s Bizarre Adventure 2nd - 3rd STAGE';
 const p=buildPresentation(event({sourceTitle:'JoJo\'s Bizarre Adventure',outcomes:[
  outcome('AniList',{targetId:'b',targetTitle:sequel,progress:2})]}));
 assert.equal(p.heading,'Logged to AniList'); assert.deepEqual(rows(p),[['AniList',sequel,'Episode 2 · Watching']]);
});
test('one tracker that wrote two entries gets one line with both under it',()=>{
 const p=buildPresentation(event({sourceTitle:'Attack on Titan',sourceEpisode:17,outcomes:[
  outcome('AniList',{targetId:'a',targetTitle:'Final Season',progress:16,status:'Completed'}),
  outcome('AniList',{targetId:'b',targetTitle:'Final Season Part 2',progress:1}),
  outcome('Kitsu',{targetId:'k',targetTitle:'The Final Season',progress:17})]}));
 assert.equal(p.lines.length,2);assert.equal(p.heading,'Logged');
 assert.deepEqual(p.lines[0].entries.map(e=>[e.entry,e.text]),[['Final Season','Episode 16 · Completed'],['Final Season Part 2','Episode 1 · Watching']]);
 const failedPart=buildPresentation(event({outcomes:[outcome('AniList',{targetId:'a'}),
  outcome('AniList',{targetId:'b',kind:'Failed',step:'transient',meaningfulChange:false,progress:null})]}));
 assert.equal(failedPart.lines.length,1);assert.equal(failedPart.lines[0].icon,'cross','the line takes its worst entry\'s icon');
});
test('two trackers get one line each, and a repeated result for one entry collapses',()=> {
 const p=buildPresentation(event({outcomes:[outcome(),outcome('Mal'),outcome()]}));
 assert.equal(p.heading,'Logged');
 assert.deepEqual(rows(p),[['MyAnimeList','','Episode 3 · Watching'],['AniList','','Episode 3 · Watching']]);
});
test('titles remain literal text; movies and unknown totals avoid fabricated fractions',()=> {
 const p=buildPresentation(event({sourceTitle:'<img onerror=bad>',isMovie:true}));
 assert.equal(p.title,'<img onerror=bad>');assert.doesNotMatch(p.detail,/of|\//);
});
test('queue caps visible at two, pending at ten, deduplicates and expires',()=> {
 let now=1000;const state=createNotificationState(()=>now);
 for(let i=0;i<20;i++)state.accept(event({eventId:'e'+i,operationId:'o'+i}));
 assert.equal(state.visible.length,2);assert.equal(state.pending.length,10);
 assert.equal(state.accept(event({eventId:'e0',operationId:'o0'})),false);
 state.dismiss(state.visible[0].eventId);assert.equal(state.visible.length,2);
 now+=120001;state.dismiss(state.visible[0].eventId);assert.equal(state.pending.length,0);
});
test('disabled/reset clears queue and dedup, then restarts from returned cursor',()=> {
 const state=createNotificationState(()=>1000);state.receive({enabled:true,cursor:'old:1',reset:false,events:[event()]});
 state.receive({enabled:false,cursor:'old:2',reset:false,events:[event()]});assert.equal(state.visible.length,0);
 state.receive({enabled:true,cursor:'new:1',reset:true,events:[]});assert.equal(state.cursor,'new:1');assert.equal(state.accept(event()),true);
});
test('visible timer pauses independently on hover, focus and hidden time without restarting',()=> {
 let now=0;const timer=createVisibleTimer(()=>now);now=2000;timer.pause('hover');now=4000;timer.pause('focus');timer.resume('hover');now=8000;
 assert.equal(timer.remaining(),4000);timer.resume('focus');now=10000;assert.equal(timer.remaining(),2000);
 timer.pause('hidden');now=30000;assert.equal(timer.remaining(),2000);timer.resume('hidden');now=32000;assert.equal(timer.remaining(),0);
});
test('different confirmed statuses keep a line per provider at identical progress',()=> {
 const p=buildPresentation(event({outcomes:[outcome(),outcome('Mal',{status:'Completed'})]}));
 assert.equal(p.heading,'Logged');
 assert.deepEqual(rows(p),[['AniList','','Episode 3 · Watching'],['MyAnimeList','','Episode 3 · Completed']]);
});
test('Annict translated title is visible and movies never gain episode copy',()=> {
 const mapped=buildPresentation(event({outcomes:[outcome('Annict',{statusOnly:true,progress:null,targetTitle:'Second season'})]}));
 assert.equal(mapped.heading,'Status updated on Annict');assert.deepEqual(rows(mapped),[['Annict','Second season','Watching']]);
 const movie=buildPresentation(event({isMovie:true,sourceEpisode:null,outcomes:[outcome('AniList',{progress:1,status:'Completed'})]}));
 assert.equal(movie.heading,'Completed on AniList');assert.equal(movie.detail,'');assert.deepEqual(rows(movie),[['AniList','','Completed']]);
 assert.doesNotMatch(JSON.stringify(movie),/Episode/);
});
test('summarized aggregates explicitly disclose omitted tracker results',()=> {
 assert.match(buildPresentation(event({summarized:true})).note,/Additional tracker results omitted/);
});
test('raw outcome names and enum provider names never reach the toast',()=> {
 const p=buildPresentation(event({outcomes:[outcome('Mal'),outcome('Kitsu',{kind:'Failed',meaningfulChange:false,progress:null})]}));
 assert.doesNotMatch(JSON.stringify(rows(p)),/\bMal\b|Unconfirmed|NoChange/);
 assert.deepEqual(rows(p)[1],['Kitsu','','Update failed']); assert.equal(p.lines[1].tone,'error'); assert.equal(p.lines[1].icon,'cross');
});

const missed=(provider,kind,step='progress',extra={})=>outcome(provider,{kind,step,meaningfulChange:false,progress:null,status:null,...extra});
const only=(...outcomes)=>buildPresentation(event({attention:true,outcomes}));
test('a toast names the worst result first, and the tracker only when it is the only one',()=>{
 for(const [kind,one,several,tone,icon] of [
  ['Failed','Not updated','Not updated','error','cross'],
  ['Unconfirmed','Not confirmed','Not confirmed','attention','triangle'],
  ['Unresolved','No AniList match','No match','attention','question'],
  ['Skipped','Skipped','Skipped','attention','skip']]){
  const p=only(missed('AniList',kind));
  assert.equal(p.heading,one);assert.equal(p.tone,tone);assert.equal(p.icon,icon);assert.equal(p.detail,'Episode 3');
  assert.equal(only(missed('AniList',kind),missed('Kitsu',kind)).heading,several);
 }
 const mixed=only(missed('Kitsu','Skipped','rewatch-disabled'),missed('AniList','Failed','transient'));
 assert.equal(mixed.heading,'Not updated');assert.equal(mixed.lines.length,2);
});
test('unresolved lines say why',()=>{
 for(const [reason,text] of [['no-cour-covers-episode','No entry covers this episode'],['past-entry-end','No entry covers this episode'],
  ['no-ids','No tracker IDs for this series'],['no-anidb-id','No tracker IDs for this series'],['no-season','Season not recognised'],
  ['sequel-fetch-failed',"Couldn't read the next season"],['no-title-match','No matching entry found'],[undefined,'No matching entry found']])
  assert.equal(rows(only(missed('AniList','Unresolved','resolve',{reason})))[0][2],text);
});
test('failed lines say whether the retry queue took them, not what the step suggests',()=>{
 for(const [step,retrying,note] of [['rate-limited',true,'Will retry automatically.'],['transient',true,'Will retry automatically.'],
  ['transient',false,'Not retried automatically.'],['rate-limited',undefined,'Not retried automatically.'],
  ['unauthorized',true,'Sign in to MyAnimeList again.'],['rejected',false,'Not retried automatically.']])
  assert.equal(only(missed('Mal','Failed',step,{retrying})).lines[0].entries[0].note,note,`${step} ${retrying}`);
});
test("one tracker's failures read alike when its retry covers them all",()=>{
 const p=only(missed('Kitsu','Failed','transient',{targetId:'1',retrying:true}),missed('Kitsu','Failed','rejected',{targetId:'2',targetTitle:'Second season',retrying:true}));
 assert.deepEqual(p.lines[0].entries.map(entry=>entry.note),['Will retry automatically.','Will retry automatically.']);
});
test('a named entry keeps its failure note',()=>{
 const [entry]=only(missed('AniList','Failed','transient',{targetTitle:'Second season',retrying:true})).lines[0].entries;
 assert.equal(entry.entry,'Second season');assert.equal(entry.text,'Update failed');assert.equal(entry.note,'Will retry automatically.');
});
test('the settings link follows the results',()=>{
 assert.equal(only(missed('AniList','Skipped','rewatch-disabled')).settingsLink,true);
 assert.equal(only(missed('AniList','Unresolved','resolve')).settingsLink,true);
 assert.equal(only(missed('AniList','Failed','unauthorized')).settingsLink,true);
 assert.equal(only(missed('AniList','Failed','transient')).settingsLink,false);
 assert.equal(only(outcome(),missed('Kitsu','Skipped','rewatch-disabled')).settingsLink,false);
 assert.equal(only(outcome(),missed('Kitsu','Failed','unauthorized')).settingsLink,true);
});

test('Undo is offered for the writes the server marked undoable, each once, and Edit progress always',()=>{
 const p=buildPresentation(event({outcomes:[outcome('AniList',{undoable:true}),outcome('AniList',{undoable:true}),outcome('Kitsu',{targetId:'2'}),
  missed('Mal','Skipped','rewatch-disabled',{undoable:true})]}));
 assert.deepEqual(p.undoTargets,[{provider:'AniList',targetId:'1'}],'only confirmed writes, never a skip');
 assert.equal(p.editLink,true);
 assert.deepEqual(only(missed('AniList','Skipped','rewatch-disabled')).undoTargets,[]);
});
const restored=new Map([['AniList:1',{status:'Watching',progress:2}],['Kitsu:2',{status:'Watching',progress:2}]]);
const undone=(outcomes,results,userPages=true)=>withUndo(buildPresentation(event({outcomes})),outcomes,'Anime',{results:new Map(results),restored},{userPages});
test('after Undo every undone line says so and the heading follows',()=>{
 const one=undone([outcome('AniList',{undoable:true})],[['AniList:1','Saved']]);
 assert.equal(one.heading,'Undone update to AniList');assert.equal(one.tone,'neutral');assert.equal(one.icon,'undo');
 assert.deepEqual(one.lines[0].entries[0],{key:'AniList:1',entry:'',text:'Undone · Episode 2',note:'Jellyfin still shows it watched.'});
 assert.deepEqual(one.undoTargets,[],'an undone toast offers no second undo');
 const both=undone([outcome('AniList',{undoable:true}),outcome('Kitsu',{targetId:'2',undoable:true})],[['AniList:1','Saved'],['Kitsu:2','Saved']]);
 assert.equal(both.heading,'Undone');
});
test('a line changed on the tracker since says so, and the heading says the undo was partial',()=>{
 const p=undone([outcome('AniList',{undoable:true}),outcome('Kitsu',{targetId:'2',undoable:true})],[['AniList:1','Saved'],['Kitsu:2','Stale']]);
 assert.equal(p.heading,'Partially undone');
 assert.deepEqual(rows(p)[1],['Kitsu','','Not undone']);assert.equal(p.lines[1].entries[0].note,'Changed on Kitsu since.');assert.equal(p.lines[1].icon,'triangle');
 const none=undone([outcome('AniList',{undoable:true})],[['AniList:1','Stale']]);
 assert.equal(none.heading,'Logged to AniList','nothing undone keeps the heading');
});
test('an undo that could not run says where to change it',()=>{
 const pages=undone([outcome('AniList',{undoable:true})],[['AniList:1','Refused']]);
 assert.deepEqual([rows(pages)[0][2],pages.lines[0].entries[0].note],["Couldn't undo",'Edit progress to change it.']);
 const noPages=undone([outcome('AniList',{undoable:true})],[['AniList:1','Failed']],false);
 assert.equal(noPages.lines[0].entries[0].note,'Change it on AniList.');
 assert.equal(undone([outcome('AniList',{undoable:true})],[['AniList:1','Unconfirmed']]).lines[0].entries[0].text,'Undo not confirmed');
});
test('a restored status-only or zero-progress entry says Undone alone',()=>{
 const annict=[outcome('Annict',{statusOnly:true,progress:null,undoable:true})];
 assert.equal(withUndo(buildPresentation(event({outcomes:annict})),annict,'Anime',{results:new Map([['Annict:1','Saved']]),restored:new Map([['Annict:1',{status:'PlanToWatch',progress:0}]])}).lines[0].entries[0].text,'Undone');
});
