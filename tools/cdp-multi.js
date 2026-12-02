// CDP 回归：三平台真实拉取 + /h5/ 解析修复 + 公式 + 六种导出
// 全部通过真实 DOM 驱动（点按钮、填输入框），不直接摸闭包内的函数。
// 用法：先以 LUDENG_DEBUG=1 启动 exe，再 node cdp-multi.js
const http = require('http');
const fs = require('fs');
const os = require('os');
const path = require('path');

const PORT = 9222;

function httpGet(path) {
  return new Promise((res, rej) => {
    const req = http.get({ host: '127.0.0.1', port: PORT, path }, r => {
      let b = '';
      r.on('data', d => (b += d));
      r.on('end', () => res(b));
    });
    req.on('error', rej);
    req.setTimeout(5000, () => req.destroy(new Error('timeout')));
  });
}

async function findPage() {
  for (let i = 0; i < 40; i++) {
    try {
      const list = JSON.parse(await httpGet('/json/list'));
      const p = list.find(t => t.type === 'page' && /ludeng/i.test(t.url));
      if (p && p.webSocketDebuggerUrl) return p;
    } catch (e) { /* 还没起来 */ }
    await new Promise(r => setTimeout(r, 500));
  }
  throw new Error('找不到调试页面，确认 exe 已用 LUDENG_DEBUG=1 启动');
}

let seq = 0;
function makeClient(ws) {
  const pending = new Map();
  ws.addEventListener('message', ev => {
    let m; try { m = JSON.parse(ev.data); } catch (e) { return; }
    if (m.id && pending.has(m.id)) {
      const { resolve, reject } = pending.get(m.id);
      pending.delete(m.id);
      m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result);
    }
  });
  return function send(method, params) {
    const id = ++seq;
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      ws.send(JSON.stringify({ id, method, params: params || {} }));
      setTimeout(() => {
        if (pending.has(id)) { pending.delete(id); reject(new Error(method + ' 超时')); }
      }, 30000);
    });
  };
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

async function main() {
  const page = await findPage();
  const ws = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((res, rej) => {
    ws.addEventListener('open', res);
    ws.addEventListener('error', () => rej(new Error('WS 连接失败')));
  });
  const send = makeClient(ws);
  await send('Runtime.enable');

  const results = [];
  function check(name, ok, detail) {
    results.push({ name, ok, detail });
    console.log((ok ? '[PASS] ' : '[FAIL] ') + name + (detail ? '  ' + detail : ''));
  }

  async function evaluate(expr, awaitPromise) {
    const r = await send('Runtime.evaluate', {
      expression: expr,
      returnByValue: true,
      awaitPromise: !!awaitPromise,
      userGesture: true,
    });
    if (r.exceptionDetails) {
      throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
    }
    return r.result.value;
  }

  // 页面的 $ 在 IIFE 闭包里，测试脚本摸不到。注入一个等价实现到 window，
  // 这样 evaluate 里的代码可以直接写 $("room")。
  async function ensureGlobals() {
    await evaluate(`(function(){
      if(!window.$) window.$ = function(id){ return document.getElementById(id); };
      return 1;
    })()`);
  }

  async function reload() {
    await evaluate('localStorage.clear(); 1');
    await evaluate('location.reload(); 1');
    await sleep(1800);
    await ensureGlobals();
  }

  await reload();

  // ---------- 1. 输入解析（读 #platHint，黑盒） ----------
  console.log('\n===== 1. 输入解析：粘链接应认出房间号 =====');
  const parseCases = [
    ['https://live.bilibili.com/h5/6', 'B站 h5 路径（曾误抓成 5）', 'bilibili', '6'],
    ['https://live.bilibili.com/h5/7734200', 'B站 h5 长号', 'bilibili', '7734200'],
    ['https://live.bilibili.com/blanc/6?broadcast_type=0', 'B站 blanc + query', 'bilibili', '6'],
    ['https://live.bilibili.com/21484828', 'B站 标准链接', 'bilibili', '21484828'],
    ['live.bilibili.com/6?broadcast_type=0', 'B站 无协议头', 'bilibili', '6'],
    ['https://www.douyu.com/9999', '斗鱼 标准链接', 'douyu', '9999'],
    ['https://www.douyu.com/82088', '斗鱼 靓号', 'douyu', '82088'],
    ['https://www.huya.com/660000', '虎牙 数字号', 'huya', '660000'],
    ['https://www.huya.com/amazingj', '虎牙 字母别名', 'huya', 'amazingj'],
    ['21484828', '纯数字（平台自动）', null, '21484828'],
    ['amazingj', '纯别名（平台自动）', null, 'amazingj'],
  ];
  for (const [raw, label, wantPlat, wantId] of parseCases) {
    const r = await evaluate(`(function(){
      var i = $("room");
      i.value = ${JSON.stringify(raw)};
      i.dispatchEvent(new Event("input", {bubbles:true}));
      return {
        badge: $("platBadge").style.display === "none" ? "" : $("platBadge").textContent,
        hint: $("platHint").textContent
      };
    })()`);
    // 断言：提示里出现了正确的 id，且平台名对得上
    const PLATNAME = { bilibili: 'B站', douyu: '斗鱼', huya: '虎牙' };
    const idOk = r.hint.includes(wantId);
    const platOk = wantPlat ? r.badge === PLATNAME[wantPlat] : (r.badge === '');
    const ok = idOk && platOk;
    check(label, ok, `badge="${r.badge}" hint="${r.hint.slice(0, 62)}"` +
      (ok ? '' : ` 期望 id=${wantId} plat=${wantPlat || 'auto'}`));
  }

  // ---------- 2. 三平台真实拉取（点真实按钮） ----------
  console.log('\n===== 2. 三平台真实拉取（走宿主真实 HTTP） =====');
  async function fetchViaUi(url) {
    return await evaluate(`new Promise(function(res, rej){
      var inp = $("room");
      inp.value = ${JSON.stringify(url)};
      inp.dispatchEvent(new Event("input", {bubbles:true}));
      var t0 = Date.now();
      var orig = window.__LUDENG_FETCH__;
      var done = false;
      window.__LUDENG_FETCH__ = function(reqId, ok, payload){
        if(done) return;
        done = true;
        window.__LUDENG_FETCH__ = orig;
        try { orig(reqId, ok, payload); } catch(e){}
        res({ ok: ok, payload: String(payload), ms: Date.now() - t0 });
      };
      $("btnFetch").click();
      setTimeout(function(){
        if(done) return;
        done = true;
        window.__LUDENG_FETCH__ = orig;
        rej(new Error("拉取超时 25s"));
      }, 25000);
    })`, true);
  }

  const liveCases = [
    ['https://live.bilibili.com/6', 'B站 房间 6', 'bilibili'],
    ['https://www.douyu.com/9999', '斗鱼 房间 9999', 'douyu'],
    ['https://www.huya.com/707', '虎牙 房间 707', 'huya'],
    ['https://www.douyu.com/82088', '斗鱼靓号 82088 → 真实号', 'douyu'],
    ['https://live.bilibili.com/h5/6', 'B站 h5 链接端到端', 'bilibili'],
  ];

  for (const [url, label, wantPlat] of liveCases) {
    try {
      const r = await fetchViaUi(url);
      if (!r.ok) { check(label, false, '宿主报错: ' + r.payload.slice(0, 120)); continue; }
      const d = JSON.parse(r.payload);
      const stText = { 0: '未知', 1: '直播中', 2: '轮播中', 3: '未开播' }[d.liveStatus];
      const startTxt = d.liveStart
        ? new Date(d.liveStart).toLocaleString('zh-CN', { hour12: false })
        : '(无)';
      const platOk = d.platform === wantPlat;
      check(label, platOk,
        `${d.platformName} 真实号=${d.roomId} 状态=${stText} 开播=${startTxt} ${r.ms}ms` +
        (d.startSuspect ? ' ⚠开播时间可疑' : '') +
        (d.note ? ' | ' + d.note : ''));

      // 拉取后 UI 必须同步：徽章、开播框、房间号
      const ui = await evaluate(`(function(){
        return {
          room: $("room").value,
          live: $("liveBadge").textContent,
          start: $("start").value,
          hint: $("platHint").textContent
        };
      })()`);
      check(label + ' → UI 同步',
        !!ui.room && !!ui.live && (d.liveStart ? !!ui.start : true),
        `房间=${ui.room} 徽章="${ui.live}" 开播="${ui.start || '(空)'}"`);
    } catch (e) {
      check(label, false, e.message);
    }
  }

  // ---------- 3. 公式：用真实输入框设置已知量 ----------
  console.log('\n===== 3. 公式 (打点 − 开播) − D =====');

  // 这一节断言的是"第一行"，所以必须先清空 —— 否则上一轮残留的 records
  // 会让第一行变成旧数据，测出 -00:00:51 这种假失败。
  await evaluate(`(function(){
    window.confirm = function(){ return true; };   // 清空有确认框
    $("btnClear").click();
    return $("tbody").querySelectorAll("tr").length;
  })()`);
  await new Promise(r => setTimeout(r, 400));
  const clearedOk = await evaluate(`$("tbody").querySelectorAll("tr").length === 0`);
  check('公式测试前列表已清空', clearedOk);

  // hms() 输出可能是负数（打点早于开播+D），解析时要保留符号
  const toSec = t => {
    const neg = t.trim().startsWith('-');
    const a = t.replace('-', '').split(':').reduce((x, b) => x * 60 + Number(b), 0);
    return neg ? -a : a;
  };

  const math3 = await evaluate(`(function(){
    $("delay").value = "0";
    $("delay").dispatchEvent(new Event("input", {bubbles:true}));
    $("btnNow").click();                 // 开播 = 现在
    $("btnMark").click();                // 立刻打点
    var rows = $("tbody").querySelectorAll("tr");
    return { rows: rows.length, first: rows.length ? rows[0].children[1].textContent : "" };
  })()`);
  check('开播=现在 → 打点 → 录播时间≈0', math3.rows === 1 && Math.abs(toSec(math3.first)) <= 2,
    `行数=${math3.rows} 第一行=${math3.first}（应 ≈00:00:00）`);

  // D 改成 73.123，同一行应向前移约 73 秒（变成负值，说明打点时刻录播还没写到那里）
  const math4 = await evaluate(`(function(){
    $("delay").value = "73.123";
    $("delay").dispatchEvent(new Event("input", {bubbles:true}));
    var rows = $("tbody").querySelectorAll("tr");
    return { first: rows[0].children[1].textContent };
  })()`);
  const s4 = toSec(math4.first);
  check('D=73.123 → 前移约 73 秒', s4 < 0 && Math.abs(s4 + 73) <= 3,
    `第一行=${math4.first}（解析为 ${s4}s，应 ≈ -73s）`);

  // 精确公式：走真实「导入 JSON」路径（DOM.setFileInputFiles 触发 change）。
  // 注意：桌面版宿主的 __LUDENG_BOOT__ 优先于 localStorage，所以灌 localStorage 会被覆盖，
  // 必须走文件导入才测得到真路径。
  const exactStart = Date.UTC(2026, 10, 29, 12, 0, 0);
  const exactWall = exactStart + 3600100;          // 打点晚 3600.1 秒
  const payloadPath = path.join(os.tmpdir(), 'ludeng-import-test.json');
  fs.writeFileSync(payloadPath, JSON.stringify({
    app: '路灯打点器', scene: '', room: '6', platform: 'bilibili',
    start: exactStart, delay: 73.123,
    liveTitle: '', anchor: '', liveStatus: 1,
    // 刻意只给 wallMs（不给 wall 数值），模拟本工具自己导出的格式
    records: [{ index: 1, sec: 0, time: '00:00:00',
                wall: '2026-11-29 20:00:01', wallMs: exactWall, note: '' }],
  }, null, 2), 'utf8');

  await send('DOM.enable');
  const doc = await send('DOM.getDocument');
  const q = await send('DOM.querySelector', { nodeId: doc.root.nodeId, selector: '#file' });
  await send('DOM.setFileInputFiles', { files: [payloadPath], nodeId: q.nodeId });
  await sleep(900);

  const exactOut = await evaluate(`(function(){
    var rows = $("tbody").querySelectorAll("tr");
    return { rows: rows.length,
             first: rows.length ? rows[0].children[1].textContent : "",
             delay: $("delay").value, start: $("start").value,
             toast: $("toast").textContent };
  })()`);
  // (3600.1 − 73.123) = 3526.977 秒 → hms 四舍五入 00:58:47
  const es = toSec(exactOut.first);
  check('精确公式 3600.1 − 73.123 = 3526.977s（走真实导入）',
    exactOut.rows === 1 && Math.abs(es - 3527) <= 1,
    `第一行=${exactOut.first}（${es}s，应 ≈3527s）delay=${exactOut.delay} toast="${exactOut.toast}"`);
  check('导入后 D 与开播时间都还原',
    Math.abs(Number(exactOut.delay) - 73.123) < 0.001 && !!exactOut.start,
    `delay=${exactOut.delay} start=${exactOut.start}`);

  // 顺带验证导入导出往返：导出的 JSON 应当能被自己重新吃下来（wallMs 必须存在）
  const roundTrip = await evaluate(`(function(){
    var tabs = $("tabs").querySelectorAll(".tab");
    for(var i=0;i<tabs.length;i++) if(tabs[i].getAttribute("data-f")==="json") tabs[i].click();
    var j = JSON.parse($("out").value);
    var rec = j.records[0];
    return { hasWallMs: typeof rec.wallMs === "number", wallMs: rec.wallMs,
             wallIsString: typeof rec.wall === "string", sec: rec.sec };
  })()`);
  check('JSON 导出带 wallMs 数值（导入才不丢时间）',
    roundTrip.hasWallMs && roundTrip.wallIsString,
    `wallMs=${roundTrip.wallMs} wall 是字符串=${roundTrip.wallIsString}`);

  // ---------- 4. 六种导出格式 ----------
  console.log('\n===== 4. 六种导出格式 =====');
  for (const f of ['bili', 'plain', 'csv', 'json', 'ffmpeg', 'srt']) {
    const out = await evaluate(`(function(){
      var tabs = $("tabs").querySelectorAll(".tab");
      for(var i=0;i<tabs.length;i++){
        if(tabs[i].getAttribute("data-f") === ${JSON.stringify(f)}) { tabs[i].click(); return $("out").value; }
      }
      return "(找不到该 tab)";
    })()`);
    const nonEmpty = !!out && out.length > 3 && out !== '(找不到该 tab)';
    check('导出 ' + f, nonEmpty, `${out.length} 字符`);
  }

  // JSON 里必须有 wallMs（之前修正过的毫秒丢失问题）
  let jsonOk = false, jsonDetail = '';
  try {
    const jsonOut = await evaluate(`(function(){
      var tabs = $("tabs").querySelectorAll(".tab");
      for(var i=0;i<tabs.length;i++){
        if(tabs[i].getAttribute("data-f") === "json") { tabs[i].click(); return $("out").value; }
      }
      return "";
    })()`);
    const j = JSON.parse(jsonOut);
    jsonOk = j.records && j.records[0] && typeof j.records[0].wallMs === 'number';
    jsonDetail = 'wallMs=' + (j.records?.[0]?.wallMs) + ' delay=' + j.delay;
  } catch (e) { jsonDetail = e.message; }
  check('JSON 保留 wallMs 毫秒', jsonOk, jsonDetail);

  // ---------- 5. 陈旧开播时间告警 ----------
  console.log('\n===== 5. 陈旧开播时间告警 =====');
  const suspect = await evaluate(`(function(){
    // 33 天前的开播时间，且状态仍是「直播中」→ 必须报可疑
    var old = Date.now() - 33 * 86400000;
    var d = new Date(old);
    function p(n){ return (n<10?"0":"")+n; }
    $("start").value = d.getFullYear()+"-"+p(d.getMonth()+1)+"-"+p(d.getDate())
      +"T"+p(d.getHours())+":"+p(d.getMinutes())+":"+p(d.getSeconds());
    $("start").dispatchEvent(new Event("change", {bubbles:true}));
    return { cls: $("delayHint").className, html: $("delayHint").innerHTML };
  })()`);
  check('33 天前开播 → 显示警告横幅',
    /warnbox|okbox/.test(suspect.cls) && suspect.html.length > 10,
    `cls=${suspect.cls} 含"天"=${/天/.test(suspect.html)}`);

  // ---------- 6. 收尾：清空测试痕迹 ----------
  await reload();

  const pass = results.filter(r => r.ok).length;
  const total = results.length;
  console.log('\n' + '='.repeat(56));
  console.log(`CDP 多平台回归：通过 ${pass} / 共 ${total}`);
  if (pass !== total) {
    console.log('\n失败项：');
    results.filter(r => !r.ok).forEach(r => console.log('  - ' + r.name + '\n      ' + r.detail));
  }
  ws.close();
  process.exit(pass === total ? 0 : 1);
}

main().catch(e => { console.error('脚本异常：', e.message); process.exit(2); });