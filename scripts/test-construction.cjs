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
 assert.equal(await verify('fresh test city'),0)
 const tile=await h('find_tile')
 assert.ok(Math.abs(tile.x+623)<2&&Math.abs(tile.z)<2,'Expected a new Plains test city')
 out(await h('speed 0'))
 await roads()
 await crossings()
 await trees()
 await mixed()
 assert.equal(await verify('done'),607)
}
main().catch(err=>{console.error(err);process.exitCode=1})
