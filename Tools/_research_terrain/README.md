# 岛屿高度（地形）数据研究 —— 需求 2「山后射击」的地基

> 目标：**非视觉**拿到岛屿高度，用于判断弹道顶点能否越岛。
> 结论：**文件找到了、容器打通了、高度数据定位到了，但 2D 排布还没对上**（下一步只剩这一关）。

---

## 1. 已打通的部分（可复现）

```powershell
python Tools\_research_terrain\dump_terrain.py atoll
```

- 复用 `Tools/_research_minimap/wows_pkg.py`（ISFP idx + raw-deflate pkg）读包。
- 地图包名规则：`bin\<build>\idx\spaces_<map>.idx` + `res_packages\spaces_<map>_0001.pkg`
  （例：`spaces_atoll.idx`，不是 `spaces_s06_Atoll`）。
- 抽出并落到 `Tools/_research_terrain/out/`：
  - `spaces__s06_Atoll__terrain.bin`（解压后 **7,368,320 B**）
  - `spaces__s06_Atoll__space.settings`（明文 XML）
  - `spaces__s06_Atoll__space.ubersettings`、`underwater.png`

## 2. `terrain.bin` 头部实测（Atoll）

```
offset 0x00: 74 72 62 00            magic "trb\0"
offset 0x04: 3c 05 00 00            1340      ← 宽度
offset 0x08: 3c 05 00 00            1340      ← 高度
offset 0x0C: 14 00                  20        ← chunk 数（每边）
offset 0x0E: 43 00                  67        ← chunk 边长（格）
offset 0x10: 00 00 a0 c1            -20.0f    ← 全局最低高度
offset 0x14: 84 c0 b3 41            22.469f   ← 全局最高高度
offset 0x2D6A0 (185,920):            float32 高度场起点
EOF:                                185,920 + 1340×1340×4 = 7,368,320 ✓ 严丝合缝
```

- `20 × 67 = 1340`，所以 1340² 就是**全部 chunk 拼起来**的整图。
- 高度场数值：`min -20.0 / max 22.5 / p50 -9.1`；`>0` 的格子占 **5.7%**，
  而同一张图小地图 `alpha>32` 的陆地占 **5.4%** —— **比例几乎完全吻合，说明这确实是陆地高度**。

## 3. 卡住的一关：2D 排布对不上

用 `Tools/_research_minimap/out/s06_Atoll__minimap.png` 的 alpha 掩码做交叉校验：

| 尝试 | IoU |
|---|---|
| 直接 reshape(1340,1340) + 8 种镜像/转置 | 0.009 ~ 0.055 |
| 按 20×20 个 67×67 chunk 重组（24 种轴排列全试） | ≤ 0.034 |
| 中心裁剪 0.5~1.0 倍 + 8 向翻转 + 掩码反转 | ≤ 0.055 |
| FFT 互相关搜平移（尺度 0.5~1.0） | 峰值 0.043（无对齐解） |

**判读**：数值分布对得上（陆地 5.7% ≈ 5.4%），但**几何位置全错** → 不是"方向错"，而是
**线性字节流到 2D 的映射不是行优先栅格**。剩下那 185,920 字节头部极可能是
**chunk 索引表 / LOD 偏移表**（185,920 = 400 × 464.8，不是整数，所以不是简单的每 chunk 定长记录）。

## 4. 下一步（只剩这一关，成本可控）

1. 把头部 185,920 B 按 u32/u64 打散，找**落在文件内部的偏移量**（值域 `[185920, 7368320)`），
   若有 400 个这样的值，就是 chunk 偏移表，直接按表拼图。
2. 若头部是变长记录，按 `(u16 chunkX, u16 chunkY, u32 offset, u32 size)` 试读，用"解出的图与 alpha 掩码 IoU > 0.6"当验收标准。
3. 验收通过后，用 `Tools/extract_terrain.py` 批量导出成紧凑网格（如 512×512 int16，0.5 m 精度 + 每图 `heightfieldMaxima`），C# 侧加 `TerrainHeightService` 直接查高度。

## 5. 兜底方案（不依赖 terrain.bin，今天就能用）

| 方案 | 精度 | 用途 |
|---|---|---|
| **小地图 alpha 掩码** | 二值（是岛/不是岛），坐标残差 0 | 判"弹道平面是否穿岛"（第一级） |
| **`hitPos.y` 运行时采样** | 单点真值 | 准星压岛时问引擎要一次高度（`battle.getSelfHoopRanging().hitPos`），可用来**校验 terrain.bin 解出来的值** |
| `space.settings` / `ubersettings` | 每图一个 `heightfieldMaxima` 标量 | 高度上界，做 clamp 与合理性检查 |

## 6. 已知元数据（Atoll）

```xml
<!-- space.settings -->
<chunkSize>100.0000</chunkSize>
<bounds><minX>-10</minX><maxX>9</maxX><minY>-10</minY><maxY>9</maxY></bounds>
<terrain><version>200</version><heightMapSize>128</heightMapSize><normalMapSize>128</normalMapSize></terrain>
```

> 注意：`heightMapSize=128` 与 `terrain.bin` 里的 1340 不一致 —— 前者可能是**编辑器**分辨率，
> 后者是**运行时烘焙**分辨率，不要用 128 去反推字节布局。
