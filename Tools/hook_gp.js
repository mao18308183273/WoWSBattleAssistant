'use strict';
// 抓 GetProcAddress 动态解析的所有函数名 —— 揭穿运行时才取的敏感 API
const seen = {};
const SUSPECT = /process|memory|virtual|thread|inject|handle|write|read|nt|protect|alloc|load|module/i;
setTimeout(() => {
  const k = Process.findModuleByName('KERNEL32.dll');
  const gp = k.getExportByName('GetProcAddress');
  Interceptor.attach(gp, { onEnter(args) {
    let n = '';
    try {
      // 第二参可能是字符串（ANSI），也可能是 MAKEINTRESOURCE 序号
      const v = args[1].toInt32();
      if (v < 0x10000) n = '#ordinal' + v;
      else n = args[1].readAnsiString() || '';
    } catch(e) { return; }
    if (!n) return;
    const tag = SUSPECT.test(n) ? '[敏感] ' : '';
    if (!seen[n]) { seen[n] = 1; if (tag) send({t:'log', m: tag + n}); }
    else seen[n]++;
  }});
  // 顺带 hook LoadLibraryW 看它动态加载什么
  const lw = k.getExportByName('LoadLibraryW');
  Interceptor.attach(lw, { onEnter(args) {
    let p=''; try { p = args[0].readUtf16String(200)||''; } catch(e){}
    if (p && !seen['lib:'+p]) { seen['lib:'+p]=1; send({t:'log', m:'[加载库] '+p}); }
  }});
  send({ t: 'log', m: '=== GetProcAddress 监控已装（30 秒）===' });
  setTimeout(() => {
    const sus = Object.keys(seen).filter(x => SUSPECT.test(x) && !x.startsWith('lib:'));
    send({ t: 'log', m: '=== 敏感 API 汇总 ' + sus.length + ' 个 ===' });
    sus.sort((a,b)=>seen[b]-seen[a]).forEach(n =>
      send({t:'log', m: '  ' + String(seen[n]).padStart(5) + 'x  ' + n}));
  }, 30000);
}, 300);
rpc.exports = { all() { return JSON.stringify(seen); } };
