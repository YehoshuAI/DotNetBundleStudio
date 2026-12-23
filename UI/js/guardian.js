/* YehoshuAI spectral fog: coherent advected cloud field, no aligned puffs.
   The field is sampled at bounded resolution and only near the perimeter. */
(() => {
 const c=document.getElementById('guardian-smoke');
 if(!c || !window.chrome?.webview)return;
 const ctx=c.getContext('2d',{alpha:true});if(!ctx)return;
 const layer=document.createElement('canvas'), field=layer.getContext('2d',{alpha:true});
 if(!field)return;
 let active=false,magic=false,frame=0,last=0,rendered=0,clock=0,intensity=.24,w=0,h=0,sw=0,sh=0,bitmap=null,pixels=[],seed=7243;
 const random=()=>{seed=(Math.imul(seed,1664525)+1013904223)>>>0;return seed/4294967296;};
 const grid=new Float32Array(128*128);
 for(let i=0;i<grid.length;i++)grid[i]=random();
 const floor=Math.floor,round=Math.round,min=Math.min,max=Math.max;
 const smooth=t=>t*t*(3-2*t);
 const clamp=v=>max(0,min(1,v));
 const ramp=(a,b,v)=>smooth(clamp((v-a)/(b-a)));
 function noise(x,y){
   const ix=floor(x),iy=floor(y),u=smooth(x-ix),v=smooth(y-iy);
   const a=(iy&127)*128,b=((iy+1)&127)*128,l=ix&127,r=(ix+1)&127;
   const top=grid[a+l]+(grid[a+r]-grid[a+l])*u, bottom=grid[b+l]+(grid[b+r]-grid[b+l])*u;
   return top+(bottom-top)*v;
 }
 function resize(){
   const d=Math.min(devicePixelRatio||1,1.5);w=Math.max(1,innerWidth);h=Math.max(1,innerHeight);
   c.width=Math.max(1,Math.round(w*d));c.height=Math.max(1,Math.round(h*d));ctx.setTransform(d,0,0,d,0,0);
   // 5 CSS px/sample at normal sizes, capped at 420 x 280. Smooth upscale.
   const step=Math.max(5,w/420,h/280);
   sw=layer.width=Math.max(1,Math.ceil(w/step));sh=layer.height=Math.max(1,Math.ceil(h/step));
   bitmap=field.createImageData(sw,sh);pixels=[];
   const depth=Math.min(66,Math.min(w,h)*.22);
   for(let j=0;j<sh;j++)for(let i=0;i<sw;i++){
     const x=(i+.5)*w/sw,y=(j+.5)*h/sh,dist=Math.min(x,y,w-x,h-y);
     if(dist<=depth)pixels.push({i:(j*sw+i)*4,x,y,dist,depth});
   }
 }
 function draw(t){
   frame=0;if(!active||document.hidden){stop();return;}
   if(t-rendered>=42){
     const dt=Math.min(.10,last?Math.max(0,(t-last)/1000):0);last=t;rendered=t;clock+=dt;
     intensity+=((magic?1:.24)-intensity)*Math.min(1,dt*3.8+.015);
     const data=bitmap.data;
     for(const p of pixels){
       const {x,y,dist,depth,i}=p;
       // Smooth global coordinates make corners connect naturally. Two moving
       // domains warp a multilayer noise field into drifting wisps and curls.
       const ax=x/126-clock*.13,ay=y/126+clock*.086;
       const curlX=(noise(ax*.72+19,ay*.72+8)-.5)*1.7;
       const curlY=(noise(ax*.72-11,ay*.72+29)-.5)*1.7;
       const u=ax+curlX,v=ay+curlY;
       const broad=noise(u,v),middle=noise(u*2.3+31,v*2.3-19),fine=noise(u*5.2-9,v*5.2+13);
       const cloud=.57*broad+.30*middle+.13*fine;
       const width=min(depth,13+39*ramp(.16,.77,noise(ax*.94+48,ay*.94-25)));
       const fall=1-ramp(width*.16,width,dist);
       // An irregular opacity envelope, softened both at the outside and
       // toward the content. No uniform stripe or hard rectangular cutout.
       const outer=.35+.65*ramp(0,9,dist);
       const plume=ramp(.29,.77,cloud);
       const filaments=ramp(.58,.82,.65*middle+.35*fine);
       const alpha=min(.43,(.035+.36*plume+.10*filaments)*fall*outer*intensity);
       data[i]=round(146+43*cloud);data[i+1]=round(180+38*cloud);data[i+2]=round(194+35*cloud);
       data[i+3]=round(alpha*255);
     }
     field.putImageData(bitmap,0,0);
     ctx.clearRect(0,0,w,h);ctx.imageSmoothingEnabled=true;ctx.imageSmoothingQuality='high';ctx.drawImage(layer,0,0,w,h);
   }
   frame=requestAnimationFrame(draw);
 }
 function stop(){if(frame)cancelAnimationFrame(frame);frame=0;last=0;c.hidden=true;ctx.clearRect(0,0,w,h);}
 function sync(){if(!active||document.hidden){stop();return;}if(!frame){c.hidden=false;resize();last=0;frame=requestAnimationFrame(draw);}}
 window.chrome.webview.addEventListener('message',e=>{if(e.data?.type!=='guardianState')return;active=e.data.active===true;magic=e.data.magic===true;sync();});
 window.addEventListener('resize',()=>{if(frame)resize();});
 document.addEventListener('visibilitychange',sync);
 window.addEventListener('pagehide',stop);
})();
