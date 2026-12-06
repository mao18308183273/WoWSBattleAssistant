'use strict';
// 确认 Start.exe 到底读什么文件 —— 尤其是是否读 temp.wowsreplay
const seen = {};
function key(p) { return p; }
setTimeout(() => {
  const k = Process.findModuleByName('KERNEL32.dll') ||
            Process.findModuleByName('kernel32.dll');
  const cf = k.getExportByName('CreateFileW');
  Interceptor.attach(cf, { onEnter(args) {
    let p = '';
    try { p = args[0].readUtf16String(300) || ''; } catch(e) { return; }
    if (!p) return;
    const low = p.toLowerCase();
    // 过滤噪音：只看数据类文件
    if (/\.(wowsreplay|cfg|ini|json|dat|log|tmp|xml|txt)$/.test(low) ||
        /replays|world_of_warships|预瞄/.test(low)) {
      if (!seen[p]) {
        seen[p] = 1;
        send({ t: 'log', m: '[文件] ' + p });
      } else {
        seen[p]++;
      }
    }
  }});
  // ReadFile 计数
  const rf = k.getExportByName('ReadFile');
  let reads = 0;
  Interceptor.attach(rf, { onEnter() { reads++; } });
  setInterval(() => {
    send({ t: 'log', m: '[ReadFile 频率] 3 秒 ' + reads + ' 次' });
    reads = 0;
  }, 3000);
  send({ t: 'log', m: '=== 文件监控已装 ===' });
}, 300);

rpc.exports = { files() { return JSON.stringify(seen); } };
