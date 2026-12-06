#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
spawn_trace.py —— 用 Frida spawn 方式启动 Start.exe，从第一条指令开始监控。
解决 attach 模式错过启动期动态 API 解析的问题。

监控四类事件：
  1. GetProcAddress 动态解析的敏感 API（OpenProcess/ReadProcessMemory 等）
  2. 文件访问（游戏 exe / 回放 / 配置）
  3. 网络连接（connect / WinHttpConnect）
  4. 抓屏（BitBlt / PrintWindow / GetDC）

输出实时打印 + 存 frida_spawn.log
"""
import frida
import subprocess
import sys
import time

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass

LOG = 'frida_spawn.log'
_log = open(LOG, 'w', encoding='utf-8')

def out(m):
    print(m, flush=True)
    _log.write(m + '\n')
    _log.flush()

JS = r'''
'use strict';
const seen = {};
let counts = { gp: 0, file: 0, conn: 0, cap: 0 };
const SUSPECT = /OpenProcess|ReadProcessMemory|WriteProcessMemory|VirtualAlloc|VirtualProtect|NtReadVirtualMemory|NtOpenProcess|CreateRemoteThread|SetWindowsHookEx|Toolhelp32|Process32/i;

function once(tag, m) { if (!seen[tag]) { seen[tag] = 1; send({t:'log', m: m}); } }

setTimeout(() => {
  const k = Process.findModuleByName('KERNEL32.dll');

  // ---- 1. GetProcAddress：动态解析揭穿 ----
  const gp = k.getExportByName('GetProcAddress');
  Interceptor.attach(gp, { onEnter(args) {
    let n = '';
    try {
      const v = args[1].toInt32();
      if (v < 0x10000) n = '#ord' + v;
      else n = args[1].readAnsiString() || '';
    } catch(e) { return; }
    if (!n) return;
    counts.gp++;
    if (SUSPECT.test(n)) {
      const key = 'gp:' + n;
      seen[key] = (seen[key] || 0) + 1;
      if (seen[key] === 1 || seen[key] % 50 === 0)
        send({t:'log', m: '[★动态API] ' + n + '  (第' + seen[key] + '次)'});
    }
  }});

  // ---- 2. 文件 ----
  const cf = k.getExportByName('CreateFileW');
  Interceptor.attach(cf, { onEnter(args) {
    let p=''; try { p = args[0].readUtf16String(300)||''; } catch(e){ return; }
    const low = p.toLowerCase();
    if (/\.(wowsreplay|cfg|dat|xml|pak|pkg)$/.test(low) ||
        /replays|world_of_warships|预瞄/.test(low)) {
      counts.file++;
      const key = 'f:' + p;
      seen[key] = (seen[key]||0)+1;
      if (seen[key] <= 3 || seen[key] % 100 === 0)
        send({t:'log', m:'[文件#' + seen[key] + '] ' + p});
    }
  }});

  // ---- 3. 网络 ----
  const w = Process.findModuleByName('WS2_32.dll');
  if (w) {
    const c = w.getExportByName('connect');
    Interceptor.attach(c, { onEnter(args) {
      try {
        const sa = args[1];
        if (sa.isNull()) return;
        const fam = sa.readU16();
        if (fam !== 2) return;
        const port = (sa.add(2).readU8() << 8) | sa.add(3).readU8();
        const ip = sa.add(4).readU8() + '.' + sa.add(5).readU8() + '.' +
                   sa.add(6).readU8() + '.' + sa.add(7).readU8();
        counts.conn++;
        send({t:'log', m:'[★connect] ' + ip + ':' + port});
      } catch(e){}
    }});
  }

  // ---- 4. 抓屏 ----
  const g = Process.findModuleByName('GDI32.dll');
  if (g) {
    const b = g.getExportByName('BitBlt');
    Interceptor.attach(b, { onEnter(args) {
      counts.cap++;
      if (counts.cap <= 3 || counts.cap % 200 === 0)
        send({t:'log', m:'[BitBlt #' + counts.cap + '] ' +
             args[5].toInt32() + 'x' + args[6].toInt32()});
    }});
  }

  send({t:'log', m:'=== 全部 hook 就位。现在：输卡密 → 进游戏 → CTRL+R 启动工具 ==='});
}, 200);

// 每 20 秒报一次心跳计数
setInterval(() => {
  send({t:'log', m:'[心跳] gp=' + counts.gp + ' file=' + counts.file +
       ' conn=' + counts.conn + ' cap=' + counts.cap});
}, 20000);
'''

def main():
    subprocess.run(['taskkill', '/F', '/IM', 'Start.exe'], capture_output=True)
    time.sleep(1)
    pid = frida.spawn([r'F:\预瞄工具\Start.exe'], cwd=r'F:\预瞄工具')
    out('[*] spawn PID = %d' % pid)
    session = frida.attach(pid)
    script = session.create_script(JS)
    script.on('message',
              lambda m, d: out(m['payload'].get('m', '') if m['type'] == 'send'
                               else str(m)[:150]))
    script.load()
    frida.resume(pid)
    out('[*] 已 resume。监控 8 分钟。')
    out('[!] 现在请你：输卡密 → 验证 → 进游戏 → 进战斗 → 按 CTRL+R')
    try:
        time.sleep(480)
    except KeyboardInterrupt:
        pass
    out('[*] 结束')
    session.detach()

if __name__ == '__main__':
    main()
