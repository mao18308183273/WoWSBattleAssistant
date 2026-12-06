'use strict';
// 精细监控：ReadFile 每次读 exe 的偏移+大小；BitBlt 真实宽高
const offsets = {};
let samples = 0;
setTimeout(() => {
  const k = Process.findModuleByName('KERNEL32.dll');
  const exeHandle = { h: null };

  // 记录打开 exe 的句柄
  const cf = k.getExportByName('CreateFileW');
  Interceptor.attach(cf, { onEnter(args) {
    try { this.p = args[0].readUtf16String(300)||''; } catch(e){ return; }
    if (/WorldOfWarships64\.exe/i.test(this.p)) {
      // onLeave 里拿返回句柄
      this.isExe = true;
    }
  }, onLeave(ret) {
    if (this.isExe && !ret.isNull()) exeHandle.h = ret.toInt32();
  }});

  // SetFilePointer / SetFilePointerEx —— 每次读的偏移
  try {
    const sf = k.getExportByName('SetFilePointer');
    Interceptor.attach(sf, { onEnter(args) {
      if (exeHandle.h && args[0].toInt32() === exeHandle.h) {
        const dist = args[1].toInt32();   // LONG distanceToMove（有符号）
        const method = args[3].toInt32(); // 0=FILE_BEGIN 1=current 2=end
        offsets['ptr:' + method + ':' + dist] = (offsets['ptr:'+method+':'+dist]||0)+1;
      }
    }});
  } catch(e){}

  // ReadFile —— 读多少字节
  const rf = k.getExportByName('ReadFile');
  Interceptor.attach(rf, { onEnter(args) {
    if (exeHandle.h && args[0].toInt32() === exeHandle.h) {
      const n = args[1].toInt32(); // 要读的字节数
      offsets['read:' + n] = (offsets['read:'+n]||0)+1;
      samples++;
      if (samples <= 5) send({t:'log', m:'[ReadFile 样本] 一次读 ' + n + ' 字节'});
    }
  }});

  // BitBlt 正确参数: (hdcDst, x, y, w, h, hdcSrc, x1, y1, rop)
  const g = Process.findModuleByName('GDI32.dll');
  const bb = g.getExportByName('BitBlt');
  Interceptor.attach(bb, { onEnter(args) {
    const w = args[3].toInt32(), h = args[4].toInt32();
    if (w > 100 && h > 100 && samples < 500)   // 过滤小操作
      send({t:'log', m:'[BitBlt 真实区域] ' + w + 'x' + h +
           '  @(' + args[1].toInt32() + ',' + args[2].toInt32() + ')'});
  }});

  send({t:'log', m:'=== 精细监控就位（30 秒后出统计）==='});
  setTimeout(() => {
    send({t:'log', m:'=== exe 文件读取统计 ==='});
    Object.keys(offsets).sort((a,b)=>offsets[b]-offsets[a]).slice(0,20)
      .forEach(kk => send({t:'log', m:'  ' + String(offsets[kk]).padStart(6) + 'x  ' + kk}));
    send({t:'log', m:'共 ' + samples + ' 次 exe ReadFile'});
  }, 30000);
}, 300);
rpc.exports = {};
