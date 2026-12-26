const V='fv101',SHELL=['./','index.html','manifest.webmanifest','icon-192.png','icon-512.png','nq-mark.png','nq-logo.png'];
self.addEventListener('install',e=>{e.waitUntil(caches.open(V).then(c=>Promise.allSettled(SHELL.map(u=>c.add(u)))).then(()=>self.skipWaiting()))});
self.addEventListener('activate',e=>e.waitUntil(caches.keys().then(k=>Promise.all(k.filter(x=>x!==V).map(x=>caches.delete(x)))).then(()=>clients.claim())));
self.addEventListener('fetch',e=>{const r=e.request,u=new URL(r.url);if(r.method!=='GET'||u.pathname.startsWith('/api'))return;
  e.respondWith(fetch(r.mode==='navigate'||/\.html$|\/$|sw\.js$/.test(u.pathname)?r.url:r,r.mode==='navigate'||/\.html$|\/$|sw\.js$/.test(u.pathname)?{cache:'no-store',credentials:'same-origin'}:undefined).then(x=>{if(x&&(x.ok||x.type==='opaque')){const c=x.clone();caches.open(V).then(z=>z.put(r,c))}return x})
    .catch(()=>caches.match(r,{ignoreSearch:true}).then(m=>m||(r.mode==='navigate'?(caches.match('index.html').then(i=>i||caches.match('./'))):Response.error()))))});
