namespace RustBuild;

// The page of File ▸ Export ▸ Web View of Selection (WebPrefabExport.cs): decodes the meshes, merges them per material
// and map cell (so only what is in view is drawn), draws them with the editor's textures (MeshStandardMaterial, a real
// sky that lights the scene, sun shadows redrawn only when something moves, animated water) on the ground patch
// (the editor's splat blend in the terrain material), and has two modes: Look around (orbit, double-click a spot to
// turn round it) and First person (pointer lock, WASD, Shift run, Space jump, C crouch, F fly; capsule collision
// against everything with three-mesh-bvh; touch: left half moves, right half looks, double tap jumps).
public partial class Main
{
    const string WpHtml = """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<title>%TITLE%</title>
<style>
:root{--bg:#0d1218;--panel:rgba(16,21,30,.58);--line:rgba(255,255,255,.13);--fg:#eef3f8;--mut:#a7b4c4;--acc:#ffc94d;--acc2:#ff8a3d}
html,body{margin:0;height:100%;overflow:hidden;user-select:none;-webkit-user-select:none;overscroll-behavior:none;background:var(--bg);font:13px/1.45 Inter,system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;color:var(--fg)}
canvas{display:block;touch-action:none}
.glass{background:var(--panel);border:1px solid var(--line);border-radius:14px;backdrop-filter:blur(16px) saturate(1.5);-webkit-backdrop-filter:blur(16px) saturate(1.5);box-shadow:0 10px 34px rgba(0,0,0,.35)}
#ui{position:absolute;z-index:3;top:14px;left:14px;padding:12px 14px;max-width:min(340px,calc(100vw - 56px))}
#ui h1{font-size:16px;font-weight:650;letter-spacing:.01em;margin:0}#sub{color:var(--mut);font-size:12px;margin:1px 0 9px}
#seg{display:flex;flex-wrap:wrap;gap:5px}
#ui button{background:rgba(255,255,255,.07);color:var(--fg);border:1px solid var(--line);border-radius:999px;padding:5px 11px;cursor:pointer;font:inherit;font-weight:550;transition:background .15s,transform .15s,border-color .15s}
#ui button:hover{background:rgba(255,255,255,.16)}#ui button:active{transform:scale(.96)}
#ui button.on{background:linear-gradient(135deg,var(--acc),var(--acc2));color:#16110a;border-color:transparent;box-shadow:0 2px 12px rgba(255,170,60,.35)}
#more{margin-top:9px;padding-top:8px;border-top:1px solid var(--line)}
#ui label{display:flex;gap:8px;align-items:center;margin:5px 0;cursor:pointer}
#ui input[type=checkbox]{appearance:none;-webkit-appearance:none;width:30px;height:17px;border-radius:999px;background:rgba(255,255,255,.18);position:relative;margin:0;cursor:pointer;transition:background .15s;flex:none}
#ui input[type=checkbox]::after{content:"";position:absolute;left:2px;top:2px;width:13px;height:13px;border-radius:50%;background:#fff;transition:transform .15s}
#ui input[type=checkbox]:checked{background:var(--acc)}#ui input[type=checkbox]:checked::after{transform:translateX(13px)}
#ui input[type=range]{flex:1;min-width:90px;accent-color:var(--acc)}
#ui label span{min-width:34px;color:var(--mut)}
#help{color:var(--mut);font-size:12px;margin-top:7px}
#info{position:absolute;z-index:3;bottom:12px;left:14px;padding:5px 12px;border-radius:999px;font-variant-numeric:tabular-nums;font-size:12px}
#cross{position:absolute;left:50%;top:50%;width:6px;height:6px;margin:-3px 0 0 -3px;border-radius:50%;background:#fff;box-shadow:0 0 3px #000;display:none;pointer-events:none}
#hint{position:absolute;left:50%;top:58%;transform:translateX(-50%);padding:9px 16px;display:none;pointer-events:none;text-align:center}
#vig{position:absolute;inset:0;pointer-events:none;background:radial-gradient(ellipse at center,transparent 60%,rgba(4,8,14,.3) 100%)}
#tc{display:none}#stick{position:absolute;display:none;width:120px;height:120px;margin:-60px 0 0 -60px;border-radius:50%;background:rgba(255,255,255,.12);border:2px solid rgba(255,255,255,.35);pointer-events:none}
#knob{position:absolute;left:50%;top:50%;width:52px;height:52px;border-radius:50%;background:rgba(255,255,255,.45);transform:translate(-50%,-50%)}
#tbtns{position:absolute;right:14px;bottom:18px;display:flex;flex-direction:column;gap:10px;align-items:flex-end}
#tbtns button{width:74px;height:56px;border-radius:16px;border:1px solid rgba(255,255,255,.3);background:rgba(16,21,30,.5);backdrop-filter:blur(10px);-webkit-backdrop-filter:blur(10px);color:#fff;font:600 14px system-ui,sans-serif;touch-action:none;user-select:none;-webkit-user-select:none}
#tbtns button.on{background:linear-gradient(135deg,var(--acc),var(--acc2));color:#16110a}
@media (max-width:600px){#ui{padding:9px 10px;font-size:12px}#ui h1{font-size:14px}#ui button{padding:4px 9px}}
#load{position:absolute;inset:0;z-index:10;display:flex;align-items:center;justify-content:center;background:radial-gradient(1200px 700px at 50% 35%,#1c2a3a,#0b1016 70%);color:var(--fg);transition:opacity .6s}
#load.out{opacity:0;pointer-events:none}
.lw{width:min(340px,76vw);text-align:center}#lt{font-size:20px;font-weight:650;margin-bottom:4px}#lsub{color:var(--mut);font-size:12px;margin-bottom:16px;min-height:1em}
.lbar{height:4px;border-radius:999px;background:rgba(255,255,255,.12);overflow:hidden}#lb{display:block;height:100%;width:4%;border-radius:999px;background:linear-gradient(90deg,var(--acc),var(--acc2));transition:width .25s}
#ls{color:var(--mut);font-size:12px;margin-top:9px}
button,label{touch-action:manipulation}
#mlab{position:absolute;inset:0;pointer-events:none;overflow:hidden}
.lb{position:absolute;left:0;top:0;white-space:nowrap;font-size:12px;font-weight:600;color:#fff;pointer-events:auto;cursor:pointer;padding:3px 9px;border-radius:999px;background:rgba(14,18,26,.52);border:1px solid rgba(255,255,255,.16);will-change:transform;transition:background .15s,color .15s}
.lb.mk{color:#a8d8ff;border-color:rgba(120,190,255,.45)}
.lb:hover{background:var(--acc);color:#16110a}
.tl{position:absolute;left:14px;right:14px;bottom:44px;display:flex;gap:8px;align-items:center;padding:7px 12px}
.tl button,.tl select{background:rgba(255,255,255,.08);color:var(--fg);border:1px solid var(--line);border-radius:999px;padding:4px 10px;font:inherit}
.tl input[type=range]{accent-color:var(--acc)}
</style>
<script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/","three-mesh-bvh":"https://cdn.jsdelivr.net/npm/three-mesh-bvh@0.7.6/build/index.module.js"}}</script>
</head><body>
<div id="load"><div class="lw"><div id="lt"></div><div id="lsub"></div><div class="lbar"><i id="lb"></i></div><div id="ls">Loading…</div></div></div>
<div id="vig"></div>
<div id="ui" class="glass"><h1 id="ttl"></h1><div id="sub"></div>
<div id="seg"><button id="bOrb" class="on">Orbit</button><button id="bFly">Fly</button><button id="bWalk">First person</button><button id="bMore">Less ▴</button><button id="bFs" title="Full screen">⛶</button></div>
<div id="more"><label id="lGnd"><input type="checkbox" id="cGnd" checked> Ground</label>
<label id="lLab" style="display:none"><input type="checkbox" id="cLab" checked> Names</label>
<label><input type="checkbox" id="cSh" checked> Shadows</label>
<label id="lEv" style="display:none"><input type="checkbox" id="cEv" checked> Events</label>
<label id="lS0" style="display:none"><input type="checkbox" id="cS0"> Trees</label>
<label id="lS1" style="display:none"><input type="checkbox" id="cS1"> Resources</label>
<label id="lS2" style="display:none"><input type="checkbox" id="cS2"> Loot</label>
<label><span>Sun</span><input type="range" id="sun" min="0" max="360" value="140" title="Where the sun stands"></label>
<label><span>Time</span><input type="range" id="tod" min="3" max="88" value="48" title="How high the sun is: sunrise to midday"></label>
<div id="help"></div></div></div>
<div id="mlab"></div><div id="info" class="glass">&nbsp;</div><div id="cross"></div><div id="hint" class="glass">Click to look around with the mouse · Esc gives the mouse back</div>
<div id="tc"><div id="stick"><div id="knob"></div></div><div id="tbtns"><button id="tUse">Use</button><button id="tRun">Run</button><button id="tUp">Up</button><button id="tDn">Down</button></div></div>
<script id="meta" type="application/json">%META%</script>
<script id="dg" type="text/plain">%GEO%</script>
<script id="dt" type="text/plain">%TEX%</script>
<script id="dh" type="text/plain">%HEIGHTS%</script>
<script id="dc" type="text/plain">%CELLS%</script>
<script id="dw" type="text/plain">%WATER%</script>
<script type="module">
import * as THREE from 'three';
import {Sky} from 'three/addons/objects/Sky.js';
import {MeshBVH} from 'three-mesh-bvh';
const $=id=>document.getElementById(id);
const M=JSON.parse($('meta').textContent),O=M.o,BX=M.box,R=M.r,MP=M.map||null;
// in an iframe on another website: the page round it keeps its wheel / swipe until the viewer takes control
let EMB=false;try{EMB=window.self!==window.top;}catch(e){EMB=true;}
$('ttl').textContent=M.name;$('sub').textContent=M.sub;$('lt').textContent=M.name;$('lsub').textContent=M.sub;
// loading: a step shows on the bar, then the page gets a moment to draw it
const step=(p,t)=>{$('lb').style.width=p+'%';$('ls').textContent=t;return new Promise(r=>setTimeout(r,20));};
function loaded(){const l=$('load');$('lb').style.width='100%';l.classList.add('out');setTimeout(()=>l.remove(),700);}
// base64 → bytes with the browser's own decoder (a data: URL), many times faster than a loop over atob; the text is dropped after
async function b64(id){const el=$(id),s=el.textContent.trim();el.textContent='';if(!s)return new Uint8Array(0);
 try{return new Uint8Array(await(await fetch('data:application/octet-stream;base64,'+s)).arrayBuffer());}
 catch(e){const a=atob(s),u=new Uint8Array(a.length);for(let i=0;i<a.length;i++)u[i]=a.charCodeAt(i);return u;}}
async function inflate(id){const s=new Blob([await b64(id)]).stream().pipeThrough(new DecompressionStream('gzip'));return new Uint8Array(await new Response(s).arrayBuffer());}
const touch=matchMedia('(pointer:coarse)').matches;
const renderer=new THREE.WebGLRenderer({antialias:true,powerPreference:'high-performance'});let PR=Math.min(devicePixelRatio,touch?1.5:2);const PRMAX=PR;renderer.setPixelRatio(PR);renderer.setSize(innerWidth,innerHeight);
renderer.toneMapping=THREE.ACESFilmicToneMapping;renderer.toneMappingExposure=0.6;renderer.shadowMap.enabled=true;renderer.shadowMap.type=THREE.PCFSoftShadowMap;
renderer.shadowMap.autoUpdate=false;let shDirty=true;   // the shadow map is redrawn only when the sun, the shadow box or a door moves
document.body.prepend(renderer.domElement);
const scene=new THREE.Scene(),fogC=new THREE.Color(0xa9bfd0);scene.background=fogC;scene.fog=new THREE.Fog(fogC,R*4+200,R*10+900);
const pm=new THREE.PMREMGenerator(renderer);
const cam=new THREE.PerspectiveCamera(60,innerWidth/innerHeight,0.05,R*20+3000);
// the sky (atmospheric scattering): it is the background and, blurred into an environment map, the light on every surface
const mkSky=()=>{const k=new Sky();k.scale.setScalar(450000);const u=k.material.uniforms;u.turbidity.value=5.5;u.rayleigh.value=2.1;u.mieCoefficient.value=0.004;u.mieDirectionalG.value=0.8;return k;};
const skyObj=mkSky(),sky2=mkSky(),envScene=new THREE.Scene();scene.add(skyObj);envScene.add(sky2);let envAt=0,envRT=null;
function envNow(){const rt=pm.fromScene(envScene);if(envRT)envRT.dispose();envRT=rt;scene.environment=rt.texture;envAt=0;}
const hemi=new THREE.HemisphereLight(0xdfe9f5,0x5a5040,0.8);scene.add(hemi);
const sun=new THREE.DirectionalLight(0xfff1dc,2.7);sun.castShadow=true;const smap=touch?2048:4096;sun.shadow.mapSize.set(smap,smap);sun.shadow.bias=-0.0003;sun.shadow.normalBias=0.03;scene.add(sun,sun.target);
// water: waves as moving normals, the sky mirrored at flat angles, clearer looking straight down
const WT={value:0};
function waterMat(off){const m=new THREE.MeshStandardMaterial({color:0x17566b,roughness:0.14,metalness:0,transparent:true,opacity:0.9,envMapIntensity:1.2});
 if(off){m.polygonOffset=true;m.polygonOffsetFactor=-1;m.polygonOffsetUnits=-2;}
 m.onBeforeCompile=sh=>{sh.uniforms.uT=WT;
  sh.vertexShader='varying vec3 vWp;\n'+sh.vertexShader.replace('#include <begin_vertex>','#include <begin_vertex>\nvWp=(modelMatrix*vec4(transformed,1.0)).xyz;');
  sh.fragmentShader='varying vec3 vWp;uniform float uT;\n'+sh.fragmentShader.replace('#include <normal_fragment_maps>',`{vec2 p=vWp.xz;vec3 vd=cameraPosition-vWp;float dd=max(length(vd),0.001);vec2 g=vec2(0.0);
p+=1.7*vec2(sin(p.y*0.031+uT*0.05),cos(p.x*0.027-uT*0.04));   // bent a little, so the rows of waves are not ruler straight
g+=vec2(0.80,0.60)*cos(dot(p,vec2(0.80,0.60))*0.17+uT*0.8)*0.040/(1.0+dd*0.003);g+=vec2(-0.35,0.94)*cos(dot(p,vec2(-0.35,0.94))*0.29+uT*1.1)*0.048/(1.0+dd*0.005);
g+=vec2(0.96,-0.28)*cos(dot(p,vec2(0.96,-0.28))*0.53+uT*1.5)*0.055/(1.0+dd*0.009);g+=vec2(-0.71,-0.70)*cos(dot(p,vec2(-0.71,-0.70))*0.97+uT*2.0)*0.052/(1.0+dd*0.018);
g+=vec2(0.21,0.98)*cos(dot(p,vec2(0.21,0.98))*1.90+uT*2.6)*0.046/(1.0+dd*0.035);g+=vec2(-0.90,0.44)*cos(dot(p,vec2(-0.90,0.44))*3.30+uT*3.3)*0.040/(1.0+dd*0.06);
vec3 wn=normalize(vec3(-g.x,1.0,-g.y));normal=normalize((viewMatrix*vec4(wn,0.0)).xyz);
float fr=pow(1.0-max(dot(vd/dd,wn),0.0),4.0);diffuseColor.a=mix(0.78,0.98,fr);diffuseColor.rgb=mix(diffuseColor.rgb,vec3(0.04,0.14,0.22),fr*0.5);}`);};
 return m;}
// each frame, both kinds of page: water time, a new environment map a moment after the sun moved, and the picture's
// resolution follows the frame rate (down when it stays under 33 a second, back up when there is room)
let fAvg=16,fT=0,upAt=0,upWait=8000;
function tickCommon(now,dt){WT.value=now/1000;if(envAt&&now-envAt>140)envNow();
 fAvg+=(dt*1000-fAvg)*0.06;if(now-fT<1500)return;fT=now;
 if(fAvg>30&&PR>0.6){PR=Math.max(0.6,PR*0.82);renderer.setPixelRatio(PR);upAt=now+upWait;upWait=Math.min(120000,upWait*2);}
 else if(fAvg<18.5&&PR<PRMAX&&now>upAt){PR=Math.min(PRMAX,PR*1.15);renderer.setPixelRatio(PR);}}
await step(8,'Textures');
// textures
// textures
const TB=await b64('dt'),aniso=renderer.capabilities.getMaxAnisotropy();
const texs=await Promise.all(M.tex.map(async t=>{if(!t[1])return null;
 try{const bm=await createImageBitmap(new Blob([TB.subarray(t[0],t[0]+t[1])],{type:'image/webp'}),{premultiplyAlpha:'none',colorSpaceConversion:'none'});
 const x=new THREE.Texture(bm);x.flipY=false;x.wrapS=x.wrapT=THREE.RepeatWrapping;x.colorSpace=t[2]?THREE.NoColorSpace:THREE.SRGBColorSpace;x.anisotropy=aniso;x.needsUpdate=true;return x;}catch(e){return null;}}));
// materials: [tex,nrm,r,g,b,a,alpha,cut,side,rough,nscale,sx,sy,ox,oy,er,eg,eb,ee]
const mats=M.mat.map(m=>{const p={color:new THREE.Color().setRGB(m[2],m[3],m[4],THREE.SRGBColorSpace),roughness:Math.min(1,Math.max(0.05,m[9])),metalness:0,envMapIntensity:0.55,side:[THREE.FrontSide,THREE.DoubleSide,THREE.BackSide][m[8]]};
 const tx=i=>{const t=texs[i];if(!t)return null;if(m[11]===1&&m[12]===1&&m[13]===0&&m[14]===0)return t;const c=t.clone();c.repeat.set(m[11],m[12]);c.offset.set(m[13],m[14]);c.needsUpdate=true;return c;};
 if(m[0]>=0){const t=tx(m[0]);if(t)p.map=t;}
 if(m[1]>=0){const t=tx(m[1]);if(t){p.normalMap=t;p.normalScale=new THREE.Vector2(m[10],-m[10]);}}
 if(m[6]===1)p.alphaTest=Math.max(0.05,m[7]);
 if(m[6]===2){p.transparent=true;p.opacity=m[5];p.depthWrite=false;p.polygonOffset=true;p.polygonOffsetFactor=-2;p.polygonOffsetUnits=-2;}
 if(m[19]){p.polygonOffset=true;p.polygonOffsetFactor=-6;p.polygonOffsetUnits=-32;}   // roads: in front of the ground they lie on, also where far ground is drawn coarser
 if(m[18]>0&&(m[15]+m[16]+m[17])>0){p.emissive=new THREE.Color().setRGB(m[15],m[16],m[17],THREE.SRGBColorSpace);p.emissiveIntensity=m[18];}
 return new THREE.MeshStandardMaterial(p);});
// meshes
await step(30,'Models');
const gb=await inflate('dg'),dv=new DataView(gb.buffer,gb.byteOffset,gb.byteLength);let o=0;
const vu=()=>{let u=0,s=1,x;do{x=gb[o++];u+=(x&127)*s;s*=128;}while(x&128);return u;};
const f=()=>{const v=dv.getFloat32(o,true);o+=4;return v;};
const G=[];for(let g=0,nG=vu();g<nG;g++){
 const V=vu(),T=vu(),fl=gb[o++],mn=[f(),f(),f()],st=f();let um=null,ust=0;if(fl&1){um=[f(),f()];ust=f();}
 const planes=(c,fn)=>{const n=V*c,a=new Int32Array(c);for(let i=0;i<n;i++){const z=gb[o+i]|gb[o+n+i]<<8,d=(z>>>1)^-(z&1),k=i%c;a[k]=(a[k]+d)&65535;fn(i,k,a[k]);}o+=n*2;};
 const P=new Float32Array(V*3);planes(3,(i,k,q)=>{P[i]=mn[k]+q*st;});
 let N=null;if(fl&2){N=new Float32Array(V*3);let px=0,py=0;for(let i=0;i<V;i++){px=(px+gb[o+i])&255;py=(py+gb[o+V+i])&255;let x=px/255*2-1,y=py/255*2-1;const z=1-Math.abs(x)-Math.abs(y),t=Math.max(-z,0);x+=x>=0?-t:t;y+=y>=0?-t:t;const l=Math.hypot(x,y,z)||1;N[i*3]=x/l;N[i*3+1]=y/l;N[i*3+2]=z/l;}o+=V*2;}
 let U=null;if(fl&1){U=new Float32Array(V*2);planes(2,(i,k,q)=>{U[i]=um[k]+q*ust;});}
 let B=null,Wt=null;if(fl&4){B=gb.slice(o,o+V*4);o+=V*4;Wt=gb.slice(o,o+V*4);o+=V*4;}
 const I=new Uint32Array(T*3);let hw=0;for(let t=0;t<T*3;t++){const u=vu();I[t]=u===0?hw++:hw-u;}
 if(!N){const g=new THREE.BufferGeometry();g.setAttribute('position',new THREE.BufferAttribute(P,3));g.setIndex(new THREE.BufferAttribute(I,1));g.computeVertexNormals();N=g.getAttribute('normal').array;}
 G.push({V,T,P,N,U,I,B,Wt});}
// static meshes are merged per material; a material with a lot of triangles (rocks, cliffs, roads: all over the map) is
// also split per cell of the map, so the cells out of view are not drawn. Small materials stay whole: splitting every
// one tripled the draw calls.
const CS=MP?Math.max(256,MP.size/6):(R>260?160:1e9),byMat=new Map(),animMat=new Map();for(let i=0,nI=vu();i<nI;i++){const g=vu(),m=vu(),a=vu()-1,e=new Float32Array(12);for(let k=0;k<12;k++)e[k]=f();
 if(a<0){let b=byMat.get(m);if(!b)byMat.set(m,b={t:0,c:new Map()});b.t+=G[g]?G[g].T:0;const k=Math.floor(e[9]/CS)+'|'+Math.floor(e[11]/CS);if(!b.c.has(k))b.c.set(k,[]);b.c.get(k).push([g,e]);}
 else{const mp=animMat.has(a)?animMat.get(a):animMat.set(a,new Map()).get(a);if(!mp.has(m))mp.set(m,[]);mp.get(m).push([g,e]);}}
// doors: open time, then every moving part with its sampled open animation (the game's clip)
const doors=[];for(let i=0,n=vu();i<n;i++)doors.push({dur:f(),t:0,to:0,parts:[]});
const parts=[],tlParts=[];for(let i=0,n=vu();i<n;i++){const d=vu()-1,k=vu(),S=[];for(let j=0;j<k;j++){const e=[];for(let q=0;q<12;q++)e.push(f());const m4=new THREE.Matrix4().set(e[0],e[3],e[6],e[9],e[1],e[4],e[7],e[10],e[2],e[5],e[8],e[11],0,0,0,1),p=new THREE.Vector3(),q=new THREE.Quaternion(),s=new THREE.Vector3();m4.decompose(p,q,s);S.push({p,q,s});}
 const grp=new THREE.Group();grp.matrixAutoUpdate=false;scene.add(grp);const pt={d,S,grp,bvh:null,inv:new THREE.Matrix4()};parts.push(pt);if(d>=0&&doors[d])doors[d].parts.push(pt);else if(d<0)tlParts.push(pt);}
// players: skeletons on the timeline, then their skinned meshes
const rigs=[];for(let r=0,n=vu();r<n;r++){const NB=vu(),S=vu(),par=new Int32Array(NB);for(let b=0;b<NB;b++)par[b]=vu()-1;const vis=new Uint8Array(S),rp=new Float32Array(S*3),rq=new Float32Array(S*4);
 for(let k=0;k<S;k++){vis[k]=gb[o++];rp[k*3]=f();rp[k*3+1]=f();rp[k*3+2]=f();rq[k*4]=f();rq[k*4+1]=f();rq[k*4+2]=f();rq[k*4+3]=f();}
 const P=new Float32Array(S*NB*7);for(let b=0;b<NB;b++)for(let c=0;c<7;c++){let a=0;for(let k=0;k<S;k++){const z=gb[o+k]|gb[o+S+k]<<8,dd=(z>>>1)^-(z&1);a=(a+dd)<<16>>16;P[(k*NB+b)*7+c]=c<3?a/5000:a/32767;}o+=S*2;}
 rigs.push({NB,S,par,vis,rp,rq,P,world:new Float32Array(NB*16),visNow:false});}
const skins=[];for(let i=0,n=vu();i<n;i++){const g=vu(),m=vu(),r=vu(),nb=vu(),bones=[],inv=[];for(let k=0;k<nb;k++){const bb=vu(),e=[];for(let q=0;q<12;q++)e.push(f());bones.push(bb);inv.push(new THREE.Matrix4().set(e[0],e[3],e[6],e[9],e[1],e[4],e[7],e[10],e[2],e[5],e[8],e[11],0,0,0,1));}skins.push({g,m,r,bones,inv});}
// server spawns (trees, resources, loot): per model its parts, then every place it stands (x y z, rotation, size)
const SPN=[];for(let i=0,n=o<gb.length?vu():0;i<n;i++){const cat=gb[o++],np=vu(),ps=[];for(let k=0;k<np;k++){const g=vu(),m=vu(),e=[];for(let q=0;q<12;q++)e.push(f());ps.push({g,m,l:new THREE.Matrix4().set(e[0],e[3],e[6],e[9],e[1],e[4],e[7],e[10],e[2],e[5],e[8],e[11],0,0,0,1)});}
 const ni=vu(),X=new Float32Array(ni*8);for(let k=0;k<ni;k++){X[k*8]=f();X[k*8+1]=f();X[k*8+2]=f();for(let q=0;q<4;q++){X[k*8+3+q]=dv.getInt16(o,true)/32767;o+=2;}X[k*8+7]=f();}SPN.push({cat,ps,X,ni});}
await step(52,'Building the scene');
const model=new THREE.Group();scene.add(model);const cells=new Map();   // collision: the merged meshes of each cell (a BVH per cell, below)
const mx=new THREE.Matrix4(),nm=new THREE.Matrix3(),v=new THREE.Vector3();
function merge(list){let V=0,T=0;for(const [g] of list){V+=G[g].V;T+=G[g].T;}
 const P=new Float32Array(V*3),N=new Float32Array(V*3),U=new Float32Array(V*2),I=new Uint32Array(T*3);let vo=0,io=0;
 for(const [g,e] of list){const q=G[g];mx.set(e[0],e[3],e[6],e[9],e[1],e[4],e[7],e[10],e[2],e[5],e[8],e[11],0,0,0,1);nm.getNormalMatrix(mx);const flip=mx.determinant()<0;
  for(let i=0;i<q.V;i++){v.fromArray(q.P,i*3).applyMatrix4(mx).toArray(P,(vo+i)*3);v.fromArray(q.N,i*3).applyMatrix3(nm).normalize().toArray(N,(vo+i)*3);if(q.U){U[(vo+i)*2]=q.U[i*2];U[(vo+i)*2+1]=q.U[i*2+1];}}
  for(let t=0;t<q.T;t++){const a=q.I[t*3],b=q.I[t*3+1],c=q.I[t*3+2];I[io++]=vo+a;I[io++]=vo+(flip?c:b);I[io++]=vo+(flip?b:c);}
  vo+=q.V;}
 const geo=new THREE.BufferGeometry();geo.setAttribute('position',new THREE.BufferAttribute(P,3));geo.setAttribute('normal',new THREE.BufferAttribute(N,3));geo.setAttribute('uv',new THREE.BufferAttribute(U,2));geo.setIndex(new THREE.BufferAttribute(I,1));
 return {geo,P,I,V};}
function addMesh(parent,m,r){const mt=mats[m],mesh=new THREE.Mesh(r.geo,mt);mesh.castShadow=!mt.transparent;mesh.receiveShadow=true;if(mt.transparent)mesh.renderOrder=1;parent.add(mesh);}
const cellOf=k=>cells.get(k)||cells.set(k,[]).get(k);
for(const [m,b] of byMat){
 if(b.t<8000||b.c.size===1){const all=[];for(const l of b.c.values())for(const x of l)all.push(x);const r=merge(all);addMesh(model,m,r);cellOf(b.c.size===1?b.c.keys().next().value:'misc').push(r);}
 else for(const [ck,list] of b.c){const r=merge(list);addMesh(model,m,r);cellOf(ck).push(r);}}
for(const [a,mp] of animMat){const pt=parts[a];if(!pt)continue;const pp=[],pi=[];let pv=0;
 for(const [m,list] of mp){const r=merge(list);addMesh(pt.grp,m,r);pp.push(r.P);const ci=new Uint32Array(r.I.length);for(let k=0;k<r.I.length;k++)ci[k]=r.I[k]+pv;pi.push(ci);pv+=r.V;}
 let n=0,ni=0;for(const p of pp)n+=p.length;for(const i of pi)ni+=i.length;const P=new Float32Array(n),I=new Uint32Array(ni);n=0;ni=0;for(const p of pp){P.set(p,n);n+=p.length;}for(const i of pi){I.set(i,ni);ni+=i.length;}
 const g=new THREE.BufferGeometry();g.setAttribute('position',new THREE.BufferAttribute(P,3));g.setIndex(new THREE.BufferAttribute(I,1));pt.bvh=new MeshBVH(g,{maxLeafTris:8});}
for(const sk of skins){const q=G[sk.g];if(!q||!q.B)continue;const geo=new THREE.BufferGeometry();geo.setAttribute('position',new THREE.BufferAttribute(q.P,3));geo.setAttribute('normal',new THREE.BufferAttribute(q.N,3));if(q.U)geo.setAttribute('uv',new THREE.BufferAttribute(q.U,2));
 geo.setAttribute('skinIndex',new THREE.Uint8BufferAttribute(q.B,4));geo.setAttribute('skinWeight',new THREE.Uint8BufferAttribute(q.Wt,4,true));geo.setIndex(new THREE.BufferAttribute(q.I,1));
 const bones=sk.bones.map(()=>{const b=new THREE.Bone();b.matrixAutoUpdate=false;b.matrixWorldAutoUpdate=false;return b;});const mesh=new THREE.SkinnedMesh(geo,mats[sk.m]);mesh.bind(new THREE.Skeleton(bones,sk.inv),new THREE.Matrix4());
 mesh.frustumCulled=false;mesh.castShadow=true;mesh.receiveShadow=true;mesh.visible=false;scene.add(mesh);sk.mesh=mesh;sk.boneObjs=bones;}
const tP=new THREE.Vector3(),tQ=new THREE.Quaternion(),tS=new THREE.Vector3();
function pose(pt,t){const S=pt.S,fk=t*(S.length-1),i0=Math.min(S.length-1,Math.floor(fk)),i1=Math.min(S.length-1,i0+1);let w=fk-i0;if(S[i0].s.x===0||S[i1].s.x===0)w=w<0.5?0:1;
 tP.lerpVectors(S[i0].p,S[i1].p,w);tQ.slerpQuaternions(S[i0].q,S[i1].q,w);tS.lerpVectors(S[i0].s,S[i1].s,w);pt.grp.matrix.compose(tP,tQ,tS);pt.grp.matrixWorldNeedsUpdate=true;pt.inv.copy(pt.grp.matrix).invert();}
for(const pt of parts)pose(pt,0);
// ground: the editor's terrain material (splat layers with tiling, distance mix and biome tints) on the height patch
await step(72,'Ground');
let ground=null,sea=null,lakes=null,HM=null,mapN=0,mapC=1,mapH=0;const gch=[];let gL1=0,gL2=0;
if(MP){const n=MP.n,N2=n*n;mapN=n;mapH=MP.size/2;mapC=MP.size/(n-1);
 const unpack=(p,b,st)=>{const q=new Int32Array(N2),o=new Float32Array(N2);for(let k=0;k<N2;k++){const z=p[k]|(p[N2+k]<<8),r=(z>>>1)^-(z&1),x=k%n;let pr=0;if(x>0&&k>=n)pr=q[k-1]+q[k-n]-q[k-n-1];else if(x>0)pr=q[k-1];else if(k>=n)pr=q[k-n];q[k]=pr+r;o[k]=b+q[k]*st-O[1];}return o;};
 const grid=ys=>{const g=new THREE.BufferGeometry(),pos=new Float32Array(N2*3),uv=new Float32Array(N2*2);
  for(let i=0;i<n;i++)for(let j=0;j<n;j++){const k=i*n+j;pos[k*3]=-mapH+j*mapC-O[0];pos[k*3+1]=ys[k];pos[k*3+2]=-mapH+i*mapC-O[2];uv[k*2]=j/(n-1);uv[k*2+1]=i/(n-1);}
  const idx=new Uint32Array((n-1)*(n-1)*6);let t=0;for(let i=0;i<n-1;i++)for(let j=0;j<n-1;j++){const a=i*n+j,b=a+1,c=a+n,d=c+1;idx[t++]=a;idx[t++]=c;idx[t++]=b;idx[t++]=b;idx[t++]=c;idx[t++]=d;}
  g.setAttribute('position',new THREE.BufferAttribute(pos,3));g.setAttribute('uv',new THREE.BufferAttribute(uv,2));g.setIndex(new THREE.BufferAttribute(idx,1));g.computeVertexNormals();return g;};
 HM=unpack(await inflate('dh'),MP.h[0],MP.h[1]);
 const gm=new THREE.MeshStandardMaterial({roughness:0.95,metalness:0,envMapIntensity:0.3}),gt=texs[MP.ti];
 if(gt){const c=gt.clone();c.wrapS=c.wrapT=THREE.ClampToEdgeWrapping;c.colorSpace=THREE.SRGBColorSpace;c.needsUpdate=true;gm.map=c;}else gm.color.set(0x7a6a52);
 // close to the camera the ground picture is a few metres a pixel: fine grain from noise keeps it from looking flat
 gm.onBeforeCompile=sh=>{sh.vertexShader='varying vec3 vW;\n'+sh.vertexShader.replace('#include <begin_vertex>','#include <begin_vertex>\nvW=(modelMatrix*vec4(transformed,1.0)).xyz;');
  sh.fragmentShader='varying vec3 vW;\nfloat h21(vec2 p){p=fract(p*vec2(123.34,456.21));p+=dot(p,p+45.32);return fract(p.x*p.y);}\nfloat vn(vec2 p){vec2 i=floor(p),f=fract(p);f=f*f*(3.0-2.0*f);return mix(mix(h21(i),h21(i+vec2(1.0,0.0)),f.x),mix(h21(i+vec2(0.0,1.0)),h21(i+vec2(1.0,1.0)),f.x),f.y);}\n'
   +sh.fragmentShader.replace('#include <map_fragment>','#include <map_fragment>\n{float d=distance(cameraPosition,vW),k=1.0-smoothstep(50.0,420.0,d);float nz=vn(vW.xz*0.9)*0.6+vn(vW.xz*3.7)*0.4;diffuseColor.rgb*=1.0+(nz-0.5)*0.34*k;}');};
 // the ground in chunks of 128 cells: only the chunks in view are drawn, and far ones with every 2nd or 4th point. Each chunk
 // has its three levels in one index buffer (a draw range picks one) and a skirt round its edge that hides the seams
 // between levels. One mesh of two million triangles was drawn whole every frame.
 {const g0=grid(HM),gp=g0.getAttribute('position').array,gn=g0.getAttribute('normal').array,gu=g0.getAttribute('uv').array,CH=n>600?128:64,SK=mapC*10,sk=new Map(),sx=[],sn=[],su=[];let vN=N2;
  const low=k=>{let v=sk.get(k);if(v===undefined){v=vN++;sk.set(k,v);sx.push(gp[k*3],gp[k*3+1]-SK,gp[k*3+2]);sn.push(gn[k*3],gn[k*3+1],gn[k*3+2]);su.push(gu[k*2],gu[k*2+1]);}return v;};
  const todo=[];
  for(let i0=0;i0<n-1;i0+=CH)for(let j0=0;j0<n-1;j0+=CH){const i1=Math.min(n-1,i0+CH),j1=Math.min(n-1,j0+CH),rng=[];let cnt=0;
   for(const s of [1,2,4]){const qi=Math.ceil((i1-i0)/s),qj=Math.ceil((j1-j0)/s);cnt+=qi*qj*6+(qi+qj)*24;}
   const idx=new Uint32Array(cnt);let t=0;
   for(const s of [1,2,4]){const t0=t;
    for(let i=i0;i<i1;i+=s){const ii=Math.min(i1,i+s);for(let j=j0;j<j1;j+=s){const jj=Math.min(j1,j+s),a=i*n+j,b=i*n+jj,c=ii*n+j,d=ii*n+jj;idx[t++]=a;idx[t++]=c;idx[t++]=b;idx[t++]=b;idx[t++]=c;idx[t++]=d;}}
    const skirt=(a,b)=>{const a2=low(a),b2=low(b);idx[t++]=a;idx[t++]=b;idx[t++]=b2;idx[t++]=a;idx[t++]=b2;idx[t++]=a2;idx[t++]=a;idx[t++]=b2;idx[t++]=b;idx[t++]=a;idx[t++]=a2;idx[t++]=b2;};
    for(let j=j0;j<j1;j+=s){const jj=Math.min(j1,j+s);skirt(i0*n+j,i0*n+jj);skirt(i1*n+j,i1*n+jj);}
    for(let i=i0;i<i1;i+=s){const ii=Math.min(i1,i+s);skirt(i*n+j0,ii*n+j0);skirt(i*n+j1,ii*n+j1);}
    rng.push(t0,t-t0);}
   let y0=1e9,y1=-1e9;for(let i=i0;i<=i1;i+=4)for(let j=j0;j<=j1;j+=4){const y=HM[i*n+j];if(y<y0)y0=y;if(y>y1)y1=y;}
   y0-=SK;const cx=(gp[(i0*n+j0)*3]+gp[(i0*n+j1)*3])/2,cz=(gp[(i0*n+j0)*3+2]+gp[(i1*n+j0)*3+2])/2,hx=(j1-j0)*mapC/2,hz=(i1-i0)*mapC/2,hy=(y1-y0)/2+4;
   todo.push({idx,rng,sph:new THREE.Sphere(new THREE.Vector3(cx,(y0+y1)/2,cz),Math.hypot(hx,hy,hz))});}
  const P=new Float32Array(vN*3),Nn=new Float32Array(vN*3),U=new Float32Array(vN*2);P.set(gp);P.set(sx,N2*3);Nn.set(gn);Nn.set(sn,N2*3);U.set(gu);U.set(su,N2*2);
  const aP=new THREE.BufferAttribute(P,3),aN=new THREE.BufferAttribute(Nn,3),aU=new THREE.BufferAttribute(U,2);
  ground=new THREE.Group();scene.add(ground);gL1=mapC*200;gL2=mapC*520;
  for(const c of todo){const g=new THREE.BufferGeometry();g.setAttribute('position',aP);g.setAttribute('normal',aN);g.setAttribute('uv',aU);g.setIndex(new THREE.BufferAttribute(c.idx,1));g.boundingSphere=c.sph;g.setDrawRange(c.rng[0],c.rng[1]);
   const m=new THREE.Mesh(g,gm);m.receiveShadow=true;m.matrixAutoUpdate=false;ground.add(m);gch.push({g,rng:c.rng,sph:c.sph,lod:0});}
  g0.dispose();}
 if(MP.wet){const W=unpack(await inflate('dw'),MP.w[0],MP.w[1]),ys=new Float32Array(N2);for(let k=0;k<N2;k++)ys[k]=W[k]>HM[k]+0.05?W[k]:HM[k]-3;
  const lg=grid(ys),li=lg.index.array,wi=[];for(let t=0;t<li.length;t+=3)if(W[li[t]]>HM[li[t]]+0.05||W[li[t+1]]>HM[li[t+1]]+0.05||W[li[t+2]]>HM[li[t+2]]+0.05)wi.push(li[t],li[t+1],li[t+2]);lg.setIndex(wi);   // only the triangles with water: the rest fought the ground far away
  lakes=new THREE.Mesh(lg,waterMat(true));lakes.renderOrder=1;scene.add(lakes);}
 $('lGnd').lastChild.textContent=' Water';
}else if(M.g){const g=M.g,n=g.n,hp=await inflate('dh'),N2=n*n,q=new Int32Array(N2),H=new Float32Array(N2);
 for(let k=0;k<N2;k++){const z=hp[k]|(hp[N2+k]<<8),r=(z>>>1)^-(z&1),x=k%n;let pr=0;if(x>0&&k>=n)pr=q[k-1]+q[k-n]-q[k-n-1];else if(x>0)pr=q[k-1];else if(k>=n)pr=q[k-n];q[k]=pr+r;H[k]=g.h[0]+q[k]*g.h[1]-O[1];}
 const pos=new Float32Array(N2*3);for(let i=0;i<n;i++)for(let j=0;j<n;j++){const k=i*n+j;pos[k*3]=g.x0+j*g.c;pos[k*3+1]=H[k];pos[k*3+2]=g.z0+i*g.c;}
 let spl=null,A=0;if(g.sw){spl=await inflate('dc');A=g.sw*g.sh;}
 const holeAt=(x,z)=>{if(!spl)return false;const c=Math.floor((x-g.rect[0])/(g.rect[2]-g.rect[0])*g.sw),r=Math.floor((z-g.rect[1])/(g.rect[3]-g.rect[1])*g.sh);if(c<0||r<0||c>=g.sw||r>=g.sh)return false;return spl[A*12+r*g.sw+c]<128;};
 const idx=[],cidx=[];for(let i=0;i<n-1;i++)for(let j=0;j<n-1;j++){const a=i*n+j,b=a+1,c=a+n,d=c+1;idx.push(a,c,b,b,c,d);
  if(!holeAt(pos[a*3]+g.c*0.5,pos[a*3+2]+g.c*0.5))cidx.push(a,c,b,b,c,d);}
 const gg=new THREE.BufferGeometry();gg.setAttribute('position',new THREE.BufferAttribute(pos,3));gg.setIndex(idx);gg.computeVertexNormals();
 let gm;
 if(spl){const dt=(arr,fmt)=>{const t=new THREE.DataTexture(arr,g.sw,g.sh,fmt);t.magFilter=t.minFilter=THREE.LinearFilter;t.unpackAlignment=1;t.needsUpdate=true;return t;};
  const U={s0:{value:dt(spl.subarray(0,A*4),THREE.RGBAFormat)},s1:{value:dt(spl.subarray(A*4,A*8),THREE.RGBAFormat)},bi:{value:dt(spl.subarray(A*8,A*12),THREE.RGBAFormat)},al:{value:dt(spl.subarray(A*12,A*13),THREE.RedFormat)},
   rect:{value:new THREE.Vector4(g.rect[0],g.rect[1],g.rect[2]-g.rect[0],g.rect[3]-g.rect[1])},org:{value:new THREE.Vector2(O[0],O[2])},til:{value:g.til},mixp:{value:g.mix.map(a=>new THREE.Vector3(a[0],a[1],a[2]))},tints:{value:g.tint.map(a=>new THREE.Vector3(a[0],a[1],a[2]))},jun:{value:g.jun?1:0}};
  for(let k=0;k<8;k++)U['t'+k]={value:texs[g.lay[k]]};
  gm=new THREE.MeshStandardMaterial({roughness:0.95,metalness:0,envMapIntensity:0.3});
  gm.onBeforeCompile=sh=>{Object.assign(sh.uniforms,U);
   sh.vertexShader='varying vec3 vW;\n'+sh.vertexShader.replace('#include <begin_vertex>','#include <begin_vertex>\nvW=(modelMatrix*vec4(transformed,1.0)).xyz;');
   sh.fragmentShader=`varying vec3 vW;uniform sampler2D s0,s1,bi,al,t0,t1,t2,t3,t4,t5,t6,t7;uniform vec4 rect;uniform vec2 org;uniform float til[8];uniform vec3 mixp[8];uniform vec3 tints[40];uniform float jun;
vec3 lay(sampler2D t,int i,vec2 tuv,float d,vec4 bw,float jg){vec2 uv=tuv/til[i];vec3 a=texture2D(t,uv).rgb;float m=clamp((d-mixp[i].y)/max(mixp[i].z,0.001),0.0,1.0);if(m>0.0)a=mix(a,texture2D(t,uv*mixp[i].x).rgb,m);int o=i*5;return a*(tints[o]*bw.r+tints[o+1]*bw.g+tints[o+2]*bw.b+tints[o+3]*bw.a+tints[o+4]*jg);}
`+sh.fragmentShader.replace('#include <map_fragment>',`{vec2 cu=(vW.xz-rect.xy)/rect.zw;if(texture2D(al,cu).r<0.5)discard;vec4 a0=texture2D(s0,cu),a1=texture2D(s1,cu),bw=texture2D(bi,cu);float bs=bw.r+bw.g+bw.b+bw.a,jg;
if(bs<0.001){bw=jun>0.5?vec4(0.0):vec4(0.0,1.0,0.0,0.0);jg=jun>0.5?1.0:0.0;}else jg=max(0.0,1.0-bs);
float d=distance(cameraPosition,vW);vec2 tuv=vec2(vW.x+org.x,-(vW.z+org.y));vec3 c=vec3(0.0);
if(a0.r>0.002)c+=lay(t0,0,tuv,d,bw,jg)*a0.r;if(a0.g>0.002)c+=lay(t1,1,tuv,d,bw,jg)*a0.g;if(a0.b>0.002)c+=lay(t2,2,tuv,d,bw,jg)*a0.b;if(a0.a>0.002)c+=lay(t3,3,tuv,d,bw,jg)*a0.a;
if(a1.r>0.002)c+=lay(t4,4,tuv,d,bw,jg)*a1.r;if(a1.g>0.002)c+=lay(t5,5,tuv,d,bw,jg)*a1.g;if(a1.b>0.002)c+=lay(t6,6,tuv,d,bw,jg)*a1.b;if(a1.a>0.002)c+=lay(t7,7,tuv,d,bw,jg)*a1.a;
float sw=a0.r+a0.g+a0.b+a0.a+a1.r+a1.g+a1.b+a1.a;diffuseColor.rgb=sw<0.001?vec3(0.106):min(c,vec3(0.9));}`);};
 }else gm=new THREE.MeshStandardMaterial({color:0x7a6a52,roughness:0.95,metalness:0});
 ground=new THREE.Mesh(gg,gm);ground.receiveShadow=true;ground.castShadow=true;scene.add(ground);
 cells.set('ground',[{P:pos,I:new Uint32Array(cidx),V:N2}]);
 // water over the patch only where the map has it (lakes, rivers, the sea on ocean topology), like the whole-map view
 if(g.wet){const wp=await inflate('dw'),wq=new Int32Array(N2),W=new Float32Array(N2);
  for(let k=0;k<N2;k++){const z=wp[k]|(wp[N2+k]<<8),r=(z>>>1)^-(z&1),x=k%n;let pr=0;if(x>0&&k>=n)pr=wq[k-1]+wq[k-n]-wq[k-n-1];else if(x>0)pr=wq[k-1];else if(k>=n)pr=wq[k-n];wq[k]=pr+r;W[k]=g.w[0]+wq[k]*g.w[1]-O[1];}
  const wpos=new Float32Array(N2*3);for(let k=0;k<N2;k++){const wet=W[k]>H[k]+0.05;wpos[k*3]=pos[k*3];wpos[k*3+1]=wet?W[k]:H[k]-3;wpos[k*3+2]=pos[k*3+2];}
  const wi=[];for(let t=0;t<idx.length;t+=3){const a=idx[t],b=idx[t+1],c=idx[t+2];if(W[a]>H[a]+0.05||W[b]>H[b]+0.05||W[c]>H[c]+0.05)wi.push(a,b,c);}
  const wg=new THREE.BufferGeometry();wg.setAttribute('position',new THREE.BufferAttribute(wpos,3));wg.setIndex(wi);wg.computeVertexNormals();
  lakes=new THREE.Mesh(wg,waterMat(true));lakes.renderOrder=1;scene.add(lakes);}
}else if(!MP)$('lGnd').style.display='none';
if(M.sea){const sz=R*30+4000;let sg=new THREE.PlaneGeometry(sz,sz);
 // whole map: the sea only round the map; inside it the water grid has the ocean (ocean topology, not everything below 0)
 // a ground patch: the sea round it only (its own water grid has the sea on it)
 if(!MP&&M.g){const g=M.g,cx=(BX[0]+BX[3])/2,cz=(BX[2]+BX[5])/2,e=g.c*(g.n-1),x0=g.x0-cx,x1=g.x0+e-cx,z0=g.z0-cz,z1=g.z0+e-cz,sh=new THREE.Shape([new THREE.Vector2(-sz/2,-sz/2),new THREE.Vector2(sz/2,-sz/2),new THREE.Vector2(sz/2,sz/2),new THREE.Vector2(-sz/2,sz/2)]);
  sh.holes.push(new THREE.Path([new THREE.Vector2(x0,-z1),new THREE.Vector2(x0,-z0),new THREE.Vector2(x1,-z0),new THREE.Vector2(x1,-z1)]));sg=new THREE.ShapeGeometry(sh);}
 if(MP){const cx=(BX[0]+BX[3])/2,cz=(BX[2]+BX[5])/2,x0=-mapH-O[0]-cx,x1=mapH-O[0]-cx,z0=-mapH-O[2]-cz,z1=mapH-O[2]-cz,sh=new THREE.Shape([new THREE.Vector2(-sz/2,-sz/2),new THREE.Vector2(sz/2,-sz/2),new THREE.Vector2(sz/2,sz/2),new THREE.Vector2(-sz/2,sz/2)]);
  sh.holes.push(new THREE.Path([new THREE.Vector2(x0,-z1),new THREE.Vector2(x0,-z0),new THREE.Vector2(x1,-z0),new THREE.Vector2(x1,-z1)]));sg=new THREE.ShapeGeometry(sh);}
 sea=new THREE.Mesh(sg,waterMat(false));sea.rotation.x=-Math.PI/2;sea.position.set((BX[0]+BX[3])/2,-O[1]+0.02,(BX[2]+BX[5])/2);scene.add(sea);$('lGnd').style.display='';
 const bed=new THREE.Mesh(new THREE.PlaneGeometry(sz,sz),new THREE.MeshBasicMaterial({color:0x0c2733}));bed.rotation.x=-Math.PI/2;bed.position.set(sea.position.x,-O[1]-(MP||M.g?40:6),sea.position.z);scene.add(bed);}
else{   // inland: flat land out to the haze, not the sky under the horizon
 let fy=BX[1];if(ground&&!MP){const pa=ground.geometry.getAttribute('position');for(let k=0;k<pa.count;k+=7)fy=Math.min(fy,pa.getY(k));}
 const fl=new THREE.Mesh(new THREE.CircleGeometry(R*30+4000,48),new THREE.MeshStandardMaterial({color:0x5d5a48,roughness:1,metalness:0}));fl.rotation.x=-Math.PI/2;fl.position.set((BX[0]+BX[3])/2,fy-0.6,(BX[2]+BX[5])/2);fl.receiveShadow=true;scene.add(fl);}
// collision / picking: a BVH per cell, made one cell a frame once the view is up (one BVH over everything held the page for
// seconds before the first picture); walking or using a door finishes them at once
const CB=[],cbQ=[...cells.values()];
function cbStep(){const rs=cbQ.shift();if(!rs)return;let cv=0,ci=0;for(const r of rs){cv+=r.V*3;ci+=r.I.length;}if(!ci)return;const CP=new Float32Array(cv),CI=new Uint32Array(ci);cv=0;ci=0;
 for(const r of rs){CP.set(r.P.subarray(0,r.V*3),cv);const o=cv/3;for(let k=0;k<r.I.length;k++)CI[ci+k]=r.I[k]+o;cv+=r.V*3;ci+=r.I.length;}
 const cg=new THREE.BufferGeometry();cg.setAttribute('position',new THREE.BufferAttribute(CP,3));cg.setIndex(new THREE.BufferAttribute(CI,1));cg.computeBoundingBox();CB.push({bvh:new MeshBVH(cg,{maxLeafTris:8}),box:cg.boundingBox});}
function cbAll(){while(cbQ.length)cbStep();}
function castAll(ray,far=1e9){let best=null,bd=far;for(const c of CB){if(!ray.intersectsBox(c.box))continue;const h=c.bvh.raycastFirst(ray,THREE.DoubleSide,0,bd);if(h&&h.distance<=bd){bd=h.distance;best=h;}}return best;}
// whole map: the ground is a height grid (bilinear, like its mesh), not in the BVH
function hAt(x,z){if(!HM)return -1e9;const fj=Math.min(Math.max((x+O[0]+mapH)/mapC,0),mapN-1.001),fi=Math.min(Math.max((z+O[2]+mapH)/mapC,0),mapN-1.001),j=fj|0,i=fi|0,u=fj-j,v=fi-i,k=i*mapN+j;
 return(HM[k]*(1-u)+HM[k+1]*u)*(1-v)+(HM[k+mapN]*(1-u)+HM[k+mapN+1]*u)*v;}
function marchH(r,maxT){const o=r.origin,d=r.direction,st=Math.max(mapC*0.5,0.5),top=MP.top-O[1]+5;if(o.y<=hAt(o.x,o.z))return 0;let t=0,prev=0;
 for(let s=0;s<30000&&t<=maxT;s++){const y=o.y+d.y*t;if(y<=hAt(o.x+d.x*t,o.z+d.z*t)){let a=prev,b=t;for(let k=0;k<16;k++){const m=(a+b)/2;if(o.y+d.y*m<=hAt(o.x+d.x*m,o.z+d.z*m))b=m;else a=m;}return b;}
  if(d.y>=0&&y>top)return null;prev=t;t+=st*(1+t/300);}return null;}
function hit(ray,far=1e9){const h=castAll(ray,far);let p=h?h.point:null;
 if(HM){const t=marchH(ray,p?h.distance:far);if(t!==null)p=ray.at(t,new THREE.Vector3());}return p;}
// sun and shadow box
const SD=new THREE.Vector3();let shC=new THREE.Vector3(),shR=0;
const sunK=new THREE.Color();
function setSun(){const a=+$('sun').value*Math.PI/180,el=+$('tod').value*Math.PI/180;SD.set(Math.cos(a)*Math.cos(el),Math.sin(el),Math.sin(a)*Math.cos(el));
 skyObj.material.uniforms.sunPosition.value.copy(SD);sky2.material.uniforms.sunPosition.value.copy(SD);
 const k=Math.min(1,Math.max(0,(el-0.04)/0.5));   // 0 at the horizon, 1 from about 30° up: warm and dim to white and bright
 sun.color.setRGB(1,0.70+0.25*k,0.46+0.44*k);sun.intensity=1.0+3.4*k;hemi.intensity=0.5+0.65*k;hemi.color.setRGB(0.9-0.03*k,0.82+0.09*k,0.78+0.18*k);
 fogC.setRGB(0.80-0.20*k,0.66+0.08*k,0.56+0.30*k);renderer.toneMappingExposure=0.5+0.1*k;
 envAt=performance.now();shDirty=true;}
const shN=new THREE.Vector3();
function shadowAt(c,r){const sc=sun.shadow.camera;if(Math.abs(r-shR)>0.01){sc.left=-r;sc.right=r;sc.top=r;sc.bottom=-r;sc.near=0.5;sc.far=r*4+400;sc.updateProjectionMatrix();shR=r;shDirty=true;}
 const step=r*2/smap*4;shN.set(Math.round(c.x/step)*step,Math.round(c.y/step)*step,Math.round(c.z/step)*step);if(!shDirty&&shN.distanceToSquared(shC)<1e-8)return;
 shC.copy(shN);sun.target.position.copy(shC);sun.position.copy(shC).addScaledVector(SD,r*2+150);renderer.shadowMap.needsUpdate=true;shDirty=false;}
setSun();envNow();$('sun').oninput=setSun;$('tod').oninput=setSun;
$('cSh').onchange=e=>{renderer.shadowMap.enabled=e.target.checked;shDirty=true;scene.traverse(x=>{if(x.material){const a=[].concat(x.material);a.forEach(m=>m.needsUpdate=true);}});};
// Trees / Resources / Loot: built when first switched on. Per cell of the map: the real models near the camera (instanced),
// simple shapes further away (a cone for a tree, a stone, a box), so a whole forest costs a few thousand triangles from afar.
const spOn=[null,null,null],SPC=MP?Math.max(256,MP.size/7):1e9,SPND=[230,160,160];
const spFarGeo=[()=>{const g=new THREE.ConeGeometry(0.2,1,6);g.translate(0,0.55,0);return g;},()=>{const g=new THREE.IcosahedronGeometry(0.5,0);g.translate(0,0.35,0);return g;},()=>{const g=new THREE.BoxGeometry(1,0.8,1);g.translate(0,0.4,0);return g;}];
const spFarCol=[0x2f5a2a,0x8a8f96,0x3f86c9],spGeo=new Map();
function spGeoOf(gi){let g=spGeo.get(gi);if(!g){const q=G[gi];g=new THREE.BufferGeometry();g.setAttribute('position',new THREE.BufferAttribute(q.P,3));g.setAttribute('normal',new THREE.BufferAttribute(q.N,3));if(q.U)g.setAttribute('uv',new THREE.BufferAttribute(q.U,2));g.setIndex(new THREE.BufferAttribute(q.I,1));spGeo.set(gi,g);}return g;}
function spBuild(ci){const root=new THREE.Group();scene.add(root);const cells=new Map(),fg=spFarGeo[ci](),fm=new THREE.MeshLambertMaterial({color:spFarCol[ci]});
 const p=new THREE.Vector3(),q=new THREE.Quaternion(),s=new THREE.Vector3(),m4=new THREE.Matrix4(),qi=new THREE.Quaternion();
 SPN.forEach((t,ti)=>{if(t.cat!==ci||!t.ni)return;let h=1;if(t.ps[0]){const P=G[t.ps[0].g].P;let y0=1e9,y1=-1e9;for(let k=1;k<P.length;k+=3){if(P[k]<y0)y0=P[k];if(P[k]>y1)y1=P[k];}h=Math.max(0.6,y1-y0);}
  for(let k=0;k<t.ni;k++){const key=Math.floor(t.X[k*8]/SPC)+'|'+Math.floor(t.X[k*8+2]/SPC);let c=cells.get(key);if(!c){c={by:new Map(),far:[],box:new THREE.Box3()};cells.set(key,c);}
   let l=c.by.get(ti);if(!l){l=[];c.by.set(ti,l);}l.push(k);c.far.push(ti,k,h);c.box.expandByPoint(p.set(t.X[k*8],t.X[k*8+1],t.X[k*8+2]));}});
 const list=[];
 for(const c of cells.values()){const n=c.far.length/3,far=new THREE.InstancedMesh(fg,fm,n);
  for(let i=0;i<n;i++){const t=SPN[c.far[i*3]],k=c.far[i*3+1],hh=c.far[i*3+2]*t.X[k*8+7];p.set(t.X[k*8],t.X[k*8+1],t.X[k*8+2]);s.set(hh,hh,hh);far.setMatrixAt(i,m4.compose(p,qi,s));}
  far.instanceMatrix.needsUpdate=true;root.add(far);
  const near=new THREE.Group();near.visible=false;root.add(near);
  for(const [ti,l] of c.by){const t=SPN[ti];for(const pr of t.ps){const mt=mats[pr.m];if(!mt)continue;const im=new THREE.InstancedMesh(spGeoOf(pr.g),mt,l.length);
    for(let i=0;i<l.length;i++){const k=l[i],sc=t.X[k*8+7];p.set(t.X[k*8],t.X[k*8+1],t.X[k*8+2]);q.set(t.X[k*8+3],t.X[k*8+4],t.X[k*8+5],t.X[k*8+6]).normalize();s.set(sc,sc,sc);im.setMatrixAt(i,m4.compose(p,q,s).multiply(pr.l));}
    im.instanceMatrix.needsUpdate=true;im.castShadow=!mt.transparent;im.receiveShadow=true;near.add(im);}}
  const sp=c.box.getBoundingSphere(new THREE.Sphere());list.push({far,near,c:sp.center,r:sp.radius});}
 return{root,list};}
function spTick(){for(let ci=0;ci<3;ci++){const g=spOn[ci];if(!g||!g.root.visible)continue;for(const c of g.list){const nr=c.c.distanceTo(cam.position)-c.r<SPND[ci];if(nr!==c.near.visible){c.near.visible=nr;c.far.visible=!nr;shDirty=true;}}}}
for(let ci=0;ci<3;ci++){if(!SPN.some(t=>t.cat===ci&&t.ni))continue;$('lS'+ci).style.display='';
 $('cS'+ci).onchange=e=>{if(e.target.checked&&!spOn[ci])spOn[ci]=spBuild(ci);if(spOn[ci])spOn[ci].root.visible=e.target.checked;shDirty=true;};}
$('cGnd').onchange=e=>{if(ground&&!MP)ground.visible=e.target.checked;if(sea)sea.visible=e.target.checked;if(lakes)lakes.visible=e.target.checked;shDirty=true;};
// full screen (also from inside an iframe with allow="fullscreen")
const fsEl=document.documentElement,fsReq=fsEl.requestFullscreen||fsEl.webkitRequestFullscreen;
if(!fsReq||!(document.fullscreenEnabled||document.webkitFullscreenEnabled))$('bFs').style.display='none';
$('bFs').onclick=()=>{if(document.fullscreenElement||document.webkitFullscreenElement)(document.exitFullscreen||document.webkitExitFullscreen).call(document);else{const r=fsReq.call(fsEl);if(r&&r.catch)r.catch(()=>{});}};
const small=()=>touch||innerWidth<700||innerHeight<520;
if(M.g0){$('cGnd').checked=false;if(ground)ground.visible=false;if(sea)sea.visible=false;}
if(M.tl){
// ---- demo playback: timeline, players, cameras (third person / first person / free look attached to the player) ----
const TL=M.tl,PL=M.pl||[],DUR=TL.dur,NS=TL.n,cnv=renderer.domElement,keys={};
const K=c=>!!keys[c],gameXYZ=p=>`X ${(p.x+O[0]).toFixed(1)}  Y ${(p.y+O[1]).toFixed(1)}  Z ${(-(p.z+O[2])).toFixed(1)}`;
let T=0,playing=true,speed=1,tgt=Math.max(0,M.tgt||0),mode='orbit',locked=false,drag=false,touchUI=touch;
let cyaw=0,cpitch=-0.25,cdist=4.5,fyaw=0,fpitch=0,orbA=0;const off=new THREE.Vector3(2,1.2,3),tv3=new THREE.Vector3(),tv4=new THREE.Vector3(),eyeV=new THREE.Vector3();
// the players' eyes (sampled) at the current time
function eyeAt(pi,frac,out){const e=PL[pi].e,fk=frac*(NS-1),i0=Math.min(NS-1,Math.floor(fk)),i1=Math.min(NS-1,i0+1),w=fk-i0;
 const a=i0*6,b=i1*6;out.set(e[a]+(e[b]-e[a])*w,e[a+1]+(e[b+1]-e[a+1])*w,e[a+2]+(e[b+2]-e[a+2])*w);
 let dy=e[b+3]-e[a+3];if(dy>Math.PI)dy-=2*Math.PI;if(dy<-Math.PI)dy+=2*Math.PI;return{yaw:e[a+3]+dy*w,pitch:e[a+4]+(e[b+4]-e[a+4])*w,vis:e[(w<0.5?a:b)+5]>0};}
// skinned avatars: every bone's world matrix from the sampled skeleton
const pM=new THREE.Matrix4(),qa=new THREE.Quaternion(),qb=new THREE.Quaternion(),pa=new THREE.Vector3(),pb=new THREE.Vector3(),m4=new THREE.Matrix4(),rootM=new THREE.Matrix4(),one=new THREE.Vector3(1,1,1);
function rigPose(rg,frac){const fk=frac*(rg.S-1),i0=Math.min(rg.S-1,Math.floor(fk)),i1=Math.min(rg.S-1,i0+1),w=fk-i0;rg.visNow=rg.vis[w<0.5?i0:i1]>0;if(!rg.visNow)return;
 pa.fromArray(rg.rp,i0*3).lerp(pb.fromArray(rg.rp,i1*3),w);qa.fromArray(rg.rq,i0*4).slerp(qb.fromArray(rg.rq,i1*4),w);rootM.compose(pa,qa,one);
 const NB=rg.NB,P=rg.P;for(let b=0;b<NB;b++){const o0=(i0*NB+b)*7,o1=(i1*NB+b)*7;
  pa.set(P[o0]+(P[o1]-P[o0])*w,P[o0+1]+(P[o1+1]-P[o0+1])*w,P[o0+2]+(P[o1+2]-P[o0+2])*w);
  qa.set(P[o0+3]+(P[o1+3]-P[o0+3])*w,P[o0+4]+(P[o1+4]-P[o0+4])*w,P[o0+5]+(P[o1+5]-P[o0+5])*w,P[o0+6]+(P[o1+6]-P[o0+6])*w).normalize();
  m4.compose(pa,qa,one);const pp=rg.par[b];if(pp>=0&&pp<b)m4.premultiply(pM.fromArray(rg.world,pp*16));else m4.premultiply(rootM);m4.toArray(rg.world,b*16);}}
function applyTime(){const frac=DUR>0?Math.min(1,Math.max(0,T/DUR)):0;for(const pt of tlParts)pose(pt,frac);for(const rg of rigs)rigPose(rg,frac);
 for(const sk of skins){if(!sk.mesh)continue;const rg=rigs[sk.r];sk.mesh.visible=!!(rg&&rg.visNow)&&!(mode==='first'&&PL[tgt]&&PL[tgt].rig===sk.r);if(!sk.mesh.visible)continue;
  for(let k=0;k<sk.boneObjs.length;k++)sk.boneObjs[k].matrixWorld.fromArray(rg.world,sk.bones[k]*16);}
 shotsAt(T);return frac;}
// shots: a tracer from the muzzle to the impact while the bullet flies
const SH=M.sh||[],shGeo=new THREE.BufferGeometry(),shPos=new Float32Array(Math.max(1,SH.length)*6);shGeo.setAttribute('position',new THREE.BufferAttribute(shPos,3));
const shLine=new THREE.LineSegments(shGeo,new THREE.LineBasicMaterial({color:0xffd27a,transparent:true,opacity:0.9}));shLine.frustumCulled=false;scene.add(shLine);
function shotsAt(t){let n=0;for(const s of SH){const fl=Math.max(0.06,s[7])*1000;if(t<s[0]||t>s[0]+fl+60)continue;const k=Math.min(1,(t-s[0])/fl),k0=Math.max(0,k-0.35);
 for(let j=0;j<3;j++){shPos[n*6+j]=s[1+j]+(s[4+j]-s[1+j])*k0;shPos[n*6+3+j]=s[1+j]+(s[4+j]-s[1+j])*k;}n++;}shGeo.setDrawRange(0,n*2);shGeo.attributes.position.needsUpdate=true;}
// player names over their heads
const lw=document.createElement('div');lw.id='labels';lw.style.cssText='position:absolute;inset:0;pointer-events:none;overflow:hidden';document.body.appendChild(lw);
const labs=PL.map(p=>{const d=document.createElement('div');d.textContent=p.n;d.style.cssText='position:absolute;transform:translate(-50%,-100%);white-space:nowrap;font:600 12px system-ui;color:#fff;text-shadow:0 0 3px #000,0 0 6px #000';lw.appendChild(d);return d;});
// timeline bar
const bar=document.createElement('div');bar.className='tl glass';
bar.innerHTML='<button id="dPlay" style="min-width:40px">❚❚</button><input id="dTime" type="range" min="0" max="1000" value="0" style="flex:1"><span id="dTxt" style="font-variant-numeric:tabular-nums;min-width:86px"></span><select id="dSpd"><option value="0.25">¼×</option><option value="0.5">½×</option><option value="1" selected>1×</option><option value="2">2×</option><option value="4">4×</option></select><select id="dPl"></select>';
document.body.appendChild(bar);renderer.shadowMap.autoUpdate=true;   // players and timeline parts move every frame
PL.forEach((p,i)=>{const o=document.createElement('option');o.value=i;o.textContent=p.n;$('dPl').appendChild(o);});$('dPl').value=tgt;
const fmt=ms=>{const s=Math.max(0,ms)/1000;return `${Math.floor(s/60)}:${(s%60).toFixed(1).padStart(4,'0')}`;};
$('dPlay').onclick=()=>{playing=!playing;if(playing&&T>=DUR)T=0;};$('dSpd').onchange=e=>speed=+e.target.value;$('dPl').onchange=e=>{tgt=+e.target.value;};
let scrub=false;$('dTime').addEventListener('pointerdown',()=>scrub=true);addEventListener('pointerup',()=>scrub=false);$('dTime').oninput=e=>{T=e.target.value/1000*DUR;};
// mode buttons: Third person / First person / Free look (the panel's buttons, relabelled)
$('bOrb').textContent='Third person';$('bFly').textContent='First person';$('bWalk').textContent='Free look';
function setMode(m){mode=m;for(const [b,n] of [['bOrb','third'],['bFly','first'],['bWalk','free']])$(b).classList.toggle('on',m===n);if(m!=='free'&&m!=='third'&&document.pointerLockElement)document.exitPointerLock();
 if(m==='free'){off.copy(cam.position).sub(eyeV);cam.getWorldDirection(tv3);fyaw=Math.atan2(-tv3.x,-tv3.z);fpitch=Math.asin(Math.max(-1,Math.min(1,tv3.y)));}ui();}
function takeControl(){if(mode==='orbit'){cyaw=orbA;setMode('third');}}
$('bOrb').onclick=()=>setMode('third');$('bFly').onclick=()=>setMode('first');$('bWalk').onclick=()=>setMode('free');
function ui(){$('cross').style.display=mode==='first'||mode==='free'&&locked?'block':'none';$('hint').style.display=(mode==='free'||mode==='third')&&!locked&&!touchUI?'block':'none';
 $('tc').style.display=mode==='free'&&touchUI?'block':'none';$('tUse').style.display='none';$('tUp').textContent='Up';$('tDn').textContent='Down';
 $('help').textContent=touchUI?{orbit:'The camera turns round the player. Touch to take control.',third:'Drag: turn round the player · pinch or the wheel: distance',first:'The player\'s own view',free:'Left thumb: move round the player · Right thumb: look · Up / Down'}[mode]
  :{orbit:'The camera turns round the player. Click, drag or press a key to take control.',third:'Click: mouse look (Esc gives the mouse back) · drag: turn · wheel: distance · 1/2/3: modes · Space: play / pause · ← →: 5 s',first:'The player\'s own view · 1/2/3: modes · Space: play / pause · ← →: 5 s',free:'Click: mouse look (Esc gives it back) · WASD: move (stays with the player) · E / Q: up / down · Shift: fast · Space: play / pause'}[mode];}
document.querySelectorAll('#ui button,#tc button').forEach(b=>{b.tabIndex=-1;});
$('bMore').onclick=()=>{const m=$('more'),hide=m.style.display!=='none';m.style.display=hide?'none':'';$('bMore').textContent=hide?'More ▾':'Less ▴';};
if(small()){$('more').style.display='none';$('bMore').textContent='More ▾';}
addEventListener('keydown',e=>{keys[e.code]=true;if(e.target&&e.target.tagName==='SELECT')return;
 if(e.code==='Space'){e.preventDefault();playing=!playing;if(playing&&T>=DUR)T=0;}
 if(e.code==='ArrowLeft')T=Math.max(0,T-5000);if(e.code==='ArrowRight')T=Math.min(DUR,T+5000);
 if(e.code==='Digit1'){takeControl();setMode('third');}if(e.code==='Digit2'){takeControl();setMode('first');}if(e.code==='Digit3'){takeControl();setMode('free');}
 if(['KeyW','KeyA','KeyS','KeyD','KeyQ','KeyE'].includes(e.code)){touchUI=false;takeControl();if(mode==='third')setMode('free');}});
addEventListener('keyup',e=>{keys[e.code]=false;});addEventListener('blur',()=>{for(const k in keys)keys[k]=false;drag=false;});
function lockMouse(){if(touchUI)return;try{const r=cnv.requestPointerLock();if(r&&r.catch)r.catch(()=>{});}catch(e){}}
document.addEventListener('pointerlockchange',()=>{locked=document.pointerLockElement===cnv;ui();});
cnv.addEventListener('contextmenu',e=>e.preventDefault());
const look=(dx,dy,k)=>{if(mode==='third'||mode==='orbit'){cyaw-=dx*k;cpitch=Math.max(-1.45,Math.min(1.2,cpitch-dy*k));}else if(mode==='free'){fyaw-=dx*k;fpitch=Math.max(-1.55,Math.min(1.55,fpitch-dy*k));}};
const tm={x:0,y:0};let stick=null,lookT=null,pinch=null,tUpH=false,tDnH=false,tRun=false;
cnv.addEventListener('pointerdown',e=>{if(e.pointerType==='touch'){touchUI=true;takeControl();try{cnv.setPointerCapture(e.pointerId);}catch(x){}
  if(mode==='free'&&e.clientX<innerWidth*0.45&&!stick){stick={id:e.pointerId,sx:e.clientX,sy:e.clientY};const b=$('stick');b.style.left=e.clientX+'px';b.style.top=e.clientY+'px';b.style.display='block';}
  else if(!lookT)lookT={id:e.pointerId,x:e.clientX,y:e.clientY};else pinch={id:e.pointerId,x:e.clientX,y:e.clientY,d:Math.hypot(e.clientX-lookT.x,e.clientY-lookT.y),d0:cdist};ui();return;}
 touchUI=false;takeControl();drag=true;if(e.button===0&&mode!=='first')lockMouse();ui();});
addEventListener('pointerup',e=>{if(e.pointerType!=='touch')drag=false;});
cnv.addEventListener('pointermove',e=>{if(e.pointerType==='touch'){if(stick&&e.pointerId===stick.id){let dx=e.clientX-stick.sx,dy=e.clientY-stick.sy;const l=Math.hypot(dx,dy),mx=55;if(l>mx){dx*=mx/l;dy*=mx/l;}tm.x=dx/mx;tm.y=-dy/mx;$('knob').style.transform=`translate(calc(-50% + ${dx}px),calc(-50% + ${dy}px))`;}
  else if(pinch&&e.pointerId===pinch.id&&lookT){const d=Math.hypot(e.clientX-lookT.x,e.clientY-lookT.y);cdist=Math.max(1.2,Math.min(60,pinch.d0*pinch.d/Math.max(10,d)));}
  else if(lookT&&e.pointerId===lookT.id){look(e.clientX-lookT.x,e.clientY-lookT.y,0.006);lookT.x=e.clientX;lookT.y=e.clientY;}return;}
 if(locked||drag)look(e.movementX,e.movementY,0.0025);});
const tEnd=e=>{if(e.pointerType!=='touch')return;if(stick&&e.pointerId===stick.id){stick=null;tm.x=tm.y=0;$('stick').style.display='none';}if(lookT&&e.pointerId===lookT.id)lookT=null;if(pinch&&e.pointerId===pinch.id)pinch=null;};
cnv.addEventListener('pointerup',tEnd);cnv.addEventListener('pointercancel',tEnd);
cnv.addEventListener('wheel',e=>{if(EMB&&mode==='orbit')return;e.preventDefault();touchUI=false;takeControl();cdist=Math.max(1.2,Math.min(60,cdist*(e.deltaY<0?0.85:1.18)));},{passive:false});
const hold=(id,set)=>{const b=$(id);b.addEventListener('pointerdown',e=>{e.preventDefault();e.stopPropagation();try{b.setPointerCapture(e.pointerId);}catch(x){}set(true);});for(const ev of ['pointerup','pointercancel','lostpointercapture'])b.addEventListener(ev,()=>set(false));};
hold('tUp',v=>tUpH=v);hold('tDn',v=>tDnH=v);$('tRun').addEventListener('pointerdown',e=>{e.preventDefault();e.stopPropagation();tRun=!tRun;$('tRun').classList.toggle('on',tRun);});
const fitView=()=>{cam.aspect=innerWidth/innerHeight;cam.updateProjectionMatrix();renderer.setPixelRatio(PR);renderer.setSize(innerWidth,innerHeight);};addEventListener('resize',fitView);(function dprWatch(){matchMedia('(resolution: '+devicePixelRatio+'dppx)').addEventListener('change',()=>{fitView();dprWatch();},{once:true});})();   // browser zoom / another monitor: the pixel ratio changes too (a stale one drew the view into a corner)
window.wpView={doors,parts,cam,setMode,THREE,renderer,scene,get T(){return T;},set T(v){T=v;},rigs,skins};
ui();await step(96,'Starting');loaded();
let last=performance.now(),infoT=0;const v2=new THREE.Vector3();
renderer.setAnimationLoop(now=>{const dt=Math.min(0.05,(now-last)/1000);last=now;tickCommon(now,dt);
 for(const dr of doors)if(dr.t!==dr.to){dr.t=dr.to>dr.t?Math.min(dr.to,dr.t+dt/dr.dur):Math.max(dr.to,dr.t-dt/dr.dur);for(const pt of dr.parts)pose(pt,dr.t);}
 if(playing&&!scrub){T+=dt*1000*speed;if(T>=DUR){T=DUR;playing=false;}}
 const frac=applyTime();
 const ev=PL[tgt]?eyeAt(tgt,frac,eyeV):{yaw:0,pitch:0,vis:false};
 if(mode==='orbit'){orbA+=dt*0.25;cyaw=orbA;}
 if(mode==='orbit'||mode==='third'){tv3.set(Math.sin(cyaw)*Math.cos(cpitch),-Math.sin(cpitch),Math.cos(cyaw)*Math.cos(cpitch));cam.position.copy(eyeV).addScaledVector(tv3,mode==='orbit'?Math.max(cdist,6):cdist);cam.lookAt(eyeV);}
 else if(mode==='first'){cam.position.copy(eyeV);cam.rotation.set(ev.pitch,ev.yaw,0,'YXZ');}
 else{cam.rotation.set(fpitch,fyaw,0,'YXZ');const f=(K('KeyW')?1:0)-(K('KeyS')?1:0)+tm.y,s=(K('KeyD')?1:0)-(K('KeyA')?1:0)+tm.x,u=(K('KeyE')||tUpH?1:0)-(K('KeyQ')||tDnH?1:0),sp=(K('ShiftLeft')||K('ShiftRight')||tRun?20:6)*dt;
  tv3.set(0,0,-1).applyQuaternion(cam.quaternion);tv4.set(1,0,0).applyQuaternion(cam.quaternion);off.addScaledVector(tv3,f*sp).addScaledVector(tv4,s*sp);off.y+=u*sp;
  if(off.length()>150)off.setLength(150);cam.position.copy(eyeV).add(off);}
 shadowAt(eyeV,Math.min(R*1.1+10,70));
 for(let i=0;i<labs.length;i++){const d=labs[i],p=PL[i];const e=eyeAt(i,frac,v2);if(!e.vis||(mode==='first'&&i===tgt)){d.style.display='none';continue;}v2.y+=0.45;const dist=v2.distanceTo(cam.position);v2.project(cam);
  if(v2.z>1||dist>200||Math.abs(v2.x)>1.1||Math.abs(v2.y)>1.1){d.style.display='none';continue;}d.style.display='';d.style.left=((v2.x+1)/2*innerWidth)+'px';d.style.top=((1-v2.y)/2*innerHeight)+'px';d.style.opacity=dist>80?0.6:1;}
 if(!scrub)$('dTime').value=DUR>0?Math.round(T/DUR*1000):0;
 if(now-infoT>150){infoT=now;$('dTxt').textContent=`${fmt(T)} / ${fmt(DUR)}`;$('dPlay').textContent=playing?'❚❚':'▶';$('info').textContent=(PL[tgt]?PL[tgt].n+' · ':'')+gameXYZ(eyeV)+(mode==='orbit'?(touchUI?' · touch to take control':' · click or drag to take control'):'');}
 renderer.render(scene,cam);});
}else{
// camera: orbit (by default, until the viewer takes control), fly (the editor's camera) and walk (first person)
const FB=M.focus||BX,ctr=new THREE.Vector3((FB[0]+FB[3])/2,(FB[1]+FB[4])/2,(FB[2]+FB[5])/2),cnv=renderer.domElement,keys={};
let FR=M.focus?Math.max(4,Math.hypot(FB[3]-FB[0],FB[4]-FB[1],FB[5]-FB[2])/2):R,orbR=FR*1.25+12,orbH=FR*0.6+8;
if(MP){orbR=FR*0.8;orbH=FR*0.75;}   // whole map: from higher up, the island not edge-on
const pl={p:new THREE.Vector3(),vy:0,ground:false,noclip:false};
let mode='orbit',locked=false,drag=false,yaw=0,pitch=0,orbA=0.7,speed=MP?120:Math.round(Math.min(60,Math.max(6,R/5))),touchUI=touch,blend=1,tapT=null,pinch=null;
const fromP=new THREE.Vector3(),fromQ=new THREE.Quaternion(),dummy=new THREE.PerspectiveCamera(),rc=new THREE.Raycaster(),tv3=new THREE.Vector3(),tv4=new THREE.Vector3();
const K=c=>!!keys[c],gameXYZ=p=>`X ${(p.x+O[0]).toFixed(1)}  Y ${(p.y+O[1]).toFixed(1)}  Z ${(-(p.z+O[2])).toFixed(1)}`;
function lockMouse(){if(touchUI)return;try{const r=cnv.requestPointerLock();if(r&&r.catch)r.catch(()=>{});}catch(e){}}
function orbitPose(a,o){o.position.set(ctr.x+Math.cos(a)*orbR,ctr.y+orbH,ctr.z+Math.sin(a)*orbR);o.lookAt(ctr);}
function lookFromCam(){cam.getWorldDirection(tv3);yaw=Math.atan2(-tv3.x,-tv3.z);pitch=Math.asin(Math.max(-1,Math.min(1,tv3.y)));}
function spawnWalk(){cbAll();cam.getWorldDirection(tv3);rc.ray.origin.copy(cam.position);rc.ray.direction.copy(tv3);const p=hit(rc.ray,R*4+200);let from;
 if(p){from=p.clone().addScaledVector(tv3,-0.4);from.y+=1.6;}else from=new THREE.Vector3(ctr.x,BX[4]+5,ctr.z);
 rc.ray.origin.copy(from);rc.ray.direction.set(0,-1,0);const g=hit(rc.ray);pl.p.copy(g||from);pl.p.y+=0.05;pl.vy=0;pl.noclip=false;pitch=Math.max(-0.6,Math.min(0.6,pitch));}
function setMode(m,force){const prev=mode;if(m===prev&&m!=='walk'&&!force)return;mode=m;
 for(const [b,n] of [['bOrb','orbit'],['bFly','fly'],['bWalk','walk']])$(b).classList.toggle('on',m===n);
 if(prev==='orbit')lookFromCam();
 if(m==='walk')spawnWalk();
 if(m==='orbit'){if(document.pointerLockElement)document.exitPointerLock();orbA=Math.atan2(cam.position.z-ctr.z,cam.position.x-ctr.x);fromP.copy(cam.position);fromQ.copy(cam.quaternion);blend=0;}
 ui();}
function takeControl(){if(mode==='orbit')setMode('fly');}
// whole map: names over the monuments (click one: the camera turns round it), links to a spot (page.html#x,z[,radius], game coordinates)
function focusOn(p,r){ctr.copy(p);FR=r;orbR=r*1.25+12;orbH=r*0.6+8;setMode('orbit',true);}
// monument_marker (m[5]=1): the editor's blue pin, named by its category field, clickable like the monuments
const mkMat=new THREE.MeshBasicMaterial({color:0x1a80ff}),mkPole=new THREE.CylinderGeometry(0.15,0.15,7,8),mkHead=new THREE.OctahedronGeometry(1.5);
const mlab=$('mlab'),labs=(M.mon||(MP&&MP.mon)||[]).map(m=>{const d=document.createElement('div');d.className=m[5]?'lb mk':'lb';d.textContent=m[0];mlab.appendChild(d);
 const p=new THREE.Vector3(m[1]-O[0],m[2]-O[1],m[3]-O[2]);
 if(m[5]===1){const pole=new THREE.Mesh(mkPole,mkMat),head=new THREE.Mesh(mkHead,mkMat);pole.position.set(p.x,p.y+3.5,p.z);head.position.set(p.x,p.y+8,p.z);head.scale.y=1.2;scene.add(pole);scene.add(head);}d.addEventListener('click',e=>{e.stopPropagation();focusOn(p,m[4]||120);});return{d,p};});
// the cargo ship, CH47 and Bradley: moving parts that play their sampled path in a loop (six times the real speed)
const SIM=(M.sim||[]).map((s,i)=>({n:s[0],dur:Math.max(5,s[1]),pt:parts[i]})).filter(s=>s.pt&&s.pt.d<0);
for(const s of SIM){s.pt.grp.traverse(x=>{x.castShadow=false;});const d=document.createElement('div');d.className='lb mk';d.textContent=s.n;mlab.appendChild(d);const p=new THREE.Vector3();
 d.addEventListener('click',e=>{e.stopPropagation();focusOn(p.clone(),140);});labs.push({d,p,dyn:s});}
if(SIM.length){$('lEv').style.display='';$('cEv').onchange=e=>{for(const s of SIM)s.pt.grp.visible=e.target.checked;};}
if(labs.length){$('lLab').style.display='';$('cLab').onchange=e=>{mlab.style.display=e.target.checked?'':'none';};}
const lv=new THREE.Vector3();
function drawLabels(){if(!labs.length||mlab.style.display==='none')return;const w=innerWidth,h=innerHeight,cp=cam.position;
 for(const l of labs){if(l.dyn){if(!l.dyn.pt.grp.visible){l.d.style.display='none';continue;}l.p.setFromMatrixPosition(l.dyn.pt.grp.matrix);}lv.set(l.p.x,l.p.y+14,l.p.z);const dist=lv.distanceTo(cp);lv.project(cam);
  if(lv.z>1||lv.x<-1.1||lv.x>1.1||lv.y<-1.1||lv.y>1.1||dist>R*2.2||dist<8){l.d.style.display='none';continue;}
  l.d.style.display='';l.d.style.transform='translate(-50%,-100%) translate('+((lv.x+1)/2*w).toFixed(1)+'px,'+((1-lv.y)/2*h).toFixed(1)+'px)';l.d.style.opacity=dist>R*1.1?0.55:1;}}
function fromHash(){if(!MP)return;const m=location.hash.match(/^#(-?[\d.]+),(-?[\d.]+)(?:,([\d.]+))?/);if(!m)return;const x=+m[1]-O[0],z=-m[2]-O[2];focusOn(new THREE.Vector3(x,Math.max(hAt(x,z),0),z),m[3]?+m[3]:150);}
addEventListener('hashchange',fromHash);
function gridName(gx,gz){if(!MP||!MP.grid)return'';const c=MP.grid,cs=Math.floor(MP.size)/c,h=MP.size/2,x=Math.floor((gx+h)/cs),y=Math.floor((h-gz)/cs);if(x<0||y<0||x>=c||y>=c)return'';let t='',k=x+1;while(k>0){k--;t=String.fromCharCode(65+k%26)+t;k=Math.floor(k/26);}return t+y;}
// the game position (and grid cell) under the mouse
const mp=new THREE.Vector2();let mpOn=false,hov='';
cnv.addEventListener('pointerleave',()=>{mpOn=false;hov='';});
function hover(){if(!mpOn||locked){hov='';return;}rc.setFromCamera(mp,cam);const p=hit(rc.ray,R*6);if(!p){hov='';return;}const gx=p.x+O[0],gz=-(p.z+O[2]);
 hov=(MP&&(Math.abs(gx)>MP.size/2||Math.abs(gz)>MP.size/2))?'outside the map':`X ${gx.toFixed(0)}  Y ${(p.y+O[1]).toFixed(1)}  Z ${gz.toFixed(0)}`+(MP?`  ·  ${gridName(gx,gz)}`:'');}
// doors: E (first person), the Use button, or double-click / double tap a door; nearest surface along the ray wins
const rayL=new THREE.Ray();
function useRay(ray,maxD){cbAll();const sh=castAll(ray);const ds=sh?sh.distance:1e9;let best=null,bd=Math.min(maxD,ds+0.05);
 for(const pt of parts){if(!pt.bvh)continue;rayL.copy(ray).applyMatrix4(pt.inv);const h=pt.bvh.raycastFirst(rayL,THREE.DoubleSide);if(!h)continue;const d=tv3.copy(h.point).applyMatrix4(pt.grp.matrix).distanceTo(ray.origin);if(d<bd){bd=d;best=pt;}}
 if(best&&doors[best.d]){const dr=doors[best.d];dr.to=dr.to>0.5?0:1;return true;}return false;}
function useCentre(){rc.setFromCamera({x:0,y:0},cam);return useRay(rc.ray,mode==='walk'?3.5:40);}
function useAtScreen(x,y){rc.setFromCamera({x:x/innerWidth*2-1,y:-(y/innerHeight)*2+1},cam);return useRay(rc.ray,mode==='walk'?3.5:60);}
function ui(){const c=mode!=='orbit';$('cross').style.display=c&&(locked||touchUI)?'block':'none';cnv.style.touchAction=EMB&&!c?'pan-y':'none';
 $('hint').style.display=c&&!locked&&!touchUI?'block':'none';$('tc').style.display=c&&touchUI?'block':'none';$('tUse').style.display=doors.length?'':'none';
 $('tUp').textContent=mode==='walk'&&!pl.noclip?'Jump':'Up';$('tDn').textContent=mode==='walk'&&!pl.noclip?'Crouch':'Down';$('tRun').classList.toggle('on',tRun);
 const what=MP?'map':'model',names=labs.length?' · tap a name to go there':'';
 const pc=touchUI?{orbit:'The camera turns round the '+what+'. '+(EMB?'Tap':'Touch')+' the screen to take control.'+names,fly:'Left thumb: move · Right thumb: look · two fingers on the right: pinch to move forward / back · Up / Down: fly up and down · Run: faster'+(doors.length?' · double tap a door: open / close':''),walk:'Left thumb: walk · Right thumb: look · double tap or Jump: jump · Crouch · Run'+(doors.length?' · Use or double tap: open / close a door':'')}
  :{orbit:'The camera turns round the '+what+'. Click, drag or press a key to take control.'+(labs.length?' · click a name to go there':''),fly:'Click: mouse look (Esc gives the mouse back) · Right drag: look · WASD: move · E / Space: up · Q / C: down · Shift: fast · Wheel: speed · P: first person · F: orbit again'+(doors.length?' · double-click a door: open / close':''),
   walk:'Click: mouse look (Esc gives the mouse back) · WASD: walk · Shift: run · Space: jump · C / Ctrl: crouch · N: noclip · P: fly camera · F: orbit again'+(doors.length?' · E: open / close a door':'')};
 $('help').textContent=pc[mode];}
// touch: left thumb = move stick, right thumb = look, buttons for up / down (jump / crouch) and run
const tm={x:0,y:0};let stick=null,lookT=null,tUpH=false,tDnH=false,tRun=false,tJump=false,lastTap=0;
document.querySelectorAll('#ui button,#tc button').forEach(b=>{b.tabIndex=-1;});
$('bOrb').onclick=()=>setMode('orbit');$('bFly').onclick=()=>setMode('fly');$('bWalk').onclick=()=>setMode('walk');
$('bMore').onclick=()=>{const m=$('more'),hide=m.style.display!=='none';m.style.display=hide?'none':'';$('bMore').textContent=hide?'More ▾':'Less ▴';};
if(small()){$('more').style.display='none';$('bMore').textContent='More ▾';}
// keyboard (the editor's keys)
const moveKeys=new Set(['KeyW','KeyA','KeyS','KeyD','KeyQ','KeyE','KeyC','Space','ArrowUp','ArrowDown','ArrowLeft','ArrowRight','ShiftLeft','ShiftRight','ControlLeft']);
addEventListener('keydown',e=>{keys[e.code]=true;
 if(moveKeys.has(e.code)){touchUI=false;takeControl();if(e.code==='Space'||e.code.startsWith('Arrow'))e.preventDefault();}
 if(e.code==='KeyP')setMode(mode==='walk'?'fly':'walk');
 if(e.code==='KeyF')setMode('orbit');
 if(e.code==='KeyN'&&mode==='walk'){pl.noclip=!pl.noclip;pl.vy=0;}
 if(e.code==='KeyE'&&mode==='walk')useCentre();
 ui();});
addEventListener('keyup',e=>{keys[e.code]=false;});addEventListener('blur',()=>{for(const k in keys)keys[k]=false;drag=false;});
// mouse: click = mouse look (pointer lock, Esc gives it back), right drag = look (as in the editor), wheel = fly speed
document.addEventListener('pointerlockchange',()=>{locked=document.pointerLockElement===cnv;ui();});
cnv.addEventListener('contextmenu',e=>e.preventDefault());
cnv.addEventListener('dblclick',e=>{if(mode==='orbit')return;if(locked)useCentre();else useAtScreen(e.clientX,e.clientY);});
const look=(dx,dy,k)=>{yaw-=dx*k;pitch=Math.max(-1.55,Math.min(1.55,pitch-dy*k));};
cnv.addEventListener('pointerdown',e=>{if(e.pointerType==='touch'){tDown(e);return;}touchUI=false;takeControl();drag=true;if(e.button===0)lockMouse();ui();});
addEventListener('pointerup',e=>{if(e.pointerType!=='touch')drag=false;});
cnv.addEventListener('pointermove',e=>{if(e.pointerType==='touch'){tMove(e);return;}mp.set(e.clientX/innerWidth*2-1,-(e.clientY/innerHeight)*2+1);mpOn=true;if(mode!=='orbit'&&(locked||drag))look(e.movementX,e.movementY,0.0025);});
cnv.addEventListener('wheel',e=>{if(EMB&&mode==='orbit')return;e.preventDefault();touchUI=false;takeControl();speed=Math.max(1,Math.min(400,speed*(e.deltaY<0?1.25:0.8)));ui();},{passive:false});
function tDown(e){touchUI=true;if(EMB&&mode==='orbit'){tapT={id:e.pointerId,x:e.clientX,y:e.clientY,t:performance.now()};ui();return;}takeControl();try{cnv.setPointerCapture(e.pointerId);}catch(x){}
 if(e.clientX<innerWidth*0.45&&!stick){stick={id:e.pointerId,sx:e.clientX,sy:e.clientY};const b=$('stick');b.style.left=e.clientX+'px';b.style.top=e.clientY+'px';b.style.display='block';$('knob').style.transform='translate(-50%,-50%)';}
 else if(!lookT){lookT={id:e.pointerId,x:e.clientX,y:e.clientY};const now=performance.now();if(now-lastTap<280){if(!useAtScreen(e.clientX,e.clientY)&&mode==='walk')tJump=true;}lastTap=now;}
 else if(!pinch)pinch={id:e.pointerId,x:e.clientX,y:e.clientY,d:Math.hypot(e.clientX-lookT.x,e.clientY-lookT.y)};
 ui();}
function tMove(e){if(stick&&e.pointerId===stick.id){let dx=e.clientX-stick.sx,dy=e.clientY-stick.sy;const l=Math.hypot(dx,dy),mx=55;if(l>mx){dx*=mx/l;dy*=mx/l;}
  tm.x=dx/mx;tm.y=-dy/mx;$('knob').style.transform=`translate(calc(-50% + ${dx}px),calc(-50% + ${dy}px))`;}
 else if(pinch&&lookT&&(e.pointerId===pinch.id||e.pointerId===lookT.id)){const q=e.pointerId===pinch.id?pinch:lookT;q.x=e.clientX;q.y=e.clientY;
  const d=Math.hypot(pinch.x-lookT.x,pinch.y-lookT.y),dd=d-pinch.d;pinch.d=d;   // pinch: forward / back (fly), the speed sets how far
  if(mode==='fly'){cam.getWorldDirection(tv3);cam.position.addScaledVector(tv3,dd*speed*0.02);}}
 else if(lookT&&e.pointerId===lookT.id){look(e.clientX-lookT.x,e.clientY-lookT.y,0.006);lookT.x=e.clientX;lookT.y=e.clientY;}}
function tEnd(e){if(tapT&&e.pointerId===tapT.id){const tp=tapT;tapT=null;if(e.type==='pointerup'&&Math.hypot(e.clientX-tp.x,e.clientY-tp.y)<14&&performance.now()-tp.t<600){takeControl();ui();}return;}
 if(stick&&e.pointerId===stick.id){stick=null;tm.x=tm.y=0;$('stick').style.display='none';}if(pinch&&e.pointerId===pinch.id)pinch=null;if(lookT&&e.pointerId===lookT.id){lookT=pinch?{id:pinch.id,x:pinch.x,y:pinch.y}:null;pinch=null;}}
cnv.addEventListener('pointerup',e=>{if(e.pointerType==='touch')tEnd(e);});cnv.addEventListener('pointercancel',e=>{if(e.pointerType==='touch')tEnd(e);});
const hold=(id,set)=>{const b=$(id);b.addEventListener('pointerdown',e=>{e.preventDefault();e.stopPropagation();touchUI=true;try{b.setPointerCapture(e.pointerId);}catch(x){}set(true);});
 for(const ev of ['pointerup','pointercancel','lostpointercapture'])b.addEventListener(ev,()=>set(false));};
hold('tUp',v=>{tUpH=v;if(v&&mode==='walk'&&!pl.noclip)tJump=true;});hold('tDn',v=>{tDnH=v;});
$('tRun').addEventListener('pointerdown',e=>{e.preventDefault();e.stopPropagation();tRun=!tRun;ui();});
$('tUse').addEventListener('pointerdown',e=>{e.preventDefault();e.stopPropagation();useCentre();});
// fly: the editor's free camera (no collision)
function fly(dt){const f=(K('KeyW')||K('ArrowUp')?1:0)-(K('KeyS')||K('ArrowDown')?1:0)+tm.y,s=(K('KeyD')||K('ArrowRight')?1:0)-(K('KeyA')||K('ArrowLeft')?1:0)+tm.x;
 const u=(K('KeyE')||K('Space')||tUpH?1:0)-(K('KeyQ')||K('KeyC')||tDnH?1:0),sp=speed*(K('ShiftLeft')||K('ShiftRight')||tRun?3:1);
 cam.rotation.set(pitch,yaw,0,'YXZ');tv3.set(0,0,-1).applyQuaternion(cam.quaternion);tv4.set(1,0,0).applyQuaternion(cam.quaternion);
 cam.position.addScaledVector(tv3,f*sp*dt).addScaledVector(tv4,s*sp*dt);cam.position.y+=u*sp*dt;
 if(HM)cam.position.y=Math.max(cam.position.y,hAt(cam.position.x,cam.position.z)+1.2);}
// walk: capsule collision (three-mesh-bvh shapecast)
const CR=0.3,box3=new THREE.Box3(),seg=new THREE.Line3(),tv=new THREE.Vector3(),tv2=new THREE.Vector3(),dl=new THREE.Vector3();
function walk(dt){const crouch=!pl.noclip&&(K('KeyC')||K('ControlLeft')||tDnH),Hh=crouch?1.15:1.8;
 const fw=(K('KeyW')||K('ArrowUp')?1:0)-(K('KeyS')||K('ArrowDown')?1:0)+tm.y,st=(K('KeyD')||K('ArrowRight')?1:0)-(K('KeyA')||K('ArrowLeft')?1:0)+tm.x,run=K('ShiftLeft')||K('ShiftRight')||tRun;
 const sp=pl.noclip?(run?24:8):crouch?1.7:(run?5.5:3.0);
 const sy=Math.sin(yaw),cy=Math.cos(yaw);let mx2=-sy*fw+cy*st,mz=-cy*fw-sy*st;const ml=Math.hypot(mx2,mz);if(ml>1){mx2/=ml;mz/=ml;}
 if(pl.noclip){const up=(K('Space')||tUpH?1:0)-(K('KeyC')||K('ControlLeft')||tDnH?1:0);pl.p.x+=mx2*sp*dt;pl.p.z+=mz*sp*dt;pl.p.y+=up*sp*dt;return Hh;}
 pl.vy-=9.81*dt;if(pl.ground&&(K('Space')||tJump)){pl.vy=5.2;tJump=false;}
 pl.p.x+=mx2*sp*dt;pl.p.z+=mz*sp*dt;pl.p.y+=pl.vy*dt;
 seg.start.set(pl.p.x,pl.p.y+CR,pl.p.z);seg.end.set(pl.p.x,pl.p.y+Hh-CR,pl.p.z);
 box3.makeEmpty();box3.expandByPoint(seg.start);box3.expandByPoint(seg.end);box3.min.addScalar(-CR);box3.max.addScalar(CR);
 for(const c of CB){if(!c.box.intersectsBox(box3))continue;c.bvh.shapecast({intersectsBounds:b=>b.intersectsBox(box3),intersectsTriangle:tri=>{const d=tri.closestPointToSegment(seg,tv,tv2);if(d<CR){const dep=CR-d,dir=tv2.sub(tv).normalize();seg.start.addScaledVector(dir,dep);seg.end.addScaledVector(dir,dep);}}});}
 for(const pt of parts){const dr=doors[pt.d];if(!pt.bvh||(dr&&dr.t>0.03))continue;
  seg.start.applyMatrix4(pt.inv);seg.end.applyMatrix4(pt.inv);box3.makeEmpty();box3.expandByPoint(seg.start);box3.expandByPoint(seg.end);box3.min.addScalar(-CR);box3.max.addScalar(CR);
  pt.bvh.shapecast({intersectsBounds:b=>b.intersectsBox(box3),intersectsTriangle:tri=>{const d=tri.closestPointToSegment(seg,tv,tv2);if(d<CR){const dep=CR-d,dir=tv2.sub(tv).normalize();seg.start.addScaledVector(dir,dep);seg.end.addScaledVector(dir,dep);}}});
  seg.start.applyMatrix4(pt.grp.matrix);seg.end.applyMatrix4(pt.grp.matrix);}
 tv.set(seg.start.x,seg.start.y-CR,seg.start.z);dl.subVectors(tv,pl.p);
 pl.ground=dl.y>Math.abs(dt*pl.vy*0.25);const off=Math.max(0,dl.length()-1e-5);dl.normalize().multiplyScalar(off);pl.p.add(dl);
 if(pl.ground)pl.vy=Math.max(pl.vy,0);else if(dl.lengthSq()>0){dl.normalize();if(dl.y<-0.5&&pl.vy>0)pl.vy=0;}
 if(HM){const gy=hAt(pl.p.x,pl.p.z);if(pl.p.y<gy){pl.p.y=gy;pl.vy=Math.max(pl.vy,0);pl.ground=true;}}
 if(pl.p.y<BX[1]-80)spawnWalk();
 return Hh;}
const fitView=()=>{cam.aspect=innerWidth/innerHeight;cam.updateProjectionMatrix();renderer.setPixelRatio(PR);renderer.setSize(innerWidth,innerHeight);};addEventListener('resize',fitView);(function dprWatch(){matchMedia('(resolution: '+devicePixelRatio+'dppx)').addEventListener('change',()=>{fitView();dprWatch();},{once:true});})();   // browser zoom / another monitor: the pixel ratio changes too (a stale one drew the view into a corner)
window.wpView={doors,parts,cam,setMode,useRay,THREE,renderer,scene,get yaw(){return yaw;},set yaw(v){yaw=v;},get pitch(){return pitch;},set pitch(v){pitch=v;}};   // for debugging in the browser console
orbitPose(orbA,cam);fromHash();
// the view opens from further out and higher, and settles into the orbit
if(mode==='orbit'&&!location.hash){fromP.copy(cam.position).sub(ctr).multiplyScalar(MP?1.9:1.1).add(ctr);fromP.y+=orbH*(MP?0.9:0.1);cam.position.copy(fromP);cam.lookAt(ctr);fromQ.copy(cam.quaternion);blend=0;}else blend=1;
ui();await step(96,'Starting');loaded();
let last=performance.now(),infoT=0;const gv=new THREE.Vector3();
renderer.setAnimationLoop(now=>{const dt=Math.min(0.05,(now-last)/1000);last=now;tickCommon(now,dt);
 if(cbQ.length)cbStep();
 if(SIM.length){const st=now/1000*6;for(const s of SIM)pose(s.pt,(st%s.dur)/s.dur);}
 spTick();
 for(const dr of doors)if(dr.t!==dr.to){dr.t=dr.to>dr.t?Math.min(dr.to,dr.t+dt/dr.dur):Math.max(dr.to,dr.t-dt/dr.dur);for(const pt of dr.parts)pose(pt,dr.t);shDirty=true;}
 if(mode==='orbit'){orbA+=dt*0.12;orbitPose(orbA,dummy);if(blend<1){blend=Math.min(1,blend+dt*0.9);const s=blend*blend*(3-2*blend);cam.position.lerpVectors(fromP,dummy.position,s);cam.quaternion.slerpQuaternions(fromQ,dummy.quaternion,s);}else{cam.position.copy(dummy.position);cam.quaternion.copy(dummy.quaternion);}
  shadowAt(ctr,Math.min(R,FR*1.6)*1.15+10);}
 else if(mode==='fly'){fly(dt);if(R<70)shadowAt(ctr,R*1.15+10);else if(MP){const alt=Math.max(10,cam.position.y-Math.max(hAt(cam.position.x,cam.position.z),0));cam.getWorldDirection(tv3);shadowAt(tv4.copy(cam.position).addScaledVector(tv3,Math.min(alt,600)),Math.min(1500,Math.max(80,alt*1.5)));}else{cam.getWorldDirection(tv3);shadowAt(tv4.copy(cam.position).addScaledVector(tv3,30),80);}}
 else{let Hh=1.8;for(let k=0;k<5;k++)Hh=walk(dt/5);tJump=false;cam.position.set(pl.p.x,pl.p.y+Hh-0.12,pl.p.z);cam.rotation.set(pitch,yaw,0,'YXZ');shadowAt(pl.p,Math.min(R*1.1+10,60));}
 // near plane: whole map follows the height over the ground, an orbit follows its distance (sharp depth near and far, no flicker)
 if(MP){const alt=Math.max(0,cam.position.y-Math.max(hAt(cam.position.x,cam.position.z),0)),nr=Math.min(40,Math.max(0.1,alt*0.02));if(Math.abs(nr-cam.near)>nr*0.1){cam.near=nr;cam.updateProjectionMatrix();}}
 else if(mode==='orbit'){const nr=Math.min(40,Math.max(0.05,cam.position.distanceTo(ctr)*0.002));if(Math.abs(nr-cam.near)>nr*0.1){cam.near=nr;cam.updateProjectionMatrix();}}
 else if(cam.near!==0.05){cam.near=0.05;cam.updateProjectionMatrix();}
 if(now-infoT>150){infoT=now;hover();$('info').textContent=hov||(mode==='orbit'?(touchUI?(EMB?'Tap to take control':'Touch to take control'):'Click, drag or press a key to take control'):mode==='fly'?gameXYZ(cam.position)+`  ·  ${Math.round(speed)} m/s`:gameXYZ(pl.p)+(pl.noclip?'  ·  noclip':''));}
 // ground chunks: full detail near the camera, every 2nd / 4th point further away
 for(const c of gch){const d=c.sph.center.distanceTo(cam.position)-c.sph.radius,l=d<gL1?0:d<gL2?1:2;if(l!==c.lod){c.lod=l;c.g.setDrawRange(c.rng[l*2],c.rng[l*2+1]);}}
 renderer.render(scene,cam);drawLabels();});
}
</script></body></html>
""";
}
