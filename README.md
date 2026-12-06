# CadAI —— AutoCAD AI 助手

在 AutoCAD 里用自然语言读写图纸：查实体、做统计、批量绘制、移动/旋转/缩放、改图层颜色、删除、撤销。

- 面板直接停靠在 CAD 里，不用切窗口
- 41 个工具，读、算、改、画、审都有
- 写操作默认先预览，批量改动全成或全不写
- 支持 DeepSeek / 通义千问 / 智谱 / 混元 / MiniMax / Kimi，也可自定义

---

## 下载安装

不想自己编译，直接下打包好的：[Releases](https://github.com/kophmz/cadai/releases/latest)

1. 解压 `CADAI.zip` 到任意目录（路径别带空格，别放 C 盘根目录）
2. 运行 `install-autoload.bat` —— 它只在 `%APPDATA%\Autodesk\ApplicationPlugins\` 建一个指向该目录的**链接**，不拷贝文件
3. 重启 AutoCAD，命令行敲 `AICHAT` 打开面板（`AISTATUS` 看状态）

配置、API key、自己写的 skills 都在解压目录的 `users\` 下，跟着文件夹走。换机器或挪了路径，重跑一次 `install-autoload.bat` 即可，key 不用重填。

> 打包产物里不含 `users\config.json`（含 API key）、`runtime.json`、`baseline`——`package.cmd` 会在命中这些文件时直接失败。

---

## 兼容版本

按运行时分成两个包，都只支持 x64：

| 产物 | 目标框架 | 覆盖版本 |
|---|---|---|
| `dist/net472-acad2015-2024/` | net472 | AutoCAD 2015 ~ 2024 |
| `dist/net8-acad2025-2027/` | net8.0-windows | AutoCAD 2025 ~ 2027 |

---

## 编译

需要 .NET SDK 8。不用装 AutoCAD，API 从 NuGet 包 `AutoCAD.NET` 取。

```bat
build.cmd
```

只编一个：

```bat
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net472 -o dist\net472-acad2015-2024
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net8.0-windows -o dist\net8-acad2025-2027
```

`-t:Rebuild` 不能省，增量构建可能发旧 DLL。想对着本机真实安装的 AutoCAD 编，加 `-p:AcadDir="D:\Program Files\Autodesk\AutoCAD 2018"`。

---

## 加载

1. `SECURELOAD` 若为 1，用 `TRUSTEDPATHS` 把对应产物目录加进受信任路径
2. `NETLOAD` 选对应目录的 `CadAi.Acad.dll`
3. 命令行出现 `[CadAI] 已加载，服务地址 http://127.0.0.1:xxxxx/chat.html`
4. 输入 `AICHAT` 唤起面板

| 命令 | 作用 |
|---|---|
| `AICHAT` | 唤起面板 |
| `AIHIDE` | 隐藏面板（服务继续跑） |
| `AIWEB` | 改用系统浏览器打开 |
| `AICFG` | 打开 `config.json` |
| `AIPROV` | 列出并切换供应商 |
| `AICHECK` | 图纸自检 |
| `AISTATUS` | 查看服务地址 |
| `AISTOP` | 停掉本地服务 |

面板会跟随 CAD 深/浅色主题。

---

## 配置

面板右上角「设置」按供应商维度配置，切换供应商即换整套 endpoint / key / model。

| 供应商 | api_url | 备注 |
|---|---|---|
| DeepSeek | `https://api.deepseek.com/v1` | 支持图片输入 |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | 必须带 `/compatible-mode` |
| 智谱AI | `https://open.bigmodel.cn/api/paas/v4` | 必须带 `/paas/v4` |
| 腾讯混元 | `https://api.hunyuan.cloud.tencent.com/v1` | |
| MiniMax | `https://api.minimax.chat/v1` | |
| Kimi | `https://api.moonshot.cn/v1` | |

其它厂商选「自定义」，填自己的端点，协议可选 `openai` / `anthropic` / `gemini`。

```json
{
  "suppliers": {
    "DeepSeek": {
      "api_key": "sk-...", "api_url": "https://api.deepseek.com/v1",
      "model": "deepseek-flash", "max_tokens": 16384
    }
  },
  "current_supplier": "DeepSeek",
  "vision_model": "",
  "chat_model_supports_vision": false
}
```

完整样例见 [`docs/config.example.json`](docs/config.example.json)。改配置请改 `suppliers` 里对应条目。

**视觉模型**默认不分流，图片直接发给当前模型。要单独指定就填 `vision_model`（如 `qwen-vl-max`），默认与主模型共用同一个 Key。

**环境变量**优先级最高且不落盘：`CADAI_API_KEY`、`CADAI_API_URL`、`CADAI_MODEL`、`CADAI_VISION_MODEL`。

**长期记忆**是数据根下的 `memory.md`，每轮注入 system prompt，适合写图层命名、单位、比例这类每次都重复的约定。面板「设置 → 长期记忆」可编辑。

**max_tokens** 日常问答 4096 够用，长文档 8192 ~ 16384，别贴模型上限，只会让它有空间啰嗦。

数据根、缓存、skill 机制等细节见 [`docs/STRUCTURE.md`](docs/STRUCTURE.md) 与 [`BUILD-FOR-AI.md`](BUILD-FOR-AI.md)。

---

## 功能清单（41 个工具）

以下按 `src/CadAi.Core/Web/tools.json` 的实际 schema 逐项核对。

**图纸信息与量算**

| 工具 | 功能 |
|---|---|
| `get_drawing_info` | 图纸概览：文件名、单位、实体总数与分类、图层（颜色/开关/冻结/锁定）、块定义、当前选择集 |
| `get_layouts` | 列出所有布局及视口真实参数：纸面尺寸、视口数、各视口 center/width/height/custom_scale |
| `list_system_variables` | 只读查询系统变量（LTSCALE/DIMSCALE/PSLTSCALE/MSLTSCALE/CANNOSCALE/LWDISPLAY/PDMODE），不附建议值 |
| `get_layer_inventory` | 图层清单：每层实体数、类型分布、线型/线宽显式覆盖计数 |
| `get_block_inventory` | 块清单：每个块定义引用数、是否动态块、属性标签与取值（`include_attributes` 开启时） |
| `find_gaps` | 找悬空端点与近失（容差内未接上）；网格分桶，需配合 `exclude_layers` 排除图框/引线 |
| `trace_boundary` | 给区域内点围出闭合边界；边匹配校验闭合性，开口区域整体失败不写 |
| `get_selected_entities` | 取用户当前在 CAD 里选中的实体（handle/type/layer/color/extents） |
| `find_entities` | 按图层/类型/颜色/文字/块名/XData 搜实体，条件 AND，上限 200 |
| `query_entity` | 按 handle 查单个实体全部属性与几何：端点/长度/圆心半径/顶点/面积/文字/块属性/填充图案 |
| `get_entities_stats` | 一次性遍历聚合：按类型计数、面积总和/均值/最大/最小、长度总和/计数（曲线弧长）；只给 `xdata_app` 时按 XData 值分组 |
| `measure` | 按 handles 汇总数量/总长度/总面积；或给两点返回距离、dx/dy、方位角 |
| `list_raster_images` | 列出插入的光栅图：handle、文件名、源路径、像素尺寸、插入点、旋转缩放 |
| `show_raster_image` | 读光栅图像素交视觉模型，看清图里文字/图形/颜色；单轮最多 3 张 |
| `capture_view` | 把图纸虚拟打印成 PNG 交视觉模型，用于核对版式、标注与渲染效果 |
| `zoom_to` | 按 handle / extents / 中心点+高度设视图，改完图让用户看到结果 |

**文件读写**

| 工具 | 功能 |
|---|---|
| `read_file` | 读本机文本、xlsx/xlsm（可指定 sheet）、图片交视觉模型；默认图纸目录，其他目录弹确认 |
| `write_file` | 写 UTF-8 文本；默认只预览，`confirm=true` 落盘；已存在须显式 `overwrite` 或 `append` |
| `list_files` | 列目录文件与子目录，配合 `read_file` 用 |

**写入与编辑**

| 工具 | 功能 |
|---|---|
| `transform_entities` | 一批实体做 `move/copy/rotate/scale/set_layer/set_color/set_linetype/mirror/offset`。`offset` 传 `distance`，正负定方向，原对象保留、新曲线回 `new_handles`；`mirror` 给 `mirror_line` 或 `axis`+`base_point`，`copy:true` 保留原件 |
| `draw_entities` | 批量画 line / polyline（bulges 圆弧段）/ circle / arc / text / mtext / point / table，可指定图层与线型 |
| `replace_text` | 批量替换 TEXT/MTEXT/块属性；默认精确匹配，`substring=true` 子串；默认只预览 |
| `delete_entity` | 删指定 handle，必须 `confirm=true` |
| `undo` | 撤销 CadAI 自己做过的最近 N 步写入（账本回放，不是 CAD 原生撤销） |

**图纸级**

| 工具 | 功能 |
|---|---|
| `new_drawing` | 新建空图并切为当前图，可用模板或直接落 `path`；已存在须 `overwrite=true`+`confirm=true` |
| `open_drawing` | 打开 .dwg 并切为当前图；已打开只切换，`readonly=true` 只读打开 |
| `save_drawing` | 保存当前图，不传 `path` 存回原文件；默认预览，`confirm=true` 才落盘 |
| `close_drawing` | 关当前图，必须给 `path` 先另存或 `discard=true` 丢弃修改 |

**维护与校验**

| 工具 | 功能 |
|---|---|
| `set_units` | 设 INSUNITS，只改单位标记不动几何 |
| `purge_unused` | 清未使用的块/图层/文字样式/标注样式/线型，不碰几何；默认只回候选数，`confirm=true` 才清 |
| `set_layer_state` | 批量开关/冻结/锁定图层，支持 `except` 排除 |
| `check_drawing` | 只读自检：空文字、退化几何、丢块、代理对象、图层异常、缺字体、单位未定义等；可按 `requirements` 验收，改完图必须调 |
| `inspect` | `snapshot` 建改动基线落文件、`bounds` 看整体及分层范围、`diff` 对比基线给出增删改 |
| `apply_ops` | 原子批：多个写操作同一事务执行，任一失败整批回滚；默认 `dry_run=true` 只回计划 |
| `get_text_styles` | 列出所有文字样式及主字体/大字体文件名 |
| `set_style_font` | 改文字样式字体（天正锁死的字体也能改），默认只预览 |

**坐标与拾取**

| 工具 | 功能 |
|---|---|
| `compute_points` | 按点、handle 几何、轴网相交、两点等分算出精确坐标，返回 `points` / `args_strings` / `deltas` |
| `annotate_coordinate` | 批量标建筑/测量坐标，无需人工点选，自动画圆点+引线+文字 |
| `pick` | 算不出位置时让用户点、框选或拉范围：`point` / `selection` / `window` |

命令行坐标按当前 UCS 解析，非世界 UCS 的图要传 `wcs=true`。

**流程模板（skill）**

| 工具 | 功能 |
|---|---|
| `list_skills` | 列出本机可用的流程模板 |
| `load_skill` | 按名称读取某个 skill 的完整步骤，用前先 `list_skills` 或看 system prompt 的目录 |

---

## 安全约定

- `replace_text`、`delete_entity`、`save_drawing`、`close_drawing` 都要显式 `confirm=true`
- `apply_ops` 默认 `dry_run=true`，预演与真做走同一条代码路径，不会出现「预览 12 处、实际改 13 处」
- `read_file` / `write_file` 有路径白名单；`write_file` 拒绝写可执行脚本
- 错误统一返回 `error` + `code` + `suggestion` + `detail`

---

## 加新工具

见 [`docs/ADD_TOOL.md`](docs/ADD_TOOL.md)。

---

## 许可

[MIT License](LICENSE)。可自由使用、修改、分发，包括商业用途，保留版权声明即可。

`BUILD-FOR-AI.md` 是给 AI 助手看的施工说明，换模型或换人接手时先让它读这份。
