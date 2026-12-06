'use strict';
rpc.exports = {
  dump() {
    const mods = Process.enumerateModules();
    const interesting = [];
    const all = [];
    for (const m of mods) {
      const n = m.name.toLowerCase();
      all.push(m.name);
      // 视觉/图像/AI 相关库
      if (/cv2|opencv|numpy|pil|pillow|torch|onnx|tensorflow|d3d|dxgi|dxva|gdi|dxgi|capture|screen|mss|win32/.test(n)) {
        interesting.push(m.name + ' @ ' + m.base + ' (' + Math.round(m.size/1024) + 'KB)');
      }
    }
    return {
      total: mods.length,
      interesting: interesting,
      all: all.join('\n')
    };
  }
};
