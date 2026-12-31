// Run only on a fresh disposable Plains city with one local host and one client.
// TestPipe must be enabled individually on loopback ports 47781 and 47782.
'use strict'
const net=require('node:net')
const {setTimeout:sleep}=require('node:timers/promises')
const assert=require('node:assert/strict')
const call=(port,cmd)=>new Promise((resolve,reject)=>{
  const s=net.createConnection({host:'127.0.0.1',port},()=>s.write(cmd+'\n'))
  let data=''
  s.setTimeout(33000,()=>s.destroy(Error('timeout '+cmd)))
  s.on('error',reject);s.on('end',()=>{if(!data.includes('\n'))reject(Error('EOF '+cmd))})
  s.setEncoding('utf8')
  s.on('data',d=>{data+=d;if(data.includes('\n')){s.end();try{resolve(JSON.parse(data.trim()))}catch(e){reject(Error(data.slice(0,200)))}}})
})
const h=x=>call(47781,x), c=x=>call(47782,x), both=x=>Promise.all([h(x),c(x)])
const out=x=>console.log(JSON.stringify(x))
async function edit(w,cmd) {
 for(let i=0;i<200;i++){
  const r=await w(cmd)
  if(r.error==='busy'){await sleep(30);continue}
  if(!r.ok)throw Error(cmd+' '+JSON.stringify(r))
  return r
 }
 throw Error('busy '+cmd)
}
async function settle(ms=45000) {
 let idle=0
 const end=Date.now()+ms
 while(Date.now()<end) {
   const [s,r]=await both('sync_status')
   if (s.ok && r.ok && !s.busy && !r.busy && !r.incoming && !r.outbox && !s.incoming && s.revision===r.received && !r.hasGap) {
      if(++idle>=3) return [s,r]
   } else idle=0
   await sleep(140)
 }
 throw Error('settle timeout '+JSON.stringify(await both('sync_status')))
}
async function verify(label) {
 const [s,r]=await settle()
 const [a,b]=await both('checksum')
 out({label,revision:s.revision,received:r.received,applied:r.applied,failed:r.failedRevision,reason:r.failure,counts:[a.registered,b.registered],roads:[a.roadEdges,b.roadEdges],trees:[a.trees,b.trees],hash:[a.hash,b.hash]})
 assert.equal(s.revision,r.applied); assert.ok(a.ok&&b.ok)
 assert.equal(a.registered,b.registered)
 assert.equal(a.hash,b.hash)
 return s.revision
}
async function trees(){
 const places=async (w,z,count)=>{for(let i=0;i<count;i++)await edit(w,'place_tree '+(-755+i*10)+' '+z)}
const end=async(label,expected)=>{let r=await verify(label); assert.equal(r,expected)}
let r=await verify('before')
await places(c,80,24);await end('24 client',r+=24)
await places(h,100,24);await end('24 host',r+=24)
await Promise.all([places(c,120,24),places(h,140,24)]);await end('48 simultaneous',r+=48)
const list=async w=>(await w('nearby -640 110 150 tree')).items.filter(k=>[80,100,120,140].includes(k.z)&&k.x>=-755&&k.x<=-525)
const [a,b]=await Promise.all([list(h),list(c)]);assert.equal(a.length,96);assert.deepEqual(a,b);out('IDs identical')
const remove=async(w,z)=>{for(const t of a.filter(x=>x.z===z))await edit(w,'bulldoze_net '+t.netId)}
await remove(c,100);await end('client removes 24 host trees',r+=24)
await remove(h,80);await end('host removes 24 client trees',r+=24)
await Promise.all([remove(c,140),remove(h,120)]);await end('48 simultaneous removals',r+=48)
assert.equal((await list(h)).length,0);assert.equal((await list(c)).length,0);out('all removed')
}
async function mixed(){
 const add=async(w,z)=>{for(let i=0;i<32;i++)await edit(w,'place_tree '+(-795+i*10)+' '+z)}
const list=async(w,z)=>(await w('nearby -640 '+z+' 175 tree')).items.filter(k=>k.z===z&&k.x>=-795&&k.x<=-485)
const del=async(w,z)=>{const a=await list(w,z);assert.equal(a.length,32);for(const t of a)await edit(w,'bulldoze_net '+t.netId)}
out(await h('speed 1'));let r=await verify('unpaused');
await add(h,190);assert.equal(await verify('32 host'),r+=32)
for(let i=0;i<5;i++){const w=i%2?h:c, u=i%2?c:h;await Promise.all([del(w,190+12*i),add(u,202+12*i)]);assert.equal(await verify('32 add + 32 delete '+i),r+=64)}
await del(h,250);assert.equal(await verify('last 32'),r+=32)
out(await h('speed 0'))
}
async function roads(){
 out(await h('place_road -710 -100 -630 -100'));await verify('host segment')
out(await c('place_road -610 -140 -530 -140'));await verify('client segment')

 const list=(await h('nearby -626 -100 180 road')).items;out(list.slice(0,4));const id=list[0].netId;assert.ok(id)
const base=await verify('race baseline')
out(await both('bulldoze_net '+id));assert.equal(await verify('both removed same road'),base+1)
out(await both('bulldoze_net '+id));assert.equal(await verify('late double click'),base+1)
}
async function crossings(){
 let base=await verify('road start')
const places=async (w,x,count)=>{for(let i=0;i<count;i++)await edit(w,'place_road '+x+' '+(-380+i*32)+' '+(x+64)+' '+(-380+i*32))}
await Promise.all([places(c,-770,7),places(h,-550,7)]);assert.equal(await verify('14 rapid roads'),base+=14)
const list=async w=>(await w('nearby -622 -290 210 road')).items.filter(k=>Math.abs(k.z+380)<=193&&k.z<=-188&&k.x>=-775&&k.x<=-480)
const [a,b]=await Promise.all([list(h),list(c)]);assert.equal(a.length,14);assert.deepEqual(a,b);out('road IDs identical')
const remove=async(w,left)=>{for(const t of a.filter(x=>(x.x<-620)===left))await edit(w,'bulldoze_net '+t.netId)}
await Promise.all([remove(c,false),remove(h,true)]);assert.equal(await verify('14 simultaneous road removals'),base+=14)
assert.equal((await list(h)).length,0);assert.equal((await list(c)).length,0);out('all removed')
}
async function networks() {
 const types = ['Small Water Pipe', 'Small Sewage Pipe', 'Combined Small Pipe', 'Low-voltage Ground Cable',
    'Double Train Track', 'Double Tram Track', 'Concrete Pathway Small', 'Alley']
 const names = (await h('test_networks')).names
 for (const type of types) assert.ok(names.includes(type), 'Missing prefab ' + type)
 let revision = await verify('network baseline')
 for (const [i,type] of types.entries()) {
   const z = -410 + 32*i
   const before = (await h('recent_edges')).edges
   const placed = await edit(c, 'place_road -760 '+z+' -680 '+z+' '+type)
   assert.equal(placed.prefab,type)
   assert.equal(await verify('client places '+type),++revision)
   const edges = await both('recent_edges')
   const ids = edges.map(x=>x.edges.filter(id=>!before.includes(id)))
   assert.equal(ids[0].length,1)
   assert.deepEqual(ids[0],ids[1])
   const id = ids[0][0]
   const details = await both('inspect_net '+id)
   assert.equal(details[0].items.length,1)
   assert.deepEqual(details[0].items[0].curve,details[1].items[0].curve)
   assert.equal(details[0].items[0].key,details[1].items[0].key)
   await edit(c, 'bulldoze_net '+id)
   assert.equal(await verify('client removes '+type),++revision)
   for (const result of await both('inspect_net '+id)) assert.equal(result.items.length,0)
 }
}
async function areas() {
 let revision = await verify('areas baseline')
 for(const kind of ['district','park']) {
   const before = (await h('test_areas')).items
   await edit(c,'place_area '+kind+' -670 -50')
   assert.equal(await verify('client creates '+kind),++revision)
   const fresh = (await both('test_areas')).map(x=>x.items.filter(a=>!before.some(b=>a.id===b.id)))
   assert.equal(fresh[0].length,1)
   assert.deepEqual(fresh[0],fresh[1])
   const area=fresh[0][0]
   assert.equal(area.kind,kind)
   assert.ok(area.nodes>=4 && area.id)
   await edit(c,'remove_area '+area.id)
   assert.equal(await verify('client removes '+kind),++revision)
   for(const x of await both('test_areas')) assert.ok(!x.items.some(a=>a.id===area.id))
 }
}
// Only available in an explicit CS2M_TEST_FAULTS build with CS2M_TEST_DISPOSABLE=1.
async function until(label, check, limit = 30000) {
   const start = Date.now()
   while (Date.now() - start < limit) {
     if (await check()) return Date.now() - start
     await sleep(80)
   }
   throw Error('timeout '+label)
}
async function checkSession() {
 const initial = await both('test_chat')
 assert.ok(initial.every(x=>x.ok), 'Requires disposable test profiles')
 for (const sender of [h,c]) {
   const before = await both('test_chat')
   await edit(sender,'chat CS2M-test')
   await until('chat delivery',async()=> (await both('test_chat')).every((x,i)=>
     x.id===before[i].id+1 && x.probe && x.fromHost===(sender===h)),5000)
 }
 for (const [sender,speed] of [[h,2],[c,1],[h,0]]) {
   await edit(sender,'speed '+speed)
   await until('speed '+speed,async()=> (await both('test_speed')).every(x=>x.speed===speed),5000)
 }
 const tail = (await c('test_chat')).id
 out({chatTail:tail,speeds:[2,1,0]})
 return tail
}
async function recovery() {
 const start = await verify('fault baseline')
 const trees = async () => (await both('nearby -635 70 12 tree')).map(p=>p.items.map(t=>[t.netId,t.x]))
 assert.deepEqual(await trees(),[[],[]])
 const skip = await c('test_skip')
 assert.equal(skip.skip,start+1)
 const began=Date.now()
 await edit(h,'place_tree -645 70')
 await edit(h,'place_tree -625 70')
 await until('replay', async ()=>(await c('sync_status')).applied===start+2)
 out({skipped:skip.skip,recoveredMs:Date.now()-began})
 await verify('replayed edits')
 const ids=await trees()
 assert.equal(ids[0].length,2)
 assert.deepEqual(ids[0],ids[1])
 const swap=await c('test_swap_trees '+ids[0].map(t=>t[0]).join(' '))
 assert.ok(swap.ok)
 const wrong=await trees()
 assert.notDeepEqual(wrong[0],wrong[1])
 out({swapped:wrong,hash:(await both('checksum')).map(r=>r.hash)})
 const repaired=await until('background ID repair',async()=>{
   const [host,client]=await trees()
   return JSON.stringify(host)===JSON.stringify(client)
 })
 assert.deepEqual(await trees(),ids)
 out({repairedMs:repaired})
 await verify('repaired bindings')
}
// Panel commands are not counted in the construction revision. Poll reads only,
// never resend a write or run the simulation to initialize tax limits.
async function checkTax(expected) {
 const deadline=Date.now()+5000
 let tax
 do {
   tax=await both('test_tax')
   if(tax.every(t=>t.ok && t.rate===expected)) return tax
   await sleep(75)
 } while(Date.now()<deadline)
 throw Error('expected tax '+expected+' on both peers, got '+JSON.stringify(tax))
}
async function reconnect(interrupt) {
 const old = await c('status')
 const start = Date.now()
 const initial = await edit(h,'test_tax')
 const rate = initial.rate===14 ? 12 : 14
 assert.ok((await c('test_timeout')).ok)
 let last='',changed=false
 while (Date.now()-start < 90000) {
   const p=await c('status')
   if (p.status!==last) {
     last=p.status
     out({state:last,elapsed:Date.now()-start})
   }
   if (!changed && p.status==='LOADING_MAP') {
     if (interrupt) assert.ok((await c('test_timeout')).ok)
     else {
       assert.equal((await h('test_tax '+rate)).rate,rate)
       await edit(h,'place_tree -655 90')
     }
     changed=true
   }
   if (p.status==='PLAYING' && p.playerId!==old.playerId && p.joinedCount===2) {
     assert.ok(changed,'load stage not observed')
     await verify('reconnected')
     const tax=await checkTax(interrupt ? initial.rate : rate)
     out({interrupt,tax})
     if (!interrupt) {
       const next=rate===14 ? 12 : 14
       assert.equal((await edit(c,'test_tax '+next)).rate,next)
       out({fromClient:await checkTax(next)})
       assert.equal((await edit(h,'test_tax '+rate)).rate,rate)
       out({fromHost:await checkTax(rate)})
       const [a,b]=await both('nearby -655 90 2 tree')
       assert.equal(a.count,1)
       assert.deepEqual(a,b)
     }
     return
   }
   await sleep(75)
 }
 throw Error('reconnect timeout')
}
async function main(){
 assert.ok(process.argv.includes('--disposable-city'), 'Only use a disposable city')
 const [host,client]=await both('status')
 assert.equal(host.role,'SERVER')
 assert.equal(client.role,'CLIENT')
 for(const p of [host,client]){
  assert.equal(p.status,'PLAYING')
  assert.equal(p.joinedCount,2)
  assert.equal(p.gameMode,'Game')
 }
 const tile=await h('find_tile')
 assert.ok(Math.abs(tile.x+623)<2&&Math.abs(tile.z)<2,'Expected a new Plains test city')
 if (['--networks','--areas','--recovery','--reconnect','--interrupted-load','--session'].some(flag=>process.argv.includes(flag))) {
   assert.equal(host.username,'TestServer')
   assert.equal(client.username,'TestClient')
   await h('speed 0')
   const tail=process.argv.includes('--session') ? await checkSession() : null
   if (process.argv.includes('--networks')) await networks()
   if (process.argv.includes('--areas')) await areas()
   if (process.argv.includes('--recovery')) await recovery()
   if (process.argv.includes('--reconnect')) await reconnect(false)
   if (process.argv.includes('--interrupted-load')) await reconnect(true)
   if (tail!==null) {
     const chat=await c('test_chat')
     assert.ok(chat.ok && chat.id>=tail && chat.count>=Math.min(tail,200),'Chat history lost on reconnect')
     assert.ok((await both('test_speed')).every(x=>x.speed===0),'Paused city resumed on join')
     out({afterSession:chat,paused:true})
   }
   return
 }
 const baseline=await verify('test city')
 if (process.argv.includes('--after-recovery')) {
   assert.equal(host.username,'TestServer')
   assert.equal(client.username,'TestClient')
   assert.equal(baseline,3,'Expected just the three recovery edits')
 } else assert.equal(baseline,0)
 out(await h('speed 0'))
 await roads()
 await crossings()
 await trees()
 await mixed()
 assert.equal(await verify('done'),baseline+607)
}
main().catch(err=>{console.error(err);process.exitCode=1})
