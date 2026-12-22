namespace RustBuild;

// Remote Control web pages (RemoteControl.cs serves them): the login page and the viewer (the editor picture, mouse and
// keyboard, and a touch layer on phones / tablets: tap, long press = right click, drag, pinch, two-finger look, Look / Fly
// joystick, Shift / Ctrl / Alt, phone keyboard). Self-contained: no files, fonts or scripts from anywhere else.
public partial class Main
{
    const string RcCss = """
:root{--bg:#15171c;--panel:#1d2026;--panel2:#262a32;--border:#45546e;--text:#e6e9ee;--dim:#9aa3b0;--accent:#8fd1ff;--hot:#ffd973;--ok:#8cff99;--bad:#ff9a80}
*{box-sizing:border-box}
html,body{margin:0;height:100%;background:var(--bg);color:var(--text);font:14px/1.35 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;-webkit-tap-highlight-color:transparent}
button,select,input{font:inherit;color:var(--text)}
button,select{background:var(--panel2);border:1px solid var(--border);border-radius:4px;padding:5px 10px;cursor:pointer}
button:hover,select:hover{border-color:var(--accent)}
button.on{background:#3a3220;border-color:var(--hot);color:var(--hot)}
""";

    static string RcLoginPage(string error)
    {
        string err = string.IsNullOrEmpty(error) ? "" : "<p class=err>" + System.Net.WebUtility.HtmlEncode(error) + "</p>";
        return "<!doctype html><html lang=en><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\"><title>Rust Build Remote Control</title>"
            + "<link rel=icon href=/icon.png><link rel=apple-touch-icon href=/icon.png><link rel=manifest href=/manifest.json><meta name=theme-color content=\"#1d2026\"><style>" + RcCss + """
body{display:flex;align-items:center;justify-content:center;padding:16px}
.card{background:var(--panel);border:1px solid var(--border);border-radius:8px;padding:28px 24px;width:100%;max-width:340px;text-align:center;box-shadow:0 6px 24px #0008}
.card img{width:64px;height:64px}
h1{margin:8px 0 0;font-size:22px}.sub{margin:2px 0 18px;color:var(--accent)}
input{width:100%;padding:12px;border-radius:4px;border:1px solid var(--border);background:var(--bg);font-size:16px}
input:focus{outline:none;border-color:var(--accent)}
.card button{width:100%;margin-top:12px;padding:12px;font-size:16px;background:#2b3a50;border-color:var(--accent)}
.err{color:var(--bad);margin:0 0 12px}.tip{color:var(--dim);font-size:12px;margin:16px 0 0}
</style></head><body><form class=card method=post action=/login><img src=/icon.png alt=""><h1>Rust Build</h1><p class=sub>Remote Control</p>
""" + err + """
<input type=password name=password placeholder=Password autocomplete=current-password autofocus required><button type=submit>Connect</button>
<p class=tip>Ask the person at the editor for the password. Too many wrong tries block this device for a while.</p></form></body></html>
""";
    }

    static string RcAppPage() => "<!doctype html><html lang=en><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover\"><title>Rust Build Remote Control</title>"
        + "<link rel=icon href=/icon.png><link rel=apple-touch-icon href=/icon.png><link rel=manifest href=/manifest.json><meta name=theme-color content=\"#1d2026\"><meta name=mobile-web-app-capable content=yes><meta name=apple-mobile-web-app-capable content=yes><style>" + RcCss + RcAppCss + "</style></head><body>" + RcAppBody + "<script>" + RcAppJs + "</script></body></html>";

    const string RcAppCss = """
body{display:flex;flex-direction:column;overflow:hidden;overscroll-behavior:none;touch-action:none;user-select:none;-webkit-user-select:none}
#bar{display:flex;align-items:center;gap:6px;padding:4px 8px;background:var(--panel);border-bottom:1px solid var(--border);min-height:38px;flex:none}
#bar img{width:22px;height:22px}#bar b{white-space:nowrap}
#st{color:var(--dim);font-size:12px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;flex:1}
#st.ok{color:var(--ok)}#st.bad{color:var(--bad)}
#bar button,#bar select{padding:4px 8px;font-size:13px}
#body{flex:1;display:flex;flex-direction:column;min-height:0}
#main{position:relative;flex:1;min-width:0;background:#0d0e11}
#cv{position:absolute;inset:0;width:100%;height:100%;outline:none;touch-action:none}
#ov{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;background:#0009;color:var(--text);font-size:16px;text-align:center;padding:16px}
#ov.hide{display:none}
#ti{position:fixed;left:0;bottom:0;width:1px;height:1px;opacity:0;font-size:16px;border:0;padding:0;resize:none}
#tb{display:none;flex:none;gap:6px;padding:6px;background:var(--panel);border-top:1px solid var(--border);overflow-x:auto;overflow-y:hidden;-webkit-overflow-scrolling:touch}
body.touch #tb{display:flex}
#tb button{min-width:54px;min-height:46px;padding:4px 8px;font-size:13px;flex:none;line-height:1.1}
#tb button small{display:block;font-size:10px;color:var(--dim)}
#tb button.on small{color:var(--hot)}
.ripple{position:absolute;width:36px;height:36px;margin:-18px 0 0 -18px;border-radius:50%;border:2px solid var(--accent);pointer-events:none;animation:rp .45s ease-out forwards}
.ripple.r{border-color:var(--hot)}
@keyframes rp{from{transform:scale(.4);opacity:1}to{transform:scale(1.4);opacity:0}}
#joy{position:absolute;left:18px;bottom:18px;width:132px;height:132px;border-radius:50%;background:#0006;border:2px solid #fff3;display:none;touch-action:none}
#knob{position:absolute;left:41px;top:41px;width:50px;height:50px;border-radius:50%;background:#8fd1ff55;border:2px solid var(--accent)}
#updn{position:absolute;right:18px;bottom:18px;display:none;flex-direction:column;gap:10px}
#updn button{width:64px;height:56px;background:#0008;font-size:13px}
body.fly #joy{display:block}body.fly #updn{display:flex}
@media (max-width:640px){.wide{display:none}}
@media (orientation:landscape) and (max-height:520px){
 body.touch #body{flex-direction:row}
 body.touch #tb{flex-direction:column;border-top:0;border-left:1px solid var(--border);overflow-x:hidden;overflow-y:auto;order:2}
 body.touch #tb button{min-height:40px;min-width:62px}
 #bar{min-height:32px;padding:2px 8px}
}
""";

    const string RcAppBody = """
<div id=bar><img src=/icon.png alt=""><b class=wide>Rust Build</b><span id=st>Connecting…</span>
<button id=bKb tabindex=-1 title="Show the keyboard">⌨<span class=wide> Keyboard</span></button>
<select id=q tabindex=-1 title="Picture quality"><option value=0>Auto</option><option value=1>Low</option><option value=2>Medium</option><option value=3>High</option></select>
<button id=bFit tabindex=-1 title="Fill the screen with the picture (two fingers move it)">Fill</button>
<button id=bFs tabindex=-1 title="Full screen">⛶<span class=wide> Full screen</span></button>
<button id=bOut tabindex=-1 title="Log out">Log out</button></div>
<div id=body><div id=main><canvas id=cv tabindex=0></canvas><div id=joy><div id=knob></div></div>
<div id=updn><button id=bUp tabindex=-1>Up</button><button id=bDn tabindex=-1>Down</button></div>
<div id=ov>Connecting…</div></div>
<div id=tb>
<button id=tLook tabindex=-1>👁<small>Look</small></button>
<button id=tFly tabindex=-1>✥<small>Fly</small></button>
<button id=tShift tabindex=-1>⇧<small>Shift</small></button>
<button id=tCtrl tabindex=-1>Ctrl<small>hold</small></button>
<button id=tAlt tabindex=-1>Alt<small>hold</small></button>
<button id=tKb tabindex=-1>⌨<small>Keys</small></button>
<button id=tEsc tabindex=-1>Esc<small>&nbsp;</small></button>
<button id=tDel tabindex=-1>Del<small>&nbsp;</small></button>
<button id=tUndo tabindex=-1>↶<small>Undo</small></button>
<button id=tPinch tabindex=-1 class=on>🔍<small>Pinch: picture</small></button>
<button id=tRc tabindex=-1>R-click<small>next tap</small></button>
</div></div>
<textarea id=ti autocomplete=off autocorrect=off autocapitalize=off spellcheck=false></textarea>
""";

    const string RcAppJs = """
'use strict';
const $=id=>document.getElementById(id);
const cv=$('cv'),g=cv.getContext('2d'),main=$('main'),ov=$('ov'),st=$('st'),ti=$('ti');
const touchDev=matchMedia('(pointer: coarse)').matches||navigator.maxTouchPoints>0;
if(touchDev)document.body.classList.add('touch');
let ws=null,bmp=null,iw=16,ih=9,dpr=1,zoom=1,cx=.5,cy=.5,viewOnly=false,bye='',frames=0,bytes=0,lastW=0;
let quality=0;try{quality=+localStorage.getItem('rbq')||0}catch(e){}
$('q').value=quality;
const send=o=>{if(ws&&ws.readyState===1&&(!viewOnly||o.t==='ack'||o.t==='hello'||o.t==='size'||o.t==='ping'))ws.send(JSON.stringify(o))};
function overlay(t){if(t){ov.textContent=t;ov.classList.remove('hide')}else ov.classList.add('hide')}
// ---- view (local zoom / pan of the picture)
function view(){const W=cv.clientWidth,H=cv.clientHeight,s=Math.min(W/iw,H/ih)*zoom;
 const hw=W/(2*s*iw),hh=H/(2*s*ih);
 cx=hw>=.5?.5:Math.min(1-hw,Math.max(hw,cx));cy=hh>=.5?.5:Math.min(1-hh,Math.max(hh,cy));
 return{s,x0:W/2-cx*iw*s,y0:H/2-cy*ih*s,W,H}}
function draw(){g.setTransform(1,0,0,1,0,0);g.fillStyle='#0d0e11';g.fillRect(0,0,cv.width,cv.height);if(!bmp)return;
 const v=view();g.imageSmoothingEnabled=true;g.drawImage(bmp,v.x0*dpr,v.y0*dpr,iw*v.s*dpr,ih*v.s*dpr)}
function norm(X,Y){const r=cv.getBoundingClientRect(),v=view();return[(X-r.left-v.x0)/(iw*v.s),(Y-r.top-v.y0)/(ih*v.s)]}
function wantW(){return Math.min(3840,Math.round(cv.clientWidth*dpr*zoom))}
function layout(){dpr=window.devicePixelRatio||1;if(fill)zoom=coverZoom();cv.width=Math.max(1,Math.round(cv.clientWidth*dpr));cv.height=Math.max(1,Math.round(cv.clientHeight*dpr));draw();
 const w=wantW();if(Math.abs(w-lastW)>lastW*.1){lastW=w;send({t:'size',w,touch:touchDev,q:quality})}}
window.addEventListener('resize',layout);
if(window.visualViewport)visualViewport.addEventListener('resize',layout);
function zoomAt(z,X,Y){const r=cv.getBoundingClientRect(),[px,py]=norm(X,Y);zoom=Math.min(8,Math.max(1,z));setFill(false);const v=view();
 cx=px-(X-r.left-v.W/2)/(iw*v.s);cy=py-(Y-r.top-v.H/2)/(ih*v.s);draw();layout()}
// Fill: the picture covers the whole view (a phone held upright shows the editor at about its own size, two fingers pan);
// Fit: the whole editor. A phone held upright starts in Fill at the top left (menus), so the picture is not a thin strip.
let fill=false,firstPic=true;
function coverZoom(){const W=cv.clientWidth,H=cv.clientHeight;if(!W||!H)return 1;const a=W/iw,b=H/ih;return Math.min(8,Math.max(1,Math.max(a,b)/Math.min(a,b)))}
function setFill(on){fill=on;$('bFit').textContent=on||zoom>1.01?'Fit':'Fill';$('bFit').title=on||zoom>1.01?'Show the whole editor':'Fill the screen with the picture (two fingers move it)'}
function cover(){zoom=coverZoom();cx=0;cy=0;setFill(zoom>1.01);layout()}
$('bFit').onclick=()=>{if(zoom>1.01){zoom=1;cx=cy=.5;setFill(false);layout()}else cover()};
// ---- connection
function connect(){bye='';overlay('Connecting…');
 ws=new WebSocket((location.protocol==='https:'?'wss://':'ws://')+location.host+'/ws');ws.binaryType='arraybuffer';
 ws.onopen=()=>{overlay(null);lastW=wantW();send({t:'hello',w:lastW,touch:touchDev,q:quality})};
 ws.onmessage=ev=>{if(typeof ev.data==='string'){const m=JSON.parse(ev.data);if(m.t==='bye')bye=m.why||'';else if(m.t==='info'){viewOnly=!!m.viewOnly}return}frame(ev.data)};
 ws.onclose=()=>{ws=null;overlay(bye==='login'||bye==='logged out'||bye==='password changed'?'Logged out.':bye?'Disconnected: '+bye+'. Reconnecting…':'Disconnected. Reconnecting…');setTimeout(check,bye==='server stopped'?4000:1500)}}
async function check(){try{const r=await fetch('/check',{cache:'no-store',credentials:'same-origin'});if(r.status===401||r.status===429){location.reload();return}}catch(e){setTimeout(check,3000);return}connect()}
const curs=['default','text','pointer','crosshair','wait','progress','grabbing','copy','not-allowed','ns-resize','ew-resize','nesw-resize','nwse-resize','move','row-resize','col-resize','help'];
async function frame(buf){const dv=new DataView(buf),n=dv.getUint32(1,true),w=dv.getUint16(5,true),h=dv.getUint16(7,true),c=dv.getUint8(9);
 const blob=new Blob([new Uint8Array(buf,10)],{type:'image/jpeg'});let b;
 try{b=await createImageBitmap(blob)}catch(e){b=await new Promise(res=>{const im=new Image();im.onload=()=>res(im);im.onerror=()=>res(null);im.src=URL.createObjectURL(blob)})}
 send({t:'ack',n});if(!b)return;
 if(bmp&&bmp.close)bmp.close();bmp=b;iw=w;ih=h;
 if(firstPic){firstPic=false;if(touchDev&&cv.clientHeight>cv.clientWidth*1.2)cover();else setFill(false)}draw();frames++;bytes+=buf.byteLength;
 cv.style.cursor=c===255?'none':(curs[c]||'default')}
setInterval(()=>{st.textContent=(viewOnly?'View only · ':'')+(ws?frames+' fps · '+Math.round(bytes/1024)+' KB/s · '+iw+'×'+ih:'offline');st.className=ws?'ok':'bad';frames=0;bytes=0},1000);
setInterval(()=>send({t:'ping'}),15000);
// ---- mouse and keyboard
let tmods=0;
const mods=e=>(e.shiftKey?1:0)|(e.ctrlKey?2:0)|(e.altKey?4:0)|(e.metaKey?8:0)|tmods;
const btn=b=>b===2?2:b===1?3:1;
let mdown=0,moveQ=null;
function flushMove(){if(moveQ){send(moveQ);moveQ=null}}
cv.addEventListener('mousedown',e=>{cv.focus();mdown++;const[x,y]=norm(e.clientX,e.clientY);flushMove();send({t:'md',x,y,b:btn(e.button),m:mods(e),dbl:e.detail===2});e.preventDefault()});
window.addEventListener('mousemove',e=>{if(e.target!==cv&&!mdown)return;const[x,y]=norm(e.clientX,e.clientY);const q=!moveQ;moveQ={t:'mm',x,y,m:mods(e)};if(q)requestAnimationFrame(flushMove)});
window.addEventListener('mouseup',e=>{if(!mdown)return;mdown=Math.max(0,mdown-1);const[x,y]=norm(e.clientX,e.clientY);flushMove();send({t:'mu',x,y,b:btn(e.button),m:mods(e)})});
cv.addEventListener('contextmenu',e=>e.preventDefault());
cv.addEventListener('wheel',e=>{e.preventDefault();const k=e.deltaMode===1?40:e.deltaMode===2?400:1;
 if(e.ctrlKey&&touchDev){zoomAt(zoom*(e.deltaY<0?1.1:.9),e.clientX,e.clientY);return}
 const[x,y]=norm(e.clientX,e.clientY);send({t:'wh',x,y,dx:e.deltaX*k,dy:e.deltaY*k,m:mods(e)})},{passive:false});
const held=new Map();
function inUi(e){const t=e.target;return t&&(t.tagName==='SELECT'||t.tagName==='INPUT')}
window.addEventListener('keydown',e=>{if(document.activeElement===ti||inUi(e))return;send({t:'kd',code:e.code,key:e.key,rep:e.repeat,m:mods(e)});held.set(e.code,e.key);e.preventDefault()});
window.addEventListener('keyup',e=>{if(document.activeElement===ti||inUi(e))return;send({t:'ku',code:e.code,key:e.key,m:mods(e)});held.delete(e.code);e.preventDefault()});
function releaseAll(){held.clear();send({t:'release'});for(const id of['tShift','tCtrl','tAlt','tLook'])$(id).classList.remove('on');tmods=0;look=false;joyRmb=false}
window.addEventListener('blur',releaseAll);
document.addEventListener('visibilitychange',()=>{if(document.hidden)releaseAll()});
function tap(code,key,m){send({t:'kd',code,key,m:m||tmods});send({t:'ku',code,key,m:m||tmods})}
// phone keyboard: type into a hidden text box, send the difference
const SENT='  ';let last=SENT,composing=false;
function resetTi(){ti.value=SENT;last=SENT;try{ti.setSelectionRange(2,2)}catch(e){}}
function kb(){if(document.activeElement===ti){ti.blur();cv.focus();return}resetTi();ti.focus()}
$('bKb').onclick=kb;$('tKb').onclick=kb;
ti.addEventListener('compositionstart',()=>composing=true);
ti.addEventListener('compositionend',()=>{composing=false;setTimeout(()=>{if(ti.value.length>40)resetTi()},0)});
ti.addEventListener('input',()=>{const cur=ti.value;let p=0;while(p<cur.length&&p<last.length&&cur[p]===last[p])p++;
 for(let i=0;i<last.length-p;i++)tap('Backspace','Backspace',0);
 const add=cur.slice(p);let chunk='';for(const ch of add){if(ch==='\n'){if(chunk)send({t:'txt',s:chunk});chunk='';tap('Enter','Enter',0)}else chunk+=ch}
 if(chunk)send({t:'txt',s:chunk});last=cur;if(!composing&&(cur.length<2||cur.length>40))resetTi()});
const tiKeys=new Set();
ti.addEventListener('keydown',e=>{if(e.isComposing||e.key==='Unidentified'||e.key==='Process'||(e.key.length===1&&!e.ctrlKey&&!e.altKey&&!e.metaKey))return;
 send({t:'kd',code:e.code||e.key,key:e.key,rep:e.repeat,m:mods(e)});tiKeys.add(e.code||e.key);e.preventDefault()});
ti.addEventListener('keyup',e=>{const c=e.code||e.key;if(tiKeys.has(c)){tiKeys.delete(c);send({t:'ku',code:c,key:e.key,m:mods(e)});e.preventDefault()}});
// ---- buttons
for(const b of document.querySelectorAll('button'))b.addEventListener('mousedown',e=>e.preventDefault());
$('q').onchange=()=>{quality=+$('q').value;try{localStorage.setItem('rbq',quality)}catch(e){}send({t:'size',w:wantW(),touch:touchDev,q:quality});cv.focus()};
const fsOk=document.fullscreenEnabled||document.webkitFullscreenEnabled;if(!fsOk)$('bFs').style.display='none';
$('bFs').onclick=()=>{const d=document;if(d.fullscreenElement||d.webkitFullscreenElement)(d.exitFullscreen||d.webkitExitFullscreen).call(d);else{const el=d.documentElement;(el.requestFullscreen||el.webkitRequestFullscreen).call(el)}};
$('bOut').onclick=()=>{releaseAll();const f=document.createElement('form');f.method='post';f.action='/logout';document.body.appendChild(f);f.submit()};
let look=false,joyRmb=false,rcNext=false;
function rmb(down){send({t:down?'md':'mu',x:.5,y:.5,b:2,m:tmods})}
$('tLook').onclick=()=>{look=!look;$('tLook').classList.toggle('on',look);if(!joyRmb)rmb(look)};
$('tFly').onclick=()=>{document.body.classList.toggle('fly');$('tFly').classList.toggle('on',document.body.classList.contains('fly'))};
function modBtn(id,bit,code,key){$(id).onclick=()=>{const on=!(tmods&bit);tmods=on?tmods|bit:tmods&~bit;$(id).classList.toggle('on',on);send({t:on?'kd':'ku',code,key,m:tmods})}}
modBtn('tShift',1,'ShiftLeft','Shift');modBtn('tCtrl',2,'ControlLeft','Control');modBtn('tAlt',4,'AltLeft','Alt');
$('tEsc').onclick=()=>tap('Escape','Escape');$('tDel').onclick=()=>tap('Delete','Delete');
$('tUndo').onclick=()=>tap('KeyZ','z',2);
let pinchPic=true;
$('tPinch').onclick=()=>{pinchPic=!pinchPic;$('tPinch').classList.toggle('on',pinchPic);$('tPinch').querySelector('small').textContent=pinchPic?'Pinch: picture':'Pinch: camera'};
$('tRc').onclick=()=>{rcNext=!rcNext;$('tRc').classList.toggle('on',rcNext)};
// ---- touch on the picture
function ripple(X,Y,r){const d=document.createElement('div');const b=main.getBoundingClientRect();d.className='ripple'+(r?' r':'');d.style.left=(X-b.left)+'px';d.style.top=(Y-b.top)+'px';main.appendChild(d);setTimeout(()=>d.remove(),500)}
const T=new Map();let mode=null,lp=0,lastTap={t:0,x:0,y:0},g2=null;
function first(){return T.values().next().value}
function two(){const a=[...T.values()];return{d:Math.hypot(a[0].x-a[1].x,a[0].y-a[1].y),x:(a[0].x+a[1].x)/2,y:(a[0].y+a[1].y)/2}}
function clickAt(X,Y,b,dbl){const[x,y]=norm(X,Y);send({t:'mm',x,y,m:tmods});send({t:'md',x,y,b,m:tmods,dbl:!!dbl});send({t:'mu',x,y,b,m:tmods});ripple(X,Y,b===2)}
cv.addEventListener('touchstart',e=>{e.preventDefault();if(ti===document.activeElement&&e.touches.length===1){}
 for(const t of e.changedTouches)T.set(t.identifier,{x:t.clientX,y:t.clientY,sx:t.clientX,sy:t.clientY,px:t.clientX,py:t.clientY});
 if(T.size===1&&!mode){mode='pending';const p=first();clearTimeout(lp);
  lp=setTimeout(()=>{if(mode!=='pending')return;mode='done';clickAt(p.sx,p.sy,2);if(navigator.vibrate)navigator.vibrate(30)},520)}
 else if(T.size===2){clearTimeout(lp);const p=first();if(mode==='ldrag'){const[x,y]=norm(p.x,p.y);send({t:'mu',x,y,b:1,m:tmods})}
  const s=two();mode='two';g2={d:s.d,x:s.x,y:s.y,ld:s.d,lx:s.x,ly:s.y,kind:null,acc:0,rmb:false}}},{passive:false});
cv.addEventListener('touchmove',e=>{e.preventDefault();for(const t of e.changedTouches){const p=T.get(t.identifier);if(p){p.px=p.x;p.py=p.y;p.x=t.clientX;p.y=t.clientY}}
 if(mode==='pending'||mode==='ldrag'||mode==='look1'){const p=first();if(!p)return;
  if(mode==='pending'&&Math.hypot(p.x-p.sx,p.y-p.sy)>10){clearTimeout(lp);if(look||joyRmb)mode='look1';else{mode='ldrag';const[x,y]=norm(p.sx,p.sy);send({t:'mm',x,y,m:tmods});send({t:'md',x,y,b:rcNext?2:1,m:tmods})}}
  if(mode==='ldrag'){const[x,y]=norm(p.x,p.y);const q=!moveQ;moveQ={t:'mm',x,y,m:tmods};if(q)requestAnimationFrame(flushMove)}
  else if(mode==='look1'){send({t:'mm',rel:true,dx:(p.x-p.px)/cv.clientWidth*1.6,dy:(p.y-p.py)/cv.clientHeight*1.6,m:tmods})}}
 else if(mode==='two'&&T.size>=2){const s=two();
  if(!g2.kind){if(Math.abs(s.d-g2.d)>24)g2.kind='pinch';else if(Math.hypot(s.x-g2.x,s.y-g2.y)>14)g2.kind='pan'}
  if(g2.kind==='pinch'){if(pinchPic)zoomAt(zoom*s.d/g2.ld,s.x,s.y);else{g2.acc+=s.d-g2.ld;while(Math.abs(g2.acc)>=30){const[x,y]=norm(s.x,s.y);send({t:'wh',x,y,dx:0,dy:g2.acc>0?-100:100,m:tmods});g2.acc-=Math.sign(g2.acc)*30}}}
  else if(g2.kind==='pan'){if(pinchPic&&zoom>1.01){const v=view();cx-=(s.x-g2.lx)/(iw*v.s);cy-=(s.y-g2.ly)/(ih*v.s);draw()}
   else{if(!g2.rmb&&!look&&!joyRmb){g2.rmb=true;const[x,y]=norm(g2.x,g2.y);send({t:'mm',x,y,m:tmods});send({t:'md',x,y,b:2,m:tmods})}
    send({t:'mm',rel:true,dx:(s.x-g2.lx)/cv.clientWidth*1.6,dy:(s.y-g2.ly)/cv.clientHeight*1.6,m:tmods})}}
  g2.ld=s.d;g2.lx=s.x;g2.ly=s.y}},{passive:false});
function tend(e){e.preventDefault();let p=null;for(const t of e.changedTouches){p=T.get(t.identifier)||p;T.delete(t.identifier)}
 if(T.size>0){if(mode==='two'&&T.size===1)mode='done2';return}
 clearTimeout(lp);
 if(mode==='pending'&&p&&e.type==='touchend'){const now=Date.now(),dbl=now-lastTap.t<380&&Math.hypot(p.sx-lastTap.x,p.sy-lastTap.y)<30;
  clickAt(p.sx,p.sy,rcNext?2:1,dbl&&!rcNext);lastTap={t:dbl?0:now,x:p.sx,y:p.sy};if(rcNext){rcNext=false;$('tRc').classList.remove('on')}}
 else if(mode==='ldrag'&&p){flushMove();const[x,y]=norm(p.x,p.y);send({t:'mu',x,y,b:rcNext?2:1,m:tmods});if(rcNext){rcNext=false;$('tRc').classList.remove('on')}}
 if(g2&&g2.rmb){send({t:'mu',x:-1,y:-1,b:2,m:tmods})}
 mode=null;g2=null}
cv.addEventListener('touchend',tend,{passive:false});cv.addEventListener('touchcancel',tend,{passive:false});
// ---- fly joystick: W A S D while the right mouse button is held
const joy=$('joy'),knob=$('knob');let jid=null,jk=new Set();
function joySet(dx,dy){const want=new Set();if(dy<-.35)want.add('KeyW');if(dy>.35)want.add('KeyS');if(dx<-.35)want.add('KeyA');if(dx>.35)want.add('KeyD');
 if(want.size&&!look&&!joyRmb){joyRmb=true;rmb(true)}
 for(const k of jk)if(!want.has(k))send({t:'ku',code:k,key:k[3].toLowerCase(),m:tmods});
 for(const k of want)if(!jk.has(k))send({t:'kd',code:k,key:k[3].toLowerCase(),m:tmods});jk=want}
function joyEnd(){joySet(0,0);knob.style.left='41px';knob.style.top='41px';jid=null;if(joyRmb&&!look&&!updn){joyRmb=false;rmb(false)}}
function joyMove(t){const r=joy.getBoundingClientRect();let dx=(t.clientX-r.left-r.width/2)/(r.width/2),dy=(t.clientY-r.top-r.height/2)/(r.height/2);const l=Math.hypot(dx,dy);if(l>1){dx/=l;dy/=l}
 knob.style.left=(41+dx*41)+'px';knob.style.top=(41+dy*41)+'px';joySet(dx,dy)}
joy.addEventListener('touchstart',e=>{e.preventDefault();e.stopPropagation();const t=e.changedTouches[0];jid=t.identifier;joyMove(t)},{passive:false});
joy.addEventListener('touchmove',e=>{e.preventDefault();e.stopPropagation();for(const t of e.changedTouches)if(t.identifier===jid)joyMove(t)},{passive:false});
joy.addEventListener('touchend',e=>{e.preventDefault();e.stopPropagation();joyEnd()},{passive:false});
joy.addEventListener('touchcancel',e=>{e.stopPropagation();joyEnd()});
let updn=0;
function hold(id,code,key){const b=$(id);const dn=e=>{e.preventDefault();updn++;if(!look&&!joyRmb){joyRmb=true;rmb(true)}send({t:'kd',code,key,m:tmods});b.classList.add('on')};
 const up=e=>{e.preventDefault();if(!b.classList.contains('on'))return;updn=Math.max(0,updn-1);send({t:'ku',code,key,m:tmods});b.classList.remove('on');if(joyRmb&&!look&&jid===null&&!updn){joyRmb=false;rmb(false)}};
 b.addEventListener('touchstart',dn,{passive:false});b.addEventListener('touchend',up,{passive:false});b.addEventListener('touchcancel',up);
 b.addEventListener('mousedown',dn);b.addEventListener('mouseup',up);b.addEventListener('mouseleave',up)}
hold('bUp','Space',' ');hold('bDn','KeyC','c');
layout();connect();cv.focus();
""";
}
