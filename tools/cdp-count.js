// 设开播时间为「现在」，然后读记录数。给 hotkey-file.ps1 前置步骤用。
const http = require('http');

function httpGet(path) {
  return new Promise((res, rej) => {
    const req = http.get({ host: '127.0.0.1', port: 9222, path }, r => {
      let b = ''; r.on('data', d => (b += d)); r.on('end', () => res(b));
    });
    req.on('error', rej);
    req.setTimeout(4000, () => req.destroy(new Error('http timeout')));
  });
}
const sleep = ms => new Promise(r => setTimeout(r, ms));

async function once(cmd) {
  const list = JSON.parse(await httpGet('/json/list'));
  const page = list.find(t => t.type === 'page' && /ludeng/i.test(t.url));
  if (!page) throw new Error('找不到页面');
  const ws = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((res, rej) => {
    ws.addEventListener('open', res);
    ws.addEventListener('error', () => rej(new Error('WS 失败')));
    setTimeout(() => rej(new Error('WS 连接超时')), 5000);
  });
  let seq = 0;
  const pending = new Map();
  ws.addEventListener('message', ev => {
    let m; try { m = JSON.parse(ev.data); } catch (e) { return; }
    if (m.id && pending.has(m.id)) {
      const { resolve, reject } = pending.get(m.id);
      pending.delete(m.id);
      m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result);
    }
  });
  const send = (method, params) => {
    const id = ++seq;
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      ws.send(JSON.stringify({ id, method, params: params || {} }));
      setTimeout(() => { if (pending.has(id)) { pending.delete(id); reject(new Error('超时')); } }, 8000);
    });
  };
  await send('Runtime.enable');
  const r = await send('Runtime.evaluate', {
    expression: cmd, returnByValue: true, userGesture: true,
  });
  ws.close();
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || 'JS 异常');
  return r.result.value;
}

async function main() {
  const mode = process.argv[2] || 'count';
  const cmd = mode === 'setnow'
    ? `(function(){ document.getElementById("btnNow").click();
        return document.getElementById("start").value; })()`
    : `(function(){ return document.getElementById("cCount").textContent; })()`;

  let lastErr = '';
  for (let i = 0; i < 6; i++) {
    try { console.log(await once(cmd)); return; }
    catch (e) { lastErr = e.message; await sleep(400); }
  }
  throw new Error(lastErr);
}

main().catch(e => { console.error('ERR ' + e.message); process.exit(1); });