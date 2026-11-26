namespace DLE.Dispatch
{
    /// <summary>
    /// The board served at / by DleHttpServer: the railway map in a plain Windows 95
    /// window. One self-contained page with inline styles and script and no external
    /// assets, so it works offline. It reads the track map, switch, traffic, signal and
    /// state feeds, and its one control is throwing a switch (POST
    /// /api/v1/junctions/{index}/throw). Everything else on the API stays reachable for
    /// other tools; the page just doesn't show it.
    /// </summary>
    internal static class BoardPage
    {
        public const string Html = @"
<!doctype html><html lang='en'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'>
<link rel='icon' type='image/png' href='data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAACeUlEQVR4AexWS2gUQRB907NJ1CVKzGIk4MEPIioeRFjMQQQxN6MQryLqxYBEEHLwJHrxIAiKEC8qfsCLguYiCIJ4UBZEMBgRES9eVGIUwWCSmWm7alNL92yHLLibWUiWfV3dU1Vdb6qrZkZ1re3WWUIh498SAScD5/aF+HCmxcHo6RZc7QvRuSLgw1rZBjw+kmObW4dzfC09rO8I8HKgbJPej9a2n0MgvRGtW0Ogd5PCzf4QBUNCGR4E0tUDXgJ/pjWGSwkuvYjx7pvmOJsLAQ5tM9F5VftQ+qJx8Xni4HoprmzgJTBl9CPvE9x4nWDoSYwfkxqBiV1cZ4aKa22TzxMat9/EDoiUeHsJiJLkTxN8YpJmQK6euS9vCTUrMxMNJ7BhdYCjO0PGflPM6UNsOAGqm7N7FQiDPQqrlrnJbjgBO1yiAYJ9reEE7r9NsOXyDOPg3Qi/p+zwWARF6N5v9WreI+huD1DIB+wZpQ+Qr/7f4CXQZp7/fVsVTuxSuNAbomM5oE0B2U8wCrsmD24vaTOS1GqkE9htSHoCdYbovQTyrQEGigpDe0Js7yrf/cdxjUdjhoV4GrmxM+D2ohYTUKu1mzemUfOfgolO5MmiuUPWYv4inDbvhaefEhx/GGPcPJZn/eomnAycfxZzu0jbkNxxZQaDIzG/kCjqr7/AgTtRlR3ZEkg3+lWjZ3hum2MPItqK4RDgKws8NAcB+kzKApTs5sjA2HeNLFDJQP+9CFmgQoAmglO7FX9yS03QWnS2FL1IWydz8hU9SVqLTmRz1ICwyUJ6M2AX5FykbBua12Lns6kicO1V4hQkrX2O6aL12ZCvbUfrtN0/AAAA//89h+LdAAAABklEQVQDAI+K4FDa7/FNAAAAAElFTkSuQmCC'>
<title>DLE Dispatch</title>
<style>
*{box-sizing:border-box}
html,body{height:100%;margin:0}
body{background:#008080;color:#000;overflow:hidden;
 font:11px 'MS Sans Serif','Microsoft Sans Serif',Tahoma,Arial,sans-serif}
.win,.dlg{background:#c0c0c0;padding:3px;border:2px solid;border-color:#dfdfdf #000 #000 #dfdfdf;
 box-shadow:inset 1px 1px #fff,inset -1px -1px #808080}
.win{position:absolute;inset:4px;display:flex;flex-direction:column}
.title{background:#000080;color:#fff;font-weight:bold;padding:0 4px;height:20px;display:flex;align-items:center;gap:6px}
.title .sp{flex:1}
.title .ver{font-weight:normal}
.tb{display:flex;gap:4px;padding:4px 2px;align-items:center;flex-wrap:wrap}
button{font:inherit;color:#000;background:#c0c0c0;padding:3px 10px;min-width:72px;cursor:pointer;
 border:2px solid;border-color:#fff #000 #000 #fff;box-shadow:inset -1px -1px #808080,inset 1px 1px #dfdfdf}
button:active{border-color:#000 #fff #fff #000;box-shadow:inset 1px 1px #808080}
button:focus-visible{outline:1px dotted #000;outline-offset:-5px}
label{display:flex;align-items:center;gap:3px;padding:0 4px;cursor:pointer}
input[type=checkbox]{margin:0}
.sep{width:2px;height:22px;border-left:1px solid #808080;border-right:1px solid #fff;margin:0 3px}
.well{flex:1;position:relative;background:#fff;overflow:hidden;
 border:2px solid;border-color:#808080 #fff #fff #808080;box-shadow:inset 1px 1px #000}
canvas{position:absolute;inset:0;width:100%;height:100%;display:block;cursor:grab}
canvas.drag{cursor:grabbing}
canvas.hot{cursor:pointer}
.status{display:flex;gap:2px;padding-top:3px}
.pane{border:1px solid;border-color:#808080 #fff #fff #808080;padding:2px 6px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.pane.main{flex:1}
.dlg{position:absolute;left:50%;top:40%;transform:translate(-50%,-50%);min-width:300px;max-width:460px}
.dlg .body{padding:14px 12px 16px;display:flex;gap:14px;align-items:flex-start;white-space:pre-line;line-height:1.5}
.dlg svg{flex:none}
.dlg .btns{display:flex;justify-content:center;padding:0 0 8px}
[hidden]{display:none!important}
</style></head><body>
<div class='win'>
 <div class='title'><span>DLE Dispatch - Railway</span><span class='sp'></span><span class='ver' id='ver'></span></div>
 <div class='tb'>
  <button id='zin' title='Zoom in (+)'>Zoom In</button>
  <button id='zout' title='Zoom out (-)'>Zoom Out</button>
  <button id='fit' title='Show the whole railway (0)'>Whole Map</button>
  <span class='sep'></span>
  <label><input type='checkbox' id='oSig' checked> Signals</label>
  <label><input type='checkbox' id='oCars' checked> Trains</label>
  <label><input type='checkbox' id='oLbl' checked> Station names</label>
 </div>
 <div class='well'><canvas id='map' role='img' aria-label='Railway map. Drag to move, scroll to zoom, click a switch to throw it.'></canvas></div>
 <div class='status'>
  <div class='pane main' id='msg' aria-live='polite'>Loading the railway...</div>
  <div class='pane' id='sw'>Switches: 0</div>
  <div class='pane' id='sg'>Signals: 0</div>
  <div class='pane' id='clock'>--:--</div>
 </div>
</div>
<div class='dlg' id='dlg' hidden role='alertdialog' aria-modal='true' aria-labelledby='dlgT' aria-describedby='dlgM'>
 <div class='title'><span id='dlgT'>DLE Dispatch</span></div>
 <div class='body'><svg width='32' height='32' viewBox='0 0 32 32' aria-hidden='true'><circle cx='16' cy='16' r='14' fill='#ff0000' stroke='#000'/><path d='M10 10l12 12M22 10L10 22' stroke='#fff' stroke-width='3'/></svg><div id='dlgM'></div></div>
 <div class='btns'><button id='dlgOk'>OK</button></div>
</div>
<script>
const $=id=>document.getElementById(id);
const cv=$('map'),cx=cv.getContext('2d');
// Windows 95 palette only.
const SIGC={stop:'#ff0000',caution:'#ffff00',clear:'#00ff00',off:'#808080'};
const SHOW_SW=0.25;      // pixels per metre before switches are drawn and clickable
const LEG_M=40;          // metres of each switch leg drawn to show where it points
let MAP=null,JN=new Map(),OCC=new Set(),CARS=[],SIG=[],SIGOK=false,ST=null;
let view={x:0,z:0,s:0.05},W=0,H=0,hot=null,down=null,moved=false,fitted=false,offline=false,loading=false;

async function api(u,m){
 const send=()=>{const h={},k=localStorage.getItem('dleKey');if(k)h['X-DLE-Key']=k;return fetch(u,{method:m||'GET',headers:h})};
 const used=localStorage.getItem('dleKey');
 let r=await send();
 if(r.status===401){
  if(localStorage.getItem('dleKey')===used){
   localStorage.removeItem('dleKey');
   const p=prompt('Board password');
   if(!p)return r;
   localStorage.setItem('dleKey',p)}
  r=await send()}
 return r}
async function jget(u){const r=await api(u);if(!r.ok)throw new Error('HTTP '+r.status);return r.json()}

function setMsg(t){$('msg').textContent=t}
function dialog(text){$('dlgM').textContent=text;$('dlg').hidden=false;$('dlgOk').focus()}
$('dlgOk').onclick=()=>{$('dlg').hidden=true;cv.focus()};

// world x right, world z up
function sx(x){return W/2+(x-view.x)*view.s}
function sy(z){return H/2-(z-view.z)*view.s}
function wx(px){return view.x+(px-W/2)/view.s}
function wz(py){return view.z-(py-H/2)/view.s}

function prepare(m){
 for(const l of m.lines){
  let a=Infinity,b=-Infinity,c=Infinity,d=-Infinity;const p=l.pts;
  for(let i=0;i<p.length;i+=2){a=Math.min(a,p[i]);b=Math.max(b,p[i]);c=Math.min(c,p[i+1]);d=Math.max(d,p[i+1])}
  l.bb=[a,b,c,d]}
 for(const j of m.junctions)for(const g of j.legs){
  const p=g.pts,out=[p[0],p[1]];let run=0;
  for(let i=2;i<p.length;i+=2){
   const dx=p[i]-p[i-2],dz=p[i+1]-p[i-1],seg=Math.hypot(dx,dz);
   if(run+seg>=LEG_M){const f=(LEG_M-run)/seg;out.push(p[i-2]+dx*f,p[i-1]+dz*f);break}
   run+=seg;out.push(p[i],p[i+1])}
  g.short=out}
 return m}

function fit(){
 if(!MAP)return;const b=MAP.bounds;
 view.x=(b.minX+b.maxX)/2;view.z=(b.minZ+b.maxZ)/2;
 view.s=0.94*Math.min(W/Math.max(1,b.maxX-b.minX),H/Math.max(1,b.maxZ-b.minZ));draw()}
function zoomAt(px,py,f){
 const x=wx(px),z=wz(py);
 view.s=Math.min(12,Math.max(0.005,view.s*f));
 view.x=x-(px-W/2)/view.s;view.z=z+(py-H/2)/view.s;draw()}

function poly(p,n){cx.moveTo(sx(p[0]),sy(p[1]));for(let i=2;i<(n||p.length);i+=2)cx.lineTo(sx(p[i]),sy(p[i+1]))}
function onScreen(bb){return !(sx(bb[1])<-20||sx(bb[0])>W+20||sy(bb[2])<-20||sy(bb[3])>H+20)}

function draw(){
 cx.fillStyle='#fff';cx.fillRect(0,0,W,H);
 if(!MAP)return;
 cx.lineCap='round';cx.lineJoin='round';
 for(const busy of [false,true]){
  cx.strokeStyle=busy?'#ff0000':'#000';cx.lineWidth=busy?2.5:1.25;cx.beginPath();
  for(const l of MAP.lines)if(OCC.has(l.id)===busy&&onScreen(l.bb))poly(l.pts);
  cx.stroke()}
 const near=view.s>=SHOW_SW;
 if(near){
  for(const j of MAP.junctions){
   const live=JN.get(j.index);if(!live)continue;
   const X=sx(j.x),Y=sy(j.z);if(X<-60||X>W+60||Y<-60||Y>H+60)continue;
   for(const g of j.legs){
    if(g.branch<0)continue;
    cx.beginPath();poly(g.short);
    if(g.branch===live.branch){cx.strokeStyle='#000';cx.lineWidth=3.5}else{cx.strokeStyle='#c0c0c0';cx.lineWidth=2.5}
    cx.stroke()}}}
 if($('oCars').checked){
  for(const c of CARS){
   const X=sx(c.x),Y=sy(c.z);if(X<-30||X>W+30||Y<-30||Y>H+30)continue;
   const L=Math.max(4,c.len*view.s),T=Math.max(3,3*view.s);
   cx.save();cx.translate(X,Y);cx.rotate(Math.atan2(-c.dz,c.dx));
   cx.fillStyle=c.loco?'#800000':'#000080';cx.fillRect(-L/2,-T/2,L,T);cx.restore()}}
 if(near)for(const j of MAP.junctions){
  const X=sx(j.x),Y=sy(j.z);if(X<-10||X>W+10||Y<-10||Y>H+10)continue;
  cx.fillStyle=hot===j?'#000080':'#fff';cx.strokeStyle='#000';cx.lineWidth=1;
  cx.fillRect(X-3.5,Y-3.5,7,7);cx.strokeRect(X-3.5,Y-3.5,7,7)}
 if(SIGOK&&$('oSig').checked&&view.s>=0.1)for(const s of SIG){
  const X=sx(s.x),Y=sy(s.z);if(X<-10||X>W+10||Y<-10||Y>H+10)continue;
  cx.beginPath();cx.arc(X,Y,3.5,0,7);cx.fillStyle=SIGC[s.state]||'#808080';cx.fill();
  cx.strokeStyle='#000';cx.lineWidth=1;cx.stroke()}
 if($('oLbl').checked){
  cx.font='bold 11px Tahoma,Arial,sans-serif';cx.textAlign='center';cx.textBaseline='middle';
  for(const s of MAP.stations){
   const X=sx(s.x),Y=sy(s.z);if(X<-40||X>W+40||Y<-20||Y>H+20)continue;
   cx.lineWidth=3;cx.strokeStyle='#fff';cx.strokeText(s.id,X,Y);cx.fillStyle='#000080';cx.fillText(s.id,X,Y)}}}

function pick(px,py){
 if(!MAP||view.s<SHOW_SW)return null;
 let best=null,bd=9;
 for(const j of MAP.junctions){const d=Math.hypot(sx(j.x)-px,sy(j.z)-py);if(d<bd){bd=d;best=j}}
 return best}
function describe(j){
 const live=JN.get(j.index);
 return live?`${j.id}: set to branch ${live.branch+1} of ${live.branches}. Click to throw it.`:j.id}

async function throwSwitch(j){
 if(ST&&ST.switches===false){dialog('Throwing switches is turned off.\nTurn on Board switches in the mod settings.');return}
 let r,d={};
 try{r=await api('/api/v1/junctions/'+j.index+'/throw','POST');d=await r.json().catch(()=>({}))}
 catch(e){dialog('No connection to the game.');return}
 if(!r.ok){dialog(`Couldn't throw ${j.id}.\n${d.error||'The game answered '+r.status+'.'}`);return}
 JN.set(d.index,d);setMsg(`${d.id} is set to branch ${d.branch+1} of ${d.branches}.`);draw()}

cv.tabIndex=0;
cv.addEventListener('pointerdown',e=>{down={x:e.offsetX,y:e.offsetY,vx:view.x,vz:view.z};moved=false;cv.setPointerCapture(e.pointerId)});
cv.addEventListener('pointermove',e=>{
 if(down){
  if(Math.hypot(e.offsetX-down.x,e.offsetY-down.y)>4){moved=true;cv.classList.add('drag')}
  if(moved){view.x=down.vx-(e.offsetX-down.x)/view.s;view.z=down.vz+(e.offsetY-down.y)/view.s;draw()}
  return}
 const j=pick(e.offsetX,e.offsetY);
 if(j!==hot){hot=j;cv.classList.toggle('hot',!!j);setMsg(j?describe(j):(view.s<SHOW_SW?'Zoom in to see and throw switches.':'Ready'));draw()}});
cv.addEventListener('pointerup',e=>{
 const click=down&&!moved;down=null;cv.classList.remove('drag');
 if(click){const j=pick(e.offsetX,e.offsetY);if(j)throwSwitch(j)}});
cv.addEventListener('wheel',e=>{e.preventDefault();zoomAt(e.offsetX,e.offsetY,Math.exp(-e.deltaY*0.0015))},{passive:false});
$('zin').onclick=()=>zoomAt(W/2,H/2,1.6);
$('zout').onclick=()=>zoomAt(W/2,H/2,1/1.6);
$('fit').onclick=fit;
for(const id of ['oSig','oCars','oLbl'])$(id).onchange=draw;
document.addEventListener('keydown',e=>{
 if(!$('dlg').hidden){if(e.key==='Enter'||e.key==='Escape'){e.preventDefault();$('dlgOk').click()}return}
 if(e.target.tagName==='INPUT')return;
 if(e.key==='+'||e.key==='=')zoomAt(W/2,H/2,1.6);
 else if(e.key==='-')zoomAt(W/2,H/2,1/1.6);
 else if(e.key==='0')fit()});

function resize(){
 const dpr=window.devicePixelRatio||1;W=cv.clientWidth;H=cv.clientHeight;
 cv.width=Math.round(W*dpr);cv.height=Math.round(H*dpr);cx.setTransform(dpr,0,0,dpr,0,0);
 if(MAP&&!fitted){fitted=true;fit()}else draw()}
window.addEventListener('resize',resize);

async function loadMap(){
 if(loading)return;loading=true;
 try{
  const m=await jget('/api/v1/trackmap');
  if(!m.lines||!m.lines.length){MAP=null;draw();setMsg('Waiting for a world to load...');setTimeout(loadMap,4000);return}
  MAP=prepare(m);
  if(!fitted&&W>0){fitted=true;fit()}else draw();
  setMsg('Ready');
  if(m.partial)setTimeout(loadMap,8000)}
 catch(e){setMsg('No connection to the game. Retrying...');setTimeout(loadMap,5000)}
 finally{loading=false}}

async function poll(){
 try{
  const [j,t,s]=await Promise.all([jget('/api/v1/junctions'),jget('/api/v1/traffic'),jget('/api/v1/signals')]);
  JN=new Map(j.junctions.map(r=>[r.index,r]));
  if(MAP&&j.epoch!==MAP.epoch)loadMap();
  OCC=new Set(t.occupied||[]);CARS=[];for(const c of t.consists||[])CARS.push(...c.cars);
  SIGOK=!!s.available;SIG=s.signals||[];
  $('sw').textContent='Switches: '+JN.size;
  $('sg').textContent=SIGOK?'Signals: '+SIG.length:'Signals: DV Signals not installed';
  if(offline){offline=false;setMsg('Ready')}
  draw()}
 catch(e){offline=true;setMsg('No connection to the game. Retrying...')}}
async function pollState(){
 try{ST=await jget('/api/v1/state');$('clock').textContent=ST.gameTime||'--:--';$('ver').textContent=ST.modVersion?'v'+ST.modVersion:''}
 catch(e){}}

resize();loadMap();poll();pollState();
setInterval(poll,2000);setInterval(pollState,5000);
</script></body></html>
";
    }
}
