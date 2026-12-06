'use strict';
// 工作状态下的行为画像：共享内存？抓屏频率？热键轮询？
const c = { fm:0, mv:0, bb:0, key:0, px:0,Stretch:0, transparent:0, layer:0 };
let bbSizes = {};
setTimeout(() => {
  const k = Process.findModuleByName('KERNEL32.dll');

  // ---- 共享内存三件套 ----
  ['OpenFileMappingW','OpenFileMappingA'].forEach(n => {
    try { const f = k.getExportByName(n);
      Interceptor.attach(f, { onEnter(args) {
        let p=''; try{p=args[0].readUtf16String(200)||'';}catch(e){}
        c.fm++;
        send({t:'log', m:'[★OpenFileMapping] ' + p});
      }});
    } catch(e){}
  });
  try { const mv = k.getExportByName('MapViewOfFile');
    Interceptor.attach(mv, { onEnter(args) {
      c.mv++;
      send({t:'log', m:'[★MapViewOfFile] 大小=' + args[3].toInt32() + ' 保护=' + args[4].toInt32()});
    }});
  } catch(e){}

  // ---- 抓屏频率与真实尺寸 ----
  const g = Process.findModuleByName('GDI32.dll');
  const bb = g.getExportByName('BitBlt');
  Interceptor.attach(bb, { onEnter(args) {
    c.bb++;
    const w = args[3].toInt32(), h = args[4].toInt32();
    const kk = w + 'x' + h;
    bbSizes[kk] = (bbSizes[kk]||0)+1;
  }});
  // StretchBlt（缩放拷贝，视觉处理常用）
  try { const sb = g.getExportByName('StretchBlt');
    Interceptor.attach(sb, { onEnter(args) {
      c.Stretch++;
      send({t:'log', m:'[StretchBlt] ' + args[5].toInt32() + 'x' + args[6].toInt32() + ' ← ' + args[11].toInt32() + 'x' + args[12].toInt32()});
    }});
  } catch(e){}
  // GetPixel 逐像素
  try { const gp = g.getExportByName('GetPixel');
    Interceptor.attach(gp, { onEnter() { c.px++; } });
  } catch(e){}

  // ---- 热键轮询 ----
  const u = Process.findModuleByName('USER32.dll');
  try { const ga = u.getExportByName('GetAsyncKeyState');
    Interceptor.attach(ga, { onEnter() { c.key++; } });
  } catch(e){}
  // 分层窗口（overlay 必用）
  try { const sw = u.getExportByName('SetLayeredWindowAttributes');
    Interceptor.attach(sw, { onEnter() { c.layer++;
      send({t:'log', m:'[★SetLayeredWindowAttributes] —— 创建了半透明 overlay！'});
    }});
  } catch(e){}

  send({t:'log', m:'=== 工作状态监控就位（25 秒后出报告）==='});
  setTimeout(() => {
    send({t:'log', m:'=== 25 秒行为统计 ==='});
    send({t:'log', m:'  OpenFileMapping : ' + c.fm});
    send({t:'log', m:'  MapViewOfFile   : ' + c.mv});
    send({t:'log', m:'  BitBlt          : ' + c.bb});
    send({t:'log', m:'  StretchBlt      : ' + c.Stretch});
    send({t:'log', m:'  GetPixel        : ' + c.px});
    send({t:'log', m:'  GetAsyncKeyState: ' + c.key});
    send({t:'log', m:'  分层窗口设置    : ' + c.layer});
    send({t:'log', m:'  BitBlt 尺寸分布:'});
    Object.keys(bbSizes).sort((a,b)=>bbSizes[b]-bbSizes[a]).slice(0,8)
      .forEach(kk => send({t:'log', m:'    ' + kk + '  × ' + bbSizes[kk]}));
  }, 25000);
}, 200);
rpc.exports = {};
