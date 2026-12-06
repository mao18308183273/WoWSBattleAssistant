'use strict';
// 确认 Start.exe 用什么方式抓屏 + 频率 + 图像尺寸
const stat = {};
let lastLog = 0;

function bump(k, extra) {
  stat[k] = (stat[k] || 0) + 1;
  // 每类第一次命中时打详情
  if (stat[k] === 1 && extra) send({ t: 'log', m: '[首次] ' + k + '  ' + extra });
}

function gdihook() {
  const g = Process.findModuleByName('GDI32.dll');
  if (!g) return;
  // BitBlt(srcDC, x,y,w,h, dstDC, ...) —— 经典抓屏
  try {
    const b = g.getExportByName('BitBlt');
    Interceptor.attach(b, { onEnter(args) {
      const w = args[5].toInt32(), h = args[6].toInt32();
      bump('GDI BitBlt', '区域 ' + w + 'x' + h);
    }});
  } catch(e) {}
  // GetDIBits —— 把抓到的位图读成像素数组
  try {
    const d = g.getExportByName('GetDIBits');
    Interceptor.attach(d, { onEnter(args) {
      bump('GDI GetDIBits', '像素读取');
    }});
  } catch(e) {}
  // GetPixel —— 逐像素（很慢）
  try {
    const p = g.getExportByName('GetPixel');
    Interceptor.attach(p, { onEnter() { bump('GDI GetPixel'); } });
  } catch(e) {}
}

function dxgihook() {
  // DXGI 桌面复制：AcquireNextFrame 是虚表函数，通过 COM vtable hook
  // 简化：hook D3D11CreateDevice 的出现时机即可确认它初始化了 DX 抓屏
  const dx = Process.findModuleByName('d3d11.dll');
  if (!dx) { send({ t: 'log', m: '[!] d3d11.dll 未加载' }); return; }
  try {
    const c = dx.getExportByName('D3D11CreateDevice');
    Interceptor.attach(c, { onEnter() {
      bump('D3D11CreateDevice', '初始化 DX（可能用于桌面复制抓屏）');
    }});
  } catch(e) {}
  // AcquireNextFrame 通过 IUnknown vtable：IDXGIOutputDuplication 在
  // dxgi.dll 的 CreateDXGIFactory1 之后由用户拿到。虚表位置：
  // IDXGIOutputDuplication::AcquireNextFrame 是 vtable 第 10 个槽（索引9）
  // 太脆弱，先靠 D3D11CreateDevice + BitBlt 频率对比判断。
}

function userhook() {
  const u = Process.findModuleByName('USER32.dll');
  if (!u) return;
  // PrintWindow —— 抓指定窗口（比 BitBlt 全屏更精准）
  try {
    const p = u.getExportByName('PrintWindow');
    Interceptor.attach(p, { onEnter(args) {
      bump('USER32 PrintWindow', 'hwnd=' + args[0]);
    }});
  } catch(e) {}
  // GetDC / GetWindowDC
  try {
    const d = u.getExportByName('GetDC');
    Interceptor.attach(d, { onEnter(args) {
      bump('USER32 GetDC', args[0].isNull() ? '整屏' : 'hwnd=' + args[0]);
    }});
  } catch(e) {}
}

setTimeout(() => {
  send({ t: 'log', m: '=== 抓屏方式探测（15 秒）===' });
  gdihook(); dxgihook(); userhook();
  setTimeout(() => {
    const keys = Object.keys(stat);
    if (!keys.length) { send({ t: 'log', m: '（15 秒内无任何抓屏调用）' }); return; }
    send({ t: 'log', m: '=== 15 秒统计 ===' });
    keys.sort((a,b) => stat[b]-stat[a]).forEach(k =>
      send({ t: 'log', m: '  ' + k.padEnd(22) + stat[k] }));
  }, 15000);
}, 300);

rpc.exports = { stats() { return JSON.stringify(stat); } };
