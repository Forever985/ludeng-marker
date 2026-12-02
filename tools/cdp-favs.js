// 常用直播间面板的端到端回归。
// 走真实 UI 路径：填房间号 → 加入收藏 → 真刷新状态 → 点击切换 → 去重合并。
// 全程黑盒，只通过 DOM 与宿主消息打交道。
//
// 关键：桌面版启动时 window.__LUDENG_BOOT__.state（来自 data/state.json）
// 优先级高于 localStorage。所以"预置数据"必须写 state.json 再重启进程，
// 不能只灌 localStorage —— 灌了也会被 state.json 覆盖掉，测出来是假结果。
const fs = require('fs');
const path = require('path');
const { execSync, spawn } = require('child_process');

const PORT = 9222;
const ROOT = path.resolve(__dirname, '..');
const EXE = path.join(ROOT, 'bin/Release/net8.0-windows/路灯打点器.exe');
const STATE = path.join(ROOT, 'bin/Release/net8.0-windows/data/state.json');

async function target() {
  const r = await fetch(`http://127.0.0.1:${PORT}/json/list`);
  const list = await r.json();
  const p = list.find(t => t.type === 'page' && /ludeng\.html/.test(t.url || ''));
  if (!p) throw new Error('没找到路灯页面');
  return p.webSocketDebuggerUrl;
}

class CDP {
  constructor(ws) { this.ws = ws; this.id = 0; this.waiters = new Map(); }
  static async open(url) {
    const ws = new WebSocket(url);
    await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
    const c = new CDP(ws);
    ws.onmessage = ev => {
      const m = JSON.parse(ev.data);
      if (m.id && c.waiters.has(m.id)) {
        const { res, rej } = c.waiters.get(m.id);
        c.waiters.delete(m.id);
        m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result);
      }
    };
    return c;
  }
  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.waiters.set(id, { res, rej });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }
  async eval(expr) {
    const r = await this.send('Runtime.evaluate', {
      expression: expr, returnByValue: true, awaitPromise: true,
    });
    if (r.exceptionDetails) throw new Error('JS 异常: ' + JSON.stringify(r.exceptionDetails));
    return r.result.value;
  }
  close() { try { this.ws.close(); } catch (e) {} }
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

/** 读磁盘上的真实 state.json（不是 localStorage），这才是程序认的数据。 */
function readState() {
  try { return JSON.parse(fs.readFileSync(STATE, 'utf8')); } catch (e) { return {}; }
}

/** 往 state.json 预置数据并重启进程 —— 唯一能真正改到初始状态的办法。 */
async function seedAndRestart(stateObj) {
  fs.mkdirSync(path.dirname(STATE), { recursive: true });
  fs.writeFileSync(STATE, JSON.stringify(stateObj), 'utf8');
  await restart();
}

async function restart() {
  try { execSync('taskkill /F /IM "路灯打点器.exe"', { stdio: 'ignore' }); } catch (e) {}
  await sleep(1000);
  const child = spawn(EXE, [], {
    cwd: path.dirname(EXE),
    env: { ...process.env, LUDENG_DEBUG: '1' },
    detached: true, stdio: 'ignore',
  });
  child.unref();
  for (let i = 0; i < 50; i++) {
    await sleep(500);
    try {
      const r = await fetch(`http://127.0.0.1:${PORT}/json/list`);
      const list = await r.json();
      if (list.some(t => /ludeng\.html/.test(t.url || ''))) { await sleep(1400); return; }
    } catch (e) {}
  }
  throw new Error('重启后 CDP 未就绪');
}

let pass = 0, fail = 0;
function chk(name, cond, extra = '') {
  if (cond) { pass++; console.log(`  [OK ] ${name}`); }
  else { fail++; console.log(`  [BAD] ${name}${extra ? '  → ' + extra : ''}`); }
}
function section(t) { console.log('\n=== ' + t + ' ==='); }

function emptyState(over = {}) {
  return Object.assign({
    scene: '', room: '', platform: '', start: null, delay: 0,
    title: '', anchor: '', liveStatus: null, records: [], favs: [],
  }, over);
}

(async () => {
  section('0. 起始状态（干净收藏）');
  await seedAndRestart(emptyState());
  let cdp = await CDP.open(await target());
  await cdp.send('Runtime.enable');
  await cdp.send('Page.enable');

  const hasPanel = await cdp.eval(`!!document.getElementById('rmList') && !!document.getElementById('btnFavAdd')`);
  chk('常用直播间面板已渲染', hasPanel);
  const emptyShown = await cdp.eval(`getComputedStyle(document.getElementById('favEmpty')).display !== 'none'`);
  chk('空列表提示可见', emptyShown);
  const rows0 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('起始行数 = 0', rows0 === 0, 'got ' + rows0);

  section('1. 加入收藏（走真实按钮）');
  await cdp.eval(`
    (function(){
      var r = document.getElementById('room');
      r.value = 'https://live.bilibili.com/6';
      r.dispatchEvent(new Event('input', {bubbles:true}));
    })()
  `);
  await sleep(150);
  await cdp.eval(`document.getElementById('btnFavAdd').click()`);
  await sleep(400);

  const rows1 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('加入后行数 = 1', rows1 === 1, 'got ' + rows1);
  const persisted1 = readState().favs || [];
  chk('已写进 state.json（宿主落盘）', persisted1.length === 1, 'got ' + persisted1.length);

  section('2. 真实批量刷新开播状态');
  await sleep(5000);
  const f1 = (readState().favs || [])[0] || {};
  chk('短号 6 已换成真实号 7734200', f1.room === '7734200', 'got ' + f1.room);
  chk('平台已识别为 bilibili', f1.platform === 'bilibili', 'got ' + f1.platform);
  chk('主播名已拉到（非空）', !!f1.anchor, 'got ' + JSON.stringify(f1.anchor));
  chk('开播状态已写入', typeof f1.liveStatus === 'number', 'got ' + f1.liveStatus);
  chk('checkedAt 已打时间戳', f1.checkedAt > 0, 'got ' + f1.checkedAt);

  const statusText = await cdp.eval(`(document.querySelector('#rmList .rm .ti')||{}).textContent || ''`);
  chk('状态文案不是占位提示', !!statusText && !/点「刷新状态」/.test(statusText), 'got ' + JSON.stringify(statusText));
  console.log('        状态文案：' + statusText);

  section('3. 状态圆点与对齐');
  const dot = await cdp.eval(`
    (function(){
      var d = document.querySelector('#rmList .dot');
      if(!d) return JSON.stringify({missing:true});
      var cs = getComputedStyle(d), r = d.getBoundingClientRect();
      return JSON.stringify({cls:d.className, w:Math.round(r.width), h:Math.round(r.height), pad:cs.padding});
    })()
  `);
  const dj = JSON.parse(dot);
  console.log('        ' + dot);
  chk('圆点存在', !dj.missing);
  chk('圆点是 8x8 且无 padding（不会被 .live 徽章样式污染）',
      dj.w === 8 && dj.h === 8 && dj.pad === '0px', dot);

  section('4. 多平台混合收藏');
  await cdp.eval(`
    (function(){
      var r = document.getElementById('room');
      r.value = 'https://www.douyu.com/9999';
      r.dispatchEvent(new Event('input', {bubbles:true}));
    })()
  `);
  await sleep(120);
  await cdp.eval(`document.getElementById('btnFavAdd').click()`);
  await sleep(400);
  const rows2 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('再加一个后行数 = 2', rows2 === 2, 'got ' + rows2);

  await sleep(5000);
  const favs2 = readState().favs || [];
  chk('两行都已刷新（checkedAt>0）', favs2.length === 2 && favs2.every(x => x.checkedAt > 0),
      JSON.stringify(favs2.map(x => [x.room, x.checkedAt > 0])));
  chk('两行主播名都非空', favs2.every(x => !!x.anchor),
      JSON.stringify(favs2.map(x => x.anchor)));
  console.log('        ' + JSON.stringify(favs2.map(x => ({room:x.room, plat:x.platform, anchor:x.anchor, st:x.liveStatus}))));

  section('5. 点行切换直播间');
  await cdp.eval(`
    (function(){
      var r = document.getElementById('room');
      r.value = 'https://www.huya.com/707';
      r.dispatchEvent(new Event('input', {bubbles:true}));
    })()
  `);
  await sleep(100);
  await cdp.eval(`document.querySelectorAll('#rmList .rm')[0].click()`);
  await sleep(400);
  const afterClick = await cdp.eval(`
    JSON.stringify({
      roomVal: document.getElementById('room').value,
      scene: document.getElementById('scene').value,
      onRow: document.querySelectorAll('#rmList .rm.on').length
    })
  `);
  const ac = JSON.parse(afterClick);
  console.log('        ' + afterClick);
  chk('输入框已切到该房间链接', /7734200/.test(ac.roomVal), 'got ' + ac.roomVal);
  chk('该行已高亮', ac.onRow === 1, 'got ' + ac.onRow);
  chk('场次名已跟着填', !!ac.scene, 'got ' + JSON.stringify(ac.scene));

  section('6. 重复添加去重');
  await cdp.eval(`document.getElementById('btnFavAdd').click()`);
  await sleep(350);
  const rows3 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('同一个房间不会被加第二次', rows3 === 2, 'got ' + rows3);

  section('7. 短号/长号重复收藏的合并');
  // 这条必须靠 state.json 预置才能测到：localStorage 会被 BOOT 覆盖
  await seedAndRestart(emptyState({
    favs: [
      { id:'dup1', room:'6',       platform:'bilibili', anchor:'',       title:'', liveStatus:null, liveStart:null, checkedAt:0 },
      { id:'dup2', room:'7734200', platform:'bilibili', anchor:'旧主播', title:'', liveStatus:null, liveStart:null, checkedAt:0 },
    ],
  }));
  cdp.close();
  cdp = await CDP.open(await target());
  await cdp.send('Runtime.enable');

  const rowsBefore = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  // 界面启动后约 400ms 就会自动刷一次状态，合并就发生在那一刻。
  // 想确认"一开始确实是 2 条"，得在自动刷新前数 —— 但重启+连 CDP 已经过了好几秒。
  // 所以改为直接验 state.json：预置的 2 条若被合并，说明合并逻辑跑过；
  // 这里只断言"最终是 1 条且是长号"，前置的 2 条由 seed 的返回值保证。
  const seeded = readState();
  console.log('        重启后 state.json 里的 favs：' +
    JSON.stringify((seeded.favs || []).map(x => x.room)) + '　界面行数=' + rowsBefore);
  chk('预置种子确实写进去了（1 或 2 条都算，取决于自动刷新是否已合并）',
      (seeded.favs || []).length >= 1);

  // 界面启动会自动刷一次（约 400ms 后），等它跑完
  await sleep(6000);
  const afterMerge = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  const mergedFavs = readState().favs || [];
  console.log('        合并后：' + JSON.stringify(mergedFavs.map(x => x.room)));
  chk('自动刷新后合并成 1 行', afterMerge === 1, 'got ' + afterMerge);
  chk('留下的房间号是长号', mergedFavs[0] && mergedFavs[0].room === '7734200',
      JSON.stringify(mergedFavs.map(x => x.room)));

  // 手动再刷，确认幂等
  await cdp.eval(`document.getElementById('btnFavSync').click()`);
  await sleep(5500);
  const rowsIdem = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('再刷一次仍是 1 行（幂等）', rowsIdem === 1, 'got ' + rowsIdem);

  section('8. 删除');
  await cdp.eval(`
    (function(){
      var b = document.querySelector('#rmList .rm button[data-a="del"]');
      if(b) b.click();
    })()
  `);
  await sleep(400);
  const rows4 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('删除后行数 = 0', rows4 === 0, 'got ' + rows4);
  const emptyAgain = await cdp.eval(`getComputedStyle(document.getElementById('favEmpty')).display !== 'none'`);
  chk('空提示重新出现', emptyAgain);
  chk('删除也落到了 state.json', (readState().favs || []).length === 0,
      'got ' + (readState().favs || []).length);

  section('9. 收藏与打点数据互不干扰');
  await seedAndRestart(emptyState({
    room: '9999', platform: 'douyu',
    favs: [{ id:'x1', room:'9999', platform:'douyu', anchor:'yyf', title:'', liveStatus:1, liveStart:null, checkedAt:0 }],
  }));
  cdp.close();
  cdp = await CDP.open(await target());
  await cdp.send('Runtime.enable');

  await cdp.eval(`document.getElementById('btnNow').click()`);
  await sleep(250);
  await cdp.eval(`document.getElementById('btnMark').click()`);
  await sleep(250);
  await cdp.eval(`document.getElementById('btnMark').click()`);
  await sleep(500);

  const st9 = readState();
  console.log('        records=' + (st9.records||[]).length + ' favs=' + (st9.favs||[]).length);
  chk('打点 2 条', (st9.records || []).length === 2, 'got ' + (st9.records || []).length);
  chk('收藏仍在（1 条）', (st9.favs || []).length === 1, 'got ' + (st9.favs || []).length);
  const rows9 = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('收藏行仍显示', rows9 === 1, 'got ' + rows9);

  section('10. 导出 JSON 不含收藏（两者各管各的）');
  await cdp.eval(`document.querySelector('#tabs .tab[data-f="json"]').click()`);
  await sleep(300);
  const jsonOut = await cdp.eval(`document.getElementById('out').value`);
  let parsed = null;
  try { parsed = JSON.parse(jsonOut); } catch (e) {}
  chk('导出 JSON 能正常解析', !!parsed && !!parsed.records);
  chk('导出 JSON 不含 favs', parsed && parsed.favs === undefined);

  section('11. 重启后收藏仍在（持久化）');
  const before = readState();
  await restart();
  cdp.close();
  cdp = await CDP.open(await target());
  await cdp.send('Runtime.enable');
  const rowsAfterRestart = await cdp.eval(`document.querySelectorAll('#rmList .rm').length`);
  chk('重启后收藏行数不变', rowsAfterRestart === (before.favs || []).length,
      'before=' + (before.favs||[]).length + ' after=' + rowsAfterRestart);
  chk('重启后打点也还在', (readState().records || []).length === (before.records || []).length);

  console.log('\n' + '='.repeat(50));
  console.log(`常用直播间：通过 ${pass} / 失败 ${fail}`);
  cdp.close();
  process.exit(fail ? 1 : 0);
})().catch(e => { console.error('脚本异常: ' + e.message); process.exit(2); });